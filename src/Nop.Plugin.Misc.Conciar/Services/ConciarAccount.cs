using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Nop.Core;
using Nop.Core.Caching;
using Nop.Core.Domain.Directory;
using Nop.Data;
using Nop.Services.Helpers;
using Nop.Plugin.Misc.Conciar.Domain;
using Nop.Services.Catalog;
using Nop.Services.Directory;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>The connection to one Conciar business: signing in, and what Conciar said about it.</summary>
public class ConciarAccount(
    StateStore state,
    ConciarApi api,
    IWebHelper webHelper,
    ICurrencyService currencies,
    CurrencySettings currencySettings,
    IStaticCacheManager cache,
    IRepository<ConciarLink> links,
    IRepository<ConciarOrder> orders,
    IRepository<ConciarProduct> goods,
    IRepository<ConciarCorrection> corrections,
    IRepository<ConciarSale> sales,
    IRepository<ConciarHold> holds,
    ConciarSettings settings,
    IProductService products)
{
    public const string CALLBACK = "/Admin/Conciar/Callback";

    public record Choice(int Id, string Name);

    /// <param name="Store">Products, stock, shipments, coupons and gift cards.</param>
    /// <param name="Orders">More packages than Store take orders.</param>
    public record Info(string Guid, string Name, string Currency, string Timezone, string ConnectedBy, bool Rental, bool Store, bool Orders,
        int? SalesChannelId, List<Choice> SalesChannels, int? ShippingMethodId, List<Choice> ShippingMethods);

    private record Login(string State, string Verifier, string ClientId, string RedirectUri, int CustomerId, DateTime UntilUtc);

    /// <summary>The business this shop is connected to, as Conciar described it last; null when there is none.</summary>
    public Task<Info> GetAsync() => state.GetAsync<Info>("account");

    /// <summary>Reads it again: a merchant may have changed packages.</summary>
    public async Task<Info> RefreshAsync() => await KeepAsync(await api.GetAsync("connection"));

    /// <summary>Where Conciar puts what is sold here.</summary>
    public async Task<Info> ChooseAsync(int? salesChannelId, int? shippingMethodId) =>
        await KeepAsync(await api.PostAsync("connection", new { sales_channel_id = salesChannelId, shipping_method_id = shippingMethodId }));

    private async Task<Info> KeepAsync(JsonElement answer)
    {
        var business = answer.GetProperty("organization");
        var features = answer.GetProperty("features");
        List<Choice> choices(string name) => answer.List(name).Select(c => new Choice(c.Number("id") ?? 0, c.Text("name"))).ToList();
        var info = new Info(business.Text("guid"), business.Text("name"), business.Text("currency"), business.Text("timezone"), answer.Text("connected_by"),
            features.Flag("rental"), features.Flag("catalogue"), features.Flag("orders"),
            answer.Number("sales_channel_id"), choices("sales_channels"), answer.Number("shipping_method_id"), choices("shipping_methods"));
        await state.SetAsync("account", info);

        return info;
    }

    /// <summary>Who has the products: <see cref="ConciarSettings.CONCIAR"/>, <see cref="ConciarSettings.SHOP"/>, or null when they aren't linked.</summary>
    public async Task<string> OwnerAsync() => !string.IsNullOrEmpty(settings.Owner) && await GetAsync() is { Store: true } ? settings.Owner : null;

    public async Task<bool> SendsOrdersAsync() => settings.SendOrders && await GetAsync() is { Orders: true };

    public async Task<bool> TakesVouchersAsync() => settings is { Vouchers: true, SendOrders: true } && await GetAsync() is { Store: true } info && info.Currency == await ShopCurrencyAsync();

    /// <summary>nopCommerce keeps prices and orders in the primary store currency.</summary>
    public async Task<string> ShopCurrencyAsync() => (await currencies.GetCurrencyByIdAsync(currencySettings.PrimaryStoreCurrencyId))?.CurrencyCode?.ToUpperInvariant();

    /// <returns>The page of Conciar to send the merchant to.</returns>
    public async Task<string> ConnectAsync(int customerId)
    {
        var shop = webHelper.GetStoreLocation().TrimEnd('/');
        var redirect = shop + CALLBACK;
        var client = await api.RequestAsync(HttpMethod.Post, "/nopcommerce/v1/register", new { site_url = shop, redirect_uri = redirect });
        var login = new Login(Random(), Random(), client.Text("client_id"), redirect, customerId, DateTime.UtcNow.AddMinutes(30));
        await state.SetAsync("login", login, true);

        return QueryHelpers.AddQueryString(ConciarApi.Url + "/oauth/authorize", new Dictionary<string, string>
        {
            ["client_id"] = login.ClientId,
            ["redirect_uri"] = redirect,
            ["response_type"] = "code",
            ["scope"] = "nopcommerce",
            ["state"] = login.State,
            ["code_challenge"] = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(login.Verifier))),
            ["code_challenge_method"] = "S256",
            ["prompt"] = "consent"
        });
    }

    /// <summary>The merchant came back. Only the person who started signing in can finish it.</summary>
    public async Task FinishAsync(string code, string returned, int customerId)
    {
        var login = await state.GetAsync<Login>("login", true);
        if (login is null || string.IsNullOrEmpty(returned) || login.CustomerId != customerId || login.UntilUtc < DateTime.UtcNow
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(login.State), Encoding.UTF8.GetBytes(returned)))
            throw new ConciarException("Your sign-in took too long or was started somewhere else. Try again.", 422, "login_expired");

        await state.ForgetAsync("login");
        if (string.IsNullOrEmpty(code))
            throw new ConciarException("You did not connect Conciar. Nothing was changed.", 422, "login_cancelled");

        var answer = await api.RequestAsync(HttpMethod.Post, "/oauth/token", new
        {
            grant_type = "authorization_code", client_id = login.ClientId, redirect_uri = login.RedirectUri, code_verifier = login.Verifier, code
        });
        await api.StoreAsync(answer, login.ClientId);
        var account = await RefreshAsync();

        if (await state.GetAsync<string>("last_guid") is { } before && before != account.Guid)
        {
            // Another business: what was linked belongs to the previous one, and can't be checked any more.
            foreach (var link in await links.Table.ToListAsync())
            {
                if (await products.GetProductByIdAsync(link.ProductId) is { Deleted: false, Published: true } product)
                {
                    product.Published = false;
                    await products.UpdateProductAsync(product);
                }
            }
            await links.DeleteAsync(l => l.Id > 0);
            await orders.DeleteAsync(o => o.Id > 0);
            // What is for sale stays for sale: nobody can say it isn't there any more.
            await goods.DeleteAsync(g => g.Id > 0);
            await corrections.DeleteAsync(c => c.Id > 0);
            await sales.DeleteAsync(s => s.Id > 0);
            await holds.DeleteAsync(h => h.Id > 0);
            await state.ForgetAsync("categories", "changes", ConciarSales.SINCE, "orders_open_since", "shipments", "stock", "stock_later", "products_changed", ConciarGoods.RUN, ConciarGoods.DONE_AT, ConciarGoods.PROBLEMS);
        }

        await state.SetAsync("last_guid", account.Guid);
        await state.ForgetAsync(ConciarApi.PROBLEM);
        if (await state.GetAsync<long?>("changes") is null)
            await state.SetAsync("changes", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        // Orders from here on go to Conciar, and stay so after connecting again: nothing sold in between is missed.
        if (await state.GetAsync<DateTime?>(ConciarSales.SINCE) is null)
            await state.SetAsync(ConciarSales.SINCE, DateTime.UtcNow);
        await cache.RemoveByPrefixAsync(ConciarDefaults.CACHE_PREFIX);
    }

    /// <summary>
    /// Ends the connection. The links stay, so linked products can't be rented until the shop is
    /// connected again: without Conciar nobody knows what is free.
    /// </summary>
    /// <returns>False when Conciar could not be told.</returns>
    public async Task<bool> DisconnectAsync()
    {
        var told = true;
        try
        {
            await api.DeleteAsync("connection");
        }
        catch (ConciarException e)
        {
            told = e.Status is 401 or 403;
        }

        await api.ForgetTokensAsync();
        await state.ForgetAsync("account");
        await cache.RemoveByPrefixAsync(ConciarDefaults.CACHE_PREFIX);

        return told;
    }

    private static string Random() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
}

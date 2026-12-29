using System.Globalization;
using System.Net;
using System.Text.Json;
using Nop.Core.Caching;
using Nop.Core.Domain.Catalog;
using Nop.Data;
using Nop.Plugin.Misc.Conciar.Domain;
using Nop.Services.Catalog;
using Nop.Services.Customers;
using Nop.Services.Logging;
using Nop.Services.Media;
using Nop.Services.Seo;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>
/// Makes a rental product of everything the business rents out online. A new product gets the name, text
/// and photo from Conciar and is the shop's from then on; the price, and whether it is offered at all,
/// stay Conciar's.
/// </summary>
public class ConciarCatalogue(
    ConciarApi api,
    ConciarAccount account,
    ConciarSettings settings,
    StateStore state,
    IStaticCacheManager cache,
    ILocker locker,
    ILogger logger,
    IHttpClientFactory http,
    IRepository<ConciarLink> links,
    IProductService products,
    IProductTemplateService productTemplates,
    ICategoryService categories,
    ICategoryTemplateService categoryTemplates,
    IPictureService pictures,
    IUrlRecordService urls,
    ICustomerService customers,
    ConciarRentals rentals)
{
    /// <summary>What the merchant sees about the last sync.</summary>
    public class Report
    {
        public DateTime AtUtc { get; set; }
        public int Items { get; set; }
        /// <summary>What needs the merchant's attention.</summary>
        public List<string> Problems { get; set; } = [];
    }

    public Task<Report> LastAsync() => state.GetAsync<Report>("catalogue");

    /// <summary>For the scheduled task: once an hour is enough, prices are asked for when they matter.</summary>
    public async Task SyncWhenDueAsync()
    {
        if (await LastAsync() is not { } last || last.AtUtc < DateTime.UtcNow.AddMinutes(-55))
            await SyncAsync();
    }

    /// <returns>Null when a sync is running already.</returns>
    public async Task<Report> SyncAsync()
    {
        Report report = null;
        await locker.PerformActionWithLockAsync("Conciar.catalogue", TimeSpan.FromMinutes(15), async () => report = await RunAsync());

        return report;
    }

    private async Task<Report> RunAsync()
    {
        var report = new Report();
        var business = await account.RefreshAsync();
        if (!business.Rental)
            return await DoneAsync(report);

        var currency = await account.ShopCurrencyAsync();
        if (business.Currency != currency)
        {
            // Prices would be plain wrong, and Conciar refuses such orders.
            report.Problems.Add($"{business.Name} rents out in {business.Currency}, but the primary store currency here is {currency}. Nothing was synced.");

            return await DoneAsync(report);
        }

        var seen = new HashSet<int>();
        for (int? after = 0; after is not null;)
        {
            var page = await api.GetAsync($"rental/items?limit=100&after={after}");
            foreach (var item in page.GetProperty("items").EnumerateArray())
            {
                seen.Add(item.GetProperty("id").GetInt32());
                report.Items++;
                try
                {
                    if (await SaveAsync(item) is { } problem)
                        report.Problems.Add(problem);
                }
                catch (Exception e) when (e is not ConciarException)
                {
                    // One odd item must not keep the others from the shop.
                    report.Problems.Add($"{item.Text("name")}: could not be saved, see the log.");
                    await logger.ErrorAsync($"Conciar: item {item.Text("id")} could not be saved", e);
                }
            }
            after = page.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.Number ? next.GetInt32() : null;
        }

        foreach (var link in await links.Table.Where(l => l.Offered).ToListAsync())
        {
            if (!seen.Contains(link.ItemId))
                await WithdrawAsync(link);
        }

        return await DoneAsync(report);
    }

    private async Task<Report> DoneAsync(Report report)
    {
        report.AtUtc = DateTime.UtcNow;
        await state.SetAsync("catalogue", report);
        await cache.RemoveByPrefixAsync(ConciarDefaults.CACHE_PREFIX);

        return report;
    }

    /// <returns>What the merchant has to solve, if anything.</returns>
    private async Task<string> SaveAsync(JsonElement item)
    {
        var id = item.GetProperty("id").GetInt32();
        var name = item.Text("name");
        var sku = item.Text("sku");
        var link = await links.Table.FirstOrDefaultAsync(l => l.ItemId == id);

        if (Price(item) is not var (gross, period))
        {
            if (link is { Offered: true })
                await WithdrawAsync(link);

            return $"{name}: has no price in Conciar yet.";
        }

        var product = link is null ? null : await products.GetProductByIdAsync(link.ProductId);
        if (link is not null && (product is null || product.Deleted))
            return $"{name}: its product was deleted here. Choose \"Make it again\" to get it back, or stop offering it online in Conciar.";

        if (product is null && !string.IsNullOrWhiteSpace(sku) && await products.GetProductBySkuAsync(sku) is { Deleted: false } same)
        {
            // Something for sale must never turn into a rental because the codes happen to be the same.
            if (!same.IsRental)
                return $"{name}: \"{same.Name}\" has the same SKU ({sku}) but is not a rental. Turn on \"Is rental\" for it, or give one of them another SKU.";
            if (await links.Table.AnyAsync(l => l.ProductId == same.Id))
                return $"{name}: \"{same.Name}\" has the same SKU ({sku}) and already belongs to another item in Conciar.";
            product = same;
        }

        // As for a customer from the shop's own address; who lives elsewhere sees the tax of there added.
        var price = decimal.Round(await rentals.ShopPriceAsync(product ?? new Product { TaxCategoryId = settings.TaxCategoryId }, gross,
            await customers.GetOrCreateBackgroundTaskUserAsync()), 4);
        product ??= await CreateAsync(item, price, period);

        var back = false;
        if (link is null)
        {
            link = new ConciarLink { ItemId = id, ProductId = product.Id };
            Describe(link, item);
            await links.InsertAsync(link, false);
        }
        else
        {
            Describe(link, item);
            back = link.Hidden && !product.Published;
            link.Hidden = false;
            await links.UpdateAsync(link, false);
        }

        if (back || product.Price != price || product.RentalPricePeriod != period || product.RentalPriceLength != 1 || !product.IsRental)
        {
            product.Published |= back;
            product.IsRental = true;
            product.Price = price;
            product.RentalPricePeriod = period;
            product.RentalPriceLength = 1;
            product.UpdatedOnUtc = DateTime.UtcNow;
            await products.UpdateProductAsync(product);
        }

        return null;
    }

    private static void Describe(ConciarLink link, JsonElement item)
    {
        link.Name = item.Text("name");
        link.Deposit = item.Amount("deposit");
        link.Offered = true;
    }

    /// <summary>Not offered online any more: gone from the shop, back when it is offered again.</summary>
    private async Task WithdrawAsync(ConciarLink link)
    {
        link.Offered = false;
        if (await products.GetProductByIdAsync(link.ProductId) is { Deleted: false, Published: true } product)
        {
            product.Published = false;
            product.UpdatedOnUtc = DateTime.UtcNow;
            await products.UpdateProductAsync(product);
            link.Hidden = true;
        }
        await links.UpdateAsync(link, false);
    }

    /// <summary>
    /// The price in the list ("€ 25 per 1 day(s)"). nopCommerce can't show a price per hour, so that
    /// becomes the price of one day, from pickup to return. For a chosen period Conciar's price counts.
    /// </summary>
    private (decimal Gross, RentalPricePeriod Period)? Price(JsonElement item)
    {
        var rates = item.GetProperty("rates");
        var (gross, period) = (rates.Amount("day"), rates.Amount("week"), rates.Amount("hour")) switch
        {
            ( { } day, _, _) => (day, RentalPricePeriod.Days),
            (_, { } week, _) => (week, RentalPricePeriod.Weeks),
            (_, _, { } hour) => (hour * HoursInADay(), RentalPricePeriod.Days),
            _ => (-1, RentalPricePeriod.Days)
        };

        return gross < 0 ? null : (gross, period);
    }

    private decimal HoursInADay()
    {
        var hours = (decimal)(TimeOnly.ParseExact(settings.ReturnTime, "HH:mm", CultureInfo.InvariantCulture).ToTimeSpan()
            - TimeOnly.ParseExact(settings.PickupTime, "HH:mm", CultureInfo.InvariantCulture).ToTimeSpan()).TotalHours;

        return hours > 0 ? hours : 24 + hours;
    }

    private async Task<Product> CreateAsync(JsonElement item, decimal price, RentalPricePeriod period)
    {
        var now = DateTime.UtcNow;
        var name = item.Text("name");
        var product = new Product
        {
            ProductType = ProductType.SimpleProduct,
            ProductTemplateId = (await productTemplates.GetAllProductTemplatesAsync()).FirstOrDefault()?.Id ?? 0,
            VisibleIndividually = true,
            Name = name.Length > 400 ? name[..400] : name,
            Sku = item.Text("sku"),
            // Conciar has plain text, nopCommerce shows html.
            FullDescription = item.Text("description") is { } text ? "<p>" + WebUtility.HtmlEncode(text.Trim()).Replace("\r", "").Replace("\n", "<br />") + "</p>" : null,
            IsRental = true,
            RentalPriceLength = 1,
            RentalPricePeriod = period,
            Price = price,
            TaxCategoryId = settings.TaxCategoryId,
            // Rentals are picked up and brought back; the merchant can turn shipping on.
            IsShipEnabled = false,
            ManageInventoryMethod = ManageInventoryMethod.DontManageStock,
            OrderMinimumQuantity = 1,
            OrderMaximumQuantity = 10000,
            AllowCustomerReviews = true,
            Published = settings.Publish,
            CreatedOnUtc = now,
            UpdatedOnUtc = now
        };
        await products.InsertProductAsync(product);
        await urls.SaveSlugAsync(product, await urls.ValidateSeNameAsync(product, string.Empty, product.Name, true), 0);

        if (await CategoryAsync(item.GetProperty("category")) is { } categoryId)
            await categories.InsertProductCategoryAsync(new ProductCategory { ProductId = product.Id, CategoryId = categoryId });
        await AddPictureAsync(product, item.Text("image_url"));

        return product;
    }

    /// <summary>The shop's category for one of Conciar's. Made once: a merchant who deletes it doesn't want it.</summary>
    private async Task<int?> CategoryAsync(JsonElement category)
    {
        if (category.Text("id") is not { } id || category.Text("name") is not { Length: > 0 } name)
            return null;

        var known = await state.GetAsync<Dictionary<string, int>>("categories") ?? [];
        if (known.TryGetValue(id, out var existing))
            return await categories.GetCategoryByIdAsync(existing) is { Deleted: false } ? existing : null;

        var now = DateTime.UtcNow;
        var made = new Category
        {
            Name = name,
            CategoryTemplateId = (await categoryTemplates.GetAllCategoryTemplatesAsync()).FirstOrDefault()?.Id ?? 0,
            PageSize = 12,
            AllowCustomersToSelectPageSize = true,
            PageSizeOptions = "12, 24, 48",
            Published = settings.Publish,
            CreatedOnUtc = now,
            UpdatedOnUtc = now
        };
        await categories.InsertCategoryAsync(made);
        await urls.SaveSlugAsync(made, await urls.ValidateSeNameAsync(made, string.Empty, made.Name, true), 0);
        known[id] = made.Id;
        await state.SetAsync("categories", known);

        return made.Id;
    }

    private async Task AddPictureAsync(Product product, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
            return;

        try
        {
            using var client = http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(20);
            client.MaxResponseContentBufferSize = 15 * 1024 * 1024;
            using var response = await client.GetAsync(address);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (!response.IsSuccessStatusCode || type is not ("image/jpeg" or "image/png" or "image/webp" or "image/gif"))
                return;
            var picture = await pictures.InsertPictureAsync(await response.Content.ReadAsByteArrayAsync(), type, await pictures.GetPictureSeNameAsync(product.Name));
            await products.InsertProductPictureAsync(new ProductPicture { ProductId = product.Id, PictureId = picture.Id });
        }
        catch (Exception e)
        {
            // A product without its photo is still a product.
            await logger.WarningAsync($"Conciar: the photo of {product.Name} could not be saved", e);
        }
    }

    /// <summary>For a product that was deleted here: the next sync makes a new one.</summary>
    public async Task MakeAgainAsync(int linkId)
    {
        var link = await links.GetByIdAsync(linkId);
        if (link is not null && await products.GetProductByIdAsync(link.ProductId) is null or { Deleted: true })
            await links.DeleteAsync(link, false);
        await SyncAsync();
    }
}

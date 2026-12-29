using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Nop.Core;
using Nop.Core.Caching;
using Nop.Core.Domain.Catalog;
using Nop.Data;
using Nop.Plugin.Misc.Conciar.Domain;
using Nop.Plugin.Misc.Conciar.Infrastructure;
using Nop.Plugin.Misc.Conciar.Services;
using Nop.Services.Catalog;
using Nop.Services.Configuration;
using Nop.Services.Localization;
using Nop.Services.Messages;
using Nop.Services.Security;
using Nop.Services.Tax;
using Nop.Web.Framework;
using Nop.Web.Framework.Controllers;
using Nop.Web.Framework.Mvc.Filters;

namespace Nop.Plugin.Misc.Conciar.Controllers;

/// <summary>The plugin's page in the administration.</summary>
[Area(AreaNames.ADMIN)]
[AuthorizeAdmin]
[AutoValidateAntiforgeryToken]
public class ConciarController(
    ConciarAccount account,
    ConciarCatalogue catalogue,
    ConciarOrders orders,
    ConciarGoods goods,
    ConciarStock stock,
    ConciarSales sales,
    ConciarSettings settings,
    StateStore state,
    IRepository<ConciarLink> links,
    IRepository<ConciarOrder> rows,
    IRepository<ConciarProduct> goodsLinks,
    IRepository<ConciarSale> saleRows,
    ICategoryService categories,
    CatalogSettings catalogSettings,
    IProductService products,
    ISettingService settingService,
    IStaticCacheManager cache,
    ITaxCategoryService taxCategories,
    ILocalizationService localization,
    INotificationService notifications,
    IWorkContext workContext) : BasePluginController
{
    private const string VIEW = "~/Plugins/Misc.Conciar/Views/Configure.cshtml";

    [HttpGet, CheckPermission(StandardPermission.Configuration.MANAGE_PLUGINS)]
    public async Task<IActionResult> Configure() => View(VIEW, await FillAsync(new ConfigureModel
    {
        PickupTime = settings.PickupTime, ReturnTime = settings.ReturnTime, TaxCategoryId = settings.TaxCategoryId, Publish = settings.Publish,
        Owner = settings.Owner, CategoryId = settings.CategoryId, SendOrders = settings.SendOrders, Vouchers = settings.Vouchers,
        SalesChannelId = (await account.GetAsync())?.SalesChannelId, ShippingMethodId = (await account.GetAsync())?.ShippingMethodId
    }));

    [HttpPost, CheckPermission(StandardPermission.Configuration.MANAGE_PLUGINS)]
    public async Task<IActionResult> Configure(ConfigureModel model)
    {
        if (!ModelState.IsValid)
            return View(VIEW, await FillAsync(model));

        var info = await account.GetAsync();
        var ownerBefore = await account.OwnerAsync();
        var ordersBefore = await account.SendsOrdersAsync();
        if (ownerBefore is not null)
            await stock.ObserveAsync(); // What changed until now, as it was set up until now.
        var takenBefore = await stock.TakenAsync();
        if (ordersBefore && !model.SendOrders)
        {
            if (ownerBefore is not null)
                await stock.OrdersStopAsync();
            await sales.SwitchedAsync(false);
        }
        settings.PickupTime = model.PickupTime;
        settings.ReturnTime = model.ReturnTime;
        settings.TaxCategoryId = model.TaxCategoryId;
        settings.Publish = model.Publish;
        settings.Owner = string.IsNullOrEmpty(model.Owner) ? null : model.Owner;
        settings.CategoryId = model.CategoryId;
        settings.SendOrders = model.SendOrders;
        settings.Vouchers = model.Vouchers;
        await settingService.SaveSettingAsync(settings);
        await cache.RemoveByPrefixAsync(ConciarDefaults.CACHE_PREFIX);
        if (!ordersBefore && await account.SendsOrdersAsync())
            await sales.SwitchedAsync(true);
        await goods.SwitchedAsync(ownerBefore, ordersBefore, takenBefore);
        if (info is { Orders: true } && (info.SalesChannelId != model.SalesChannelId || info.ShippingMethodId != model.ShippingMethodId))
        {
            try
            {
                await account.ChooseAsync(model.SalesChannelId, model.ShippingMethodId);
            }
            catch (ConciarException e)
            {
                notifications.ErrorNotification($"The sales channel and shipping method were not saved: {e.Message}");
            }
        }
        notifications.SuccessNotification(await localization.GetResourceAsync("Admin.Plugins.Saved"));

        return Back();
    }

    [HttpPost, CheckPermission(StandardPermission.Configuration.MANAGE_PLUGINS)]
    public Task<IActionResult> Connect() => TryAsync(async () => Redirect(await account.ConnectAsync((await workContext.GetCurrentCustomerAsync()).Id)));

    /// <summary>Conciar sends the merchant back here.</summary>
    [HttpGet, CheckPermission(StandardPermission.Configuration.MANAGE_PLUGINS)]
    public Task<IActionResult> Callback(string code, string state) => TryAsync(async () =>
    {
        await account.FinishAsync(code, state, (await workContext.GetCurrentCustomerAsync()).Id);
        notifications.SuccessNotification($"This shop is connected to {(await account.GetAsync()).Name}. Check the settings below, then choose \"Sync now\".");

        return Back();
    });

    [HttpPost, CheckPermission(StandardPermission.Configuration.MANAGE_PLUGINS)]
    public async Task<IActionResult> Disconnect()
    {
        if (await account.DisconnectAsync())
            notifications.SuccessNotification("This shop is no longer connected. Linked rentals can't be booked here until you connect it again.");
        else
            notifications.WarningNotification("This shop is no longer connected, but Conciar could not be told. End the session in my.conciar.com too, under Settings → Security → Logged-in devices.");

        return Back();
    }

    [HttpPost, CheckPermission(StandardPermission.Configuration.MANAGE_PLUGINS)]
    public Task<IActionResult> Sync() => TryAsync(async () =>
    {
        await orders.SendPendingAsync(all: true);
        await orders.PullChangesAsync();
        Tell(await catalogue.SyncAsync());
        if (!await goods.SyncAsync(45, all: true))
            notifications.WarningNotification("Products and orders are being synced already.");
        else if ((await goods.StatusAsync()).Busy)
            notifications.SuccessNotification("There are many products. The rest follows by itself in the next minutes.");

        return Back();
    });

    [HttpPost, CheckPermission(StandardPermission.Configuration.MANAGE_PLUGINS)]
    public Task<IActionResult> MakeAgain(int id) => TryAsync(async () =>
    {
        await catalogue.MakeAgainAsync(id);

        return Back();
    });

    private void Tell(ConciarCatalogue.Report report)
    {
        if (report is null)
            notifications.WarningNotification("A sync is running already.");
        else if (report.Problems.Count > 0)
            notifications.WarningNotification($"Synced {report.Items} rental item(s), {report.Problems.Count} need(s) your attention.");
        else
            notifications.SuccessNotification(report.Items > 0 ? $"Synced {report.Items} rental item(s)." : "Synced.");
    }

    private async Task<IActionResult> TryAsync(Func<Task<IActionResult>> action)
    {
        try
        {
            return await action();
        }
        catch (ConciarException e)
        {
            notifications.ErrorNotification(e.Message);

            return Back();
        }
    }

    private RedirectToRouteResult Back() => RedirectToRoute(RouteProvider.CONFIGURE, new { action = "Configure" });

    private async Task<ConfigureModel> FillAsync(ConfigureModel model)
    {
        model.Account = await account.GetAsync();
        model.Problem = await state.GetAsync<string>(ConciarApi.PROBLEM);
        model.ShopCurrency = await account.ShopCurrencyAsync();
        model.Catalogue = await catalogue.LastAsync();
        model.TaxCategories = [new SelectListItem("---", "0"), .. (await taxCategories.GetAllTaxCategoriesAsync()).Select(c => new SelectListItem(c.Name, c.Id.ToString()))];

        var all = await links.Table.OrderBy(l => l.Name).ToListAsync();
        var found = (await products.GetProductsByIdsAsync(all.Select(l => l.ProductId).ToArray())).ToDictionary(p => p.Id);
        model.Products = all.Select(l => found.TryGetValue(l.ProductId, out var product)
            ? new ConfigureModel.Row(l.Id, l.ProductId, l.Name, l.Offered, product.Deleted, product.Published)
            : new ConfigureModel.Row(l.Id, l.ProductId, l.Name, l.Offered, true, false)).ToList();
        model.Waiting = (await rows.Table.Where(r => r.Pending && r.OrderId > 0 && r.Attempts > 0).OrderByDescending(r => r.OrderId).Take(50).ToListAsync())
            .Select(r => new ConfigureModel.WaitingOrder(r.OrderId, r.Error))
            .Concat((await saleRows.Table.Where(r => r.Pending && r.Attempts > 0).OrderByDescending(r => r.OrderId).Take(50).ToListAsync()).Select(r => new ConfigureModel.WaitingOrder(r.OrderId, r.Error))).ToList();

        model.Owners = [new("Not linked", ""), new("Conciar: its products come to this shop", ConciarSettings.CONCIAR), new("This shop: its products go to Conciar", ConciarSettings.SHOP)];
        model.Categories = [new("---", "0")];
        var tree = await categories.GetAllCategoriesAsync(showHidden: true);
        foreach (var category in tree)
            model.Categories.Add(new SelectListItem(await categories.GetFormattedBreadCrumbAsync(category, tree), category.Id.ToString()));
        model.SalesChannels = [new("---", ""), .. (model.Account?.SalesChannels ?? []).Select(c => new SelectListItem(c.Name, c.Id.ToString()))];
        model.ShippingMethods = [new("---", ""), .. (model.Account?.ShippingMethods ?? []).Select(c => new SelectListItem(c.Name, c.Id.ToString()))];
        model.Goods = await goods.StatusAsync();
        model.Linked = (await goodsLinks.Table.CountAsync(l => l.CombinationId == 0), await saleRows.Table.CountAsync(s => s.Reference != null));
        model.IgnoresDiscounts = catalogSettings.IgnoreDiscounts;

        return model;
    }
}

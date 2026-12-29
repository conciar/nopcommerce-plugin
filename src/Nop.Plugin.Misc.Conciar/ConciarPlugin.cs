using Nop.Core.Domain.Cms;
using Nop.Core.Domain.ScheduleTasks;
using Nop.Plugin.Misc.Conciar.Components;
using Nop.Plugin.Misc.Conciar.Infrastructure;
using Nop.Plugin.Misc.Conciar.Services;
using Nop.Services.Cms;
using Nop.Services.Common;
using Nop.Services.Configuration;
using Nop.Services.Localization;
using Nop.Services.Plugins;
using Nop.Services.ScheduleTasks;
using Nop.Web.Framework.Infrastructure;
using Nop.Web.Framework.Mvc.Routing;

namespace Nop.Plugin.Misc.Conciar;

/// <summary>Sell and rent out in this shop what the business has in Conciar.</summary>
public class ConciarPlugin(
    ILocalizationService localization,
    ISettingService settings,
    IScheduleTaskService tasks,
    INopUrlHelper urls,
    ConciarVouchers vouchers,
    WidgetSettings widgets) : BasePlugin, IMiscPlugin, IWidgetPlugin
{
    public bool HideInWidgetList => true;

    public override string GetConfigurationPageUrl() => urls.RouteUrl(RouteProvider.CONFIGURE, new { action = "Configure" });

    public Task<IList<string>> GetWidgetZonesAsync() => Task.FromResult<IList<string>>([PublicWidgetZones.ProductPriceTop]);

    public Type GetWidgetViewComponent(string widgetZone) => typeof(RentalViewComponent);

    public override async Task InstallAsync()
    {
        await settings.SaveSettingAsync(new ConciarSettings());

        if (!widgets.ActiveWidgetSystemNames.Contains(ConciarDefaults.SYSTEM_NAME))
        {
            widgets.ActiveWidgetSystemNames.Add(ConciarDefaults.SYSTEM_NAME);
            await settings.SaveSettingAsync(widgets);
        }

        if (await tasks.GetTaskByTypeAsync(SyncTask.TYPE) is null)
            await tasks.InsertTaskAsync(new ScheduleTask { Name = "Conciar", Seconds = 300, Type = SyncTask.TYPE, Enabled = true, LastEnabledUtc = DateTime.UtcNow, StopOnError = false });

        await localization.AddOrUpdateLocaleResourceAsync(new Dictionary<string, string>
        {
            // What customers see. The merchant can translate it under Configuration → Languages.
            [$"{ConciarDefaults.LOCALES}.Shop.Available"] = "Available",
            [$"{ConciarDefaults.LOCALES}.Shop.AvailableCount"] = "{0} available",
            [$"{ConciarDefaults.LOCALES}.Shop.Booked"] = "{0} is already booked in this period. Choose other dates.",
            [$"{ConciarDefaults.LOCALES}.Shop.NotEnough"] = "Only {1} × {0} free in this period.",
            [$"{ConciarDefaults.LOCALES}.Shop.TooSoon"] = "This is too soon for us to have it ready. Choose a later start date.",
            [$"{ConciarDefaults.LOCALES}.Shop.TooFar"] = "You can't book this far ahead yet.",
            [$"{ConciarDefaults.LOCALES}.Shop.TooLong"] = "This period is too long to book online.",
            [$"{ConciarDefaults.LOCALES}.Shop.InvalidPeriod"] = "Choose a return date after the start date.",
            [$"{ConciarDefaults.LOCALES}.Shop.NotOffered"] = "This can't be rented online at the moment.",
            [$"{ConciarDefaults.LOCALES}.Shop.Unreachable"] = "Rentals can't be booked right now. Try again in a few minutes.",
            [$"{ConciarDefaults.LOCALES}.Shop.Times"] = "Pick up from {0}, bring back before {1}.",
            [$"{ConciarDefaults.LOCALES}.Shop.Deposit"] = "Deposit: {0}, paid at pickup.",

            [$"{ConciarDefaults.LOCALES}.Shop.VoucherChanged"] = "The value of your coupon or gift card has changed. Check the new total, then confirm your order again.",
            [$"{ConciarDefaults.LOCALES}.Shop.VoucherUnreachable"] = "Your coupon or gift card can't be checked right now. Try again in a moment, or remove it to order without it.",
            [$"{ConciarDefaults.LOCALES}.Shop.VoucherNoGoods"] = "This code can be used for products, not for rentals.",

            [$"{ConciarDefaults.LOCALES}.Fields.Owner"] = "Who has your products?",
            [$"{ConciarDefaults.LOCALES}.Fields.Owner.Hint"] = "For products you sell, not rentals. Choose where you add products and change prices; the other side follows. Stock is always shared.",
            [$"{ConciarDefaults.LOCALES}.Fields.CategoryId"] = "Category for products",
            [$"{ConciarDefaults.LOCALES}.Fields.CategoryId.Hint"] = "Your categories in Conciar come below this one. Without one they come at the top.",
            [$"{ConciarDefaults.LOCALES}.Fields.SendOrders"] = "Send orders to Conciar",
            [$"{ConciarDefaults.LOCALES}.Fields.SendOrders.Hint"] = "Paid orders appear in Conciar with their customer, and what you ship there is marked as shipped here. Rentals always go to Conciar.",
            [$"{ConciarDefaults.LOCALES}.Fields.Vouchers"] = "Accept coupons and gift cards from Conciar",
            [$"{ConciarDefaults.LOCALES}.Fields.Vouchers.Hint"] = "Customers enter the code in the cart. Orders have to go to Conciar for this.",
            [$"{ConciarDefaults.LOCALES}.Fields.SalesChannelId"] = "Sales channel in Conciar",
            [$"{ConciarDefaults.LOCALES}.Fields.SalesChannelId.Hint"] = "Orders from this shop are counted there.",
            [$"{ConciarDefaults.LOCALES}.Fields.ShippingMethodId"] = "Shipping method in Conciar",
            [$"{ConciarDefaults.LOCALES}.Fields.ShippingMethodId.Hint"] = "For orders whose shipping method has no namesake in Conciar.",

            [$"{ConciarDefaults.LOCALES}.Fields.PickupTime"] = "Pickup time",
            [$"{ConciarDefaults.LOCALES}.Fields.PickupTime.Hint"] = "Customers choose dates. A rental starts at this time on its first day (in the time zone of your business in Conciar), for example 09:00.",
            [$"{ConciarDefaults.LOCALES}.Fields.ReturnTime"] = "Return time",
            [$"{ConciarDefaults.LOCALES}.Fields.ReturnTime.Hint"] = "And ends at this time on its last day, for example 17:00. When it is earlier than the pickup time, a rental takes at least one night.",
            [$"{ConciarDefaults.LOCALES}.Fields.TaxCategoryId"] = "Tax category",
            [$"{ConciarDefaults.LOCALES}.Fields.TaxCategoryId.Hint"] = "For products made from Conciar. Choose the one with the same VAT rate as in Conciar: the price stays Conciar's, this decides how much of it is VAT.",
            [$"{ConciarDefaults.LOCALES}.Fields.Publish"] = "Publish new products",
            [$"{ConciarDefaults.LOCALES}.Fields.Publish.Hint"] = "Turn off to look at new products first and publish them yourself."
        });

        await base.InstallAsync();
    }

    public override async Task UninstallAsync()
    {
        await vouchers.ForgetAsync(DateTime.UtcNow.AddDays(1));
        if (widgets.ActiveWidgetSystemNames.Remove(ConciarDefaults.SYSTEM_NAME))
            await settings.SaveSettingAsync(widgets);
        if (await tasks.GetTaskByTypeAsync(SyncTask.TYPE) is { } task)
            await tasks.DeleteTaskAsync(task);
        await settings.DeleteSettingAsync<ConciarSettings>();
        await localization.DeleteLocaleResourcesAsync(ConciarDefaults.LOCALES);

        await base.UninstallAsync();
    }
}

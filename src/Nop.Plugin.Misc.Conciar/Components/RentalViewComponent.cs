using Microsoft.AspNetCore.Mvc;
using Nop.Plugin.Misc.Conciar.Services;
using Nop.Services.Catalog;
using Nop.Services.Directory;
using Nop.Core;
using Nop.Web.Framework.Components;
using Nop.Web.Models.Catalog;

namespace Nop.Plugin.Misc.Conciar.Components;

/// <summary>Under the dates on a product page: whether it is free, when to come and the deposit. Closes booked days in the calendar.</summary>
public class RentalViewComponent(ConciarRentals rentals, ConciarSettings settings, IPriceFormatter prices, ICurrencyService currencies, IWorkContext workContext) : NopViewComponent
{
    /// <param name="Overnight">Bringing back is earlier in the day than picking up, so the last day itself doesn't have to be free.</param>
    public record Model(int ProductId, string Times, string Deposit, bool Overnight);

    public async Task<IViewComponentResult> InvokeAsync(string widgetZone, object additionalData)
    {
        if (additionalData is not ProductDetailsModel { IsRental: true } product || await rentals.LinkAsync(product.Id) is not { Offered: true } link)
            return Content(string.Empty);

        string deposit = null;
        if (link.Deposit is > 0)
        {
            var amount = await currencies.ConvertFromPrimaryStoreCurrencyAsync(link.Deposit.Value, await workContext.GetWorkingCurrencyAsync());
            deposit = await rentals.TextAsync("Deposit", await prices.FormatPriceAsync(amount, true, false));
        }

        return View("~/Plugins/Misc.Conciar/Views/Rental.cshtml", new Model(product.Id,
            await rentals.TextAsync("Times", settings.PickupTime, settings.ReturnTime), deposit,
            string.CompareOrdinal(settings.ReturnTime, settings.PickupTime) <= 0));
    }
}

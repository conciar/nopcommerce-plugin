using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Nop.Plugin.Misc.Conciar.Services;
using Nop.Services.Catalog;
using Nop.Web.Framework.Controllers;

namespace Nop.Plugin.Misc.Conciar.Controllers;

/// <summary>What the calendar on a product page asks: public, and only about products that are for rent.</summary>
public class ConciarRentalController(ConciarRentals rentals, IProductService products) : BaseController
{
    /// <summary>GET conciar/month/{productId}/{2026-07}: how many are free per day.</summary>
    [HttpGet]
    public async Task<IActionResult> Month(int productId, string month)
    {
        // Only months a customer can really look at, so nobody can fill the cache with others.
        if (!DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first)
            || first < DateTime.UtcNow.AddMonths(-2) || first > DateTime.UtcNow.AddMonths(25) || await LinkAsync(productId) is not { } link)
            return NotFound();

        try
        {
            return Json(await rentals.MonthAsync(link.ItemId, month));
        }
        catch (ConciarException)
        {
            return StatusCode(503); // the calendar stays open; the dates are checked again in the cart
        }
    }

    /// <summary>GET conciar/period/{productId}/{2026-07-10}/{2026-07-12}</summary>
    [HttpGet]
    public async Task<IActionResult> Period(int productId, string start, string end)
    {
        if (!Date(start, out var from) || !Date(end, out var to) || to < from || (to - from).TotalDays > 1100 || await LinkAsync(productId) is not { } link)
            return NotFound();

        try
        {
            var quote = await rentals.QuoteAsync(link.ItemId, from, to);
            var text = quote switch
            {
                { Problem: { } problem } => await rentals.ProblemAsync(problem, link.Name),
                { Available: < 1 } => await rentals.TextAsync("Booked", link.Name),
                { Available: 1 } => await rentals.TextAsync("Available"),
                _ => await rentals.TextAsync("AvailableCount", quote.Available)
            };

            return Json(new { ok = quote.Problem is null && quote.Available > 0, text });
        }
        catch (ConciarException)
        {
            return Json(new { ok = false, text = await rentals.TextAsync("Unreachable") });
        }
    }

    private async Task<ConciarRentals.Link> LinkAsync(int productId) =>
        await rentals.LinkAsync(productId) is { Offered: true } link && await products.GetProductByIdAsync(productId) is { Published: true, Deleted: false } ? link : null;

    private static bool Date(string text, out DateTime date) => DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}

using System.Globalization;
using Nop.Core.Caching;
using Nop.Core.Domain.Catalog;
using Nop.Core.Domain.Orders;
using Nop.Core.Domain.Tax;
using Nop.Services.Tax;
using Nop.Core.Domain.Customers;
using Nop.Data;
using Nop.Plugin.Misc.Conciar.Domain;
using Nop.Services.Catalog;
using Nop.Services.Localization;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>
/// What a linked product costs for a period and whether it is free: always as Conciar says. Answers are
/// remembered for a minute; what counts in the end is the hold at checkout (<see cref="ConciarOrders"/>).
/// </summary>
public class ConciarRentals(
    ConciarApi api,
    ConciarSettings settings,
    IStaticCacheManager cache,
    IRepository<ConciarLink> links,
    ILocalizationService localization,
    IProductService products,
    ITaxService taxes,
    TaxSettings taxSettings)
{
    public class Link
    {
        public int ProductId { get; set; }
        public int ItemId { get; set; }
        public string Name { get; set; }
        public decimal? Deposit { get; set; }
        public bool Offered { get; set; }
    }

    public class Quote
    {
        /// <summary>Why it can't be booked for this period ("too_soon"...). Null: it can.</summary>
        public string Problem { get; set; }
        public int Available { get; set; }
        /// <summary>One item for the period, VAT included.</summary>
        public decimal Price { get; set; }
        public string Label { get; set; }
        public decimal? Deposit { get; set; }
    }

    /// <summary>
    /// True while an order is being placed. Its items are held in Conciar by then, so they are not free
    /// any more for anybody, this order included; and its price must be Conciar's or none.
    /// </summary>
    public bool Placing { get; set; }

    // ---------------------------------------------------------------- links

    public async Task<Link> LinkAsync(int productId)
    {
        var all = await cache.GetAsync(ConciarDefaults.Links, async () => (await links.Table.ToListAsync())
            .Select(l => new Link { ProductId = l.ProductId, ItemId = l.ItemId, Name = l.Name, Deposit = l.Deposit, Offered = l.Offered }).ToList());

        return all.FirstOrDefault(l => l.ProductId == productId);
    }

    // ---------------------------------------------------------------- periods

    /// <summary>nopCommerce's dates as Conciar's times ("2026-07-01 09:00", the business's own time).</summary>
    public (string Pickup, string Return) Period(DateTime start, DateTime end) =>
        ($"{start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} {settings.PickupTime}", $"{end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)} {settings.ReturnTime}");

    /// <exception cref="ConciarException">Conciar gave no answer (a period that can't be booked is an answer).</exception>
    public async Task<Quote> QuoteAsync(int itemId, DateTime start, DateTime end)
    {
        var (pickup, @return) = Period(start, end);
        var key = ConciarDefaults.Quote(itemId, pickup, @return);
        if (await cache.GetAsync<Quote>(key) is { } known)
            return known;

        var answer = await AskAsync(async () =>
        {
            try
            {
                var data = await api.GetAsync($"rental/quote?item={itemId}&pickup_at={Uri.EscapeDataString(pickup)}&return_at={Uri.EscapeDataString(@return)}", 5);

                return new Quote
                {
                    Available = data.GetProperty("available").GetInt32(),
                    // Never a free rental because an answer couldn't be read.
                    Price = data.Amount("price") ?? throw new ConciarException("Conciar gave no price. Try again in a moment.", 0, "unreachable"),
                    Label = data.Text("label"),
                    Deposit = data.Amount("deposit")
                };
            }
            catch (ConciarException e) when (e.Status == 422)
            {
                return new Quote { Problem = e.Code };
            }
        });
        await cache.SetAsync(key, answer);

        return answer;
    }

    /// <summary>For the calendar: how many are free on each day of a month ("2026-07").</summary>
    public async Task<Dictionary<string, int>> MonthAsync(int itemId, string month)
    {
        var key = ConciarDefaults.Month(itemId, month);
        if (await cache.GetAsync<Dictionary<string, int>>(key) is { } known)
            return known;

        var days = await AskAsync(async () =>
        {
            var data = await api.GetAsync($"rental/days?item={itemId}&from={month}-01&days=31&pickup_time={Uri.EscapeDataString(settings.PickupTime)}&return_time={Uri.EscapeDataString(settings.ReturnTime)}", 5);

            return data.GetProperty("days").EnumerateObject().ToDictionary(d => d.Name, d => d.Value.GetInt32());
        });
        await cache.SetAsync(key, days);

        return days;
    }

    /// <summary>When Conciar doesn't answer, nobody waits for it again for a minute: the shop stays fast.</summary>
    private async Task<T> AskAsync<T>(Func<Task<T>> question)
    {
        if (!Placing && await cache.GetAsync<string>(ConciarDefaults.Down) is not null)
            throw new ConciarException("Conciar could not be reached. Try again in a moment.", 0, "unreachable");

        try
        {
            return await question();
        }
        catch (ConciarException e) when (e.Temporary)
        {
            await cache.SetAsync(ConciarDefaults.Down, e.Code);
            throw;
        }
    }

    public Task ForgetAvailabilityAsync() => cache.RemoveByPrefixAsync(ConciarDefaults.AVAILABILITY_PREFIX);

    // ---------------------------------------------------------------- price

    /// <summary>
    /// The price per nopCommerce rental period that makes the whole rental cost what Conciar asks;
    /// null when nopCommerce's own price has to do (Conciar can't be reached; checkout is closed then).
    /// </summary>
    public async Task<decimal?> PeriodPriceAsync(Product product, Customer customer, DateTime? start, DateTime? end)
    {
        if (!product.IsRental || start is null || end is null || await LinkAsync(product.Id) is not { Offered: true } link)
            return null;

        Quote quote;
        try
        {
            quote = await QuoteAsync(link.ItemId, start.Value, end.Value);
        }
        catch (ConciarException) when (!Placing)
        {
            return null;
        }

        if (quote.Problem is not null)
            return Placing ? throw new ConciarException(await ProblemAsync(quote.Problem, link.Name), 422, quote.Problem) : null;

        return await ShopPriceAsync(product, quote.Price, customer) / products.GetRentalPeriods(product, start.Value, end.Value);
    }

    /// <summary>
    /// A price of Conciar (VAT included) the way this shop keeps its prices. In a shop with prices without
    /// tax, that is without the tax this shop is going to add, whatever its rate is (none, in a shop that has
    /// no tax set up): in the end the customer pays what Conciar asks.
    /// </summary>
    public async Task<decimal> ShopPriceAsync(Product product, decimal price, Customer customer) => taxSettings.PricesIncludeTax
        ? price
        : (await taxes.GetProductPriceAsync(product, product.TaxCategoryId, price, false, customer, true)).price;

    // ---------------------------------------------------------------- can it be rented?

    /// <summary>What to tell a customer who wants this product for this period; null when it is fine.</summary>
    /// <param name="cart">What is in the cart already; the same product in an overlapping period takes from the same stock.</param>
    public async Task<string> WarningAsync(Product product, DateTime? start, DateTime? end, int quantity, IEnumerable<ShoppingCartItem> cart, int exceptCartItemId = 0)
    {
        if (Placing || quantity < 1 || await LinkAsync(product.Id) is not { } link)
            return null;

        if (!product.IsRental || !link.Offered)
            return await TextAsync("NotOffered", link.Name);

        // Without dates nopCommerce asks for them itself.
        if (start is null || end is null || end < start)
            return null;

        Quote quote;
        try
        {
            quote = await QuoteAsync(link.ItemId, start.Value, end.Value);
        }
        catch (ConciarException)
        {
            return await TextAsync("Unreachable");
        }

        if (quote.Problem is not null)
            return await ProblemAsync(quote.Problem, link.Name);

        var also = cart.Where(i => i.ProductId == product.Id && i.Id != exceptCartItemId && i.ShoppingCartType == ShoppingCartType.ShoppingCart
                && i.RentalStartDateUtc <= end && i.RentalEndDateUtc >= start).Sum(i => i.Quantity);
        if (quote.Available >= quantity + also)
            return null;

        return quote.Available < 1 ? await TextAsync("Booked", link.Name) : await TextAsync("NotEnough", link.Name, quote.Available);
    }

    public async Task<string> ProblemAsync(string code, string name) => code switch
    {
        "too_soon" => await TextAsync("TooSoon"),
        "too_far" => await TextAsync("TooFar"),
        "too_long" => await TextAsync("TooLong"),
        "invalid_period" or "too_short" => await TextAsync("InvalidPeriod"),
        _ => await TextAsync("NotOffered", name)
    };

    public async Task<string> TextAsync(string name, params object[] values) =>
        string.Format(await localization.GetResourceAsync($"{ConciarDefaults.LOCALES}.Shop.{name}"), values);
}

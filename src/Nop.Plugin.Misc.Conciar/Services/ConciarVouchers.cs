using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Nop.Core;
using Nop.Core.Caching;
using Nop.Core.Domain.Catalog;
using Nop.Core.Domain.Customers;
using Nop.Core.Domain.Discounts;
using Nop.Core.Domain.Orders;
using Nop.Data;
using Nop.Plugin.Misc.Conciar.Domain;
using Nop.Services.Catalog;
using Nop.Services.Common;
using Nop.Services.Customers;
using Nop.Services.Discounts;
using Nop.Services.Logging;
using Nop.Services.Orders;
using Nop.Services.Payments;
using Nop.Services.Tax;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>
/// Conciar's coupons and gift cards at checkout. Conciar works out what each code is worth for this cart.
/// For nopCommerce a code is a discount or a gift card of its own, made when someone enters it, that is
/// worth nothing by itself: the amounts are put in where nopCommerce asks for them (the interceptors).
/// </summary>
public class ConciarVouchers(
    ConciarApi api,
    ConciarAccount account,
    ConciarRentals rentals,
    ConciarStock stock,
    IStaticCacheManager cache,
    ILogger logger,
    IHttpContextAccessor http,
    IWorkContext workContext,
    IStoreContext storeContext,
    CatalogSettings catalogSettings,
    IRepository<ConciarVoucher> rows,
    IRepository<ConciarHold> holds,
    IRepository<ConciarSale> sales,
    IRepository<Discount> discountTable,
    IRepository<DiscountUsageHistory> discountUse,
    IRepository<GiftCard> cardTable,
    IRepository<GiftCardUsageHistory> cardUse,
    IRepository<Order> orders,
    IDiscountService discounts,
    IGiftCardService cards,
    ICustomerService customers,
    IShoppingCartService carts,
    IOrderTotalCalculationService totals,
    IProductService products,
    ITaxService taxes,
    IPaymentService payments,
    IGenericAttributeService attributes)
{
    private const int MOST = 10;

    /// <summary>In the database such a gift card has this amount, so without the plugin it is worth nothing.</summary>
    private const decimal TOKEN = 0.01m;

    /// <param name="Kind">Null when Conciar doesn't know the code.</param>
    /// <param name="Taxed">Its amount includes VAT, as a discount does.</param>
    public record Code(string Text, string Kind, bool Valid, string Message, string Label, decimal Amount, bool Shipping, bool Taxed, decimal Balance);

    private class Quote
    {
        public Dictionary<string, object> Body { get; set; }
        public List<Code> Codes { get; set; } = [];
        /// <summary>Why there are no codes.</summary>
        public string Problem { get; set; }
        public decimal Subtotal { get; set; }
        public decimal SubtotalNet { get; set; }
        public decimal Shipping { get; set; }
        public decimal ShippingNet { get; set; }
    }

    private readonly Dictionary<string, Quote> _quotes = [];
    private readonly Dictionary<int, (Code Code, Quote Quote)> _worth = [];
    private readonly HashSet<string> _unknown = [];

    /// <summary>What was reserved for the order that is being placed: from then on nothing else counts.</summary>
    private Quote _fixed;

    private DiscountType? _type;

    /// <summary>True while the cart is worked out without Conciar's codes, to ask Conciar what they are worth.</summary>
    public bool Quiet { get; private set; }

    // ---------------------------------------------------------------- discounts, for nopCommerce

    /// <summary>nopCommerce looks up the discounts of a kind, or the one with a code.</summary>
    public async Task<IList<Discount>> FoundAsync(IList<Discount> found, DiscountType? type, string code)
    {
        if (Quiet)
            return found;
        if (type is DiscountType.AssignedToOrderSubTotal or DiscountType.AssignedToShipping or DiscountType.AssignedToOrderTotal)
            _type = type;
        if (type is DiscountType.AssignedToShipping && await AppliedAsync(await workContext.GetCurrentCustomerAsync(), null) is { Count: > 0 } applied)
        {
            var ids = applied.Where(a => a.Kind == ConciarVoucher.COUPON).Select(a => a.EntityId).ToArray();
            var ours = ids.Length == 0 ? [] : await discountTable.Table.Where(d => ids.Contains(d.Id)).ToListAsync();

            return [.. found, .. ours.Where(o => found.All(f => f.Id != o.Id))];
        }
        if (found.Count > 0 || string.IsNullOrWhiteSpace(code) || type is not null || catalogSettings.IgnoreDiscounts || !await InShopAsync())
            return found;

        return await LookUpAsync(code) is { Kind: ConciarVoucher.COUPON } known ? [await DiscountAsync(known)] : found;
    }

    /// <summary>nopCommerce thinks this discount is fine; does Conciar?</summary>
    public async Task<DiscountValidationResult> ValidateAsync(DiscountValidationResult result, Discount discount, Customer customer, string[] entered)
    {
        if (!result.IsValid || !discount.RequiresCouponCode || !(await OursAsync()).Contains(discount.Id))
            return result;
        if (Quiet)
            return new DiscountValidationResult();

        var quote = await QuoteAsync(customer, entered);
        var code = quote?.Codes.FirstOrDefault(c => Same(c.Text, discount.CouponCode));
        if (code is { Valid: true, Kind: ConciarVoucher.COUPON })
        {
            _worth[discount.Id] = (code, quote);

            return result;
        }

        return new DiscountValidationResult { Errors = (code?.Message ?? quote?.Problem) is { Length: > 0 } reason ? [reason] : [] };
    }

    /// <summary>Adds what Conciar's coupons take off to the best of the shop's own discounts.</summary>
    /// <param name="own">Works out nopCommerce's choice.</param>
    public (List<Discount> Applied, decimal Amount) Prefer(IList<Discount> all, decimal amount, Func<IList<Discount>, (List<Discount>, decimal)> own)
    {
        var ours = all.Where(d => _worth.ContainsKey(d.Id)).ToList();
        if (ours.Count == 0 || Quiet)
            return own(all);

        var (applied, off) = own(all.Except(ours).ToList());
        foreach (var discount in ours)
        {
            var (code, quote) = _worth[discount.Id];
            var of = _type == DiscountType.AssignedToShipping ? quote.Shipping : quote.Subtotal;
            if (code.Shipping != (_type == DiscountType.AssignedToShipping) || code.Amount <= 0 && of > 0)
                continue;
            // nopCommerce counts without tax here, or with it, as the shop is set up: in proportion it is the same.
            var part = of > 0 ? amount * Math.Min(1, code.Amount / of) : code.Shipping ? amount : 0;
            if (part <= 0)
                continue;
            off += part;
            applied.Add(discount);
        }

        return (applied, Math.Min(off, amount));
    }

    // ---------------------------------------------------------------- gift cards, for nopCommerce

    public async Task<IPagedList<GiftCard>> FoundAsync(IPagedList<GiftCard> found, string code)
    {
        if (Quiet || string.IsNullOrWhiteSpace(code) || !await InShopAsync() || (found.Count > 0 && !await rows.Table.AnyAsync(r => r.Kind == ConciarVoucher.GIFT_CARD && r.EntityId == found[0].Id)))
            return found;
        if (await LookUpAsync(code) is not { Kind: ConciarVoucher.GIFT_CARD, Valid: true, Balance: > 0 } known)
            return new PagedList<GiftCard>([], 0, 1);

        return new PagedList<GiftCard>([Copy(found.FirstOrDefault() ?? await CardAsync(known), known.Balance)], 0, 1);
    }

    /// <summary>The gift cards a customer uses, each with what it pays of this order.</summary>
    public async Task<IList<GiftCard>> ActiveAsync(IList<GiftCard> active, Customer customer)
    {
        if (customer is null || active.Count == 0)
            return active;

        var ids = active.Select(a => a.Id).ToArray();
        var ours = (await rows.Table.Where(r => r.Kind == ConciarVoucher.GIFT_CARD && ids.Contains(r.EntityId)).Select(r => r.EntityId).ToListAsync()).ToHashSet();
        if (ours.Count == 0)
            return active;

        var own = active.Where(a => !ours.Contains(a.Id)).ToList();
        var quote = Quiet ? null : await QuoteAsync(customer, null);
        var paying = active.Where(a => ours.Contains(a.Id)).Select(a => (Card: a, Code: quote?.Codes.FirstOrDefault(c => c is { Valid: true, Kind: ConciarVoucher.GIFT_CARD } && Same(c.Text, a.GiftCardCouponCode))))
            .Where(p => p.Code is { Amount: > 0 }).Select(p => Copy(p.Card, p.Code.Amount)).ToList();

        return [.. paying, .. own];
    }

    /// <summary>With another amount, and never saved.</summary>
    private static GiftCard Copy(GiftCard card, decimal amount) => new()
    {
        Id = card.Id, Amount = amount, GiftCardCouponCode = card.GiftCardCouponCode, IsGiftCardActivated = card.IsGiftCardActivated,
        GiftCardTypeId = card.GiftCardTypeId, CreatedOnUtc = card.CreatedOnUtc
    };

    // ---------------------------------------------------------------- codes

    private async Task<bool> InShopAsync() =>
        http.HttpContext?.Request.Path is { } path && !path.StartsWithSegments("/Admin", StringComparison.OrdinalIgnoreCase) && await account.TakesVouchersAsync();

    /// <summary>A code someone typed that this shop doesn't know.</summary>
    private async Task<Code> LookUpAsync(string text)
    {
        text = text.Trim();
        if (text.Length is 0 or > 64 || _unknown.Contains(text.ToLowerInvariant()))
            return null;

        var quote = await AskAsync(await workContext.GetCurrentCustomerAsync(), [text]);
        var code = quote.Codes.FirstOrDefault();
        if (code?.Kind is null)
            _unknown.Add(text.ToLowerInvariant());

        return code;
    }

    private async Task<Discount> DiscountAsync(Code code)
    {
        var text = code.Text.ToLowerInvariant();
        var known = await (from r in rows.Table
                           join d in discountTable.Table on r.EntityId equals d.Id
                           where r.Kind == ConciarVoucher.COUPON && d.CouponCode.ToLower() == text
                           select new { Row = r, Discount = d }).FirstOrDefaultAsync();
        if (known is not null)
        {
            // Not used for a while, so it was put aside.
            known.Discount.IsActive = true;
            await discounts.UpdateDiscountAsync(known.Discount);
            known.Row.CreatedOnUtc = DateTime.UtcNow;
            await rows.UpdateAsync(known.Row, false);

            return known.Discount;
        }

        var discount = new Discount
        {
            Name = "Conciar " + code.Label, AdminComment = "Made by the Conciar plugin. Conciar decides what this coupon is worth; change it there.",
            DiscountType = DiscountType.AssignedToOrderSubTotal, DiscountLimitation = DiscountLimitationType.Unlimited,
            RequiresCouponCode = true, CouponCode = code.Text, IsActive = true
        };
        await discounts.InsertDiscountAsync(discount);
        await RememberAsync(ConciarVoucher.COUPON, discount.Id, code.Label);

        return discount;
    }

    private async Task<GiftCard> CardAsync(Code code)
    {
        var card = new GiftCard { GiftCardType = GiftCardType.Virtual, Amount = TOKEN, IsGiftCardActivated = true, GiftCardCouponCode = code.Text, RecipientName = "Conciar", CreatedOnUtc = DateTime.UtcNow };
        await cards.InsertGiftCardAsync(card);
        await RememberAsync(ConciarVoucher.GIFT_CARD, card.Id, code.Label);

        return card;
    }

    private async Task RememberAsync(string kind, int entityId, string label)
    {
        await rows.InsertAsync(new ConciarVoucher { Kind = kind, EntityId = entityId, Label = label, CreatedOnUtc = DateTime.UtcNow }, false);
        await cache.RemoveAsync(ConciarDefaults.Coupons);
    }

    /// <summary>Discounts that stand for a coupon of Conciar.</summary>
    private async Task<HashSet<int>> OursAsync() =>
        [.. await cache.GetAsync(ConciarDefaults.Coupons, () => rows.Table.Where(r => r.Kind == ConciarVoucher.COUPON).Select(r => r.EntityId).ToListAsync())];

    private record Applied(string Text, string Kind, int EntityId, string Label);

    /// <summary>Conciar's codes in a customer's cart, coupons first.</summary>
    private async Task<List<Applied>> AppliedAsync(Customer customer, string[] entered)
    {
        if (customer is null || !await account.TakesVouchersAsync())
            return [];

        var applied = new List<Applied>();
        var codes = (await customers.ParseAppliedDiscountCouponCodesAsync(customer)).Concat(entered ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim().ToLowerInvariant()).Distinct().ToArray();
        if (codes.Length > 0 && !catalogSettings.IgnoreDiscounts)
            applied.AddRange((await (from r in rows.Table
                                     join d in discountTable.Table on r.EntityId equals d.Id
                                     where r.Kind == ConciarVoucher.COUPON && d.IsActive && codes.Contains(d.CouponCode.ToLower())
                                     orderby r.Id
                                     select new { d.CouponCode, d.Id, r.Label }).ToListAsync()).Select(d => new Applied(d.CouponCode, ConciarVoucher.COUPON, d.Id, d.Label)));
        codes = (await customers.ParseAppliedGiftCardCouponCodesAsync(customer)).Select(c => c.Trim().ToLowerInvariant()).Distinct().ToArray();
        if (codes.Length > 0)
            applied.AddRange((await (from r in rows.Table
                                     join c in cardTable.Table on r.EntityId equals c.Id
                                     where r.Kind == ConciarVoucher.GIFT_CARD && !r.Used && c.IsGiftCardActivated && codes.Contains(c.GiftCardCouponCode.ToLower())
                                     orderby r.Id
                                     select new { c.GiftCardCouponCode, c.Id, r.Label }).ToListAsync()).Select(c => new Applied(c.GiftCardCouponCode, ConciarVoucher.GIFT_CARD, c.Id, c.Label)));

        return applied.DistinctBy(a => a.Text.ToLowerInvariant()).Take(MOST).ToList();
    }

    // ---------------------------------------------------------------- what they are worth

    private async Task<Quote> QuoteAsync(Customer customer, string[] entered)
    {
        if (_fixed is not null)
            return _fixed;

        var applied = await AppliedAsync(customer, entered);
        if (applied.Count == 0)
            return null;

        // One page asks for this many times, and can change the cart in between.
        var cart = await CartAsync(customer);
        var method = await attributes.GetAttributeAsync<string>(customer, NopCustomerDefaults.SelectedPaymentMethodAttribute, (await storeContext.GetCurrentStoreAsync()).Id);
        var shipping = await attributes.GetAttributeAsync<string>(customer, NopCustomerDefaults.SelectedShippingOptionAttribute, (await storeContext.GetCurrentStoreAsync()).Id);
        var key = ConciarUnits.Print(new object[]
        {
            customer.Id, customer.BillingAddressId, customer.ShippingAddressId, method, shipping, applied.Select(a => a.Text).ToArray(),
            cart.Select(i => new { i.Id, i.Quantity, i.AttributesXml, i.RentalStartDateUtc, i.RentalEndDateUtc }).ToArray()
        });
        if (_quotes.TryGetValue(key, out var known))
            return known;

        var quote = await AskAsync(customer, applied.Select(a => a.Text).ToList());
        _quotes[key] = quote;
        if (entered is null && quote.Problem is null)
            await cache.SetAsync(ConciarDefaults.Shown(customer.Id), Worth(quote));

        return quote;
    }

    private static Dictionary<string, decimal> Worth(Quote quote) => quote.Codes.Where(c => c is { Valid: true, Amount: > 0 }).ToDictionary(c => c.Text.ToLowerInvariant(), c => c.Amount);

    private async Task<Quote> AskAsync(Customer customer, List<string> codes, bool fresh = false)
    {
        var quote = await DescribeAsync(customer, codes);
        if (quote.Problem is not null)
            return quote;

        var key = ConciarDefaults.Voucher(ConciarUnits.Print(quote.Body));
        if (!fresh && await cache.GetAsync<List<Code>>(key) is { } known)
            quote.Codes = known;
        else
        {
            try
            {
                quote.Codes = Read(await api.PostAsync("vouchers/check", quote.Body, 8));
                await cache.SetAsync(key, quote.Codes);
            }
            catch (ConciarException e)
            {
                await logger.WarningAsync($"Conciar: coupons and gift cards could not be checked: {e.Message} ({e.Code})");
                quote.Problem = await rentals.TextAsync("VoucherUnreachable");
            }
        }

        return quote;
    }

    private static List<Code> Read(JsonElement answer) => answer.List("codes").Select(c => new Code(c.Text("code"), c.Text("kind"), c.Flag("valid"), c.Text("message"), c.Text("label"),
        c.Amount("amount") ?? 0, c.Flag("shipping"), c.Text("tax") != "none", c.Amount("balance") ?? 0)).ToList();

    private async Task<IList<ShoppingCartItem>> CartAsync(Customer customer) =>
        await carts.GetShoppingCartAsync(customer, ShoppingCartType.ShoppingCart, (await storeContext.GetCurrentStoreAsync()).Id);

    /// <summary>The cart as Conciar has to know it: what is sold, not what is rented out, and with VAT.</summary>
    private async Task<Quote> DescribeAsync(Customer customer, List<string> codes)
    {
        var cart = await CartAsync(customer);
        var lines = new List<object>();
        decimal goods = 0, all = 0;
        // nopCommerce's tax plugins remember the tax of a cart for the rest of the request. The one worked
        // out here is without the codes, so it must not stay, and one from before can't be used here.
        var before = ForgetTax();
        Quiet = true;
        try
        {
            foreach (var item in cart)
            {
                var product = await products.GetProductByIdAsync(item.ProductId);
                var (subTotal, _, _, _) = await carts.GetSubTotalAsync(item, true);
                var total = decimal.Round((await taxes.GetProductPriceAsync(product, subTotal, true, customer)).price, 2);
                all += total;
                if (item.RentalStartDateUtc is not null && await rentals.LinkAsync(item.ProductId) is not null)
                    continue;
                goods += total;
                var key = await stock.KeyAsync(item.ProductId, item.AttributesXml);
                var link = (await stock.LinksAsync([item.ProductId])).FirstOrDefault(l => l.CombinationId == key.CombinationId);
                lines.Add(new { key = item.Id.ToString(), conciar_id = link?.ConciarId, conciar_variant_id = link?.VariantId > 0 ? link.VariantId : (int?)null, sku = string.IsNullOrEmpty(product.Sku) || product.Sku.Length > 100 ? null : product.Sku, total });
            }
            if (lines.Count == 0)
                return new Quote { Problem = await rentals.TextAsync("VoucherNoGoods") };

            var (own, _, _, subtotal, subtotalNet, _, _, _) = await totals.GetShoppingCartSubTotalsAsync(cart);
            var options = Math.Max(0, subtotal - all); // Checkout attributes with a price.
            var part = subtotal > 0 ? Math.Max(0, subtotal - (all - goods)) / subtotal : 1;
            var (shipping, shippingNet, _, _) = await totals.GetShoppingCartShippingTotalsAsync(cart);
            var method = await attributes.GetAttributeAsync<string>(customer, NopCustomerDefaults.SelectedPaymentMethodAttribute, (await storeContext.GetCurrentStoreAsync()).Id);
            var fee = string.IsNullOrEmpty(method) ? 0 : (await taxes.GetPaymentMethodAdditionalFeeAsync(await payments.GetAdditionalHandlingFeeAsync(cart, method), true, customer)).price;
            var (_, onTotal, _, _, _, _) = await totals.GetShoppingCartTotalAsync(cart, false);
            var whole = subtotal - own + (shipping ?? 0) + fee;
            var ofWhole = whole > 0 ? Math.Max(0, whole - (all - goods) * ConciarSums.Left(subtotal, own)) / whole : 1;

            return new Quote
            {
                Subtotal = subtotal, SubtotalNet = subtotalNet, Shipping = decimal.Round(shipping ?? 0, 2), ShippingNet = shippingNet ?? 0,
                Body = new Dictionary<string, object>
                {
                    ["codes"] = codes,
                    ["currency"] = await account.ShopCurrencyAsync(),
                    ["customer_email"] = customer.Email,
                    ["shipping"] = decimal.Round(shipping ?? 0, 2),
                    ["fees"] = decimal.Round(fee + options, 2),
                    ["discount"] = -decimal.Round(own * part + onTotal * ofWhole, 2),
                    ["lines"] = lines
                }
            };
        }
        finally
        {
            Quiet = false;
            ForgetTax();
            foreach (var (key, tax) in before)
                http.HttpContext.Items[key] = tax;
        }
    }

    /// <summary>Takes away the tax totals that tax plugins remember, "nop.TaxTotal" and the like.</summary>
    private List<KeyValuePair<object, object>> ForgetTax()
    {
        var items = http.HttpContext?.Items;
        var found = items?.Where(i => i.Value is TaxTotalResult || (i.Key is string key && key.Contains("TaxTotal"))).ToList() ?? [];
        found.ForEach(i => items.Remove(i.Key));

        return found;
    }

    // ---------------------------------------------------------------- placing an order

    /// <summary>
    /// Takes the coupons and the gift card money in this cart, right before the order is placed.
    /// </summary>
    /// <returns>Null when there are none.</returns>
    /// <exception cref="ConciarException">With what to tell the customer.</exception>
    public async Task<ConciarHold> ReserveAsync(Customer customer, Guid orderGuid)
    {
        var applied = await AppliedAsync(customer, null);
        if (applied.Count == 0)
            return null;

        var quote = await AskAsync(customer, applied.Select(a => a.Text).ToList(), true);
        if (quote.Problem is not null && quote.Body is null)
            return null; // Only rentals: the codes did nothing, and the cart said so.
        if (quote.Problem is not null)
            throw new ConciarException(quote.Problem, 0, "unreachable");

        var worth = Worth(quote);
        if (await cache.GetAsync<Dictionary<string, decimal>>(ConciarDefaults.Shown(customer.Id)) is { } shown && !Equal(shown, worth))
            throw await ChangedAsync(customer, worth);
        _fixed = quote;
        if (worth.Count == 0)
            return null;

        var used = quote.Codes.Where(c => c is { Valid: true, Amount: > 0 }).ToList();
        var net = quote.Subtotal > 0 ? quote.SubtotalNet / quote.Subtotal : 1;
        var shippingNet = quote.Shipping > 0 ? quote.ShippingNet / quote.Shipping : 1;
        var hold = new ConciarHold
        {
            HoldGuid = Guid.NewGuid(), OrderGuid = orderGuid, CreatedOnUtc = DateTime.UtcNow,
            Vouchers = JsonSerializer.Serialize(used.Select(c => new ConciarSums.Taken(c.Kind, c.Kind == ConciarVoucher.COUPON ? c.Text : null, c.Label, c.Amount,
                c.Taxed ? c.Amount * (c.Shipping ? shippingNet : net) : c.Amount, c.Shipping, applied.First(a => Same(a.Text, c.Text)).EntityId)).ToList())
        };
        // Kept before anything is taken: whatever breaks from here on, the task finds out how it ended.
        await holds.InsertAsync(hold, false);
        try
        {
            await api.PostAsync("vouchers/reserve", new Dictionary<string, object>(quote.Body) { ["codes"] = used.Select(c => c.Text).ToList(), ["key"] = hold.HoldGuid, ["expected"] = used.Select(c => c.Amount).ToList() }, 15);
        }
        catch (ConciarException e)
        {
            _fixed = null;
            if (e.Status == 409)
            {
                await holds.DeleteAsync(hold, false);
                var now = e.Answer is { } answer ? Read(answer).Where(c => c is { Valid: true, Amount: > 0 }).ToDictionary(c => c.Text.ToLowerInvariant(), c => c.Amount) : [];
                throw await ChangedAsync(customer, now);
            }
            await DropAsync(hold);
            await logger.WarningAsync($"Conciar: an order was refused, its coupons and gift cards could not be taken: {e.Message} ({e.Code})", null, customer);
            throw new ConciarException(await rentals.TextAsync("VoucherUnreachable"), e.Status, e.Code);
        }

        return hold;
    }

    private async Task<ConciarException> ChangedAsync(Customer customer, Dictionary<string, decimal> worth)
    {
        await cache.RemoveByPrefixAsync(ConciarDefaults.VOUCHER_PREFIX);
        await cache.SetAsync(ConciarDefaults.Shown(customer.Id), worth);

        return new ConciarException(await rentals.TextAsync("VoucherChanged"), 409, "changed");
    }

    /// <summary>There is no order after all.</summary>
    public async Task DropAsync(ConciarHold hold)
    {
        _fixed = null;
        if (hold is null)
            return;

        hold.Dropped = true;
        await holds.UpdateAsync(hold, false);
        try
        {
            await ReleaseAsync(hold);
        }
        catch (ConciarException)
        {
            // The task tries again.
        }
    }

    private async Task ReleaseAsync(ConciarHold hold)
    {
        await api.PostAsync("vouchers/release", new { key = hold.HoldGuid }, 10);
        await holds.DeleteAsync(hold, false);
    }

    /// <summary>The order is there, so its row has them from now on.</summary>
    /// <returns>What the merchant should know, if anything.</returns>
    public async Task<string> SettleAsync(ConciarHold hold, Order order, ConciarSale sale)
    {
        _fixed = null;
        (sale.Reservation, sale.Vouchers, sale.Released) = (hold.HoldGuid, hold.Vouchers, false);
        await sales.UpdateAsync(sale, false);

        string note = null;
        foreach (var taken in ConciarSums.Read(hold.Vouchers).Where(t => t.Kind == ConciarVoucher.GIFT_CARD))
        {
            if (await cardTable.GetByIdAsync(taken.EntityId) is { } card)
            {
                // The code is money, and this card is done here.
                (card.GiftCardCouponCode, card.Amount, card.IsGiftCardActivated) = (taken.Label, taken.Amount, false);
                await cards.UpdateGiftCardAsync(card);
            }
            var used = await cardUse.Table.Where(u => u.UsedWithOrderId == order.Id && u.GiftCardId == taken.EntityId).SumAsync(u => u.UsedValue);
            if (Math.Abs(used - taken.Amount) > 0.05m)
                note = $"Conciar took {taken.Amount:0.00} from gift card {taken.Label}, but this order used {used:0.00} of it. Put the difference back in Conciar.";
        }
        var ids = ConciarSums.Read(hold.Vouchers).Where(t => t.Kind == ConciarVoucher.GIFT_CARD).Select(t => t.EntityId).ToArray();
        foreach (var row in await rows.Table.Where(r => r.Kind == ConciarVoucher.GIFT_CARD && ids.Contains(r.EntityId)).ToListAsync())
        {
            row.Used = true;
            await rows.UpdateAsync(row, false);
        }
        await holds.DeleteAsync(hold, false);
        await cache.RemoveAsync(ConciarDefaults.Shown(order.CustomerId));

        return note;
    }

    public void Placed() => _fixed = null;

    // ---------------------------------------------------------------- the task

    /// <summary>Holds without an order go back, those of unpaid orders stay, and what nobody used is cleared away.</summary>
    public async Task TidyAsync()
    {
        var old = DateTime.UtcNow.AddMinutes(-15);
        foreach (var hold in await holds.Table.Where(h => h.Dropped || h.CreatedOnUtc < old).Take(50).ToListAsync())
        {
            if (!hold.Dropped && await orders.Table.FirstOrDefaultAsync(o => o.OrderGuid == hold.OrderGuid) is { } order)
            {
                // The shop stopped right after placing it.
                if (await sales.Table.FirstOrDefaultAsync(s => s.OrderId == order.Id) is not { } sale)
                    await sales.InsertAsync(sale = new ConciarSale { OrderId = order.Id, NextTryUtc = DateTime.UtcNow }, false);
                sale.Pending = true;
                await SettleAsync(hold, order, sale);
            }
            else
                await ReleaseAsync(hold);
        }

        var keys = await (from s in sales.Table
                          join o in orders.Table on s.OrderId equals o.Id
                          where s.Reservation != null && s.Reference == null && !s.Released && !o.Deleted && o.OrderStatusId != (int)OrderStatus.Cancelled
                          select s.Reservation).Take(200).ToListAsync();
        if (keys.Count > 0)
            await api.PostAsync("vouchers/keep", new { keys });

        await ForgetAsync(DateTime.UtcNow.AddDays(-30));
    }

    /// <summary>Removes what stands for codes nobody used since then. What an order has stays with it.</summary>
    public async Task ForgetAsync(DateTime before)
    {
        foreach (var row in await rows.Table.Where(r => r.Kind == ConciarVoucher.GIFT_CARD && !r.Used && r.CreatedOnUtc < before).Take(500).ToListAsync())
        {
            if (await cardTable.GetByIdAsync(row.EntityId) is { } card)
                await cards.DeleteGiftCardAsync(card);
            await rows.DeleteAsync(row, false);
        }
        foreach (var row in await rows.Table.Where(r => r.Kind == ConciarVoucher.COUPON && r.CreatedOnUtc < before && discountTable.Table.Any(d => d.Id == r.EntityId && d.IsActive)).Take(500).ToListAsync())
        {
            var discount = await discountTable.GetByIdAsync(row.EntityId);
            if (await discountUse.Table.AnyAsync(u => u.DiscountId == row.EntityId))
            {
                discount.IsActive = false;
                await discounts.UpdateDiscountAsync(discount);
                continue;
            }
            await discounts.DeleteDiscountAsync(discount);
            await rows.DeleteAsync(row, false);
            await cache.RemoveAsync(ConciarDefaults.Coupons);
        }
    }

    private static bool Equal(Dictionary<string, decimal> a, Dictionary<string, decimal> b) => a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var other) && Math.Abs(other - p.Value) < 0.005m);

    private static bool Same(string a, string b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
}

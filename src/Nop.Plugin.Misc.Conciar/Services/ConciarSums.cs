using System.Text.Json;
using Nop.Core.Domain.Customers;
using Nop.Core.Domain.Orders;
using Nop.Data;
using Nop.Plugin.Misc.Conciar.Domain;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>
/// Divides an order's money between its rentals (a booking in Conciar) and everything else (an order in
/// Conciar). The shop's own discounts are for both, in proportion; Conciar's coupons and gift cards are
/// only for what is sold.
/// </summary>
public class ConciarSums(
    IRepository<ConciarSale> sales,
    IRepository<ConciarHold> holds,
    IRepository<GiftCardUsageHistory> cardUse,
    IRepository<ConciarVoucher> vouchers,
    IRepository<RewardPointsHistory> points)
{
    /// <summary>A coupon or gift card of Conciar that an order used.</summary>
    /// <param name="Code">Only of a coupon: a gift card's code is money.</param>
    /// <param name="Amount">VAT included.</param>
    /// <param name="Net">Without VAT; the same as Amount for a gift card that wasn't taxed when it was sold.</param>
    public record Taken(string Kind, string Code, string Label, decimal Amount, decimal Net, bool Shipping, int EntityId);

    /// <param name="OwnDiscount">The shop's own discount on the subtotal.</param>
    /// <param name="OwnPaid">Paid with the shop's own gift cards.</param>
    /// <param name="Points">Paid with reward points.</param>
    /// <param name="Whole">What the order costs before the shop's discount on the total, gift cards and points.</param>
    public record Sums(List<Taken> Taken, decimal OwnDiscount, decimal OwnDiscountNet, decimal OwnPaid, decimal Points, decimal Whole)
    {
        /// <summary>What is left of the price of a line after the shop's own discounts on the whole order.</summary>
        public decimal Share(Order order) => Left(order.OrderSubtotalInclTax, OwnDiscount) * Left(Whole, order.OrderDiscount);
    }

    public async Task<Sums> OfAsync(Order order)
    {
        // While it is being placed the row isn't there yet, the hold is.
        var json = (await sales.Table.FirstOrDefaultAsync(s => s.OrderId == order.Id))?.Vouchers
            ?? (await holds.Table.FirstOrDefaultAsync(h => h.OrderGuid == order.OrderGuid && !h.Dropped))?.Vouchers;
        var taken = Read(json);
        var coupons = taken.Where(t => t.Kind == ConciarVoucher.COUPON && !t.Shipping).ToList();
        var cards = taken.Where(t => t.Kind == ConciarVoucher.GIFT_CARD).ToList();
        var own = await cardUse.Table.Where(u => u.UsedWithOrderId == order.Id && !vouchers.Table.Any(v => v.Kind == ConciarVoucher.GIFT_CARD && v.EntityId == u.GiftCardId)).Select(u => u.UsedValue).ToListAsync();
        var pointsId = order.RedeemedRewardPointsEntryId ?? 0;
        var redeemed = pointsId > 0 ? (await points.Table.FirstOrDefaultAsync(p => p.Id == pointsId))?.UsedAmount ?? 0 : 0;

        return new Sums(taken,
            Math.Max(0, order.OrderSubTotalDiscountInclTax - coupons.Sum(c => c.Amount)), Math.Max(0, order.OrderSubTotalDiscountExclTax - coupons.Sum(c => c.Net)),
            own.Sum(), redeemed, order.OrderTotal + order.OrderDiscount + own.Sum() + redeemed + cards.Sum(c => c.Amount));
    }

    public static List<Taken> Read(string json) => string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<Taken>>(json);

    public static decimal Left(decimal total, decimal discount) => total > 0 && discount > 0 ? Math.Max(0, total - discount) / total : 1;
}

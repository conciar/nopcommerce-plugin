using Nop.Core;

namespace Nop.Plugin.Misc.Conciar.Domain;

/// <summary>A discount or gift card in nopCommerce that stands for one of Conciar.</summary>
public class ConciarVoucher : BaseEntity
{
    public const string COUPON = "coupon";

    public const string GIFT_CARD = "gift_card";

    public string Kind { get; set; }

    /// <summary>Of the Discount or the GiftCard.</summary>
    public int EntityId { get; set; }

    /// <summary>What people may see: a coupon's code, or the last characters of a gift card.</summary>
    public string Label { get; set; }

    /// <summary>A gift card that paid for an order. It can't be used again.</summary>
    public bool Used { get; set; }

    public DateTime CreatedOnUtc { get; set; }
}

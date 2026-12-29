using Nop.Core.Configuration;

namespace Nop.Plugin.Misc.Conciar;

/// <summary>The merchant's choices. The connection itself is in <see cref="Domain.ConciarState"/>.</summary>
public class ConciarSettings : ISettings
{
    public const string CONCIAR = "conciar";

    public const string SHOP = "shop";

    /// <summary>Who has the products for sale: Conciar (they come here), this shop (they go there), or null: not linked.</summary>
    public string Owner { get; set; }

    /// <summary>Whether Conciar gets the orders. Rentals always go there.</summary>
    public bool SendOrders { get; set; } = true;

    /// <summary>Whether customers can use Conciar's coupons and gift cards.</summary>
    public bool Vouchers { get; set; } = true;

    /// <summary>Conciar's categories come below this one. 0: at the top.</summary>
    public int CategoryId { get; set; }

    /// <summary>nopCommerce rents by date, Conciar by the minute: a rental starts at this time ("HH:mm") on its first day.</summary>
    public string PickupTime { get; set; } = "09:00";

    /// <summary>And ends at this time on its last day.</summary>
    public string ReturnTime { get; set; } = "17:00";

    /// <summary>For products the plugin makes.</summary>
    public int TaxCategoryId { get; set; }

    /// <summary>Whether products the plugin makes are visible at once.</summary>
    public bool Publish { get; set; } = true;
}

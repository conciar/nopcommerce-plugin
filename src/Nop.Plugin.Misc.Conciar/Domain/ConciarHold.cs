using Nop.Core;

namespace Nop.Plugin.Misc.Conciar.Domain;

/// <summary>Coupons and gift card money taken for an order that is being placed right now.</summary>
public class ConciarHold : BaseEntity
{
    /// <summary>The key in Conciar.</summary>
    public Guid HoldGuid { get; set; }

    public Guid OrderGuid { get; set; }

    /// <summary>JSON, as in <see cref="ConciarSale.Vouchers"/>.</summary>
    public string Vouchers { get; set; }

    /// <summary>Not needed after all; Conciar still has to hear it.</summary>
    public bool Dropped { get; set; }

    public DateTime CreatedOnUtc { get; set; }
}

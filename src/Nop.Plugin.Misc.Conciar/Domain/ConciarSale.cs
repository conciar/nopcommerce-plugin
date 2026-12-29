using Nop.Core;

namespace Nop.Plugin.Misc.Conciar.Domain;

/// <summary>An order and what Conciar knows about the products sold in it. Its rentals are in a <see cref="ConciarOrder"/>.</summary>
public class ConciarSale : BaseEntity
{
    public int OrderId { get; set; }

    /// <summary>Something changed that Conciar may not know yet.</summary>
    public bool Pending { get; set; }

    public int Attempts { get; set; }

    public DateTime NextTryUtc { get; set; }

    /// <summary>Why the last attempt failed.</summary>
    public string Error { get; set; }

    /// <summary>Fingerprint of what was sent last.</summary>
    public string Sent { get; set; }

    /// <summary>The order's number in Conciar; null until it is there.</summary>
    public string Reference { get; set; }

    /// <summary>The coupons and gift card money Conciar took for it (<see cref="Services.ConciarVouchers"/>).</summary>
    public Guid? Reservation { get; set; }

    /// <summary>They were given back, because the order ended before Conciar had it.</summary>
    public bool Released { get; set; }

    /// <summary>JSON: which ones, and what each was worth.</summary>
    public string Vouchers { get; set; }

    /// <summary>JSON: ids of the shipments from Conciar that are on the order.</summary>
    public string Shipments { get; set; }
}

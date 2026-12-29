using Nop.Core;

namespace Nop.Plugin.Misc.Conciar.Domain;

/// <summary>An order with rentals in it: what Conciar knows about it and what it still has to hear.</summary>
public class ConciarOrder : BaseEntity
{
    /// <summary>The key in Conciar. Exists before the order does.</summary>
    public Guid OrderGuid { get; set; }

    /// <summary>0 while the customer is paying.</summary>
    public int OrderId { get; set; }

    /// <summary>Something changed that Conciar doesn't know yet.</summary>
    public bool Pending { get; set; }

    public int Attempts { get; set; }

    public DateTime NextTryUtc { get; set; }

    /// <summary>Why the last attempt failed.</summary>
    public string Error { get; set; }

    /// <summary>Fingerprint of what was sent last.</summary>
    public string Sent { get; set; }

    /// <summary>JSON: per booking what the merchant was last told about it.</summary>
    public string Bookings { get; set; }

    public DateTime CreatedOnUtc { get; set; }
}

using Nop.Core;

namespace Nop.Plugin.Misc.Conciar.Domain;

/// <summary>Stock someone changed by hand, that Conciar doesn't know yet.</summary>
public class ConciarCorrection : BaseEntity
{
    /// <summary>As Quantity: only the difference counts.</summary>
    public const int UNKNOWN = int.MinValue;

    /// <summary>Conciar counts each of these once, however often it is sent.</summary>
    public Guid CorrectionGuid { get; set; }

    public int ProductId { get; set; }

    public int CombinationId { get; set; }

    public int Delta { get; set; }

    /// <summary>The stock after it, for an item Conciar didn't count until now.</summary>
    public int Quantity { get; set; }
}

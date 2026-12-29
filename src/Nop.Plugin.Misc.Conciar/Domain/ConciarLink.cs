using Nop.Core;

namespace Nop.Plugin.Misc.Conciar.Domain;

/// <summary>A rental product of this shop and the item it is in Conciar.</summary>
public class ConciarLink : BaseEntity
{
    public int ProductId { get; set; }

    public int ItemId { get; set; }

    public string Name { get; set; }

    /// <summary>Taken at pickup, never in the shop. Null: none.</summary>
    public decimal? Deposit { get; set; }

    /// <summary>False when Conciar doesn't offer it online any more.</summary>
    public bool Offered { get; set; }

    /// <summary>The plugin took the product offline, so the plugin may put it back.</summary>
    public bool Hidden { get; set; }
}

using Nop.Core;

namespace Nop.Plugin.Misc.Conciar.Domain;

/// <summary>A product for sale, or one combination of it, and what it is in Conciar. Rentals are <see cref="ConciarLink"/>s.</summary>
public class ConciarProduct : BaseEntity
{
    public int ProductId { get; set; }

    /// <summary>0 for the product itself.</summary>
    public int CombinationId { get; set; }

    public int ConciarId { get; set; }

    /// <summary>0 for the product itself.</summary>
    public int VariantId { get; set; }

    public string Name { get; set; }

    /// <summary>Fingerprint of what was exchanged last; null makes the next run do it again.</summary>
    public string Hash { get; set; }

    /// <summary>The last run that saw it in Conciar.</summary>
    public string Run { get; set; }

    /// <summary>Conciar says it is sold out, whatever the count is.</summary>
    public bool SoldOut { get; set; }

    /// <summary>The plugin took the product offline, so the plugin may put it back.</summary>
    public bool Hidden { get; set; }

    /// <summary>The stock and the units taken by orders the plugin last saw here (<see cref="Services.ConciarStock"/>).</summary>
    public int? Stock { get; set; }

    public int? Taken { get; set; }

    /// <summary>JSON: the categories and pictures that came from Conciar.</summary>
    public string Data { get; set; }
}

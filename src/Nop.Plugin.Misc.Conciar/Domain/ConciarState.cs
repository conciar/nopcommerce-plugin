using Nop.Core;

namespace Nop.Plugin.Misc.Conciar.Domain;

/// <summary>What the plugin has to remember (tokens, the account, cursors). Always read from the database, never from a cache.</summary>
public class ConciarState : BaseEntity
{
    public string Name { get; set; }

    public string Value { get; set; }
}

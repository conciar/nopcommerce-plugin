using Nop.Core.Caching;

namespace Nop.Plugin.Misc.Conciar;

public static class ConciarDefaults
{
    public const string SYSTEM_NAME = "Misc.Conciar";

    /// <summary>For development: set this environment variable to use another Conciar.</summary>
    public const string API_URL_VARIABLE = "CONCIAR_API_URL";

    public const string API_URL = "https://api.conciar.com";

    public const string LOCALES = "Plugins.Misc.Conciar";

    /// <summary>Everything the plugin remembers about Conciar's answers.</summary>
    public const string CACHE_PREFIX = "Conciar.";

    /// <summary>Quotes and calendars: forgotten as soon as this shop holds or gives back something.</summary>
    public const string AVAILABILITY_PREFIX = "Conciar.availability.";

    public static CacheKey Links => new("Conciar.links") { CacheTime = 60 };

    public const string VOUCHER_PREFIX = "Conciar.voucher.";

    /// <summary>What Conciar said about codes in a cart.</summary>
    public static CacheKey Voucher(string fingerprint) => new(VOUCHER_PREFIX + fingerprint) { CacheTime = 1 };

    /// <summary>What a customer saw last that their codes are worth.</summary>
    public static CacheKey Shown(int customerId) => new($"Conciar.shown.{customerId}") { CacheTime = 120 };

    /// <summary>Ids of the discounts that stand for coupons.</summary>
    public static CacheKey Coupons => new("Conciar.coupons") { CacheTime = 60 };

    public static CacheKey Down => new("Conciar.down") { CacheTime = 1 };

    public static CacheKey Quote(int item, string pickup, string @return) => new($"Conciar.availability.quote.{item}.{pickup}.{@return}") { CacheTime = 1 };

    public static CacheKey Month(int item, string month) => new($"Conciar.availability.month.{item}.{month}") { CacheTime = 2 };
}

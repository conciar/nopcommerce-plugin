using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nop.Core.Caching;
using Nop.Core.Domain.Catalog;
using Nop.Core.Domain.Directory;
using Nop.Core.Domain.Tax;
using Nop.Data;
using Nop.Plugin.Misc.Conciar.Domain;
using Nop.Services.Customers;
using Nop.Services.Directory;
using Nop.Services.Tax;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>
/// Keeps products for sale, their stock, orders and shipments the same on both sides. What happened here
/// always goes first: Conciar's numbers must include it before they are taken over.
/// </summary>
public class ConciarGoods(
    ConciarAccount account,
    ConciarStock stock,
    ConciarSales sales,
    ConciarVouchers vouchers,
    ConciarImporter importer,
    ConciarExporter exporter,
    StateStore state,
    IRepository<ConciarCorrection> corrections,
    ILocker locker)
{
    public const string RUN = "products_run";

    public const string DONE_AT = "products_at";

    /// <summary>What the merchant has to solve about products.</summary>
    public const string PROBLEMS = "products_problems";

    /// <param name="After">The id the next page starts after.</param>
    private record Run(string Id, string Owner, int After);

    public record Status(DateTime? DoneAtUtc, bool Busy, List<string> Problems);

    public async Task<Status> StatusAsync() =>
        new(await state.GetAsync<DateTime?>(DONE_AT), await state.GetAsync<Run>(RUN) is not null, await state.GetAsync<List<string>>(PROBLEMS) ?? []);

    /// <param name="seconds">After this long it starts on nothing new; the next time goes on from there.</param>
    /// <returns>False when a sync is running already.</returns>
    public Task<bool> SyncAsync(int seconds, bool all = false) => locker.PerformActionWithLockAsync("Conciar.goods", TimeSpan.FromMinutes(15), async () =>
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        var owner = await account.OwnerAsync();
        if (all)
            await state.ForgetAsync(DONE_AT);

        await SendAsync(owner, all);
        await vouchers.TidyAsync();
        if (owner is not null)
            await stock.PullAsync();
        await sales.PullShipmentsAsync();

        while (owner is not null && await NextAsync(owner) is { } run && DateTime.UtcNow < until)
        {
            var problems = run.After > 0 ? await state.GetAsync<List<string>>(PROBLEMS) ?? [] : [];
            int? next;
            if ((await account.GetAsync()).Currency != await account.ShopCurrencyAsync())
            {
                // Prices would be plain wrong. The page says so.
                next = null;
            }
            else
                next = owner == ConciarSettings.CONCIAR ? await importer.PageAsync(run.Id, run.After, problems) : await exporter.PageAsync(run.After, problems);

            await state.SetAsync(PROBLEMS, problems.Take(30).ToList());
            if (next is null)
            {
                await state.SetAsync(DONE_AT, DateTime.UtcNow);
                await state.ForgetAsync(RUN);
            }
            else
                await state.SetAsync(RUN, run with { After = next.Value });

            await SendAsync(owner, false); // Orders don't wait for a large catalogue.
        }
    });

    private async Task SendAsync(string owner, bool all)
    {
        if (owner is not null)
        {
            await stock.ObserveAsync();
            await stock.FlushAsync();
        }
        await sales.SendPendingAsync(all);
        if (owner == ConciarSettings.SHOP)
            await exporter.SendChangedAsync();
    }

    /// <summary>The run to go on with; null when all products were done this hour.</summary>
    private async Task<Run> NextAsync(string owner)
    {
        var run = await state.GetAsync<Run>(RUN);
        if (run?.Owner == owner)
            return run;
        if (run is null && await state.GetAsync<DateTime?>(DONE_AT) > DateTime.UtcNow.AddMinutes(-55))
            return null;

        run = new Run(Guid.NewGuid().ToString("N"), owner, 0);
        await state.SetAsync(RUN, run);

        return run;
    }

    /// <summary>The merchant chose other settings.</summary>
    /// <param name="takenBefore"><see cref="ConciarStock.TakenAsync()"/> from before that.</param>
    public async Task SwitchedAsync(string ownerBefore, bool ordersBefore, Dictionary<ConciarStock.Key, int> takenBefore)
    {
        var owner = await account.OwnerAsync();
        var orders = await account.SendsOrdersAsync();
        if (owner != ownerBefore)
            await state.ForgetAsync(RUN, DONE_AT, PROBLEMS);
        if (owner is null || ownerBefore is null)
            await corrections.DeleteAsync(c => c.Id > 0); // Nothing was counted together until now.
        if (owner is null || ownerBefore is null)
        {
            await stock.ForgetMarksAsync();
            if (owner is not null)
                await stock.ObserveAsync(); // From this moment on, not from the next sync.
        }
        else if (orders != ordersBefore)
            await stock.RecountAsync(takenBefore);
    }
}

/// <summary>Taxes and sizes, translated between this shop and Conciar. Prices in Conciar include VAT.</summary>
public class ConciarUnits(ITaxCategoryService taxCategories, ITaxService taxes, TaxSettings taxSettings, ICustomerService customers, IMeasureService measures, MeasureSettings measureSettings)
{
    private Dictionary<int, decimal> _rates;

    /// <summary>The VAT rate for a customer at the shop's own address.</summary>
    public async Task<decimal> RateAsync(int taxCategoryId)
    {
        _rates ??= [];
        if (!_rates.TryGetValue(taxCategoryId, out var rate))
        {
            var customer = await customers.GetOrCreateBackgroundTaskUserAsync();
            _rates[taxCategoryId] = rate = (await taxes.GetProductPriceAsync(new Product { TaxCategoryId = taxCategoryId }, taxCategoryId, 100, true, customer, false)).taxRate;
        }

        return rate;
    }

    /// <summary>The tax category with this rate: the one that is there already, if it fits.</summary>
    public async Task<int> TaxCategoryAsync(decimal? rate, int current, int fallback)
    {
        if (rate is null)
            return current > 0 ? current : fallback;
        if (current > 0 && await RateAsync(current) == rate)
            return current;
        if (fallback > 0 && await RateAsync(fallback) == rate)
            return fallback;
        foreach (var category in await taxCategories.GetAllTaxCategoriesAsync())
        {
            if (await RateAsync(category.Id) == rate)
                return category.Id;
        }

        return current > 0 ? current : fallback;
    }

    public async Task<decimal> GrossAsync(Product product, decimal price) =>
        decimal.Round((await taxes.GetProductPriceAsync(product, product.TaxCategoryId, price, true, await customers.GetOrCreateBackgroundTaskUserAsync(), taxSettings.PricesIncludeTax)).price, 2);

    /// <returns>Null when this shop has no such unit.</returns>
    public async Task<decimal?> FromGramsAsync(decimal value) =>
        await measures.GetMeasureWeightBySystemKeywordAsync("grams") is { } grams && await measures.GetMeasureWeightByIdAsync(measureSettings.BaseWeightId) is { } own
            ? decimal.Round(await measures.ConvertWeightAsync(value, grams, own, false), 4) : null;

    public async Task<int?> ToGramsAsync(decimal value) =>
        value > 0 && await measures.GetMeasureWeightBySystemKeywordAsync("grams") is { } grams && await measures.GetMeasureWeightByIdAsync(measureSettings.BaseWeightId) is { } own
            ? (int)Math.Min(100_000_000, decimal.Round(await measures.ConvertWeightAsync(value, own, grams, false))) : null;

    public async Task<decimal?> FromMillimetresAsync(decimal value) =>
        await measures.GetMeasureDimensionBySystemKeywordAsync("millimetres") is { } mm && await measures.GetMeasureDimensionByIdAsync(measureSettings.BaseDimensionId) is { } own
            ? decimal.Round(await measures.ConvertDimensionAsync(value, mm, own, false), 4) : null;

    public async Task<int?> ToMillimetresAsync(decimal value) =>
        value > 0 && await measures.GetMeasureDimensionBySystemKeywordAsync("millimetres") is { } mm && await measures.GetMeasureDimensionByIdAsync(measureSettings.BaseDimensionId) is { } own
            ? (int)Math.Min(10_000_000, decimal.Round(await measures.ConvertDimensionAsync(value, own, mm, false))) : null;

    public static string Print(object data) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data))));
}

/// <summary>What of a product came from Conciar (<see cref="Domain.ConciarProduct.Data"/>).</summary>
public class ConciarOrigin
{
    public List<int> Categories { get; set; } = [];

    /// <summary>nopCommerce's picture by Conciar's id.</summary>
    public Dictionary<string, int> Pictures { get; set; } = [];

    /// <summary>Attribute mappings of the variants.</summary>
    public List<int> Options { get; set; } = [];

    public static ConciarOrigin Read(string data) => string.IsNullOrEmpty(data) ? new() : JsonSerializer.Deserialize<ConciarOrigin>(data);
}

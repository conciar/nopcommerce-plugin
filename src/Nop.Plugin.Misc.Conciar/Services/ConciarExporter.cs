using System.Net;
using System.Text.RegularExpressions;
using Nop.Core.Domain.Catalog;
using Nop.Data;
using Nop.Plugin.Misc.Conciar.Domain;
using Nop.Services.Catalog;
using Nop.Services.Localization;
using Nop.Services.Logging;
using Nop.Services.Media;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>Products to Conciar, when this shop has them. The first time a product goes there, its stock goes along.</summary>
public partial class ConciarExporter(
    ConciarApi api,
    ConciarStock stock,
    ConciarUnits units,
    StateStore state,
    ILogger logger,
    IRepository<ConciarProduct> links,
    IRepository<ConciarLink> rentalLinks,
    IRepository<Product> table,
    IProductAttributeService attributes,
    IProductAttributeParser parser,
    IProductService products,
    ICategoryService categories,
    IManufacturerService manufacturers,
    ILanguageService languages,
    ILocalizationService localization,
    IPictureService pictures)
{
    private const int PAGE = 10;

    private const string VERSION = "s1";

    private const string CHANGED = "products_changed";

    private IQueryable<Product> Sellable => table.Table.Where(p => !p.Deleted && p.ProductTypeId == (int)ProductType.SimpleProduct && !p.IsRental && !p.IsGiftCard
        && !p.CustomerEntersPrice && !rentalLinks.Table.Any(l => l.ProductId == p.Id));

    /// <returns>The id the next page starts after, null when all products were done.</returns>
    public async Task<int?> PageAsync(int after, List<string> problems)
    {
        var page = await Sellable.Where(p => p.Id > after).OrderBy(p => p.Id).Take(PAGE).ToListAsync();
        await SendAsync(page, problems);

        return page.Count == PAGE ? page[^1].Id : null;
    }

    /// <summary>What was saved here since the last time, and what was deleted.</summary>
    public async Task SendChangedAsync()
    {
        var now = DateTime.UtcNow;
        if (await state.GetAsync<DateTime?>(CHANGED) is { } since)
        {
            for (var after = 0; ;)
            {
                var page = await Sellable.Where(p => p.UpdatedOnUtc >= since && p.Id > after).OrderBy(p => p.Id).Take(PAGE).ToListAsync();
                await SendAsync(page, []);
                if (page.Count < PAGE)
                    break;
                after = page[^1].Id;
            }
        }
        while (await links.Table.Where(l => l.CombinationId == 0 && !Sellable.Any(p => p.Id == l.ProductId)).Take(25).ToListAsync() is { Count: > 0 } gone)
            await RetireAsync(gone);
        await state.SetAsync(CHANGED, now.AddSeconds(-5));
    }

    /// <summary>They stop being sold in Conciar; past orders there keep pointing at them.</summary>
    private async Task RetireAsync(List<ConciarProduct> gone)
    {
        await api.PostAsync("products", new
        {
            products = gone.Select(l => new { external_id = l.ProductId.ToString(), conciar_id = l.ConciarId, name = string.IsNullOrEmpty(l.Name) ? "-" : Cut(l.Name, 255), active = false }).ToArray()
        }, 60);
        var ids = gone.Select(l => l.ProductId).ToArray();
        await links.DeleteAsync(l => ids.Contains(l.ProductId));
    }

    private async Task SendAsync(List<Product> some, List<string> problems)
    {
        if (some.Count == 0)
            return;

        await stock.ObserveAsync(some.Select(p => p.Id).ToArray());
        var held = await stock.HeldAsync();
        var known = (await stock.LinksAsync(some.Select(p => p.Id))).Where(l => l.CombinationId == 0).ToDictionary(l => l.ProductId);
        var waiting = new List<(Product Product, Dictionary<string, object> Data, string Print)>();
        foreach (var product in some)
        {
            var link = known.GetValueOrDefault(product.Id);
            var variants = await CombinationsAsync(product);
            if (variants.Count > 500)
            {
                problems.Add($"{product.Name}: it has more than 500 combinations.");
                continue;
            }
            if (product.UseMultipleWarehouses && product.ManageInventoryMethod == ManageInventoryMethod.ManageStock)
                problems.Add($"{product.Name}: it uses multiple warehouses, so its stock isn't kept up to date in Conciar.");
            var data = await DescribeAsync(product, variants, link);
            var print = ConciarUnits.Print(new object[] { VERSION, data });
            if (link?.Hash == print)
                continue;

            data["conciar_id"] = link?.ConciarId;
            Count(product, variants, data, held);
            waiting.Add((product, data, print));
        }
        await DeliverAsync(waiting, problems);
    }

    private async Task DeliverAsync(List<(Product Product, Dictionary<string, object> Data, string Print)> waiting, List<string> problems)
    {
        if (waiting.Count == 0)
            return;

        List<System.Text.Json.JsonElement> answers;
        try
        {
            answers = (await api.PostAsync("products", new { products = waiting.Select(w => w.Data).ToArray() }, 120)).List("products").ToList();
        }
        catch (ConciarException e) when (!e.Temporary)
        {
            if (waiting.Count == 1)
            {
                problems.Add($"{waiting[0].Product.Name}: {e.Message}");
                await logger.WarningAsync($"Conciar: product {waiting[0].Product.Id} was refused: {e.Message}");

                return;
            }
            // One of them is not accepted; the others are.
            foreach (var one in waiting)
                await DeliverAsync([one], problems);

            return;
        }

        foreach (var answer in answers)
        {
            if (answer.Number("conciar_id") is not { } conciarId || answer.Number("external_id") is not { } id)
                continue; // Not sold here and unknown there.
            var (product, _, print) = waiting.First(w => w.Product.Id == id);
            var complete = await UploadAsync(product, conciarId, answer.List("missing_images").Select(i => i.ToString()).ToList());

            var old = await links.Table.Where(l => l.ProductId == id).ToListAsync();
            await KeepAsync(old, id, 0, conciarId, 0, product.Name, complete ? print : null);
            var variants = answer.List("variants").Select(v => (Combination: v.Number("external_id") ?? 0, Variant: v.Number("conciar_id") ?? 0)).ToList();
            foreach (var (combination, variant) in variants)
                await KeepAsync(old, id, combination, conciarId, variant, null, null);
            await links.DeleteAsync(old.Where(l => l.CombinationId > 0 && variants.All(v => v.Combination != l.CombinationId)).ToList(), false);
            problems.AddRange(answer.List("warnings").Select(w => $"{product.Name}: {w}"));
        }
        // From here on changes to their stock are noticed.
        await stock.ObserveAsync(waiting.Select(w => w.Product.Id).ToArray());
    }

    private async Task KeepAsync(List<ConciarProduct> old, int productId, int combinationId, int conciarId, int variantId, string name, string hash)
    {
        var link = old.FirstOrDefault(l => l.CombinationId == combinationId) ?? new ConciarProduct { ProductId = productId, CombinationId = combinationId };
        (link.ConciarId, link.VariantId, link.Name, link.Hash, link.SoldOut) = (conciarId, variantId, Cut(name, 400), hash, false);
        if (link.Id > 0)
            await links.UpdateAsync(link, false);
        else
            await links.InsertAsync(link, false);
    }

    /// <returns>False when one could not be sent now.</returns>
    private async Task<bool> UploadAsync(Product product, int conciarId, List<string> missing)
    {
        var complete = true;
        var order = (await products.GetProductPicturesByProductIdAsync(product.Id)).Select(p => p.PictureId.ToString()).ToList();
        foreach (var id in missing)
        {
            try
            {
                if (!int.TryParse(id, out var number) || await pictures.GetPictureByIdAsync(number) is not { } picture || await pictures.LoadPictureBinaryAsync(picture) is not { Length: > 0 and <= 10 * 1024 * 1024 } file)
                    continue;
                var type = picture.MimeType is "image/jpg" or "image/pjpeg" ? "image/jpeg" : picture.MimeType;
                if (type is not ("image/jpeg" or "image/png" or "image/webp" or "image/gif"))
                    continue;
                await api.UploadAsync($"products/{conciarId}/images", new Dictionary<string, string> { ["external_id"] = id, ["position"] = Math.Max(0, order.IndexOf(id)).ToString() }, file, type);
            }
            catch (ConciarException e)
            {
                complete &= !e.Temporary; // Without a hash the next run sends it again.
                await logger.WarningAsync($"Conciar: picture {id} of product {product.Id} could not be sent: {e.Message}");
            }
        }

        return complete;
    }

    // ---------------------------------------------------------------- describing a product

    /// <summary>Combinations are variants, unless the product has one stock for all of them: Conciar counts each variant by itself.</summary>
    private async Task<IList<ProductAttributeCombination>> CombinationsAsync(Product product) =>
        product.ManageInventoryMethod == ManageInventoryMethod.ManageStock ? [] : await attributes.GetAllProductAttributeCombinationsAsync(product.Id);

    private static void Count(Product product, IList<ProductAttributeCombination> combinations, Dictionary<string, object> data, Dictionary<ConciarStock.Key, int> held)
    {
        if (combinations.Count == 0)
        {
            if (product.ManageInventoryMethod == ManageInventoryMethod.ManageStock && !product.UseMultipleWarehouses)
                data["stock"] = Math.Max(0, product.StockQuantity + held.GetValueOrDefault(new ConciarStock.Key(product.Id, 0)));

            return;
        }
        if (product.ManageInventoryMethod != ManageInventoryMethod.ManageStockByAttributes)
            return;
        foreach (var (combination, variant) in combinations.Zip((List<Dictionary<string, object>>)data["variants"]))
            variant["stock"] = Math.Max(0, combination.StockQuantity + held.GetValueOrDefault(new ConciarStock.Key(product.Id, combination.Id)));
    }

    private async Task<Dictionary<string, object>> DescribeAsync(Product product, IList<ProductAttributeCombination> combinations, ConciarProduct link)
    {
        var now = DateTime.UtcNow;
        var translations = new Dictionary<string, object>();
        var all = await languages.GetAllLanguagesAsync(true);
        foreach (var language in all.Count > 1 ? all : [])
        {
            var name = Plain(await localization.GetLocalizedAsync(product, p => p.Name, language.Id, false, false), 255);
            if (name is not null)
                translations[language.LanguageCulture] = new { name, description = Cut(await localization.GetLocalizedAsync(product, p => p.FullDescription, language.Id, true, false), 60000) };
        }

        var paths = new List<string[]>();
        foreach (var category in await categories.GetProductCategoriesByProductIdAsync(product.Id, true))
        {
            if (await categories.GetCategoryByIdAsync(category.CategoryId) is { Deleted: false } found)
                paths.Add((await categories.GetCategoryBreadCrumbAsync(found, null, true)).Select(c => Plain(c.Name, 191) ?? "-").ToArray());
        }
        var brand = (await manufacturers.GetProductManufacturersByProductIdAsync(product.Id, true)).FirstOrDefault();
        var fromConciar = ConciarOrigin.Read(link?.Data).Pictures.Values.ToHashSet(); // Those are there already.

        var data = new Dictionary<string, object>
        {
            ["external_id"] = product.Id.ToString(),
            ["sku"] = Plain(product.Sku, 100),
            ["barcode"] = Plain(product.Gtin, 50),
            ["name"] = Plain(product.Name, 255) ?? "#" + product.Id,
            ["description"] = Cut(string.IsNullOrWhiteSpace(product.FullDescription) ? product.ShortDescription : product.FullDescription, 60000),
            ["translations"] = translations.Count > 0 ? translations : null,
            ["manufacturer"] = brand is null ? null : Plain((await manufacturers.GetManufacturerByIdAsync(brand.ManufacturerId))?.Name, 191),
            ["digital"] = product.IsDownload || !product.IsShipEnabled,
            ["weight_grams"] = await units.ToGramsAsync(product.Weight),
            ["length_mm"] = await units.ToMillimetresAsync(product.Length),
            ["width_mm"] = await units.ToMillimetresAsync(product.Width),
            ["height_mm"] = await units.ToMillimetresAsync(product.Height),
            ["tax_rate"] = product.IsTaxExempt ? 0 : await units.RateAsync(product.TaxCategoryId),
            ["price"] = product.CallForPrice ? null : await units.GrossAsync(product, product.Price),
            ["compare_price"] = product.OldPrice > product.Price ? await units.GrossAsync(product, product.OldPrice) : null,
            ["active"] = product.Published && !product.DisableBuyButton && !(product.AvailableStartDateTimeUtc > now) && !(product.AvailableEndDateTimeUtc < now),
            ["categories"] = paths,
            ["images"] = (await products.GetProductPicturesByProductIdAsync(product.Id)).Where(p => !fromConciar.Contains(p.PictureId)).Select(p => p.PictureId.ToString()).Distinct().Take(50).ToArray()
        };
        if (combinations.Count > 0)
        {
            var variants = new List<Dictionary<string, object>>();
            foreach (var combination in combinations)
                variants.Add(await DescribeAsync(product, combination));
            data["variants"] = variants;
        }

        return data;
    }

    private async Task<Dictionary<string, object>> DescribeAsync(Product product, ProductAttributeCombination combination)
    {
        var options = new List<object>();
        var price = product.Price;
        foreach (var mapping in await parser.ParseProductAttributeMappingsAsync(combination.AttributesXml))
        {
            var name = Plain((await attributes.GetProductAttributeByIdAsync(mapping.ProductAttributeId))?.Name, 100) ?? "-";
            var values = await parser.ParseProductAttributeValuesAsync(combination.AttributesXml, mapping.Id);
            foreach (var value in values)
                price += value.PriceAdjustmentUsePercentage ? product.Price * value.PriceAdjustment / 100 : value.PriceAdjustment;
            var chosen = values.Count > 0 ? values.Select(v => v.Name) : parser.ParseValues(combination.AttributesXml, mapping.Id);
            options.Add(new { name, value = Plain(string.Join(", ", chosen), 191) ?? "-" });
        }

        return new Dictionary<string, object>
        {
            ["external_id"] = combination.Id.ToString(),
            ["sku"] = Plain(combination.Sku, 100),
            ["barcode"] = Plain(combination.Gtin, 50),
            ["price"] = product.CallForPrice ? null : await units.GrossAsync(product, combination.OverriddenPrice ?? price),
            ["compare_price"] = null,
            ["active"] = true,
            ["options"] = options
        };
    }

    private static string Plain(string text, int length)
    {
        text = WebUtility.HtmlDecode(Tags().Replace(text ?? string.Empty, " ")).Trim();

        return text.Length == 0 ? null : Cut(text, length);
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tags();

    private static string Cut(string text, int length) => text?.Length > length ? text[..length] : text;
}

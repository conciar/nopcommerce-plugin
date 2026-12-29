using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nop.Core.Domain.Catalog;
using Nop.Data;
using Nop.Plugin.Misc.Conciar.Domain;
using Nop.Services.Catalog;
using Nop.Services.Customers;
using Nop.Services.Localization;
using Nop.Services.Logging;
using Nop.Services.Media;
using Nop.Services.Seo;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>
/// Products from Conciar, when Conciar has them. A run goes through all of them and takes offline what is
/// no longer there. A product without a number in Conciar gets CNC-(id) here, so it is found again after
/// the plugin was reinstalled.
/// </summary>
public partial class ConciarImporter(
    ConciarApi api,
    ConciarStock stock,
    ConciarUnits units,
    ConciarRentals rentals,
    ConciarSettings settings,
    ILogger logger,
    IHttpClientFactory http,
    IRepository<ConciarProduct> links,
    IRepository<ConciarLink> rentalLinks,
    IRepository<Category> categoryTable,
    IProductService products,
    IProductTemplateService productTemplates,
    IProductAttributeService attributes,
    IProductAttributeParser parser,
    ICategoryService categories,
    ICategoryTemplateService categoryTemplates,
    IManufacturerService manufacturers,
    IManufacturerTemplateService manufacturerTemplates,
    ILanguageService languages,
    ILocalizedEntityService localized,
    IPictureService pictures,
    IUrlRecordService urls,
    ICustomerService customers)
{
    private const int PAGE = 25;

    /// <summary>Raise this to have every product written again after an update.</summary>
    private const string VERSION = "c1";

    /// <summary>Something the merchant has to solve.</summary>
    private class ProblemException(string message) : Exception(message);

    /// <returns>Where the next page starts, null when the run is complete.</returns>
    public async Task<int?> PageAsync(string run, int after, List<string> problems)
    {
        var held = await stock.HeldAsync();
        var answer = await api.GetAsync($"products?limit={PAGE}&after={after}", 60);
        var levels = new List<ConciarStock.Level>();
        foreach (var data in answer.List("products"))
        {
            var id = data.Number("id") ?? 0;
            try
            {
                if (await SaveAsync(id, data, run) is { } problem)
                    problems.Add($"{data.Text("name")}: {problem}");
            }
            catch (Exception e) when (e is not ConciarException)
            {
                // One odd product must not keep the others from the shop. It is still sold in Conciar, so the run must not take it offline.
                problems.Add($"{data.Text("name")}: " + (e is ProblemException ? e.Message : "could not be saved, see the log."));
                if (e is not ProblemException)
                    await logger.ErrorAsync($"Conciar: product {id} could not be saved", e);
                await SeenAsync(id, run);
                continue;
            }
            levels.Add(new ConciarStock.Level("product", id, data.Number("available")));
            levels.AddRange(data.List("variants").Select(v => new ConciarStock.Level("variant", v.Number("id") ?? 0, v.Number("available"))));
        }
        await stock.ApplyAsync(levels, held);

        if (answer.Number("next") is { } next)
            return next;
        await WithdrawAsync(run);

        return null;
    }

    private async Task SeenAsync(int conciarId, string run)
    {
        var seen = await links.Table.Where(l => l.ConciarId == conciarId).ToListAsync();
        seen.ForEach(l => l.Run = run);
        await links.UpdateAsync(seen, false);
    }

    /// <summary>What this run did not see is no longer sold in Conciar. When it comes back it is written in full.</summary>
    private async Task WithdrawAsync(string run)
    {
        foreach (var link in await links.Table.Where(l => l.CombinationId == 0 && !l.Hidden && l.Run != null && l.Run != run).ToListAsync())
        {
            link.Hidden = await HideAsync(await products.GetProductByIdAsync(link.ProductId));
            link.Hash = null;
            await links.UpdateAsync(link, false);
        }
    }

    /// <returns>True when the plugin took it offline.</returns>
    private async Task<bool> HideAsync(Product product)
    {
        if (product is null or { Deleted: true } or { Published: false })
            return false;
        product.Published = false;
        product.UpdatedOnUtc = DateTime.UtcNow;
        await products.UpdateProductAsync(product);

        return true;
    }

    /// <returns>What the merchant has to solve, if anything.</returns>
    private async Task<string> SaveAsync(int id, JsonElement data, string run)
    {
        var known = await links.Table.Where(l => l.ConciarId == id).ToListAsync();
        var link = known.FirstOrDefault(l => l.CombinationId == 0);
        var product = link is null ? null : await products.GetProductByIdAsync(link.ProductId);
        if (link is not null && product is null or { Deleted: true })
        {
            // Deleted here. Conciar has the products, so it comes back.
            await links.DeleteAsync(known, false);
            (known, link, product) = ([], null, null);
        }

        var variants = data.List("variants").ToList();
        // What is available changes all the time and has its own way (ConciarStock); whether it is counted doesn't.
        var print = ConciarUnits.Print(new object[] { VERSION, settings.CategoryId, settings.TaxCategoryId, Content(data), variants.Select(Content).ToList() });
        if (link is not null && link.Hash == print)
        {
            await SeenAsync(id, run);

            return null;
        }

        var priced = data.Amount("price") is not null ? data : variants.FirstOrDefault(v => v.Amount("price") is not null);
        if (priced.ValueKind == JsonValueKind.Undefined)
        {
            if (link is not null)
            {
                link.Hidden |= await HideAsync(product);
                link.Hash = null;
                await links.UpdateAsync(link, false);
                await SeenAsync(id, run);
            }

            return "it has no price in Conciar yet.";
        }

        var isNew = product is null && (product = await ByNumberAsync(data)) is null;
        product ??= await BlankAsync(data);
        if (product.UseMultipleWarehouses)
            throw new ProblemException("it uses multiple warehouses here, which Conciar can't keep up to date. Turn that off for it.");

        var origin = ConciarOrigin.Read(link?.Data);
        product.Name = Cut(data.Text("name"), 400);
        product.FullDescription = Html(data.Text("description"));
        product.Sku = Number(data);
        product.Gtin = Cut(data.Text("barcode"), 400);
        product.TaxCategoryId = await units.TaxCategoryAsync(data.Amount("tax_rate"), product.TaxCategoryId, settings.TaxCategoryId);
        product.IsShipEnabled = !data.Flag("digital");
        product.Price = await PriceAsync(product, priced.Amount("price").Value);
        product.OldPrice = priced.Amount("compare_price") is { } old && old > priced.Amount("price") ? await PriceAsync(product, old) : 0;
        product.Weight = data.Amount("weight_grams") is { } grams ? await units.FromGramsAsync(grams) ?? product.Weight : product.Weight;
        product.Length = data.Amount("length_mm") is { } length ? await units.FromMillimetresAsync(length) ?? product.Length : product.Length;
        product.Width = data.Amount("width_mm") is { } width ? await units.FromMillimetresAsync(width) ?? product.Width : product.Width;
        product.Height = data.Amount("height_mm") is { } height ? await units.FromMillimetresAsync(height) ?? product.Height : product.Height;
        product.AllowAddingOnlyExistingAttributeCombinations = variants.Count > 0;
        var items = variants.Count > 0 ? variants : [data];
        var counted = items.Any(Counted);
        var method = !counted ? ManageInventoryMethod.DontManageStock : variants.Count > 0 ? ManageInventoryMethod.ManageStockByAttributes : ManageInventoryMethod.ManageStock;
        if (method != product.ManageInventoryMethod)
        {
            product.ManageInventoryMethod = method;
            product.StockQuantity = 0; // Until Conciar's number is written, right after this.
        }
        if (counted)
            product.BackorderMode = BackorderMode.NoBackorders;
        if (link?.Hidden == true)
            product.Published = true;
        product.UpdatedOnUtc = DateTime.UtcNow;

        if (isNew)
        {
            await products.InsertProductAsync(product);
            await urls.SaveSlugAsync(product, await urls.ValidateSeNameAsync(product, string.Empty, product.Name, true), 0);
        }
        else
            await products.UpdateProductAsync(product);

        // Linked at once: when something below fails, the next run goes on with this product and doesn't make another.
        if (link is null)
            await links.InsertAsync(link = new ConciarProduct { ProductId = product.Id, ConciarId = id }, false);
        link.Name = product.Name;
        link.Run = run;
        link.SoldOut = variants.Count == 0 && data.Flag("out_of_stock");
        link.Hidden = false;
        link.Hash = null;
        await links.UpdateAsync(link, false);

        await TranslateAsync(product, data);
        await ManufacturerAsync(product, data.Text("manufacturer"));
        await VariantsAsync(product, id, variants, known, origin, run);
        origin.Categories = await CategoriesAsync(product, data, origin.Categories);
        var complete = await PicturesAsync(product, data.List("images").ToList(), origin);

        link.Data = JsonSerializer.Serialize(origin);
        link.Hash = complete ? print : null; // A picture failed. Without a hash the next run tries it again.
        await links.UpdateAsync(link, false);

        return null;
    }

    private static Dictionary<string, string> Content(JsonElement item)
    {
        var content = item.EnumerateObject().Where(p => p.Name is not ("available" or "variants")).ToDictionary(p => p.Name, p => p.Value.GetRawText());
        content["counted"] = Counted(item).ToString();
        // A link to a picture can be signed, and so differ each time.
        content["images"] = string.Join(',', item.List("images").Select(i => i.Text("id")));

        return content;
    }

    private static bool Counted(JsonElement item) => item.Number("available") is not null || item.Flag("out_of_stock");

    private async Task<decimal> PriceAsync(Product product, decimal gross) =>
        decimal.Round(await rentals.ShopPriceAsync(product, gross, await customers.GetOrCreateBackgroundTaskUserAsync()), 4);

    // ---------------------------------------------------------------- finding or making it

    private static string Number(JsonElement data) => data.Text("sku")?.Trim() is { Length: > 0 and <= 400 } sku ? sku : "CNC-" + data.Text("id");

    /// <summary>A product already here with this number, that isn't linked to anything else.</summary>
    private async Task<Product> ByNumberAsync(JsonElement data)
    {
        var number = Number(data);
        if (await products.GetProductBySkuAsync(number) is not { Deleted: false } same)
            return null;
        if (same.IsRental || same.IsGiftCard || same.ProductType != ProductType.SimpleProduct)
            throw new ProblemException($"\"{same.Name}\" has the same SKU ({number}) but is not a normal product. Give one of them another SKU.");
        if (await links.Table.AnyAsync(l => l.ProductId == same.Id) || await rentalLinks.Table.AnyAsync(l => l.ProductId == same.Id))
            throw new ProblemException($"\"{same.Name}\" has the same SKU ({number}) and already belongs to another product in Conciar.");

        return same;
    }

    private async Task<Product> BlankAsync(JsonElement data) => new()
    {
        ProductType = ProductType.SimpleProduct,
        ProductTemplateId = (await productTemplates.GetAllProductTemplatesAsync()).FirstOrDefault()?.Id ?? 0,
        VisibleIndividually = true,
        DisplayStockAvailability = true,
        OrderMinimumQuantity = 1,
        OrderMaximumQuantity = 10000,
        AllowCustomerReviews = true,
        Published = settings.Publish,
        CreatedOnUtc = DateTime.UtcNow
    };

    // ---------------------------------------------------------------- variants

    private async Task VariantsAsync(Product product, int conciarId, List<JsonElement> variants, List<ConciarProduct> known, ConciarOrigin origin, string run)
    {
        var mappings = (await attributes.GetProductAttributeMappingsByProductIdAsync(product.Id)).ToList();
        var used = new List<int>();
        var usedValues = new HashSet<int>();
        var kept = new HashSet<int>();
        foreach (var variant in variants)
        {
            var variantId = variant.Number("id") ?? 0;
            var link = known.FirstOrDefault(l => l.VariantId == variantId);
            if (variant.Amount("price") is not { } gross)
                continue; // Not for sale; with only existing combinations nobody can choose it.

            var xml = string.Empty;
            var options = variant.List("options").Select(o => (Name: o.Text("name")?.Trim(), Value: o.Text("value")?.Trim())).Where(o => !string.IsNullOrEmpty(o.Name) && !string.IsNullOrEmpty(o.Value)).ToList();
            if (options.Count == 0)
                options.Add(("Variant", variant.Text("sku") ?? "#" + variantId));
            foreach (var (name, value) in options)
            {
                var mapping = await MappingAsync(product, name, mappings);
                var chosen = await ValueAsync(mapping, value);
                if (!used.Contains(mapping.Id))
                    used.Add(mapping.Id);
                usedValues.Add(chosen.Id);
                xml = parser.AddProductAttribute(xml, mapping, chosen.Id.ToString());
            }

            var combination = link is null ? null : await attributes.GetProductAttributeCombinationByIdAsync(link.CombinationId);
            combination ??= await parser.FindProductAttributeCombinationAsync(product, xml);
            if (combination is not null && kept.Contains(combination.Id))
                throw new ProblemException("two of its variants have the same options.");
            var made = combination is null;
            combination ??= new ProductAttributeCombination { ProductId = product.Id, NotifyAdminForQuantityBelow = 1 };
            combination.AttributesXml = xml;
            combination.Sku = Cut(variant.Text("sku"), 400);
            combination.Gtin = Cut(variant.Text("barcode"), 400);
            combination.OverriddenPrice = await PriceAsync(product, gross);
            combination.AllowOutOfStockOrders = !Counted(variant);
            if (made)
                await attributes.InsertProductAttributeCombinationAsync(combination);
            else
                await attributes.UpdateProductAttributeCombinationAsync(combination);
            kept.Add(combination.Id);

            if (link is null)
                await links.InsertAsync(new ConciarProduct { ProductId = product.Id, CombinationId = combination.Id, ConciarId = conciarId, VariantId = variantId, Run = run, SoldOut = variant.Flag("out_of_stock") }, false);
            else
            {
                if (link.CombinationId != combination.Id)
                    (link.Stock, link.Taken) = (null, null);
                (link.CombinationId, link.Run, link.SoldOut) = (combination.Id, run, variant.Flag("out_of_stock"));
                await links.UpdateAsync(link, false);
            }
        }

        // What Conciar doesn't have any more. A merchant's own options for a product, such as a text to print, stay.
        if (variants.Count > 0 || known.Any(l => l.CombinationId > 0))
        {
            foreach (var old in (await attributes.GetAllProductAttributeCombinationsAsync(product.Id)).Where(c => !kept.Contains(c.Id)))
            {
                await links.DeleteAsync(l => l.ProductId == product.Id && l.CombinationId == old.Id);
                await attributes.DeleteProductAttributeCombinationAsync(old);
            }
            await links.DeleteAsync(l => l.ProductId == product.Id && l.CombinationId > 0 && !kept.Contains(l.CombinationId));
        }
        foreach (var mapping in mappings.Where(m => used.Contains(m.Id)))
        {
            foreach (var value in (await attributes.GetProductAttributeValuesAsync(mapping.Id)).Where(v => !usedValues.Contains(v.Id)))
                await attributes.DeleteProductAttributeValueAsync(value);
        }
        foreach (var mapping in mappings.Where(m => origin.Options.Contains(m.Id) && !used.Contains(m.Id)))
            await attributes.DeleteProductAttributeMappingAsync(mapping);
        origin.Options = used;
    }

    private async Task<ProductAttributeMapping> MappingAsync(Product product, string name, List<ProductAttributeMapping> mappings)
    {
        name = Cut(name, 400);
        var all = await attributes.GetAllProductAttributesAsync();
        var attribute = all.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
        if (attribute is null)
            await attributes.InsertProductAttributeAsync(attribute = new ProductAttribute { Name = name });

        var mapping = mappings.FirstOrDefault(m => m.ProductAttributeId == attribute.Id);
        if (mapping is null)
        {
            mapping = new ProductAttributeMapping
            {
                ProductId = product.Id, ProductAttributeId = attribute.Id, AttributeControlType = AttributeControlType.DropdownList, IsRequired = true, DisplayOrder = mappings.Count
            };
            await attributes.InsertProductAttributeMappingAsync(mapping);
            mappings.Add(mapping);
        }

        return mapping;
    }

    private async Task<ProductAttributeValue> ValueAsync(ProductAttributeMapping mapping, string name)
    {
        name = Cut(name, 400);
        var values = await attributes.GetProductAttributeValuesAsync(mapping.Id);
        var value = values.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
        if (value is null)
            await attributes.InsertProductAttributeValueAsync(value = new ProductAttributeValue
            {
                ProductAttributeMappingId = mapping.Id, AttributeValueType = AttributeValueType.Simple, Name = name, Quantity = 1, DisplayOrder = values.Count
            });

        return value;
    }

    // ---------------------------------------------------------------- what is around it

    private async Task TranslateAsync(Product product, JsonElement data)
    {
        if (!data.TryGetProperty("translations", out var translations) || translations.ValueKind != JsonValueKind.Object)
            return;

        var all = await languages.GetAllLanguagesAsync(true);
        if (all.Count < 2)
            return;
        var texts = translations.EnumerateObject().ToDictionary(t => t.Name.Replace('_', '-'), t => t.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var language in all)
        {
            var main = language.LanguageCulture.Split('-')[0];
            if (!texts.TryGetValue(language.LanguageCulture, out var text))
                text = texts.FirstOrDefault(t => t.Key.Split('-')[0].Equals(main, StringComparison.OrdinalIgnoreCase)).Value;
            if (text.Text("name") is not { Length: > 0 } name)
                continue;
            await localized.SaveLocalizedValueAsync(product, p => p.Name, Cut(name, 400), language.Id);
            await localized.SaveLocalizedValueAsync(product, p => p.FullDescription, Html(text.Text("description")), language.Id);
        }
    }

    private async Task ManufacturerAsync(Product product, string name)
    {
        var current = await manufacturers.GetProductManufacturersByProductIdAsync(product.Id, true);
        name = Cut(name?.Trim(), 400);
        if (string.IsNullOrEmpty(name))
            return; // Conciar doesn't know; what the merchant chose here stays.

        var brand = (await manufacturers.GetAllManufacturersAsync(name, showHidden: true)).FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        if (brand is null)
        {
            brand = new Manufacturer
            {
                Name = name, ManufacturerTemplateId = (await manufacturerTemplates.GetAllManufacturerTemplatesAsync()).FirstOrDefault()?.Id ?? 0,
                PageSize = 12, AllowCustomersToSelectPageSize = true, PageSizeOptions = "12, 24, 48", Published = true, CreatedOnUtc = DateTime.UtcNow, UpdatedOnUtc = DateTime.UtcNow
            };
            await manufacturers.InsertManufacturerAsync(brand);
            await urls.SaveSlugAsync(brand, await urls.ValidateSeNameAsync(brand, string.Empty, brand.Name, true), 0);
        }
        if (current.Any(m => m.ManufacturerId == brand.Id))
            return;
        foreach (var other in current)
            await manufacturers.DeleteProductManufacturerAsync(other);
        await manufacturers.InsertProductManufacturerAsync(new ProductManufacturer { ProductId = product.Id, ManufacturerId = brand.Id });
    }

    /// <summary>Conciar's category tree. Other categories the merchant gave the product here stay.</summary>
    private async Task<List<int>> CategoriesAsync(Product product, JsonElement data, List<int> before)
    {
        var ids = new List<int>();
        foreach (var path in data.List("categories").Where(p => p.ValueKind == JsonValueKind.Array))
        {
            var parent = settings.CategoryId;
            foreach (var name in path.EnumerateArray().Select(n => Cut(n.GetString()?.Trim(), 400)).Where(n => !string.IsNullOrEmpty(n)))
                parent = await CategoryAsync(parent, name);
            if (parent > 0 && !ids.Contains(parent))
                ids.Add(parent);
        }
        if (ids.Count == 0 && settings.CategoryId > 0)
            ids.Add(settings.CategoryId);

        var current = await categories.GetProductCategoriesByProductIdAsync(product.Id, true);
        foreach (var id in ids.Where(id => current.All(c => c.CategoryId != id)))
            await categories.InsertProductCategoryAsync(new ProductCategory { ProductId = product.Id, CategoryId = id });
        foreach (var gone in current.Where(c => before.Contains(c.CategoryId) && !ids.Contains(c.CategoryId)))
            await categories.DeleteProductCategoryAsync(gone);

        return ids;
    }

    private async Task<int> CategoryAsync(int parent, string name)
    {
        var below = await categoryTable.Table.Where(c => c.ParentCategoryId == parent && !c.Deleted).Select(c => new { c.Id, c.Name }).ToListAsync();
        if (below.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) is { } found)
            return found.Id;

        var made = new Category
        {
            Name = name, ParentCategoryId = parent, CategoryTemplateId = (await categoryTemplates.GetAllCategoryTemplatesAsync()).FirstOrDefault()?.Id ?? 0,
            PageSize = 12, AllowCustomersToSelectPageSize = true, PageSizeOptions = "12, 24, 48", Published = true, CreatedOnUtc = DateTime.UtcNow, UpdatedOnUtc = DateTime.UtcNow
        };
        await categories.InsertCategoryAsync(made);
        await urls.SaveSlugAsync(made, await urls.ValidateSeNameAsync(made, string.Empty, made.Name, true), 0);

        return made.Id;
    }

    /// <returns>False when one could not be fetched.</returns>
    private async Task<bool> PicturesAsync(Product product, List<JsonElement> images, ConciarOrigin origin)
    {
        var complete = true;
        var current = (await products.GetProductPicturesByProductIdAsync(product.Id)).ToList();
        var wanted = new Dictionary<string, int>();
        for (var position = 0; position < images.Count; position++)
        {
            var id = images[position].Text("id");
            if (id is null || wanted.ContainsKey(id))
                continue;
            if (origin.Pictures.TryGetValue(id, out var pictureId) && current.FirstOrDefault(p => p.PictureId == pictureId) is { } there)
            {
                if (there.DisplayOrder != position)
                {
                    there.DisplayOrder = position;
                    await products.UpdateProductPictureAsync(there);
                }
                wanted[id] = pictureId;
                continue;
            }
            try
            {
                if (await FetchAsync(images[position].Text("url"), product.Name) is { } made)
                {
                    await products.InsertProductPictureAsync(new ProductPicture { ProductId = product.Id, PictureId = made, DisplayOrder = position });
                    wanted[id] = made;
                }
            }
            catch (Exception e)
            {
                complete = false;
                await logger.WarningAsync($"Conciar: a picture of {product.Name} could not be saved", e);
            }
        }

        foreach (var (id, pictureId) in origin.Pictures.Where(p => !wanted.ContainsKey(p.Key)))
        {
            if (current.FirstOrDefault(p => p.PictureId == pictureId) is not { } gone)
                continue;
            await products.DeleteProductPictureAsync(gone);
            if (await pictures.GetPictureByIdAsync(pictureId) is { } picture)
                await pictures.DeletePictureAsync(picture);
        }
        origin.Pictures = wanted;

        return complete;
    }

    /// <returns>Null for something that isn't a picture.</returns>
    private async Task<int?> FetchAsync(string url, string name)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
            return null;

        using var client = http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(20);
        client.MaxResponseContentBufferSize = 15 * 1024 * 1024;
        using var response = await client.GetAsync(address);
        response.EnsureSuccessStatusCode();
        var type = response.Content.Headers.ContentType?.MediaType;
        if (type is not ("image/jpeg" or "image/png" or "image/webp" or "image/gif"))
            return null;

        return (await pictures.InsertPictureAsync(await response.Content.ReadAsByteArrayAsync(), type, await pictures.GetPictureSeNameAsync(name))).Id;
    }

    // ---------------------------------------------------------------- text

    /// <summary>Text with harmless markup stays as it is; anything else is shown as text.</summary>
    private static string Html(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        return Tag().IsMatch(text) && !Unsafe().IsMatch(text) ? text : WebUtility.HtmlEncode(text.Trim()).Replace("\r", "").Replace("\n", "<br />");
    }

    [GeneratedRegex(@"</?(p|br|div|span|b|i|u|strong|em|ul|ol|li|h[1-6]|a|table)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex Tag();

    [GeneratedRegex(@"<\s*/?\s*(script|iframe|object|embed|form|input|style|link|meta|base|svg|math)\b|[\s/""']on\w+\s*=|(javascript|vbscript|data)\s*:|&#", RegexOptions.IgnoreCase)]
    private static partial Regex Unsafe();

    private static string Cut(string text, int length) => text?.Length > length ? text[..length] : text;
}

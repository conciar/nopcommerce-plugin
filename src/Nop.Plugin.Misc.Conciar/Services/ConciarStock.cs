using System.Text.Json;
using Nop.Core.Domain.Catalog;
using Nop.Core.Domain.Orders;
using Nop.Core.Events;
using Nop.Data;
using Nop.Plugin.Misc.Conciar.Data;
using Nop.Plugin.Misc.Conciar.Domain;
using Nop.Services.Catalog;
using Nop.Services.Logging;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>
/// Conciar counts, for the till and the shop together. Here stock is set to what Conciar has available,
/// minus what orders took that Conciar hasn't heard of yet, plus corrections it hasn't heard of yet.
///
/// nopCommerce doesn't say why a stock changed. So every link remembers the stock (S) and the units taken
/// by orders (T) the plugin last saw. Orders lower S by what they add to T; whatever else happened to S,
/// someone did by hand: (S now - S then) + (T now - T then).
/// </summary>
public class ConciarStock(
    ConciarApi api,
    ConciarAccount account,
    StateStore state,
    IEventPublisher events,
    ILogger logger,
    IProductService productService,
    IProductAttributeParser parser,
    IRepository<ConciarProduct> links,
    IRepository<ConciarCorrection> corrections,
    IRepository<ConciarSale> sales,
    IRepository<Product> products,
    IRepository<ProductAttributeCombination> combinations,
    IRepository<Order> orders,
    IRepository<OrderItem> items)
{
    /// <summary>A product, or one combination of it.</summary>
    public readonly record struct Key(int ProductId, int CombinationId);

    /// <summary>What Conciar has of a product or a variant; null when it isn't counted.</summary>
    public record Level(string Type, int Id, int? Available);

    private const string CURSOR = "stock";

    /// <summary>JSON: items whose stock couldn't be set because something was being sold.</summary>
    private const string LATER = "stock_later";

    private readonly Dictionary<(int, string), int> _found = [];

    // ---------------------------------------------------------------- what someone changed here

    /// <summary>Notes what someone changed by hand since the last look.</summary>
    /// <param name="ids">All products when null.</param>
    /// <returns>Products that are being sold at this moment. They can't be judged: an order and its stock aren't written at once.</returns>
    public async Task<HashSet<int>> ObserveAsync(ICollection<int> ids = null)
    {
        if (ids is { Count: 0 })
            return [];

        var rows = await CountedAsync(ids);
        if (ids is null)
            rows = rows.Where(r => r.Link.Stock != r.Stock).ToList();
        if (rows.Count == 0)
            return [];

        var seen = rows.Select(r => r.Link.ProductId).Distinct().ToArray();
        var busy = await BusyAsync(seen);
        var taken = await TakenAsync(seen);
        Dictionary<Key, int> held = null;
        foreach (var (link, stock) in rows.Where(r => !busy.Contains(r.Link.ProductId)))
        {
            var key = new Key(link.ProductId, link.CombinationId);
            var units = taken.GetValueOrDefault(key);
            if (link.Stock == stock && link.Taken == units)
                continue;

            var delta = link.Stock is null ? 0 : stock - link.Stock.Value + units - (link.Taken ?? 0);
            if (!await links.MoveMarksAsync(link, stock, units) || delta == 0)
                continue;

            held ??= await OnTheirWayAsync();
            await corrections.InsertAsync(new ConciarCorrection
            {
                CorrectionGuid = Guid.NewGuid(), ProductId = link.ProductId, CombinationId = link.CombinationId, Delta = delta,
                Quantity = stock + held.GetValueOrDefault(key)
            }, false);
        }

        return busy;
    }

    /// <summary>Sends the corrections.</summary>
    /// <exception cref="ConciarException">Conciar can't take them now.</exception>
    public async Task FlushAsync()
    {
        while (await corrections.Table.OrderBy(c => c.Id).Take(100).ToListAsync() is { Count: > 0 } rows)
        {
            var linked = (await LinksAsync(rows.Select(r => r.ProductId))).ToDictionary(l => new Key(l.ProductId, l.CombinationId));
            var adjustments = rows.Where(r => linked.ContainsKey(new Key(r.ProductId, r.CombinationId))).Select(r =>
            {
                var link = linked[new Key(r.ProductId, r.CombinationId)];

                return new { key = r.CorrectionGuid, conciar_id = link.ConciarId, conciar_variant_id = link.VariantId > 0 ? link.VariantId : (int?)null, delta = r.Delta, quantity = r.Quantity == ConciarCorrection.UNKNOWN ? (int?)null : Math.Max(0, r.Quantity) };
            }).ToArray();
            try
            {
                if (adjustments.Length > 0)
                    await api.PostAsync("stock", new { adjustments });
            }
            catch (ConciarException e) when (!e.Temporary)
            {
                await logger.ErrorAsync($"Conciar: stock corrections were refused: {e.Message}", e);
            }
            await corrections.DeleteAsync(rows, false);
        }
    }

    // ---------------------------------------------------------------- what Conciar has

    /// <summary>
    /// Reads what changed since the last time. Corrections and orders must have been sent first: without
    /// them Conciar's numbers would undo what happened here.
    /// </summary>
    public async Task PullAsync()
    {
        if (await state.GetAsync<List<string>>(LATER) is { Count: > 0 } later)
        {
            await state.ForgetAsync(LATER);
            foreach (var some in later.Chunk(100))
                await AskAsync(some, 20);
        }

        var after = await state.GetAsync<string>(CURSOR);
        for (var page = 0; page < 500; page++)
        {
            var before = await HeldAsync();
            var answer = await api.GetAsync("stock?limit=200" + (string.IsNullOrEmpty(after) ? "" : "&after=" + Uri.EscapeDataString(after)));
            await ApplyAsync(Levels(answer), before);
            after = answer.Text("next");
            await state.SetAsync(CURSOR, after);
            if (!answer.Flag("more"))
                return;
        }
    }

    /// <summary>The stock of these products now, for a cart: something may have been sold at the till a moment ago.</summary>
    public async Task RefreshAsync(ICollection<Key> keys, int seconds)
    {
        var asked = (await LinksAsync(keys.Select(k => k.ProductId))).Where(l => keys.Contains(new Key(l.ProductId, l.CombinationId)))
            .Select(l => l.VariantId > 0 ? $"variant:{l.VariantId}" : $"product:{l.ConciarId}").Distinct().Take(100).ToArray();
        if (asked.Length > 0)
            await AskAsync(asked, seconds);
    }

    private async Task AskAsync(string[] asked, int seconds)
    {
        var before = await HeldAsync();
        await ApplyAsync(Levels(await api.GetAsync("stock?" + string.Join('&', asked.Select(i => "items[]=" + i)), seconds)), before);
    }

    private static List<Level> Levels(JsonElement answer) =>
        answer.List("stock").Select(s => new Level(s.Text("type"), s.Number("id") ?? 0, s.Number("available"))).ToList();

    /// <param name="before"><see cref="HeldAsync"/> from before the levels were read.</param>
    public async Task ApplyAsync(ICollection<Level> levels, Dictionary<Key, int> before)
    {
        var counted = levels.Where(l => l.Available is not null).GroupBy(l => (l.Type, l.Id)).ToDictionary(g => g.Key, g => g.Last().Available.Value);
        var productIds = counted.Keys.Where(k => k.Type == "product").Select(k => k.Id).ToArray();
        var variantIds = counted.Keys.Where(k => k.Type == "variant").Select(k => k.Id).ToArray();
        var found = await links.Table.Where(l => (l.VariantId == 0 && productIds.Contains(l.ConciarId)) || (l.VariantId > 0 && variantIds.Contains(l.VariantId))).ToListAsync();
        if (found.Count == 0)
            return;

        var ids = found.Select(l => l.ProductId).Distinct().ToArray();
        var busy = await ObserveAsync(ids);
        var held = await HeldAsync();
        var asked = found.Select(l => l.Id).ToHashSet();
        var later = new List<string>();
        var changed = new HashSet<int>();
        foreach (var (link, stock) in (await CountedAsync(ids)).Where(r => asked.Contains(r.Link.Id)))
        {
            var key = new Key(link.ProductId, link.CombinationId);
            var name = link.VariantId > 0 ? $"variant:{link.VariantId}" : $"product:{link.ConciarId}";
            var available = link.VariantId > 0 ? counted[("variant", link.VariantId)] : counted[("product", link.ConciarId)];
            // An order placed or sent in between can be in either count: the lower stock is the safe one.
            var wanted = link.SoldOut ? 0 : Math.Max(0, available - Math.Max(held.GetValueOrDefault(key), before.GetValueOrDefault(key)));
            if (busy.Contains(link.ProductId) || link.Stock != stock)
                later.Add(name);
            else if (stock != wanted)
            {
                if (!await SetAsync(key, stock, wanted))
                {
                    later.Add(name);
                    continue;
                }
                await links.SetMarkAsync(link.Id, wanted);
                changed.Add(link.ProductId);
                if (await productService.GetProductByIdAsync(link.ProductId) is { } product)
                    await productService.AddStockQuantityHistoryEntryAsync(product, wanted - stock, wanted, message: "Conciar", combinationId: link.CombinationId > 0 ? link.CombinationId : null);
            }
        }

        foreach (var product in changed.Count == 0 ? [] : await products.Table.Where(p => changed.Contains(p.Id)).ToListAsync())
        {
            foreach (var combination in await combinations.Table.Where(c => c.ProductId == product.Id).ToListAsync())
                await events.EntityUpdatedAsync(combination);
            await events.EntityUpdatedAsync(product); // Forgets what was cached.
        }
        if (later.Count > 0)
            await state.SetAsync(LATER, (await state.GetAsync<List<string>>(LATER) ?? []).Union(later).ToList());
    }

    private Task<bool> SetAsync(Key key, int from, int to) => key.CombinationId > 0
        ? combinations.SetStockAsync(key.CombinationId, from, to)
        : products.SetStockAsync(key.ProductId, from, to);

    // ---------------------------------------------------------------- who has what

    /// <summary>Which of a product's links an order item or cart item is about.</summary>
    public async Task<Key> KeyAsync(int productId, string attributesXml)
    {
        if (string.IsNullOrEmpty(attributesXml))
            return new Key(productId, 0);
        if (!_found.TryGetValue((productId, attributesXml), out var combination))
        {
            if (await links.Table.AnyAsync(l => l.ProductId == productId && l.CombinationId > 0) && await productService.GetProductByIdAsync(productId) is { } product)
                combination = (await parser.FindProductAttributeCombinationAsync(product, attributesXml))?.Id ?? 0;
            _found[(productId, attributesXml)] = combination;
        }

        return new Key(productId, combination);
    }

    public async Task<List<ConciarProduct>> LinksAsync(IEnumerable<int> productIds)
    {
        var ids = productIds.Distinct().ToArray();

        return await links.Table.Where(l => ids.Contains(l.ProductId)).ToListAsync();
    }

    /// <summary>Units Conciar still counts as available but that are gone here.</summary>
    public async Task<Dictionary<Key, int>> HeldAsync()
    {
        var held = await OnTheirWayAsync();
        foreach (var row in await corrections.Table.GroupBy(c => new { c.ProductId, c.CombinationId }).Select(g => new { g.Key.ProductId, g.Key.CombinationId, Delta = g.Sum(c => c.Delta) }).ToListAsync())
        {
            var key = new Key(row.ProductId, row.CombinationId);
            held[key] = held.GetValueOrDefault(key) - row.Delta;
        }

        return held;
    }

    /// <summary>Units in orders that Conciar will get but doesn't have yet.</summary>
    public async Task<Dictionary<Key, int>> OnTheirWayAsync() => await OnTheirWayAsync(await account.SendsOrdersAsync());

    /// <param name="all">False: only orders with a coupon or gift card of Conciar, which always go.</param>
    private async Task<Dictionary<Key, int>> OnTheirWayAsync(bool all)
    {
        if (await state.GetAsync<DateTime?>(ConciarSales.SINCE) is not { } since)
            return [];

        var rows = await (from o in orders.Table
                          join i in items.Table on o.Id equals i.OrderId
                          where !o.Deleted && o.OrderStatusId != (int)OrderStatus.Cancelled
                              && links.Table.Any(l => l.ProductId == i.ProductId)
                              && ((all && (o.CreatedOnUtc >= since || sales.Table.Any(s => s.OrderId == o.Id))) || sales.Table.Any(s => s.OrderId == o.Id && s.Reservation != null))
                              && !sales.Table.Any(s => s.OrderId == o.Id && s.Reference != null)
                          select new { i.ProductId, i.AttributesXml, i.Quantity }).ToListAsync();

        return await SumAsync(rows.Select(r => (r.ProductId, r.AttributesXml, r.Quantity)));
    }

    /// <summary>
    /// Units all orders ever took. A cancelled or deleted order gave them back. When orders stay here, only
    /// those that went to Conciar before, or still will: it hears when one of them is cancelled.
    /// </summary>
    private async Task<Dictionary<Key, int>> TakenAsync(int[] ids)
    {
        var all = await account.SendsOrdersAsync();
        var rows = await (from i in items.Table
                          join o in orders.Table on i.OrderId equals o.Id
                          where ids.Contains(i.ProductId) && !o.Deleted && o.OrderStatusId != (int)OrderStatus.Cancelled
                              && (all || sales.Table.Any(s => s.OrderId == o.Id && (s.Reference != null || s.Reservation != null)))
                          group i by new { i.ProductId, i.AttributesXml } into g
                          select new { g.Key.ProductId, g.Key.AttributesXml, Quantity = g.Sum(i => i.Quantity) }).ToListAsync();

        return await SumAsync(rows.Select(r => (r.ProductId, r.AttributesXml, r.Quantity)));
    }

    private async Task<Dictionary<Key, int>> SumAsync(IEnumerable<(int ProductId, string AttributesXml, int Quantity)> rows)
    {
        var sum = new Dictionary<Key, int>();
        foreach (var (productId, xml, quantity) in rows)
        {
            var key = await KeyAsync(productId, xml);
            sum[key] = sum.GetValueOrDefault(key) + quantity;
        }

        return sum;
    }

    private async Task<HashSet<int>> BusyAsync(int[] ids)
    {
        var moment = DateTime.UtcNow.AddSeconds(-20);

        return (await (from o in orders.Table join i in items.Table on o.Id equals i.OrderId where o.CreatedOnUtc >= moment && ids.Contains(i.ProductId) select i.ProductId).Distinct().ToListAsync()).ToHashSet();
    }

    /// <summary>Links whose stock nopCommerce keeps in one number, with that number.</summary>
    private async Task<List<(ConciarProduct Link, int Stock)>> CountedAsync(ICollection<int> ids)
    {
        var all = ids is null;
        ids ??= [];
        var whole = await (from l in links.Table
                           join p in products.Table on l.ProductId equals p.Id
                           where (all || ids.Contains(p.Id)) && l.CombinationId == 0 && !p.Deleted && p.ManageInventoryMethodId == (int)ManageInventoryMethod.ManageStock && !p.UseMultipleWarehouses
                           select new { Link = l, p.StockQuantity }).ToListAsync();
        var parts = await (from l in links.Table
                           join p in products.Table on l.ProductId equals p.Id
                           join c in combinations.Table on l.CombinationId equals c.Id
                           where (all || ids.Contains(p.Id)) && l.CombinationId > 0 && !p.Deleted && p.ManageInventoryMethodId == (int)ManageInventoryMethod.ManageStockByAttributes
                           select new { Link = l, c.StockQuantity }).ToListAsync();

        return whole.Concat(parts).Select(r => (r.Link, r.StockQuantity)).ToList();
    }

    // ---------------------------------------------------------------- settings

    /// <summary>
    /// Without orders going to Conciar, what they take from stock goes there as a correction. So when that
    /// is switched off, orders Conciar didn't get yet are settled in that way first.
    /// </summary>
    public async Task OrdersStopAsync()
    {
        var going = await OnTheirWayAsync(false);
        foreach (var (key, units) in (await OnTheirWayAsync(true)).Select(w => (w.Key, w.Value - going.GetValueOrDefault(w.Key))).Where(w => w.Item2 != 0))
            await corrections.InsertAsync(new ConciarCorrection { CorrectionGuid = Guid.NewGuid(), ProductId = key.ProductId, CombinationId = key.CombinationId, Delta = -units, Quantity = ConciarCorrection.UNKNOWN }, false);
    }

    /// <summary>What orders took of every link that is followed, counted as the settings are at this moment.</summary>
    public async Task<Dictionary<Key, int>> TakenAsync() =>
        await TakenAsync(await links.Table.Where(l => l.Stock != null).Select(l => l.ProductId).Distinct().ToArrayAsync());

    /// <summary>
    /// Which orders count changed with the settings. The marks move along, so what happened since the last
    /// look is neither lost nor counted twice, not even for a product that is being sold right now.
    /// </summary>
    /// <param name="before"><see cref="TakenAsync()"/> from before the change.</param>
    public async Task RecountAsync(Dictionary<Key, int> before)
    {
        var now = await TakenAsync();
        foreach (var link in await links.Table.Where(l => l.Stock != null).ToListAsync())
        {
            var key = new Key(link.ProductId, link.CombinationId);
            var difference = now.GetValueOrDefault(key) - before.GetValueOrDefault(key);
            if (difference != 0)
                await links.MoveMarksAsync(link, link.Stock.Value, (link.Taken ?? 0) + difference);
        }
    }

    /// <summary>Starts looking at stock afresh; what is known to be changed stays.</summary>
    public async Task ForgetMarksAsync()
    {
        await links.ForgetMarksAsync();
        await state.ForgetAsync(CURSOR);
    }
}

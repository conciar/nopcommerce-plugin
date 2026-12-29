using LinqToDB;
using LinqToDB.Async;
using Nop.Core.Domain.Catalog;
using Nop.Data;
using Nop.Plugin.Misc.Conciar.Domain;

namespace Nop.Plugin.Misc.Conciar.Data;

/// <summary>Changes that must hold when an order is placed at the same moment: done by the database in one step.</summary>
public static class Atomic
{
    /// <returns>False when the stock isn't <paramref name="from"/> any more: something was sold or changed meanwhile.</returns>
    public static async Task<bool> SetStockAsync(this IRepository<Product> products, int id, int from, int to) =>
        await products.Table.Where(p => p.Id == id && p.StockQuantity == from).Set(p => p.StockQuantity, to).UpdateAsync() > 0;

    public static async Task<bool> SetStockAsync(this IRepository<ProductAttributeCombination> combinations, int id, int from, int to) =>
        await combinations.Table.Where(c => c.Id == id && c.StockQuantity == from).Set(c => c.StockQuantity, to).UpdateAsync() > 0;

    /// <returns>False when someone else moved the marks first, and so noted the change.</returns>
    public static async Task<bool> MoveMarksAsync(this IRepository<ConciarProduct> links, ConciarProduct link, int stock, int taken)
    {
        var (id, oldStock, oldTaken) = (link.Id, link.Stock, link.Taken);
        var rows = links.Table.Where(l => l.Id == id);
        rows = oldStock is null ? rows.Where(l => l.Stock == null) : rows.Where(l => l.Stock == oldStock && l.Taken == oldTaken);
        var moved = await rows.Set(l => l.Stock, (int?)stock).Set(l => l.Taken, (int?)taken).UpdateAsync() > 0;
        if (moved)
            (link.Stock, link.Taken) = (stock, taken);

        return moved;
    }

    public static Task SetMarkAsync(this IRepository<ConciarProduct> links, int id, int stock) =>
        links.Table.Where(l => l.Id == id && l.Taken != null).Set(l => l.Stock, (int?)stock).UpdateAsync();

    public static Task ForgetMarksAsync(this IRepository<ConciarProduct> links) =>
        links.Table.Where(l => l.Stock != null || l.Taken != null).Set(l => l.Stock, (int?)null).Set(l => l.Taken, (int?)null).UpdateAsync();

    /// <summary>Before an order is read to be sent: a change after this moment is a new one.</summary>
    public static Task TakeUpAsync(this IRepository<ConciarSale> sales, int id) =>
        sales.Table.Where(s => s.Id == id).Set(s => s.Pending, false).UpdateAsync();

    public static Task KeepAsync(this IRepository<ConciarSale> sales, ConciarSale row) =>
        sales.Table.Where(s => s.Id == row.Id).Set(s => s.Attempts, row.Attempts).Set(s => s.Error, row.Error).Set(s => s.Sent, row.Sent)
            .Set(s => s.Reference, row.Reference).Set(s => s.Released, row.Released).Set(s => s.Shipments, row.Shipments).UpdateAsync();

    public static Task ChangedAsync(this IRepository<ConciarSale> sales, int orderId) =>
        sales.Table.Where(s => s.OrderId == orderId).Set(s => s.Pending, true).Set(s => s.Attempts, 0).Set(s => s.NextTryUtc, DateTime.UtcNow).UpdateAsync();
}

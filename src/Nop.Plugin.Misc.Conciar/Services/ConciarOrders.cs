using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nop.Core.Caching;
using Nop.Core.Domain.Customers;
using Nop.Core.Domain.Orders;
using Nop.Core.Domain.Payments;
using Nop.Data;
using Nop.Plugin.Misc.Conciar.Domain;
using Nop.Services.Catalog;
using Nop.Services.Common;
using Nop.Services.Customers;
using Nop.Services.Logging;
using Nop.Services.Orders;
using Nop.Services.Payments;
using Nop.Services.Tax;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>
/// Orders with rentals in them. Before nopCommerce takes any money the items are held in Conciar; when
/// they can't be, there is no order. After that Conciar is told how the order is now, whenever it
/// changes, until it has heard it (<see cref="ConciarOrder.Pending"/>).
/// </summary>
public class ConciarOrders(
    ConciarApi api,
    ConciarAccount account,
    ConciarRentals rentals,
    ConciarSums sums,
    StateStore state,
    ILocker locker,
    ILogger logger,
    IRepository<ConciarOrder> rows,
    IRepository<Order> orderTable,
    IRepository<OrderItem> itemTable,
    IOrderService orders,
    IAddressService addresses,
    ICustomerService customers,
    IShoppingCartService carts,
    IProductService products,
    ITaxService taxes)
{
    /// <summary>A rental in a cart or an order. Total: all of them together, VAT included.</summary>
    private record Line(int Item, DateTime Start, DateTime End, int Quantity, decimal Total);

    // ---------------------------------------------------------------- placing an order

    /// <summary>Places the order between holding its items and telling Conciar about it.</summary>
    public async Task<PlaceOrderResult> PlaceAsync(ProcessPaymentRequest request, Func<Task<PlaceOrderResult>> place)
    {
        var customer = await customers.GetCustomerByIdAsync(request.CustomerId);
        var lines = customer is null ? [] : await CartLinesAsync(customer, request.StoreId);
        if (lines.Count == 0)
            return await place();

        if (request.OrderGuid == Guid.Empty)
            request.OrderGuid = Guid.NewGuid();

        ConciarOrder row;
        try
        {
            row = await HoldAsync(request.OrderGuid, customer, lines);
        }
        catch (ConciarException e)
        {
            await rentals.ForgetAvailabilityAsync();
            var refused = new PlaceOrderResult();
            foreach (var reason in await ReasonsAsync(e))
                refused.AddError(reason);
            if (e.Code is not ("unavailable" or "too_soon"))
                await logger.WarningAsync($"Conciar: an order was refused, its items could not be held: {e.Message} ({e.Code})", null, customer);

            return refused;
        }

        PlaceOrderResult result;
        rentals.Placing = true;
        try
        {
            result = await place();
        }
        catch
        {
            await ReleaseAsync(row);
            throw;
        }
        finally
        {
            rentals.Placing = false;
        }

        if (result.Success && result.PlacedOrder is { } order)
        {
            row.OrderId = order.Id;
            row.NextTryUtc = DateTime.UtcNow;
            await rows.UpdateAsync(row, false);
            await SendAsync(row);
        }
        else
            await ReleaseAsync(row);

        return result;
    }

    private async Task<ConciarOrder> HoldAsync(Guid key, Customer customer, List<Line> lines)
    {
        // Kept before anything happens: whatever breaks from here on, the task finds out how it ended.
        var row = await rows.Table.FirstOrDefaultAsync(r => r.OrderGuid == key);
        if (row is null)
        {
            row = new ConciarOrder { OrderGuid = key, Pending = true, NextTryUtc = DateTime.UtcNow.AddMinutes(10), CreatedOnUtc = DateTime.UtcNow };
            await rows.InsertAsync(row, false);
        }
        else if (row.OrderId > 0)
            return row; // paid twice for one order: nopCommerce deals with that itself
        else
        {
            row.NextTryUtc = DateTime.UtcNow.AddMinutes(10); // or the task would end this attempt
            await rows.UpdateAsync(row, false);
        }

        try
        {
            await api.PostAsync("rental/orders", new
            {
                key,
                state = "held",
                currency = await account.ShopCurrencyAsync(),
                customer = await CustomerAsync(customer, customer.BillingAddressId),
                bookings = Bookings(lines)
            }, 15);
        }
        catch (ConciarException e) when (e.Status is 409 or 422)
        {
            await rows.DeleteAsync(row, false);
            throw;
        }
        await rentals.ForgetAvailabilityAsync();

        return row;
    }

    /// <summary>There is no order after all. If Conciar doesn't hear it, the hold ends by itself.</summary>
    private async Task ReleaseAsync(ConciarOrder row)
    {
        if (row.OrderId > 0)
            return;

        try
        {
            await CancelHoldAsync(row);
        }
        catch (ConciarException)
        {
            // The task tries again.
        }
    }

    private async Task CancelHoldAsync(ConciarOrder row)
    {
        await api.PostAsync("rental/orders", new { key = row.OrderGuid, state = "cancelled", currency = await account.ShopCurrencyAsync() }, 10);
        await rows.DeleteAsync(row, false);
        await rentals.ForgetAvailabilityAsync();
    }

    private async Task<List<string>> ReasonsAsync(ConciarException e)
    {
        if (e.Code == "unavailable" && e.Answer?.TryGetProperty("items", out var items) == true)
        {
            var reasons = new List<string>();
            foreach (var item in items.EnumerateArray())
                reasons.Add(item.GetProperty("available").GetInt32() is var free and > 0
                    ? await rentals.TextAsync("NotEnough", item.Text("name"), free)
                    : await rentals.TextAsync("Booked", item.Text("name")));

            return reasons;
        }

        if (e.Code.StartsWith("too_", StringComparison.Ordinal) || e.Code is "invalid_period" or "item_unavailable" or "not_priced")
            return [await rentals.ProblemAsync(e.Code, string.Empty)];

        return [await rentals.TextAsync("Unreachable")];
    }

    // ---------------------------------------------------------------- telling Conciar

    /// <summary>Something happened to an order.</summary>
    public async Task ChangedAsync(Order order)
    {
        if (await rows.Table.FirstOrDefaultAsync(r => r.OrderGuid == order.OrderGuid) is not { OrderId: > 0 } row)
            return; // no rentals, or it is being placed right now and will be sent after that

        row.Pending = true;
        row.Attempts = 0;
        row.NextTryUtc = DateTime.UtcNow;
        await rows.UpdateAsync(row, false);
        await SendAsync(row);
    }

    /// <summary>For the scheduled task, and "Sync now".</summary>
    public async Task SendPendingAsync(bool all = false)
    {
        var now = DateTime.UtcNow;
        var due = await rows.Table.Where(r => r.Pending && (r.NextTryUtc <= now || (all && r.OrderId > 0))).OrderBy(r => r.NextTryUtc).Take(50).ToListAsync();
        foreach (var row in due)
        {
            if (row.OrderId == 0)
            {
                // The shop stopped in the middle of placing it. Is there an order?
                if (await orders.GetOrderByGuidAsync(row.OrderGuid) is not { } order)
                {
                    await TryAsync(row, () => CancelHoldAsync(row));
                    continue;
                }
                row.OrderId = order.Id;
                await rows.UpdateAsync(row, false);
            }
            await SendAsync(row);
        }
    }

    private Task SendAsync(ConciarOrder row) => TryAsync(row, async () =>
    {
        await locker.PerformActionWithLockAsync($"Conciar.order.{row.OrderId}", TimeSpan.FromSeconds(60), async () =>
        {
            // As it is now, not as it was in the event: an order can change again while it is sent.
            var order = await orderTable.Table.FirstOrDefaultAsync(o => o.Id == row.OrderId);
            if (order is null)
            {
                await CancelHoldAsync(row);
                return;
            }

            var (body, note) = await DescribeAsync(order);
            if (((object[])body["bookings"]).Length == 0)
            {
                // Its products aren't linked any more, so there is nothing to say about them.
                row.Pending = false;
                await rows.UpdateAsync(row, false);
                return;
            }
            var print = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body))));
            if (print != row.Sent)
            {
                var answer = await api.PostAsync("rental/orders", body, 10);
                await rentals.ForgetAvailabilityAsync();
                await HeardAsync(row, order, answer.GetProperty("bookings").EnumerateArray().ToList(), (string)body["state"]);
                if (note is not null)
                    await NoteAsync(order.Id, note);
            }

            row.Sent = print;
            row.Pending = false;
            row.Attempts = 0;
            row.Error = null;
            await rows.UpdateAsync(row, false);
        });
    });

    private async Task TryAsync(ConciarOrder row, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception e)
        {
            // An order must never fail because of this: it is tried again, less and less often.
            var told = row.Error;
            row.Attempts++;
            row.Error = Cut(e is ConciarException ? e.Message : e.GetType().Name + ": " + e.Message, 1000);
            row.NextTryUtc = DateTime.UtcNow.AddMinutes(Math.Min(24 * 60, 5 * Math.Pow(2, Math.Min(row.Attempts - 1, 10))));
            await rows.UpdateAsync(row, false);

            if (row.OrderId > 0 && row.Error != told && e is ConciarException { Temporary: false })
                await NoteAsync(row.OrderId, $"Conciar has NOT booked this rental: {row.Error} Contact the customer, or make room in Conciar and choose \"Sync now\" on the Conciar page.");
            if (e is not ConciarException { Temporary: true })
                await logger.ErrorAsync($"Conciar: order {row.OrderId} could not be sent", e);
        }
    }

    private async Task<(Dictionary<string, object> Body, string Note)> DescribeAsync(Order order)
    {
        var items = await itemTable.Table.Where(i => i.OrderId == order.Id).ToListAsync();
        var lines = new List<Line>();
        // The shop's discounts on the whole order are for its rentals too, in proportion.
        var share = (await sums.OfAsync(order)).Share(order);
        foreach (var item in items)
        {
            if (item.RentalStartDateUtc is { } start && item.RentalEndDateUtc is { } end && await rentals.LinkAsync(item.ProductId) is { } link)
                lines.Add(new Line(link.ItemId, start.Date, end.Date, item.Quantity, item.PriceInclTax * share));
        }

        var cancelled = order.Deleted || order.OrderStatus == OrderStatus.Cancelled || order.PaymentStatus == PaymentStatus.Refunded;
        var paid = order.PaymentStatus is PaymentStatus.Paid or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded;
        var total = lines.Sum(l => decimal.Round(l.Total, 2));

        decimal refunded = 0;
        string note = null;
        if (order.PaymentStatus == PaymentStatus.Refunded)
            refunded = total;
        else if (order.RefundedAmount > 0 && lines.Count == items.Count)
            refunded = Math.Min(order.RefundedAmount, total);
        else if (order.RefundedAmount > 0)
            note = "Conciar was not told about the partial refund: this order has more in it than rentals. If it was for the rental, note it in Conciar too.";

        var body = new Dictionary<string, object>
        {
            ["key"] = order.OrderGuid,
            ["state"] = cancelled ? "cancelled" : paid ? "paid" : "placed",
            ["number"] = order.CustomOrderNumber,
            ["currency"] = await account.ShopCurrencyAsync(),
            ["refunded"] = Number(refunded),
            ["customer"] = await CustomerAsync(await customers.GetCustomerByIdAsync(order.CustomerId), order.BillingAddressId),
            ["bookings"] = Bookings(lines)
        };

        return (body, note);
    }

    // ---------------------------------------------------------------- hearing from Conciar

    /// <summary>What the business did with the bookings: a note on the order says so. Money is never moved.</summary>
    public async Task PullChangesAsync()
    {
        if (await account.GetAsync() is not { Rental: true })
            return;

        var since = await state.GetAsync<long?>("changes") ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        for (var page = 0; page < 20; page++)
        {
            var answer = await api.GetAsync($"rental/changes?since={since}&limit=100");
            var bookings = answer.GetProperty("bookings").EnumerateArray().ToList();
            foreach (var group in bookings.GroupBy(b => b.Text("key")))
            {
                if (!Guid.TryParse(group.Key, out var key) || await rows.Table.FirstOrDefaultAsync(r => r.OrderGuid == key) is not { OrderId: > 0 } row)
                    continue;
                if (await orders.GetOrderByIdAsync(row.OrderId) is { } order)
                {
                    await HeardAsync(row, order, group.ToList(), null);
                    await rows.UpdateAsync(row, false);
                }
            }

            var next = answer.GetProperty("next").GetInt64();
            if (next != since)
                await state.SetAsync("changes", next);
            if (bookings.Count < 100 || next == since)
                return;
            since = next;
        }
    }

    /// <param name="sent">The state Conciar just heard; null when it told something by itself.</param>
    private async Task HeardAsync(ConciarOrder row, Order order, List<JsonElement> bookings, string sent)
    {
        var known = string.IsNullOrEmpty(row.Bookings) ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(row.Bookings);
        foreach (var booking in bookings)
        {
            var id = booking.Text("id");
            var status = booking.Text("status");
            var now = $"{status}|{booking.Text("pickup_at")}|{booking.Text("return_at")}";
            var before = known.GetValueOrDefault(id);
            var what = $"{booking.Text("reference")} ({booking.Text("items")}, {booking.Text("pickup_at")} – {booking.Text("return_at")})";

            var note = (sent, status) switch
            {
                ("cancelled", "cancelled") when now != before => $"Conciar: booking {what} was cancelled.",
                ("cancelled", not "cancelled") => $"Conciar did NOT cancel booking {what}: it is already {Words(status)}. Settle it in Conciar.",
                (not null, "cancelled") when now != before => $"Conciar: booking {what} was cancelled by the business, but this order goes on. Refund the customer or book it again.",
                (_, _) when now == before => null,
                (_, "cancelled") => $"Conciar: booking {what} was cancelled there. Cancel this order, and refund the customer if they paid.",
                (_, "reserved") when before is null => $"Conciar: booked as {what}.",
                (_, "reserved") => $"Conciar: booking {what} was changed.",
                _ when before?.Split('|')[0] == status => $"Conciar: booking {what} was changed.",
                _ => $"Conciar: booking {what} is {Words(status)}."
            };
            if (note is not null)
                await NoteAsync(order.Id, note);
            known[id] = now;
        }
        row.Bookings = JsonSerializer.Serialize(known);
    }

    private static string Words(string status) => status switch
    {
        "reserved" => "reserved",
        "out" => "with the customer",
        "returned" => "back",
        _ => status
    };

    // ---------------------------------------------------------------- helpers

    private async Task<List<Line>> CartLinesAsync(Customer customer, int storeId)
    {
        var lines = new List<Line>();
        foreach (var item in await carts.GetShoppingCartAsync(customer, ShoppingCartType.ShoppingCart, storeId))
        {
            if (item.RentalStartDateUtc is not { } start || item.RentalEndDateUtc is not { } end || await rentals.LinkAsync(item.ProductId) is not { } link)
                continue;
            var (subTotal, _, _, _) = await carts.GetSubTotalAsync(item, true);
            var (total, _) = await taxes.GetProductPriceAsync(await products.GetProductByIdAsync(item.ProductId), subTotal, true, customer);
            lines.Add(new Line(link.ItemId, start.Date, end.Date, item.Quantity, total));
        }

        return lines;
    }

    /// <summary>One booking per period, always in the same order: that is how Conciar tells them apart.</summary>
    private object[] Bookings(List<Line> lines) => lines
        .GroupBy(l => rentals.Period(l.Start, l.End)).OrderBy(g => g.Key.Pickup, StringComparer.Ordinal).ThenBy(g => g.Key.Return, StringComparer.Ordinal)
        .Select(object (g) => new
        {
            pickup_at = g.Key.Pickup,
            return_at = g.Key.Return,
            lines = g.GroupBy(l => l.Item).OrderBy(i => i.Key).Select(i => new { item = i.Key, quantity = i.Sum(l => l.Quantity), total = Number(i.Sum(l => l.Total)) }).ToArray()
        }).ToArray();

    public async Task<Dictionary<string, object>> CustomerAsync(Customer customer, int? addressId)
    {
        var address = addressId is > 0 ? await addresses.GetAddressByIdAsync(addressId.Value) : null;

        return new Dictionary<string, object>
        {
            ["email"] = First(address?.Email, customer?.Email),
            ["first_name"] = Cut(First(address?.FirstName, customer?.FirstName), 191),
            ["last_name"] = Cut(First(address?.LastName, customer?.LastName), 191),
            ["phone"] = Cut(First(address?.PhoneNumber, customer?.Phone), 40),
            ["company"] = Cut(First(address?.Company, customer?.Company), 191),
            ["vat_number"] = Cut(First(customer?.VatNumber), 50)
        };
    }

    public Task NoteAsync(int orderId, string text) =>
        orders.InsertOrderNoteAsync(new OrderNote { OrderId = orderId, Note = text, DisplayToCustomer = false, CreatedOnUtc = DateTime.UtcNow });

    private static string Number(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);

    private static string First(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static string Cut(string text, int length) => text?.Length > length ? text[..length] : text;
}

using System.Net;
using System.Net.Mail;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nop.Core.Caching;
using Nop.Core.Domain.Orders;
using Nop.Core.Domain.Payments;
using Nop.Core.Domain.Shipping;
using Nop.Data;
using Nop.Plugin.Misc.Conciar.Data;
using Nop.Plugin.Misc.Conciar.Domain;
using Nop.Services.Catalog;
using Nop.Services.Common;
using Nop.Services.Customers;
using Nop.Services.Directory;
using Nop.Services.Logging;
using Nop.Services.Orders;
using Nop.Services.Payments;
using Nop.Services.Shipping;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>
/// What is sold in this shop, as orders in Conciar. An order goes there once it is paid, or when the
/// merchant goes on with it without that, and again, whole, whenever it changes. Rentals in the same order
/// are not in it: those are bookings (<see cref="ConciarOrders"/>).
/// </summary>
public partial class ConciarSales(
    ConciarApi api,
    ConciarAccount account,
    ConciarRentals rentals,
    ConciarOrders bookings,
    ConciarStock stock,
    ConciarSums sums,
    ConciarVouchers vouchers,
    StateStore state,
    ILocker locker,
    ILogger logger,
    IRepository<ConciarSale> rows,
    IRepository<Order> orderTable,
    IRepository<OrderItem> itemTable,
    IOrderService orders,
    IOrderProcessingService processing,
    IShipmentService shipments,
    IProductService products,
    IAddressService addresses,
    ICountryService countries,
    IStateProvinceService states,
    ICustomerService customers,
    IShoppingCartService carts)
{
    /// <summary>Orders placed from this moment on go to Conciar.</summary>
    public const string SINCE = "orders_since";

    /// <summary>Unpaid orders from before SINCE go too, but none from before this moment.</summary>
    private const string OPEN_SINCE = "orders_open_since";

    private const string SHIPMENTS = "shipments";

    private bool _placing;

    // ---------------------------------------------------------------- placing an order

    public async Task<PlaceOrderResult> PlaceAsync(ProcessPaymentRequest request, Func<Task<PlaceOrderResult>> place)
    {
        var customer = await customers.GetCustomerByIdAsync(request.CustomerId);
        if (customer is null || await account.GetAsync() is null)
            return await place();

        await RefreshStockAsync(customer, request.StoreId);
        if (request.OrderGuid == Guid.Empty)
            request.OrderGuid = Guid.NewGuid();

        ConciarHold hold;
        try
        {
            hold = await vouchers.ReserveAsync(customer, request.OrderGuid);
        }
        catch (ConciarException e)
        {
            var refused = new PlaceOrderResult();
            refused.AddError(e.Message);

            return refused;
        }

        PlaceOrderResult result;
        _placing = true;
        try
        {
            result = await place();
        }
        catch
        {
            await vouchers.DropAsync(hold);
            throw;
        }
        finally
        {
            _placing = false;
            vouchers.Placed();
        }

        if (!result.Success || result.PlacedOrder is not { } order)
        {
            await vouchers.DropAsync(hold);

            return result;
        }

        try
        {
            if (hold is null && !await account.SendsOrdersAsync())
                return result;
            var row = await RowAsync(order.Id);
            if (hold is not null && await vouchers.SettleAsync(hold, order, row) is { } note)
                await bookings.NoteAsync(order.Id, note);
            await SendAsync(row);
        }
        catch (Exception e)
        {
            // The customer has an order. The task does the rest.
            await logger.ErrorAsync($"Conciar: order {order.Id} could not be prepared", e);
        }

        return result;
    }

    /// <summary>Something may have been sold at the till a moment ago; nopCommerce checks the stock after this.</summary>
    private async Task RefreshStockAsync(Nop.Core.Domain.Customers.Customer customer, int storeId)
    {
        if (await account.OwnerAsync() is null)
            return;

        try
        {
            var keys = new HashSet<ConciarStock.Key>();
            foreach (var item in await carts.GetShoppingCartAsync(customer, ShoppingCartType.ShoppingCart, storeId))
                keys.Add(await stock.KeyAsync(item.ProductId, item.AttributesXml));
            await stock.RefreshAsync(keys, 4);
        }
        catch (ConciarException)
        {
            // An order counts more: the stock known here has to do.
        }
    }

    private async Task<ConciarSale> RowAsync(int orderId)
    {
        if (await rows.Table.FirstOrDefaultAsync(r => r.OrderId == orderId) is { } known)
            return known;

        var row = new ConciarSale { OrderId = orderId, Pending = true, NextTryUtc = DateTime.UtcNow };
        try
        {
            await rows.InsertAsync(row, false);

            return row;
        }
        catch (Exception) when (rows.Table.Any(r => r.OrderId == orderId))
        {
            return await rows.Table.FirstAsync(r => r.OrderId == orderId); // Made at the same moment by the task.
        }
    }

    // ---------------------------------------------------------------- telling Conciar

    /// <summary>Something happened to an order that Conciar should hear now.</summary>
    public async Task ChangedAsync(Order order)
    {
        if (_placing || !await MarkAsync(order.Id))
            return;

        if (await rows.Table.FirstOrDefaultAsync(r => r.OrderId == order.Id) is { } row)
            await SendAsync(row);
    }

    /// <summary>Something about an order was saved. The task looks whether Conciar needs it.</summary>
    /// <returns>False when this order doesn't go to Conciar.</returns>
    public async Task<bool> MarkAsync(int orderId)
    {
        if (_placing || await account.GetAsync() is null)
            return false;
        await rows.ChangedAsync(orderId);

        return true;
    }

    /// <summary>For the scheduled task, and "Sync now".</summary>
    public async Task SendPendingAsync(bool all = false)
    {
        if (await account.SendsOrdersAsync())
            await AdoptAsync();

        for (var round = 0; round < 40; round++)
        {
            var now = DateTime.UtcNow;
            var due = await rows.Table.Where(r => r.Pending && (r.NextTryUtc <= now || (all && round == 0))).OrderBy(r => r.OrderId).Take(50).ToListAsync();
            foreach (var row in due)
                await SendAsync(row);
            if (due.Count < 50)
                return;
        }
    }

    /// <summary>Orders placed while the shop wasn't connected or stopped halfway, and those that waited for payment when it was connected.</summary>
    private async Task AdoptAsync()
    {
        if (await state.GetAsync<DateTime?>(SINCE) is not { } since)
            return;

        var settled = DateTime.UtcNow.AddMinutes(-2); // Later ones may be on their way still.
        var open = new[] { since.AddDays(-60), await state.GetAsync<DateTime?>(OPEN_SINCE) ?? DateTime.MinValue }.Max();
        var ids = await orderTable.Table.Where(o => !rows.Table.Any(r => r.OrderId == o.Id) && !o.Deleted && o.CreatedOnUtc < settled
            && (o.CreatedOnUtc >= since || (o.CreatedOnUtc >= open && o.OrderStatusId == (int)OrderStatus.Pending && o.PaymentStatusId == (int)PaymentStatus.Pending)))
            .OrderBy(o => o.Id).Select(o => o.Id).Take(1000).ToListAsync();
        foreach (var id in ids)
            await RowAsync(id);
    }

    /// <summary>The merchant chose whether orders go to Conciar.</summary>
    public async Task SwitchedAsync(bool on)
    {
        if (on)
        {
            // What was sold until now went there as stock corrections.
            await state.SetAsync(SINCE, DateTime.UtcNow);
            await state.SetAsync(OPEN_SINCE, DateTime.UtcNow);
        }
        else
            await rows.DeleteAsync(r => r.Reference == null && r.Reservation == null);
    }

    private async Task SendAsync(ConciarSale row)
    {
        var order = row.OrderId;
        try
        {
            await locker.PerformActionWithLockAsync($"Conciar.sale.{order}", TimeSpan.FromSeconds(60), async () => await SendNowAsync(order));
        }
        catch (Exception e)
        {
            // An order must never fail because of this: it is tried again, less and less often.
            if (await rows.Table.FirstOrDefaultAsync(r => r.OrderId == order) is not { } now)
                return;
            var told = now.Error;
            var error = e is ConciarException ? e.Message : e.GetType().Name + ": " + e.Message;
            now.Pending = true;
            now.Attempts++;
            now.Error = error.Length > 1000 ? error[..1000] : error;
            now.NextTryUtc = DateTime.UtcNow.AddMinutes(Math.Min(24 * 60, 5 * Math.Pow(2, Math.Min(now.Attempts - 1, 10))));
            await rows.UpdateAsync(now, false);
            if (now.Error != told && e is ConciarException { Temporary: false })
                await bookings.NoteAsync(order, $"Conciar did not accept this order: {now.Error}");
            if (e is not ConciarException { Temporary: true })
                await logger.ErrorAsync($"Conciar: order {order} could not be sent", e);
        }
    }

    private async Task SendNowAsync(int orderId)
    {
        // As it is now, not as it was in the event. What changes after this moment is a new change.
        await rows.TakeUpAsync((await rows.Table.FirstAsync(r => r.OrderId == orderId)).Id);
        var row = await rows.Table.FirstAsync(r => r.OrderId == orderId);
        var order = await orderTable.Table.FirstOrDefaultAsync(o => o.Id == orderId);
        if (row.Reference is null)
        {
            if (order is null || Ended(order))
            {
                if (row is { Reservation: { } key, Released: false })
                {
                    await api.PostAsync("vouchers/release", new { key }, 10);
                    row.Released = true;
                    await SaveAsync(row);
                }

                return;
            }
            // One that used a coupon or gift card of Conciar goes there even when others don't any more.
            if (!Ready(order) || (row.Reservation is null && !await account.SendsOrdersAsync()))
                return;
        }
        if (order is null)
            return;

        var body = await DescribeAsync(order, row);
        if (body is null)
            return; // Only rentals.
        var print = ConciarUnits.Print(body);
        if (print != row.Sent)
        {
            var answer = await api.PostAsync("orders", body, 15);
            if (row.Reference is null)
                await bookings.NoteAsync(orderId, $"Conciar: this is order {answer.Text("reference")} there.");
            row.Reference = answer.Text("reference") ?? row.Reference;
            row.Sent = print;
        }
        (row.Attempts, row.Error) = (0, null);
        await SaveAsync(row);
    }

    /// <summary>Everything but Pending, which someone else may have set meanwhile.</summary>
    private Task SaveAsync(ConciarSale row) => rows.KeepAsync(row);

    private static bool Ended(Order order) => order.Deleted || order.OrderStatus == OrderStatus.Cancelled;

    /// <summary>Someone paid, or the merchant went on with the order without it (bank transfer, cash on delivery).</summary>
    private static bool Ready(Order order) => order.PaymentStatus is PaymentStatus.Paid or PaymentStatus.PartiallyRefunded or PaymentStatus.Refunded
        || order.ShippingStatus is ShippingStatus.PartiallyShipped or ShippingStatus.Shipped or ShippingStatus.Delivered
        || order.OrderStatus == OrderStatus.Complete
        || (order.OrderStatus == OrderStatus.Processing && order.PaymentStatus == PaymentStatus.Pending);

    private static string State(Order order) =>
        Ended(order) ? "cancelled"
        : order.PaymentStatus == PaymentStatus.Refunded ? "refunded"
        : order.OrderStatus == OrderStatus.Complete ? "completed"
        : order.ShippingStatus is ShippingStatus.Shipped or ShippingStatus.Delivered ? "shipped"
        : "paid";

    // ---------------------------------------------------------------- describing an order

    /// <summary>What the customer pays for what is sold, VAT included, whatever way the shop shows its prices.</summary>
    private async Task<Dictionary<string, object>> DescribeAsync(Order order, ConciarSale row)
    {
        var goods = new List<OrderItem>();
        decimal items = 0, itemsNet = 0, rented = 0, rentedNet = 0;
        foreach (var item in await itemTable.Table.Where(i => i.OrderId == order.Id).OrderBy(i => i.Id).ToListAsync())
        {
            (items, itemsNet) = (items + item.PriceInclTax, itemsNet + item.PriceExclTax);
            if (item.RentalStartDateUtc is not null && await rentals.LinkAsync(item.ProductId) is not null)
                (rented, rentedNet) = (rented + item.PriceInclTax, rentedNet + item.PriceExclTax);
            else if (item.Quantity > 0)
                goods.Add(item);
        }
        if (goods.Count == 0 && row.Reference is null)
            return null;

        var state = State(order);
        var lines = new List<Dictionary<string, object>>();
        var linked = await stock.LinksAsync(goods.Select(g => g.ProductId));
        foreach (var item in goods)
        {
            var product = await products.GetProductByIdAsync(item.ProductId);
            var key = await stock.KeyAsync(item.ProductId, item.AttributesXml);
            var link = linked.FirstOrDefault(l => l.ProductId == key.ProductId && l.CombinationId == key.CombinationId);
            var line = Line(item.Id.ToString(), "product", string.Join(" – ", new[] { product?.Name, Plain(item.AttributeDescription) }.Where(t => !string.IsNullOrWhiteSpace(t))), item.PriceInclTax, item.PriceExclTax);
            line["qty"] = item.Quantity;
            line["sku"] = product is null || await products.FormatSkuAsync(product, item.AttributesXml) is not { Length: > 0 and <= 100 } sku ? null : sku;
            line["conciar_id"] = link?.ConciarId;
            line["conciar_variant_id"] = link?.VariantId > 0 ? link.VariantId : null;
            line["stock_taken"] = state == "cancelled" ? 0 : item.Quantity;
            lines.Add(line);
        }

        var sum = await sums.OfAsync(order);
        void add(string id, string kind, string name, decimal total, decimal net, string code = null)
        {
            if (Math.Abs(total) < 0.005m && kind != "shipping")
                return;
            var line = Line(id, kind, name, total, net);
            if (code is not null)
                line["sku"] = code;
            lines.Add(line);
        }

        var options = order.OrderSubtotalInclTax - items;
        if (options > 0.02m)
            add("options", "fee", Plain(order.CheckoutAttributeDescription) ?? "Options", options, order.OrderSubtotalExclTax - itemsNet);
        var part = order.OrderSubtotalInclTax > 0 ? Math.Max(0, order.OrderSubtotalInclTax - rented) / order.OrderSubtotalInclTax : 1;
        add("discount", "discount", "Discount", -sum.OwnDiscount * part, -sum.OwnDiscountNet * part);
        var number = 0;
        foreach (var coupon in sum.Taken.Where(t => t.Kind == ConciarVoucher.COUPON))
            add("coupon" + ++number, "coupon", coupon.Label, -coupon.Amount, -coupon.Net, coupon.Code);
        var free = sum.Taken.Where(t => t.Shipping).ToList();
        if (order.ShippingStatus != ShippingStatus.ShippingNotRequired || order.OrderShippingInclTax > 0)
            add("shipping", "shipping", Plain(order.ShippingMethod) ?? "Shipping", order.OrderShippingInclTax + free.Sum(t => t.Amount), order.OrderShippingExclTax + free.Sum(t => t.Net));
        add("fee", order.PaymentMethodAdditionalFeeInclTax < 0 ? "discount" : "fee", "Payment method", order.PaymentMethodAdditionalFeeInclTax, order.PaymentMethodAdditionalFeeExclTax);

        // Everything after this is taken off the order as a whole, so its rentals have their part of it.
        var before = lines.Sum(l => (decimal)l["total"]);
        var mine = sum.Whole > 0 && rented > 0 ? Math.Clamp(before / sum.Whole, 0, 1) : 1;
        add("total", "discount", "Discount", -order.OrderDiscount * mine, -order.OrderDiscount * mine);
        number = 0;
        decimal cards = 0;
        var (gross, net) = (lines.Sum(l => (decimal)l["total"]), lines.Sum(l => (decimal)l["total"] - (decimal)l["tax"]));
        foreach (var card in sum.Taken.Where(t => t.Kind == ConciarVoucher.GIFT_CARD))
        {
            cards += card.Amount;
            add("giftcard" + ++number, "gift_card", "Gift card " + card.Label, -card.Amount, card.Net == card.Amount || gross <= 0 ? -card.Amount : -card.Amount * net / gross);
        }
        var left = sum.Whole - order.OrderDiscount - cards;
        var due = rented > 0 && left > 0 ? Math.Clamp((gross - cards) / left, 0, 1) : 1;
        add("owncard", "gift_card", "Gift card of the shop", -sum.OwnPaid * due, -sum.OwnPaid * due);
        add("points", "discount", "Reward points", -sum.Points * due, -sum.Points * due);

        // Rounding per line can leave the sum a few cents off what was asked; the largest line takes it.
        var off = decimal.Round(order.OrderTotal * due - lines.Sum(l => (decimal)l["total"]), 2);
        if (off != 0 && Math.Abs(off) <= 0.05m && lines.MaxBy(l => (decimal)l["total"]) is { } largest)
            largest["total"] = (decimal)largest["total"] + off;

        if (order.PaymentStatus == PaymentStatus.PartiallyRefunded && rented == 0 && order.RefundedAmount > 0)
            add("refund", "discount", "Refund", -order.RefundedAmount, gross > 0 ? -order.RefundedAmount * net / gross : -order.RefundedAmount);

        var customer = await customers.GetCustomerByIdAsync(order.CustomerId);
        var who = await bookings.CustomerAsync(customer, order.BillingAddressId);
        who["email"] = MailAddress.TryCreate((string)who["email"], out _) ? who["email"] : null;
        if (!string.IsNullOrWhiteSpace(order.VatNumber) && order.VatNumber.Length <= 50)
            who["vat_number"] = order.VatNumber;

        return new Dictionary<string, object>
        {
            ["external_id"] = order.Id.ToString(),
            ["number"] = order.CustomOrderNumber is { Length: > 0 and <= 64 } custom ? custom : order.Id.ToString(),
            ["currency"] = await account.ShopCurrencyAsync(),
            ["state"] = state,
            ["reservation"] = row.Reservation,
            ["customer"] = who,
            ["billing_address"] = await AddressAsync(order.BillingAddressId),
            ["shipping_address"] = order.PickupInStore ? null : await AddressAsync(order.ShippingAddressId),
            ["lines"] = lines
        };
    }

    private static Dictionary<string, object> Line(string id, string kind, string name, decimal total, decimal net) => new()
    {
        ["external_id"] = id,
        ["kind"] = kind,
        ["name"] = string.IsNullOrWhiteSpace(name) ? "-" : name.Length > 1000 ? name[..1000] : name,
        ["qty"] = 1,
        ["total"] = decimal.Round(total, 2, MidpointRounding.AwayFromZero),
        ["tax"] = decimal.Round(total - net, 2, MidpointRounding.AwayFromZero)
    };

    private async Task<object> AddressAsync(int? id)
    {
        if (id is not > 0 || await addresses.GetAddressByIdAsync(id.Value) is not { } address)
            return null;

        return new
        {
            name = Cut($"{address.FirstName} {address.LastName}"),
            street = Cut(address.Address1),
            additional = Cut(address.Address2),
            zipcode = Cut(address.ZipPostalCode, 50),
            city = Cut(address.City),
            state = address.StateProvinceId > 0 ? Cut((await states.GetStateProvinceByIdAsync(address.StateProvinceId.Value))?.Name) : null,
            country = address.CountryId > 0 && (await countries.GetCountryByIdAsync(address.CountryId.Value))?.TwoLetterIsoCode is { Length: 2 } iso ? iso : null
        };
    }

    // ---------------------------------------------------------------- shipped from Conciar

    /// <summary>Puts what Conciar shipped on the orders here. The customer gets nopCommerce's own mail.</summary>
    public async Task PullShipmentsAsync()
    {
        if (await account.GetAsync() is not { Store: true } || !await account.SendsOrdersAsync())
            return;

        for (var page = 0; page < 50; page++)
        {
            var answer = await api.GetAsync($"shipments?after={await state.GetAsync<string>(SHIPMENTS) ?? "0"}");
            foreach (var shipment in answer.List("shipments"))
            {
                try
                {
                    await ShipAsync(shipment);
                }
                catch (Exception e) when (e is not ConciarException)
                {
                    await logger.ErrorAsync($"Conciar: shipment {shipment.Text("id")} could not be saved", e);
                }
            }
            await state.SetAsync(SHIPMENTS, answer.Text("next") ?? "0");
            if (!answer.Flag("more"))
                return;
        }
    }

    private async Task ShipAsync(JsonElement data)
    {
        var id = data.Text("id");
        if (data.Number("order_external_id") is not { } orderId || await rows.Table.FirstOrDefaultAsync(r => r.OrderId == orderId) is not { Reference: not null } row)
            return;
        var known = string.IsNullOrEmpty(row.Shipments) ? [] : JsonSerializer.Deserialize<List<string>>(row.Shipments);
        if (known.Contains(id) || await orders.GetOrderByIdAsync(orderId) is not { } order)
            return; // Conciar repeats the last minutes, so nothing is missed.

        // Noted first: a mail that fails must not be sent again every five minutes.
        row.Shipments = JsonSerializer.Serialize(known.Append(id));
        await SaveAsync(row);

        var number = data.Text("tracking_number")?.Trim();
        var url = Uri.TryCreate(data.Text("tracking_url"), UriKind.Absolute, out var address) && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp) ? address.AbsoluteUri : null;
        var what = string.Join(" ", new[] { data.Text("carrier"), number, url }.Where(t => !string.IsNullOrWhiteSpace(t)));

        var packed = new List<(OrderItem Item, int Quantity)>();
        if (!Ended(order) && !order.PickupInStore && order.ShippingStatus != ShippingStatus.ShippingNotRequired)
        {
            foreach (var line in data.List("lines"))
            {
                if (line.Number("external_id") is not { } itemId || await orders.GetOrderItemByIdAsync(itemId) is not { } item || item.OrderId != order.Id)
                    continue;
                var quantity = Math.Min(line.Number("qty") ?? 0, await orders.GetTotalNumberOfItemsCanBeAddedToShipmentAsync(item));
                if (quantity > 0 && await products.GetProductByIdAsync(item.ProductId) is { IsShipEnabled: true })
                    packed.Add((item, quantity));
            }
        }
        if (packed.Count == 0)
        {
            // Shipped here by hand already, or picked up.
            await bookings.NoteAsync(orderId, $"Conciar: shipped there. {what}".Trim());

            return;
        }

        var shipment = new Shipment
        {
            OrderId = orderId, TrackingNumber = number, AdminComment = $"Conciar: {what}".Trim(), CreatedOnUtc = DateTime.UtcNow,
            TotalWeight = packed.Any(p => p.Item.ItemWeight is not null) ? packed.Sum(p => (p.Item.ItemWeight ?? 0) * p.Quantity) : null
        };
        await shipments.InsertShipmentAsync(shipment);
        foreach (var (item, quantity) in packed)
            await shipments.InsertShipmentItemAsync(new ShipmentItem { ShipmentId = shipment.Id, OrderItemId = item.Id, Quantity = quantity });
        if (url is not null)
            await orders.InsertOrderNoteAsync(new OrderNote { OrderId = orderId, Note = what, DisplayToCustomer = true, CreatedOnUtc = DateTime.UtcNow });
        await processing.ShipAsync(shipment, true);
    }

    // ---------------------------------------------------------------- text

    private static string Plain(string html)
    {
        var text = WebUtility.HtmlDecode(Tags().Replace(html ?? string.Empty, ", ")).Trim(' ', ',');

        return text.Length == 0 ? null : text;
    }

    [GeneratedRegex("(<[^>]+>\\s*)+")]
    private static partial Regex Tags();

    private static string Cut(string text, int length = 191)
    {
        text = text?.Trim();

        return string.IsNullOrEmpty(text) ? null : text.Length > length ? text[..length] : text;
    }
}

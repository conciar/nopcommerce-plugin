using Nop.Core.Domain.Orders;
using Nop.Core.Events;
using Nop.Plugin.Misc.Conciar.Services;
using Nop.Services.Events;

namespace Nop.Plugin.Misc.Conciar.Infrastructure;

/// <summary>Everything that can happen to an order after it is placed.</summary>
public class EventConsumer(ConciarOrders bookings, ConciarSales sales) :
    IConsumer<OrderPaidEvent>,
    IConsumer<OrderStatusChangedEvent>,
    IConsumer<OrderRefundedEvent>,
    IConsumer<OrderVoidedEvent>,
    IConsumer<EntityDeletedEvent<Order>>,
    IConsumer<EntityUpdatedEvent<Order>>,
    IConsumer<EntityInsertedEvent<OrderItem>>,
    IConsumer<EntityUpdatedEvent<OrderItem>>,
    IConsumer<EntityDeletedEvent<OrderItem>>
{
    public Task HandleEventAsync(OrderPaidEvent e) => ChangedAsync(e.Order);

    public Task HandleEventAsync(OrderStatusChangedEvent e) => ChangedAsync(e.Order);

    public Task HandleEventAsync(OrderRefundedEvent e) => ChangedAsync(e.Order);

    public Task HandleEventAsync(OrderVoidedEvent e) => ChangedAsync(e.Order);

    public Task HandleEventAsync(EntityDeletedEvent<Order> e) => ChangedAsync(e.Entity);

    // The rest a merchant can change (shipping, amounts, lines) goes along with the task.

    public Task HandleEventAsync(EntityUpdatedEvent<Order> e) => sales.MarkAsync(e.Entity.Id);

    public Task HandleEventAsync(EntityInsertedEvent<OrderItem> e) => sales.MarkAsync(e.Entity.OrderId);

    public Task HandleEventAsync(EntityUpdatedEvent<OrderItem> e) => sales.MarkAsync(e.Entity.OrderId);

    public Task HandleEventAsync(EntityDeletedEvent<OrderItem> e) => sales.MarkAsync(e.Entity.OrderId);

    private async Task ChangedAsync(Order order)
    {
        await bookings.ChangedAsync(order);
        await sales.ChangedAsync(order);
    }
}

using Microsoft.AspNetCore.Mvc;
using OrderService.Clients;
using OrderService.Models;
using OrderService.Notifications;
using OrderService.Observability;
using OrderService.Orders;

namespace OrderService.Controllers;

[ApiController]
[Route("api/orders")]
public sealed class OrdersController(
    IOrderRepository orders,
    ICustomerClient customers,
    INotificationOutbox outbox,
    OrderMetrics metrics,
    ILogger<OrdersController> logger) : ControllerBase
{
    /// <summary>
    /// Gets an order, enriched with the customer's name. If the Customer service is unavailable the order is
    /// still returned (200) with <c>customerStatus: Degraded</c> and the reason, instead of failing.
    /// </summary>
    [HttpGet("{orderId:int}")]
    [ProducesResponseType<OrderResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OrderResponse>> Get(int orderId, CancellationToken cancellationToken)
    {
        var order = orders.Get(orderId);
        if (order is null)
        {
            return NotFound();
        }

        var lookup = await customers.GetAsync(order.CustomerCode, cancellationToken);
        return OrderResponse.From(order, lookup);
    }

    /// <summary>
    /// Creates an order. This path deliberately has no hard dependency on other services: the notification
    /// is handed to an in-process outbox and delivered asynchronously.
    /// </summary>
    [HttpPost]
    [ProducesResponseType<OrderResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<OrderResponse> Create(CreateOrderRequest request)
    {
        var items = request.Items.Select(i => new OrderItem(i.Id, i.Name)).ToList();
        var order = orders.Add(request.CustomerCode, items);
        metrics.OrderCreated();

        if (!outbox.TryEnqueue(new OrderCreatedNotification(order.Id, order.CustomerCode)))
        {
            metrics.Notification("rejected");
            logger.LogWarning("Notification outbox full or closed; no notification for order {OrderId}", order.Id);
        }

        return CreatedAtAction(nameof(Get), new { orderId = order.Id }, OrderResponse.Unverified(order));
    }
}

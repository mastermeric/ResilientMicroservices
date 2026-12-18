using System.ComponentModel.DataAnnotations;
using OrderService.Clients;

namespace OrderService.Models;

public sealed record OrderItem(int Id, string Name);

public sealed record Order(int Id, int CustomerCode, DateTimeOffset SetupDate, IReadOnlyList<OrderItem> Items);

public sealed record CreateOrderItem(
    [Range(1, int.MaxValue)] int Id,
    [Required, StringLength(200)] string Name);

public sealed record CreateOrderRequest(
    [Range(1, int.MaxValue)] int CustomerCode,
    [Required, MinLength(1), MaxLength(100)] IReadOnlyList<CreateOrderItem> Items);

/// <summary>How the customer name in an <see cref="OrderResponse"/> was obtained.</summary>
public enum CustomerStatus
{
    /// <summary>Name resolved from the Customer service.</summary>
    Found,

    /// <summary>The Customer service answered: no such customer.</summary>
    NotFound,

    /// <summary>Customer service unavailable; the order is returned without the name (see <c>degradedReason</c>).</summary>
    Degraded,

    /// <summary>Not looked up (write path deliberately does not depend on the Customer service).</summary>
    Unchecked,
}

public sealed record OrderResponse(
    int Id,
    int CustomerCode,
    string? CustomerName,
    CustomerStatus CustomerStatus,
    string? DegradedReason,
    DateTimeOffset SetupDate,
    IReadOnlyList<OrderItem> Items)
{
    public static OrderResponse From(Order order, CustomerLookup lookup) => new(
        order.Id,
        order.CustomerCode,
        lookup.Name,
        lookup.Status,
        lookup.DegradedReason,
        order.SetupDate,
        order.Items);

    public static OrderResponse Unverified(Order order) => From(order, CustomerLookup.Unchecked());
}

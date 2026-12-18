using System.Collections.Concurrent;
using OrderService.Models;

namespace OrderService.Orders;

public interface IOrderRepository
{
    Order? Get(int id);

    Order Add(int customerCode, IReadOnlyList<OrderItem> items);
}

/// <summary>Demo persistence. Swap for a real database; the controller only knows the interface.</summary>
public sealed class InMemoryOrderRepository : IOrderRepository
{
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<int, Order> _orders = new();
    private int _lastId = 7261;

    public InMemoryOrderRepository(TimeProvider clock)
    {
        _clock = clock;
        _orders[7261] = new Order(7261, 1, clock.GetUtcNow().AddDays(-10), [new OrderItem(6514, ".NET Core Book")]);
    }

    public Order? Get(int id) => _orders.GetValueOrDefault(id);

    public Order Add(int customerCode, IReadOnlyList<OrderItem> items)
    {
        var id = Interlocked.Increment(ref _lastId);
        var order = new Order(id, customerCode, _clock.GetUtcNow(), items);
        _orders[id] = order;
        return order;
    }
}

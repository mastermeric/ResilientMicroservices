using System.Diagnostics.Metrics;

namespace OrderService.Observability;

/// <summary>Business-level signals that complement the built-in HTTP and Polly metrics.</summary>
public sealed class OrderMetrics
{
    public const string MeterName = "OrderService";

    private readonly Counter<long> _ordersCreated;
    private readonly Counter<long> _customerLookups;
    private readonly Counter<long> _notifications;

    public OrderMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        _ordersCreated = meter.CreateCounter<long>("orders.created", description: "Orders accepted.");
        _customerLookups = meter.CreateCounter<long>("orders.customer_lookups", description: "Customer lookups by outcome; 'degraded' means the fallback was served.");
        _notifications = meter.CreateCounter<long>("orders.notifications", description: "Notification dispatch outcomes (sent / dropped / rejected).");
    }

    public void OrderCreated() => _ordersCreated.Add(1);

    public void CustomerLookup(string status, string? reason = null)
        => _customerLookups.Add(1, new KeyValuePair<string, object?>("status", status), new KeyValuePair<string, object?>("reason", reason ?? "none"));

    public void Notification(string outcome)
        => _notifications.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
}

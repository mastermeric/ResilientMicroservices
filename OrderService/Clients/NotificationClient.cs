using System.Net.Http.Json;

namespace OrderService.Clients;

public sealed record OrderCreatedNotification(int OrderId, int CustomerCode);

public interface INotificationClient
{
    /// <summary>Delivers the notification; throws if it ultimately could not be delivered.</summary>
    Task SendAsync(OrderCreatedNotification notification, CancellationToken cancellationToken);
}

/// <summary>
/// POSTs are retried by the resilience pipeline, which is only safe because every request carries a
/// deterministic <c>Idempotency-Key</c> that the Notification service de-duplicates on.
/// </summary>
public sealed class NotificationClient(HttpClient http) : INotificationClient
{
    public async Task SendAsync(OrderCreatedNotification notification, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/notifications")
        {
            Content = JsonContent.Create(new
            {
                type = "order-created",
                customerCode = notification.CustomerCode,
                message = $"Your order {notification.OrderId} has been received.",
            }),
        };
        request.Headers.Add("Idempotency-Key", $"order-created-{notification.OrderId}");

        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}

using System.Threading.Channels;
using OrderService.Clients;
using OrderService.Observability;

namespace OrderService.Notifications;

public interface INotificationOutbox
{
    /// <summary>Non-blocking. False when the buffer is full or the service is shutting down.</summary>
    bool TryEnqueue(OrderCreatedNotification notification);
}

/// <summary>
/// In-process bounded buffer that decouples "order accepted" from "notification delivered", so a slow or
/// dead Notification service can never slow down or fail order creation.
/// NOTE: in-memory, so queued items are lost if the process crashes. Use a durable outbox table or a
/// broker when notifications must never be lost.
/// </summary>
public sealed class ChannelNotificationOutbox : INotificationOutbox
{
    private readonly Channel<OrderCreatedNotification> _channel =
        Channel.CreateBounded<OrderCreatedNotification>(new BoundedChannelOptions(1_000)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait, // TryWrite just returns false when full
        });

    public ChannelReader<OrderCreatedNotification> Reader => _channel.Reader;

    public bool TryEnqueue(OrderCreatedNotification notification) => _channel.Writer.TryWrite(notification);

    public void Complete() => _channel.Writer.TryComplete();
}

/// <summary>Drains the outbox. On shutdown it stops accepting work and delivers what is queued.</summary>
public sealed class NotificationDispatcher(
    ChannelNotificationOutbox outbox,
    INotificationClient client,
    OrderMetrics metrics,
    ILogger<NotificationDispatcher> logger) : BackgroundService
{
    private readonly CancellationTokenSource _hardStop = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Read until the channel is completed (StopAsync) so queued items are drained, not abandoned.
        await foreach (var notification in outbox.Reader.ReadAllAsync(CancellationToken.None))
        {
            try
            {
                await client.SendAsync(notification, _hardStop.Token);
                metrics.Notification("sent");
            }
            catch (Exception ex)
            {
                // Retries / breaker already ran inside the client's pipeline; this is the final failure.
                metrics.Notification("dropped");
                logger.LogError(ex, "Notification for order {OrderId} could not be delivered and was dropped", notification.OrderId);
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        outbox.Complete();
        // When the host's shutdown budget is exhausted, abort in-flight sends.
        await using var registration = cancellationToken.Register(_hardStop.Cancel);
        await base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _hardStop.Dispose();
        base.Dispose();
    }
}

using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;

namespace NotificationService.Models;

public sealed record NotificationRequest(
    [Required, StringLength(64)] string Type,
    [Range(1, int.MaxValue)] int CustomerCode,
    [Required, StringLength(1000)] string Message);

public sealed record NotificationRecord(
    Guid Id,
    string IdempotencyKey,
    string Type,
    int CustomerCode,
    string Message,
    DateTimeOffset CreatedAt);

public interface INotificationStore
{
    /// <summary>Stores the notification unless one with the same idempotency key already exists.</summary>
    (NotificationRecord Record, bool Created) AddIfAbsent(string idempotencyKey, NotificationRequest request);

    IReadOnlyList<NotificationRecord> Latest(int count);
}

/// <summary>
/// Demo store. Bounded so a flood of unique keys can't exhaust memory.
/// A real service would persist to a database with a unique index on the idempotency key.
/// </summary>
public sealed class InMemoryNotificationStore(TimeProvider clock) : INotificationStore
{
    private const int Capacity = 10_000;

    private readonly ConcurrentDictionary<string, NotificationRecord> _byKey = new();
    private readonly ConcurrentQueue<string> _order = new();

    public InMemoryNotificationStore() : this(TimeProvider.System)
    {
    }

    public (NotificationRecord Record, bool Created) AddIfAbsent(string idempotencyKey, NotificationRequest request)
    {
        var created = false;
        var record = _byKey.GetOrAdd(idempotencyKey, key =>
        {
            created = true;
            return new NotificationRecord(Guid.NewGuid(), key, request.Type, request.CustomerCode, request.Message, clock.GetUtcNow());
        });

        if (created)
        {
            _order.Enqueue(idempotencyKey);
            while (_order.Count > Capacity && _order.TryDequeue(out var oldest))
            {
                _byKey.TryRemove(oldest, out _);
            }
        }

        return (record, created);
    }

    public IReadOnlyList<NotificationRecord> Latest(int count)
        => _byKey.Values.OrderByDescending(r => r.CreatedAt).Take(count).ToList();
}

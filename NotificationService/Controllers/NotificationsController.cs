using Microsoft.AspNetCore.Mvc;
using NotificationService.Models;

namespace NotificationService.Controllers;

[ApiController]
[Route("api/notifications")]
public sealed class NotificationsController(INotificationStore store, ILogger<NotificationsController> logger) : ControllerBase
{
    public const string IdempotencyHeader = "Idempotency-Key";

    /// <summary>
    /// Accepts a notification. Safe to retry: repeating a request with the same
    /// <c>Idempotency-Key</c> returns the original result (200) instead of sending twice.
    /// </summary>
    [HttpPost]
    [ProducesResponseType<NotificationRecord>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<NotificationRecord>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<NotificationRecord> Post(
        [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey,
        NotificationRequest request)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: $"The {IdempotencyHeader} header is required (max 128 characters).");
        }

        var (record, created) = store.AddIfAbsent(idempotencyKey, request);

        if (!created)
        {
            logger.LogInformation("Duplicate notification {IdempotencyKey} ignored", idempotencyKey);
            Response.Headers["Idempotent-Replayed"] = "true";
            return Ok(record);
        }

        // A real implementation would hand off to e-mail / SMS / push here.
        logger.LogInformation("Notification {NotificationId} ({Type}) queued for customer {CustomerCode}",
            record.Id, record.Type, record.CustomerCode);
        return Accepted(record);
    }

    [HttpGet]
    public ActionResult<IReadOnlyList<NotificationRecord>> List([FromQuery] int count = 20)
        => Ok(store.Latest(Math.Clamp(count, 1, 100)));
}

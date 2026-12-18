using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Serilog.Context;

namespace BuildingBlocks;

/// <summary>
/// Reads (or creates) <c>X-Correlation-Id</c>, echoes it on the response, tags the current
/// trace span and pushes it into the log context so every log line of a request carries it.
/// </summary>
public sealed class CorrelationIdMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Correlation-Id";
    private const int MaxLength = 64;

    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = ReadIncoming(context) ?? Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");

        context.Items[HeaderName] = correlationId;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = correlationId;
            return Task.CompletedTask;
        });

        Activity.Current?.SetTag("correlation.id", correlationId);

        using (LogContext.PushProperty("CorrelationId", correlationId))
        using (LogContext.PushProperty("TraceId", Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier))
        {
            await next(context);
        }
    }

    // Only accept a conservative character set so a caller can't inject newlines / junk into logs.
    private static string? ReadIncoming(HttpContext context)
    {
        var value = context.Request.Headers[HeaderName].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxLength)
        {
            return null;
        }

        foreach (var c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                return null;
            }
        }

        return value;
    }
}

/// <summary>
/// Outbound handler: propagates the correlation id and the service API key to downstream calls.
/// Registered <em>outside</em> the resilience pipeline so headers are set once per logical call.
/// </summary>
public sealed class OutboundHeadersHandler(
    IHttpContextAccessor accessor,
    Microsoft.Extensions.Options.IOptions<SecurityOptions> security) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (accessor.HttpContext?.Items[CorrelationIdMiddleware.HeaderName] is string correlationId
            && !request.Headers.Contains(CorrelationIdMiddleware.HeaderName))
        {
            request.Headers.TryAddWithoutValidation(CorrelationIdMiddleware.HeaderName, correlationId);
        }

        var apiKey = security.Value.ApiKey;
        if (!string.IsNullOrEmpty(apiKey) && !request.Headers.Contains(ApiKeyAuthenticationHandler.HeaderName))
        {
            request.Headers.TryAddWithoutValidation(ApiKeyAuthenticationHandler.HeaderName, apiKey);
        }

        return base.SendAsync(request, cancellationToken);
    }
}

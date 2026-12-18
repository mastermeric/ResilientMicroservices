using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace CustomerService.Chaos;

public enum ChaosMode
{
    /// <summary>Healthy behaviour.</summary>
    None,

    /// <summary>Every request is delayed by <see cref="ChaosSettings.LatencyMs"/> (exercises timeouts / bulkhead).</summary>
    Latency,

    /// <summary>A fraction (<see cref="ChaosSettings.FailureRate"/>) of requests fail with 503 (exercises retry).</summary>
    TransientFailure,

    /// <summary>Every request fails with 500 (exercises circuit breaker + fallback).</summary>
    PermanentFailure,
}

public sealed record ChaosSettings(ChaosMode Mode, double FailureRate, int LatencyMs)
{
    public static ChaosSettings Off { get; } = new(ChaosMode.None, 0.5, 5_000);
}

public sealed class ChaosOptions
{
    public const string SectionName = "Chaos";

    /// <summary>Master switch. Must stay false outside dev / test environments.</summary>
    public bool Enabled { get; set; }
}

/// <summary>Process-wide, runtime-switchable fault injection state.</summary>
public sealed class ChaosState
{
    private volatile ChaosSettings _current = ChaosSettings.Off;

    public ChaosSettings Current => _current;

    public void Set(ChaosSettings settings) => _current = settings;
}

/// <summary>Applies the current chaos mode to the actions it decorates (no-op unless Chaos:Enabled).</summary>
public sealed class ChaosFilter(ChaosState state, IOptions<ChaosOptions> options, ILogger<ChaosFilter> logger) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (options.Value.Enabled)
        {
            var settings = state.Current;
            switch (settings.Mode)
            {
                case ChaosMode.Latency:
                    logger.LogWarning("Chaos: delaying request by {LatencyMs} ms", settings.LatencyMs);
                    // Honour cancellation so a caller that timed out frees this thread immediately.
                    await Task.Delay(settings.LatencyMs, context.HttpContext.RequestAborted);
                    break;

                case ChaosMode.TransientFailure when Random.Shared.NextDouble() < settings.FailureRate:
                    logger.LogWarning("Chaos: injecting transient failure");
                    context.Result = Failure(StatusCodes.Status503ServiceUnavailable, "Injected transient failure.");
                    return;

                case ChaosMode.PermanentFailure:
                    logger.LogWarning("Chaos: injecting permanent failure");
                    context.Result = Failure(StatusCodes.Status500InternalServerError, "Injected permanent failure.");
                    return;
            }
        }

        await next();
    }

    private static ObjectResult Failure(int status, string title)
        => new(new ProblemDetails { Status = status, Title = title }) { StatusCode = status };
}

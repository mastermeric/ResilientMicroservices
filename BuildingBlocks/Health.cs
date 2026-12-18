using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace BuildingBlocks;

public static class HealthTags
{
    /// <summary>Process is up. Never check dependencies here: a failing liveness probe restarts the pod.</summary>
    public const string Live = "live";

    /// <summary>Safe to receive traffic. Dependency checks belong here.</summary>
    public const string Ready = "ready";
}

/// <summary>
/// Probes a downstream service's readiness endpoint. Register with
/// <see cref="HealthStatus.Degraded"/> as the failure status for dependencies the service can
/// survive without (it keeps serving through its fallback), so the pod is not pulled from the load balancer.
/// </summary>
public sealed class HttpDependencyHealthCheck(IHttpClientFactory httpClientFactory, Uri url) : IHealthCheck
{
    public const string ClientName = "dependency-health";

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var client = httpClientFactory.CreateClient(ClientName);
            using var response = await client.GetAsync(url, cancellationToken);
            return response.IsSuccessStatusCode
                ? HealthCheckResult.Healthy($"{url} -> {(int)response.StatusCode}")
                : new HealthCheckResult(context.Registration.FailureStatus, $"{url} -> {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, $"{url} unreachable: {ex.GetType().Name}");
        }
    }
}

internal static class HealthResponseWriter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        var payload = new
        {
            status = report.Status.ToString(),
            totalDurationMs = report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(e => new
            {
                name = e.Key,
                status = e.Value.Status.ToString(),
                description = e.Value.Description,
                durationMs = e.Value.Duration.TotalMilliseconds,
            }),
        };
        return context.Response.WriteAsync(JsonSerializer.Serialize(payload, Json));
    }
}

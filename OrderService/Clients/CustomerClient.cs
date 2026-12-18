using System.Net;
using OrderService.Models;
using OrderService.Observability;
using Polly.CircuitBreaker;
using Polly.RateLimiting;
using Polly.Timeout;

namespace OrderService.Clients;

public sealed record CustomerDto(int Code, string Name);

public sealed record CustomerLookup(CustomerStatus Status, string? Name, string? DegradedReason)
{
    public static CustomerLookup Found(string name) => new(CustomerStatus.Found, name, null);

    public static CustomerLookup NotFound() => new(CustomerStatus.NotFound, null, null);

    public static CustomerLookup Degraded(string reason) => new(CustomerStatus.Degraded, null, reason);

    public static CustomerLookup Unchecked() => new(CustomerStatus.Unchecked, null, null);
}

public interface ICustomerClient
{
    /// <summary>
    /// Resolves a customer. Never throws for downstream trouble: it returns a
    /// <see cref="CustomerStatus.Degraded"/> result (the fallback) so callers keep serving.
    /// </summary>
    Task<CustomerLookup> GetAsync(int customerCode, CancellationToken cancellationToken);
}

/// <summary>
/// Calls the Customer service. The HttpClient it receives is wrapped (see Program.cs) by the pipeline
/// bulkhead -> total timeout -> retry (backoff+jitter) -> circuit breaker -> per-attempt timeout.
/// This class is the outermost layer: the <b>fallback</b>.
/// </summary>
public sealed class CustomerClient(HttpClient http, OrderMetrics metrics, ILogger<CustomerClient> logger) : ICustomerClient
{
    public async Task<CustomerLookup> GetAsync(int customerCode, CancellationToken cancellationToken)
    {
        CustomerLookup result;
        try
        {
            using var response = await http.GetAsync($"api/customers/{customerCode}", cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                result = CustomerLookup.NotFound();
            }
            else if (response.IsSuccessStatusCode)
            {
                var dto = await response.Content.ReadFromJsonAsync<CustomerDto>(cancellationToken);
                result = dto is null
                    ? Degrade("invalid-response", null)
                    : CustomerLookup.Found(dto.Name);
            }
            else
            {
                // Retries are exhausted (or the breaker let a final 4xx/5xx through).
                result = Degrade($"http-{(int)response.StatusCode}", null);
            }
        }
        // The caller itself gave up: propagate, this is not a downstream failure.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (BrokenCircuitException ex)
        {
            result = Degrade("circuit-open", ex);
        }
        catch (RateLimiterRejectedException ex)
        {
            result = Degrade("bulkhead-full", ex);
        }
        catch (TimeoutRejectedException ex)
        {
            result = Degrade("timeout", ex);
        }
        catch (HttpRequestException ex)
        {
            result = Degrade("unreachable", ex);
        }

        metrics.CustomerLookup(result.Status.ToString().ToLowerInvariant(), result.DegradedReason);
        return result;
    }

    private CustomerLookup Degrade(string reason, Exception? ex)
    {
        logger.LogWarning(ex, "Customer lookup degraded ({Reason}); serving fallback", reason);
        return CustomerLookup.Degraded(reason);
    }
}

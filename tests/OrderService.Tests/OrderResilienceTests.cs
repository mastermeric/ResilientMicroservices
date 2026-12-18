using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TestSupport;

namespace OrderService.Tests;

public class OrderResilienceTests
{
    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
        => await response.Content.ReadFromJsonAsync<JsonElement>();

    [Fact]
    public async Task Healthy_customer_service_returns_enriched_order()
    {
        using var factory = new OrderApiFactory();
        factory.Customer.Respond = (_, _) => Task.FromResult(OrderApiFactory.CustomerJson());
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/orders/7261");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal("Found", body.GetProperty("customerStatus").GetString());
        Assert.Equal("Pro Code Guide", body.GetProperty("customerName").GetString());
        Assert.Equal(1, factory.Customer.Calls);
    }

    [Fact]
    public async Task Unknown_order_returns_problem_details_404()
    {
        using var factory = new OrderApiFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/orders/999999");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(0, factory.Customer.Calls);
    }

    [Fact]
    public async Task Unknown_customer_is_reported_without_retrying_or_tripping_the_breaker()
    {
        using var factory = new OrderApiFactory();
        factory.Customer.Respond = (_, _) => Task.FromResult(StubHttpMessageHandler.Status(HttpStatusCode.NotFound));
        using var client = factory.CreateClient();

        var body = await ReadAsync(await client.GetAsync("/api/orders/7261"));

        Assert.Equal("NotFound", body.GetProperty("customerStatus").GetString());
        Assert.Equal(1, factory.Customer.Calls); // 4xx is a business answer, not a transient failure
    }

    [Fact]
    public async Task Transient_failures_are_retried_until_success()
    {
        using var factory = new OrderApiFactory();
        factory.Customer.Respond = (call, _) => Task.FromResult(call <= 2
            ? StubHttpMessageHandler.Status(HttpStatusCode.ServiceUnavailable)
            : OrderApiFactory.CustomerJson());
        using var client = factory.CreateClient();

        var body = await ReadAsync(await client.GetAsync("/api/orders/7261"));

        Assert.Equal("Found", body.GetProperty("customerStatus").GetString());
        Assert.Equal(3, factory.Customer.Calls); // 2 failures + 1 success
    }

    [Fact]
    public async Task Permanent_failure_serves_degraded_fallback_after_bounded_retries()
    {
        using var factory = new OrderApiFactory();
        factory.Customer.Respond = (_, _) => Task.FromResult(StubHttpMessageHandler.Status(HttpStatusCode.InternalServerError));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/orders/7261");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // the caller still gets its order
        var body = await ReadAsync(response);
        Assert.Equal("Degraded", body.GetProperty("customerStatus").GetString());
        Assert.Equal("http-500", body.GetProperty("degradedReason").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("customerName").ValueKind);
        Assert.Equal(4, factory.Customer.Calls); // 1 attempt + 3 retries, not an unbounded storm
    }

    [Fact]
    public async Task Circuit_opens_after_repeated_failures_and_stops_calling_the_dependency()
    {
        using var factory = new OrderApiFactory()
            .With("Resilience:Customer:CircuitBreaker:MinimumThroughput", "4")
            .With("Resilience:Customer:CircuitBreaker:FailureRatio", "0.5")
            .With("Resilience:Customer:CircuitBreaker:BreakDuration", "00:00:30");
        factory.Customer.Respond = (_, _) => Task.FromResult(StubHttpMessageHandler.Status(HttpStatusCode.InternalServerError));
        using var client = factory.CreateClient();

        await client.GetAsync("/api/orders/7261");            // 4 failed attempts -> breaker opens
        var callsAfterTrip = factory.Customer.Calls;
        var body = await ReadAsync(await client.GetAsync("/api/orders/7261"));

        Assert.Equal(4, callsAfterTrip);
        Assert.Equal("Degraded", body.GetProperty("customerStatus").GetString());
        Assert.Equal("circuit-open", body.GetProperty("degradedReason").GetString());
        Assert.Equal(callsAfterTrip, factory.Customer.Calls); // fail fast: dependency is left alone to recover
    }

    [Fact]
    public async Task Slow_dependency_is_cut_off_by_timeout_and_falls_back()
    {
        using var factory = new OrderApiFactory();
        factory.Customer.Respond = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct); // never answers; only cancellation ends it
            return OrderApiFactory.CustomerJson();
        };
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/orders/7261");

        var body = await ReadAsync(response);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Degraded", body.GetProperty("customerStatus").GetString());
        Assert.Equal("timeout", body.GetProperty("degradedReason").GetString());
    }

    [Fact]
    public async Task Bulkhead_rejects_excess_concurrency_instead_of_piling_up()
    {
        using var factory = new OrderApiFactory()
            .With("Resilience:Customer:RateLimiter:DefaultRateLimiterOptions:PermitLimit", "1")
            .With("Resilience:Customer:RateLimiter:DefaultRateLimiterOptions:QueueLimit", "0")
            .With("Resilience:Customer:AttemptTimeout:Timeout", "00:00:05");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Customer.Respond = async (_, _) =>
        {
            await gate.Task;
            return OrderApiFactory.CustomerJson();
        };
        using var client = factory.CreateClient();

        var first = client.GetAsync("/api/orders/7261");
        await factory.Customer.WaitForCallsAsync(1);          // the only permit is now taken
        var second = await ReadAsync(await client.GetAsync("/api/orders/7261"));
        var third = await ReadAsync(await client.GetAsync("/api/orders/7261"));
        gate.SetResult();
        var firstBody = await ReadAsync(await first);

        Assert.Equal("bulkhead-full", second.GetProperty("degradedReason").GetString());
        Assert.Equal("bulkhead-full", third.GetProperty("degradedReason").GetString());
        Assert.Equal("Found", firstBody.GetProperty("customerStatus").GetString());
        Assert.Equal(1, factory.Customer.Calls);
    }

    [Fact]
    public async Task Client_disconnect_is_not_reported_as_a_downstream_failure()
    {
        using var factory = new OrderApiFactory();
        factory.Customer.Respond = async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return OrderApiFactory.CustomerJson();
        };
        using var client = factory.CreateClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("/api/orders/7261", cts.Token));
    }
}

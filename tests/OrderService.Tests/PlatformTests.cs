using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TestSupport;

namespace OrderService.Tests;

public class PlatformTests
{
    [Fact]
    public async Task Liveness_does_not_touch_dependencies_and_is_healthy()
    {
        using var factory = new OrderApiFactory();
        factory.HealthProbe.Respond = (_, _) => Task.FromResult(StubHttpMessageHandler.Status(HttpStatusCode.ServiceUnavailable));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, factory.HealthProbe.Calls);
    }

    [Fact]
    public async Task Readiness_is_healthy_when_dependencies_are_up()
    {
        using var factory = new OrderApiFactory();
        factory.HealthProbe.Respond = (_, _) => Task.FromResult(StubHttpMessageHandler.Status(HttpStatusCode.OK));
        using var client = factory.CreateClient();

        var body = await client.GetFromJsonAsync<JsonElement>("/health/ready");

        Assert.Equal("Healthy", body.GetProperty("status").GetString());
        Assert.Equal(2, body.GetProperty("checks").GetArrayLength());
    }

    [Fact]
    public async Task Readiness_reports_degraded_but_stays_200_when_a_dependency_is_down()
    {
        using var factory = new OrderApiFactory();
        factory.HealthProbe.Respond = (_, _) => Task.FromResult(StubHttpMessageHandler.Status(HttpStatusCode.ServiceUnavailable));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // pod stays in rotation: it can serve via the fallback
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Degraded", body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Api_key_is_enforced_but_health_is_open()
    {
        using var factory = new OrderApiFactory().With("Security:ApiKey", "s3cret");
        factory.Customer.Respond = (_, _) => Task.FromResult(OrderApiFactory.CustomerJson());
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/orders/7261")).StatusCode);

        using var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/orders/7261");
        wrong.Headers.Add("X-Api-Key", "nope");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(wrong)).StatusCode);

        using var right = new HttpRequestMessage(HttpMethod.Get, "/api/orders/7261");
        right.Headers.Add("X-Api-Key", "s3cret");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(right)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(1, factory.Customer.Calls); // only the authorised request reached the dependency
    }

    [Fact]
    public async Task Outbound_calls_carry_api_key_and_correlation_id()
    {
        using var factory = new OrderApiFactory().With("Security:ApiKey", "s3cret");
        factory.Customer.Respond = (_, _) => Task.FromResult(OrderApiFactory.CustomerJson());
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/orders/7261");
        request.Headers.Add("X-Api-Key", "s3cret");
        request.Headers.Add("X-Correlation-Id", "trace-me-123");
        var response = await client.SendAsync(request);

        Assert.Equal("trace-me-123", response.Headers.GetValues("X-Correlation-Id").Single());
        var downstream = Assert.Single(factory.Customer.Requests);
        Assert.Equal("s3cret", downstream.Headers["X-Api-Key"]);
        Assert.Equal("trace-me-123", downstream.Headers["X-Correlation-Id"]);
    }

    [Fact]
    public async Task Resilience_and_business_metrics_are_exposed_for_scraping()
    {
        using var factory = new OrderApiFactory();
        factory.Customer.Respond = (call, _) => Task.FromResult(call == 1
            ? StubHttpMessageHandler.Status(HttpStatusCode.ServiceUnavailable) // forces one retry => Polly emits telemetry
            : OrderApiFactory.CustomerJson());
        using var client = factory.CreateClient();
        await client.GetAsync("/api/orders/7261");

        var metrics = await client.GetStringAsync("/metrics");

        Assert.Contains("orders_customer_lookups", metrics);
        Assert.Contains("http_server_request_duration", metrics);
        Assert.Contains("resilience_polly", metrics);
    }
}

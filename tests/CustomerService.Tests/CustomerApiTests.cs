using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace CustomerService.Tests;

public class CustomerApiTests
{
    private static WebApplicationFactory<Program> Create(bool chaos = false, string? apiKey = null)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Chaos:Enabled"] = chaos.ToString(),
                ["Security:ApiKey"] = apiKey,
            }));
        });

    private static Task<HttpResponseMessage> SetChaos(HttpClient client, object body) => client.PutAsJsonAsync("/api/chaos", body);

    [Fact]
    public async Task Known_customer_is_returned_as_json()
    {
        using var factory = Create();
        using var client = factory.CreateClient();

        var body = await client.GetFromJsonAsync<JsonElement>("/api/customers/1");

        Assert.Equal("Pro Code Guide", body.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Unknown_customer_is_a_404_not_a_200_with_an_error_string()
    {
        using var factory = Create();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/customers/999");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Chaos_endpoints_do_not_exist_unless_enabled()
    {
        using var factory = Create(chaos: false);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/chaos")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SetChaos(client, new { mode = "PermanentFailure" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/customers/1")).StatusCode);
    }

    [Fact]
    public async Task Permanent_failure_mode_returns_500_until_reset()
    {
        using var factory = Create(chaos: true);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await SetChaos(client, new { mode = "PermanentFailure" })).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await client.GetAsync("/api/customers/1")).StatusCode);

        await SetChaos(client, new { mode = "None" });
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/customers/1")).StatusCode);
    }

    [Theory]
    [InlineData(1.0, HttpStatusCode.ServiceUnavailable)]
    [InlineData(0.0, HttpStatusCode.OK)]
    public async Task Transient_failure_mode_respects_failure_rate(double rate, HttpStatusCode expected)
    {
        using var factory = Create(chaos: true);
        using var client = factory.CreateClient();
        await SetChaos(client, new { mode = "TransientFailure", failureRate = rate });

        Assert.Equal(expected, (await client.GetAsync("/api/customers/1")).StatusCode);
    }

    [Fact]
    public async Task Latency_mode_delays_and_releases_the_request_when_the_caller_gives_up()
    {
        using var factory = Create(chaos: true);
        using var client = factory.CreateClient();
        await SetChaos(client, new { mode = "Latency", latencyMs = 60_000 });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        var started = DateTime.UtcNow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("/api/customers/1", cts.Token));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10)); // no 60 s thread parking
    }

    [Fact]
    public async Task Invalid_chaos_settings_are_rejected()
    {
        using var factory = Create(chaos: true);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.BadRequest, (await SetChaos(client, new { mode = "TransientFailure", failureRate = 5 })).StatusCode);
    }

    [Fact]
    public async Task Api_key_is_required_when_configured_but_probes_stay_open()
    {
        using var factory = Create(apiKey: "s3cret");
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/customers/1")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/customers/1");
        request.Headers.Add("X-Api-Key", "s3cret");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
    }
}

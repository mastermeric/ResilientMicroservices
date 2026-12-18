using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace NotificationService.Tests;

public class NotificationApiTests
{
    private static WebApplicationFactory<Program> Create(params (string Key, string Value)[] settings)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)));
        });

    private static HttpRequestMessage Post(string? key, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/notifications") { Content = JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return request;
    }

    private static readonly object Valid = new { type = "order-created", customerCode = 1, message = "hi" };

    [Fact]
    public async Task First_request_is_accepted()
    {
        using var factory = Create();
        using var client = factory.CreateClient();

        var response = await client.SendAsync(Post("k-1", Valid));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task Replaying_the_same_idempotency_key_does_not_create_a_second_notification()
    {
        using var factory = Create();
        using var client = factory.CreateClient();

        var first = await (await client.SendAsync(Post("k-1", Valid))).Content.ReadFromJsonAsync<JsonElement>();
        var replay = await client.SendAsync(Post("k-1", Valid));
        var replayBody = await replay.Content.ReadFromJsonAsync<JsonElement>();
        var all = await client.GetFromJsonAsync<JsonElement>("/api/notifications");

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(first.GetProperty("id").GetGuid(), replayBody.GetProperty("id").GetGuid());
        Assert.Equal(1, all.GetArrayLength());
    }

    [Fact]
    public async Task Different_keys_create_different_notifications()
    {
        using var factory = Create();
        using var client = factory.CreateClient();

        await client.SendAsync(Post("k-1", Valid));
        await client.SendAsync(Post("k-2", Valid));

        Assert.Equal(2, (await client.GetFromJsonAsync<JsonElement>("/api/notifications")).GetArrayLength());
    }

    [Fact]
    public async Task Missing_idempotency_key_is_rejected()
    {
        using var factory = Create();
        using var client = factory.CreateClient();

        var response = await client.SendAsync(Post(null, Valid));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Invalid_body_is_rejected()
    {
        using var factory = Create();
        using var client = factory.CreateClient();

        var response = await client.SendAsync(Post("k-1", new { type = "", customerCode = 0, message = "" }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Rate_limit_returns_429_with_retry_after_but_never_throttles_probes()
    {
        using var factory = Create(("RateLimiting:PermitLimit", "2"), ("RateLimiting:WindowSeconds", "60"));
        using var client = factory.CreateClient();

        await client.GetAsync("/api/notifications");
        await client.GetAsync("/api/notifications");
        var limited = await client.GetAsync("/api/notifications");

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.Contains("Retry-After"));
        Assert.Equal("application/problem+json", limited.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
    }

    [Fact]
    public async Task Correlation_id_is_echoed_when_valid_and_replaced_when_unsafe()
    {
        using var factory = Create();
        using var client = factory.CreateClient();

        using var good = new HttpRequestMessage(HttpMethod.Get, "/api/notifications");
        good.Headers.Add("X-Correlation-Id", "abc-123");
        var goodResponse = await client.SendAsync(good);

        using var bad = new HttpRequestMessage(HttpMethod.Get, "/api/notifications");
        bad.Headers.Add("X-Correlation-Id", "bad id with spaces!");
        var badResponse = await client.SendAsync(bad);

        Assert.Equal("abc-123", goodResponse.Headers.GetValues("X-Correlation-Id").Single());
        var replaced = badResponse.Headers.GetValues("X-Correlation-Id").Single();
        Assert.NotEqual("bad id with spaces!", replaced);
        Assert.NotEmpty(replaced);
    }
}

using BuildingBlocks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OrderService.Clients;
using TestSupport;

namespace OrderService.Tests;

/// <summary>
/// Boots the real OrderService with its real resilience pipelines, but replaces the network at the very bottom
/// (the primary HttpMessageHandler) with scriptable stubs. Each factory has its own pipeline state
/// (circuit breaker, bulkhead), so tests do not influence each other.
/// </summary>
public sealed class OrderApiFactory : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _settings = new()
    {
        // Fast, deterministic pipeline for tests (production values live in appsettings.json).
        ["Resilience:Customer:Retry:Delay"] = "00:00:00.001",
        ["Resilience:Customer:Retry:UseJitter"] = "false",
        ["Resilience:Customer:AttemptTimeout:Timeout"] = "00:00:00.300",
        ["Resilience:Notification:Retry:Delay"] = "00:00:00.001",
        ["Resilience:Notification:Retry:UseJitter"] = "false",
        ["Resilience:Notification:AttemptTimeout:Timeout"] = "00:00:00.500",
    };

    public StubHttpMessageHandler Customer { get; } = new();

    public StubHttpMessageHandler Notification { get; } = new() { Respond = (_, _) => Task.FromResult(StubHttpMessageHandler.Status(System.Net.HttpStatusCode.Accepted)) };

    /// <summary>What the readiness probe sees when it calls the dependencies.</summary>
    public StubHttpMessageHandler HealthProbe { get; } = new();

    public OrderApiFactory With(string key, string value)
    {
        _settings[key] = value;
        return this;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(_settings));
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient<ICustomerClient, CustomerClient>().ConfigurePrimaryHttpMessageHandler(() => Customer);
            services.AddHttpClient<INotificationClient, NotificationClient>().ConfigurePrimaryHttpMessageHandler(() => Notification);
            services.AddHttpClient(HttpDependencyHealthCheck.ClientName).ConfigurePrimaryHttpMessageHandler(() => HealthProbe);
        });
    }

    public static HttpResponseMessage CustomerJson(int code = 1, string name = "Pro Code Guide")
        => StubHttpMessageHandler.Json(System.Net.HttpStatusCode.OK, $$"""{"code":{{code}},"name":"{{name}}"}""");
}

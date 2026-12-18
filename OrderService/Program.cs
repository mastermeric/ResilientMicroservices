using System.Text.Json.Serialization;
using BuildingBlocks;
using Microsoft.Extensions.Options;
using OrderService;
using OrderService.Clients;
using OrderService.Notifications;
using OrderService.Observability;
using OrderService.Orders;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.Services
    .AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddOptions<DownstreamOptions>()
    .BindConfiguration(DownstreamOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<OrderMetrics>();
builder.Services.AddSingleton<IOrderRepository, InMemoryOrderRepository>();
builder.Services.AddSingleton<ChannelNotificationOutbox>();
builder.Services.AddSingleton<INotificationOutbox>(sp => sp.GetRequiredService<ChannelNotificationOutbox>());
builder.Services.AddHostedService<NotificationDispatcher>();

// ---- Customer service: read path. Bulkhead + total timeout + retry + circuit breaker + attempt timeout. ----
// Tuned in appsettings.json ("Resilience:Customer"); the fallback lives in CustomerClient.
builder.Services
    .AddHttpClient<ICustomerClient, CustomerClient>((sp, client) =>
        client.BaseAddress = sp.GetRequiredService<IOptions<DownstreamOptions>>().Value.Customer.BaseUri)
    .AddOutboundHeaders()
    .AddStandardResilienceHandler(builder.Configuration.GetSection("Resilience:Customer"));

// ---- Notification service: write path. Retries are safe because requests carry an Idempotency-Key. ----
builder.Services
    .AddHttpClient<INotificationClient, NotificationClient>((sp, client) =>
        client.BaseAddress = sp.GetRequiredService<IOptions<DownstreamOptions>>().Value.Notification.BaseUri)
    .AddOutboundHeaders()
    .AddStandardResilienceHandler(builder.Configuration.GetSection("Resilience:Notification"));

// ---- Readiness: dependencies report Degraded (still HTTP 200) because we can serve through the fallback. ----
builder.Services.AddHealthChecks()
    .AddDependencyCheck("customer-service",
        sp => new Uri(sp.GetRequiredService<IOptions<DownstreamOptions>>().Value.Customer.BaseUri, "health/ready"))
    .AddDependencyCheck("notification-service",
        sp => new Uri(sp.GetRequiredService<IOptions<DownstreamOptions>>().Value.Notification.BaseUri, "health/ready"));

var app = builder.Build();

app.UseServiceDefaults();
app.MapControllers();
app.MapServiceDefaults();

app.Run();

// Exposed for WebApplicationFactory<Program> in integration tests.
public partial class Program;

using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace BuildingBlocks;

/// <summary>
/// One place for the cross-cutting SRE concerns every service needs:
/// structured logs, traces + metrics, health probes, problem+json errors, rate limiting,
/// request deadlines, correlation ids, API-key auth and graceful shutdown.
/// </summary>
public static class ServiceDefaults
{
    private static readonly string[] InfrastructurePaths = ["/health", "/metrics"];

    public static WebApplicationBuilder AddServiceDefaults(this WebApplicationBuilder builder)
    {
        var serviceName = builder.Environment.ApplicationName;
        var services = builder.Services;

        builder.AddLogging(serviceName);
        builder.AddTelemetry(serviceName);

        // ---- options (bound lazily so tests / env vars can override them) ----
        services.AddOptions<SecurityOptions>().BindConfiguration(SecurityOptions.SectionName);
        services.AddOptions<RateLimitingOptions>().BindConfiguration(RateLimitingOptions.SectionName);
        services.AddOptions<RequestDeadlineOptions>().BindConfiguration(RequestDeadlineOptions.SectionName);

        // ---- graceful shutdown: let in-flight requests finish after SIGTERM ----
        services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));

        // ---- errors: RFC 7807 everywhere ----
        services.AddProblemDetails(o => o.CustomizeProblemDetails = ProblemDetailsEnrichment.Enrich);
        services.AddExceptionHandler<GlobalExceptionHandler>();

        // ---- health ----
        services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: [HealthTags.Live]);
        services.AddHttpClient(HttpDependencyHealthCheck.ClientName, c => c.Timeout = TimeSpan.FromSeconds(2));

        // ---- authentication (API key) ----
        services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationHandler.SchemeName, null);
        services.AddAuthorization(o =>
            o.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build());

        // ---- inbound protection ----
        services.AddRateLimiter(_ => { });
        services.AddOptions<RateLimiterOptions>()
            .Configure<IOptions<RateLimitingOptions>>(ConfigureRateLimiter);

        services.AddRequestTimeouts();
        services.AddOptions<Microsoft.AspNetCore.Http.Timeouts.RequestTimeoutOptions>()
            .Configure<IOptions<RequestDeadlineOptions>>((o, cfg) =>
                o.DefaultPolicy = new RequestTimeoutPolicy
                {
                    Timeout = TimeSpan.FromSeconds(cfg.Value.Seconds),
                    TimeoutStatusCode = StatusCodes.Status504GatewayTimeout,
                });

        // ---- outbound plumbing ----
        services.AddHttpContextAccessor();
        services.AddTransient<OutboundHeadersHandler>();

        // ---- docs ----
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new OpenApiInfo { Title = serviceName, Version = "v1" });
            c.AddSecurityDefinition(ApiKeyAuthenticationHandler.SchemeName, new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                In = ParameterLocation.Header,
                Name = ApiKeyAuthenticationHandler.HeaderName,
            });
            c.AddSecurityRequirement(new OpenApiSecurityRequirement
            {
                [new OpenApiSecurityScheme
                {
                    Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = ApiKeyAuthenticationHandler.SchemeName },
                }] = [],
            });
        });

        return builder;
    }

    /// <summary>Adds correlation-id + API-key propagation to a typed/named client (before its resilience handler).</summary>
    public static IHttpClientBuilder AddOutboundHeaders(this IHttpClientBuilder builder)
        => builder.AddHttpMessageHandler<OutboundHeadersHandler>();

    /// <summary>
    /// Adds a readiness check against a downstream service. Failure reports <em>Degraded</em>
    /// (HTTP 200) because the services keep working through fallbacks.
    /// </summary>
    public static IHealthChecksBuilder AddDependencyCheck(
        this IHealthChecksBuilder builder, string name, Func<IServiceProvider, Uri> healthUrl)
        => builder.Add(new HealthCheckRegistration(
            name,
            sp => new HttpDependencyHealthCheck(sp.GetRequiredService<IHttpClientFactory>(), healthUrl(sp)),
            HealthStatus.Degraded,
            [HealthTags.Ready]));

    public static WebApplication UseServiceDefaults(this WebApplication app)
    {
        var security = app.Services.GetRequiredService<IOptions<SecurityOptions>>().Value;
        if (string.IsNullOrEmpty(security.ApiKey))
        {
            app.Logger.LogWarning("Security:ApiKey is not configured - the API is OPEN. Set it for any shared environment.");
        }

        app.UseMiddleware<CorrelationIdMiddleware>();
        app.UseSerilogRequestLogging(o =>
            o.GetLevel = (ctx, _, ex) =>
                ex is not null || ctx.Response.StatusCode >= 500 ? LogEventLevel.Error
                : IsInfrastructure(ctx.Request.Path) ? LogEventLevel.Verbose
                : LogEventLevel.Information);

        app.UseExceptionHandler();
        app.UseStatusCodePages();

        if (security.RedirectToHttps)
        {
            app.UseHttpsRedirection();
        }

        app.UseRateLimiter();
        app.UseRequestTimeouts();
        app.UseAuthentication();
        app.UseAuthorization();

        var swaggerEnabled = app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Swagger:Enabled");
        if (swaggerEnabled)
        {
            app.UseSwagger();
            app.UseSwaggerUI();
        }

        return app;
    }

    /// <summary>Maps <c>/health/live</c>, <c>/health/ready</c> and <c>/metrics</c> (all anonymous).</summary>
    public static WebApplication MapServiceDefaults(this WebApplication app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains(HealthTags.Live),
            ResponseWriter = HealthResponseWriter.WriteAsync,
        }).AllowAnonymous().DisableRateLimiting();

        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains(HealthTags.Ready),
            ResponseWriter = HealthResponseWriter.WriteAsync,
        }).AllowAnonymous().DisableRateLimiting();

        app.MapPrometheusScrapingEndpoint("/metrics").AllowAnonymous();

        return app;
    }

    private static bool IsInfrastructure(PathString path)
        => InfrastructurePaths.Any(p => path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase));

    private static void ConfigureRateLimiter(RateLimiterOptions options, IOptions<RateLimitingOptions> settings)
    {
        var cfg = settings.Value;
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        {
            if (IsInfrastructure(ctx.Request.Path))
            {
                return RateLimitPartition.GetNoLimiter("infrastructure");
            }

            var client = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            return RateLimitPartition.GetFixedWindowLimiter(client, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = cfg.PermitLimit,
                Window = TimeSpan.FromSeconds(cfg.WindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true,
            });
        });

        options.OnRejected = async (context, _) =>
        {
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            {
                context.HttpContext.Response.Headers.RetryAfter =
                    ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            var problems = context.HttpContext.RequestServices.GetRequiredService<IProblemDetailsService>();
            context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await problems.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = context.HttpContext,
                ProblemDetails = { Status = StatusCodes.Status429TooManyRequests, Title = "Too many requests." },
            });
        };
    }

    private static void AddLogging(this WebApplicationBuilder builder, string serviceName)
    {
        builder.Host.UseSerilog((context, _, logger) =>
        {
            logger
                .ReadFrom.Configuration(context.Configuration)
                .MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
                .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Service", serviceName);

            if (context.HostingEnvironment.IsDevelopment())
            {
                logger.WriteTo.Console(
                    outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Service} {CorrelationId} {Message:lj}{NewLine}{Exception}");
            }
            else
            {
                // One JSON object per line: what Loki / ELK / CloudWatch want.
                logger.WriteTo.Console(new RenderedCompactJsonFormatter());
            }
        });
    }

    private static void AddTelemetry(this WebApplicationBuilder builder, string serviceName)
    {
        var otlpConfigured = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(serviceName))
            .WithTracing(t =>
            {
                t.AddAspNetCoreInstrumentation(o => o.Filter = ctx => !IsInfrastructure(ctx.Request.Path))
                 .AddHttpClientInstrumentation();
                if (otlpConfigured)
                {
                    t.AddOtlpExporter();
                }
            })
            .WithMetrics(m =>
            {
                m.AddAspNetCoreInstrumentation()
                 .AddHttpClientInstrumentation()
                 .AddRuntimeInstrumentation()
                 .AddMeter(
                     serviceName,                              // custom business / resilience metrics
                     "Polly",                                  // retry / circuit-breaker / timeout / rate-limiter telemetry
                     "Microsoft.AspNetCore.RateLimiting",
                     "Microsoft.AspNetCore.Hosting",
                     "Microsoft.AspNetCore.Server.Kestrel")
                 .AddPrometheusExporter();
                if (otlpConfigured)
                {
                    m.AddOtlpExporter();
                }
            });
    }
}

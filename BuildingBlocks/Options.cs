namespace BuildingBlocks;

/// <summary>Service-to-service security settings (section "Security").</summary>
public sealed class SecurityOptions
{
    public const string SectionName = "Security";

    /// <summary>
    /// Shared API key expected in the <c>X-Api-Key</c> header. When empty, authentication is
    /// disabled (local development only) and a warning is logged at startup.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>Redirect HTTP to HTTPS. Leave off when TLS is terminated by an ingress / gateway.</summary>
    public bool RedirectToHttps { get; set; }
}

/// <summary>Global per-client rate limit (section "RateLimiting").</summary>
public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    public int PermitLimit { get; set; } = 100;

    public int WindowSeconds { get; set; } = 10;
}

/// <summary>Server-side request deadline (section "RequestTimeout").</summary>
public sealed class RequestDeadlineOptions
{
    public const string SectionName = "RequestTimeout";

    public int Seconds { get; set; } = 30;
}

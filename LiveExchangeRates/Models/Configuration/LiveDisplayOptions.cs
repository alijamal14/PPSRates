namespace LiveExchangeRates.Models.Configuration;

/// <summary>
/// Configuration for the real-time public TV/PWA display feed and snapshot cache.
/// </summary>
public sealed class LiveDisplayOptions
{
    public const string SectionName = "LiveDisplay";

    /// <summary>How often the background worker refreshes the SQL snapshot (seconds).</summary>
    public int RefreshIntervalSeconds { get; set; } = 2;

    /// <summary>Age (seconds) after which a cached snapshot is marked stale while retrying.</summary>
    public int StaleAfterSeconds { get; set; } = 10;

    /// <summary>Age (seconds) after which /display fails closed with HTTP 503 so obsolete rates cannot be traded.</summary>
    public int HardExpireAfterSeconds { get; set; } = 15;

    /// <summary>Bounded SQL command timeout for background snapshot refreshes (seconds).</summary>
    public int RefreshTimeoutSeconds { get; set; } = 5;

    /// <summary>CDN edge cache TTL (s-maxage seconds) emitted on fresh /display responses.</summary>
    public int EdgeCacheSeconds { get; set; } = 2;

    /// <summary>Single canonical browser origin allowed for /display (prevents Cloudflare Free Vary: Origin cache poisoning).</summary>
    public string AllowedOrigin { get; set; } = "https://pakistancurrency.com";

    /// <summary>Disable ASP.NET Core HTTPS redirection when TLS is terminated upstream by Cloudflare Tunnel.</summary>
    public bool DisableHttpsRedirection { get; set; } = true;

    /// <summary>Per-IP fixed-window request cap per minute (generous for branch NATs with multiple TVs).</summary>
    public int RateLimitPerMinute { get; set; } = 300;

    /// <summary>Maximum concurrent SSE display stream subscribers before excess clients fall back to CDN-cached HTTP GET.</summary>
    public int MaxStreamSubscribers { get; set; } = 600;

    /// <summary>Interval (seconds) for tiny liveness heartbeat frames on idle SSE streams (stays below HardExpireAfterSeconds &amp; tunnel idle timeout).</summary>
    public int StreamHeartbeatSeconds { get; set; } = 8;

    /// <summary>Shared secret required in X-Config-Notify-Key for POST /api/v1/LiveRates/display/config-ping (empty disables endpoint).</summary>
    public string ConfigNotifyKey { get; set; } = string.Empty;
}

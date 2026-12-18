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

    /// <summary>How often the background worker refreshes the zone catalog via GetZones (seconds).</summary>
    public int ZonesRefreshIntervalSeconds { get; set; } = 300;

    /// <summary>Shared secret required in X-Zone-Settings-Key for zone settings GET/PUT endpoints (empty disables endpoints).</summary>
    public bool DisableLegacyPricingKey { get; set; }
    public string ZoneSettingsAdminKey { get; set; } = string.Empty;

    /// <summary>Enforces authenticated session or paired device cookie on /display endpoints.</summary>
    public bool RequireAuth { get; set; }

    /// <summary>Hard-coded rollout deadline after which auth is automatically enforced even if RequireAuth is false.</summary>
    public DateTime RequireAuthEnforceAfterUtc { get; set; } = new(2027, 1, 15, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Sliding idle expiration window (hours) for human sessions.</summary>
    public int SessionIdleHours { get; set; } = 8;

    /// <summary>Absolute maximum lifetime (hours) for human sessions.</summary>
    public int SessionAbsoluteHours { get; set; } = 12;

    /// <summary>Threshold (minutes) after which a paired TV with no check-in is flagged offline in admin.</summary>
    public int DeviceStaleAlertMinutes { get; set; } = 10;

    /// <summary>Optional key for encrypting TOTP secrets at rest (falls back to ZoneSettingsAdminKey hash when unset).</summary>
    public string TotpEncryptionKey { get; set; } = string.Empty;

    /// <summary>Server-side read-only rollback switch pausing admin access, role, and branch mutations.</summary>
    public bool AdminAccessReadOnly { get; set; }

    /// <summary>Enables permanent user deletion after least-privilege SQL verification passes.</summary>
    public bool AllowPermanentUserDeletion { get; set; }

    /// <summary>Rejects unversioned legacy admin role/assignment writes during staged client cutover.</summary>
    public bool RejectLegacyUnversionedAdminWrites { get; set; } = true;

    /// <summary>Enables Cloudflare Turnstile verification on login and device pair-start.</summary>
    public bool TurnstileEnabled { get; set; }

    /// <summary>Public Turnstile sitekey (also returned to the Rates frontend).</summary>
    public string TurnstileSiteKey { get; set; } = string.Empty;

    /// <summary>Turnstile siteverify secret (never expose to the browser).</summary>
    public string TurnstileSecretKey { get; set; } = string.Empty;

    /// <summary>
    /// Optional hostname allowlist for siteverify (e.g. pakistancurrency.com).
    /// Empty skips hostname checks. Production should set this without localhost.
    /// </summary>
    public string[] TurnstileHostnames { get; set; } = ["pakistancurrency.com", "www.pakistancurrency.com"];

    /// <summary>Enables per-IP failed-attempt bans for login / pair-start.</summary>
    public bool IpBanEnabled { get; set; } = true;

    /// <summary>Failed attempts within the window before an IP is banned.</summary>
    public int IpBanMaxFailedAttempts { get; set; } = 5;

    /// <summary>Sliding window (minutes) for counting failed attempts.</summary>
    public int IpBanAttemptWindowMinutes { get; set; } = 15;

    /// <summary>Ban duration (minutes) after the threshold is reached.</summary>
    public int IpBanDurationMinutes { get; set; } = 60;

    /// <summary>Returns true if anonymous live-display access must be rejected at the current UTC time.</summary>
    public bool IsAuthRequired(DateTime nowUtc) =>
        RequireAuth || nowUtc >= RequireAuthEnforceAfterUtc;
}

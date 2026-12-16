using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Models.Display;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using LiveExchangeRates.Services.Implementations;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Controllers;

/// <summary>
/// RAM-backed live display endpoint with optional authenticated RBAC/device gating,
/// private cache isolation, fail-closed 503 expiry, and SSE live push.
/// </summary>
[ApiController]
[Route("api/v1/LiveRates/display")]
[Produces("application/json")]
[EnableRateLimiting("LiveDisplayPolicy")]
public sealed class LiveDisplayController : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ILiveDisplaySnapshotStore _snapshotStore;
    private readonly LiveDisplayOptions _options;
    private readonly IHostEnvironment _environment;
    private readonly TimeProvider _timeProvider;
    private readonly ILiveDisplayStreamHub? _streamHub;
    private readonly IAuthRepository? _authRepo;
    private readonly IRevocationEpochTracker? _epochTracker;

    public LiveDisplayController(
        ILiveDisplaySnapshotStore snapshotStore,
        IOptions<LiveDisplayOptions> options,
        IHostEnvironment environment,
        TimeProvider? timeProvider = null,
        ILiveDisplayStreamHub? streamHub = null,
        IAuthRepository? authRepo = null,
        IRevocationEpochTracker? epochTracker = null)
    {
        _snapshotStore = snapshotStore ?? throw new ArgumentNullException(nameof(snapshotStore));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _streamHub = streamHub;
        _authRepo = authRepo;
        _epochTracker = epochTracker;
    }

    [HttpGet]
    [HttpHead]
    public async Task<IActionResult> GetDisplayRates(CancellationToken cancellationToken)
    {
        ApplyStaticCorsHeader();
        if (!TryAuthorizeDisplayAccess(zoneId: null, out var deniedResult))
        {
            return deniedResult!;
        }

        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal?.IsDevice == true && principal.DeviceZoneId.HasValue)
        {
            var devSnap = await _snapshotStore.GetZoneSnapshotAsync(principal.DeviceZoneId.Value, cancellationToken);
            return ServeSnapshot(devSnap, _snapshotStore.GetZoneLastError(principal.DeviceZoneId.Value), privateMode: true);
        }

        var snapshot = await _snapshotStore.GetSnapshotAsync(cancellationToken);
        return ServeSnapshot(snapshot, _snapshotStore.LastError, IsPrivateResponse(principal));
    }

    /// <summary>
    /// Returns the cached zone catalog from dbo.GetZones (filtered to the caller's authorized scope when signed in).
    /// </summary>
    [HttpGet("zones")]
    [HttpHead("zones")]
    public async Task<IActionResult> GetZones(CancellationToken cancellationToken)
    {
        ApplyStaticCorsHeader();
        if (!TryAuthorizeDisplayAccess(zoneId: null, out var deniedResult))
        {
            return deniedResult!;
        }

        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        var zones = await _snapshotStore.GetZonesAsync(cancellationToken);
        if (principal is not null)
        {
            zones = zones.Where(z => principal.CanViewZone(z.ZoneId)).ToArray();
        }

        var fetchedAtUtc = _snapshotStore.ZonesFetchedAtUtc ?? _timeProvider.GetUtcNow().UtcDateTime;
        Response.Headers.CacheControl = IsPrivateResponse(principal)
            ? "private, no-store"
            : "public, max-age=0, s-maxage=30, must-revalidate";
        return Ok(new ZoneListEnvelope(Success: true, FetchedAtUtc: fetchedAtUtc, Zones: zones));
    }

    /// <summary>
    /// Returns the RAM-backed live display feed for a specific zone (from dbo.GetLiveRatesByZoneid).
    /// </summary>
    [HttpGet("zones/{zoneId:int}")]
    [HttpHead("zones/{zoneId:int}")]
    public async Task<IActionResult> GetZoneDisplayRates(int zoneId, CancellationToken cancellationToken)
    {
        ApplyStaticCorsHeader();
        if (!TryAuthorizeDisplayAccess(zoneId, out var deniedResult))
        {
            return deniedResult!;
        }

        if (!await EnsureKnownZoneAsync(zoneId, cancellationToken))
        {
            return UnknownZone();
        }

        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        var snapshot = await _snapshotStore.GetZoneSnapshotAsync(zoneId, cancellationToken);
        return ServeSnapshot(snapshot, _snapshotStore.GetZoneLastError(zoneId), IsPrivateResponse(principal));
    }

    /// <summary>
    /// RAM-backed intraday tick history ring buffer (max 120 points/symbol, 0 SQL queries)
    /// so newly opened branch TVs immediately display a live curve on page load.
    /// </summary>
    [HttpGet("history")]
    [HttpHead("history")]
    public async Task<IActionResult> GetDisplayHistory(CancellationToken cancellationToken)
    {
        ApplyStaticCorsHeader();
        if (!TryAuthorizeDisplayAccess(zoneId: null, out var deniedResult))
        {
            return deniedResult!;
        }

        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal?.IsDevice == true && principal.DeviceZoneId.HasValue)
        {
            var devSnap = await _snapshotStore.GetZoneSnapshotAsync(principal.DeviceZoneId.Value, cancellationToken);
            return ServeHistory(devSnap, _snapshotStore.PeekZoneHistoryJsonBytes(principal.DeviceZoneId.Value), privateMode: true);
        }

        var snapshot = await _snapshotStore.GetSnapshotAsync(cancellationToken);
        return ServeHistory(snapshot, _snapshotStore.PeekHistoryJsonBytes(), IsPrivateResponse(principal));
    }

    /// <summary>
    /// RAM-backed intraday tick history ring buffer for a specific zone.
    /// </summary>
    [HttpGet("zones/{zoneId:int}/history")]
    [HttpHead("zones/{zoneId:int}/history")]
    public async Task<IActionResult> GetZoneDisplayHistory(int zoneId, CancellationToken cancellationToken)
    {
        ApplyStaticCorsHeader();
        if (!TryAuthorizeDisplayAccess(zoneId, out var deniedResult))
        {
            return deniedResult!;
        }

        if (!await EnsureKnownZoneAsync(zoneId, cancellationToken))
        {
            return UnknownZone();
        }

        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        var snapshot = await _snapshotStore.GetZoneSnapshotAsync(zoneId, cancellationToken);
        return ServeHistory(snapshot, _snapshotStore.PeekZoneHistoryJsonBytes(zoneId), IsPrivateResponse(principal));
    }

    /// <summary>
    /// Real-time Server-Sent Events (SSE) push stream for branch TVs &amp; desktop PWAs.
    /// </summary>
    [HttpGet("stream")]
    [DisableRateLimiting]
    public async Task StreamDisplayRates(CancellationToken cancellationToken)
    {
        ApplyStaticCorsHeader();
        if (!TryAuthorizeDisplayAccess(zoneId: null, out var deniedResult))
        {
            await WriteDeniedStreamAsync(deniedResult!, cancellationToken);
            return;
        }

        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        var zoneId = principal?.IsDevice == true ? principal.DeviceZoneId : null;
        await StreamFeedAsync(zoneId, cancellationToken, corsApplied: true);
    }

    /// <summary>
    /// Real-time SSE push stream scoped to a specific pricing zone.
    /// </summary>
    [HttpGet("zones/{zoneId:int}/stream")]
    [DisableRateLimiting]
    public async Task StreamZoneDisplayRates(int zoneId, CancellationToken cancellationToken)
    {
        ApplyStaticCorsHeader();
        if (!TryAuthorizeDisplayAccess(zoneId, out var deniedResult))
        {
            await WriteDeniedStreamAsync(deniedResult!, cancellationToken);
            return;
        }

        if (!await EnsureKnownZoneAsync(zoneId, cancellationToken))
        {
            Response.Headers.CacheControl = "private, no-store";
            Response.StatusCode = StatusCodes.Status404NotFound;
            await Response.WriteAsJsonAsync(new { success = false, message = "Unknown zone." }, JsonOptions, cancellationToken);
            return;
        }

        await StreamFeedAsync(zoneId, cancellationToken, corsApplied: true);
    }

    private bool IsPrivateResponse(PpsPrincipal? principal) =>
        principal is not null || _options.IsAuthRequired(_timeProvider.GetUtcNow().UtcDateTime);

    private bool TryAuthorizeDisplayAccess(int? zoneId, out IActionResult? deniedResult)
    {
        deniedResult = null;
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;

        if (_options.IsAuthRequired(nowUtc) && principal is null)
        {
            Response.Headers.CacheControl = "private, no-store";
            deniedResult = Unauthorized(new { success = false, message = "Authentication required to view live rates." });
            return false;
        }

        if (principal is not null && zoneId.HasValue && !principal.CanViewZone(zoneId.Value))
        {
            Response.Headers.CacheControl = "private, no-store";
            deniedResult = NotFound(new { success = false, message = "Unknown zone." });
            return false;
        }

        return true;
    }

    private async Task WriteDeniedStreamAsync(IActionResult denied, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (denied is UnauthorizedObjectResult)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            await Response.WriteAsJsonAsync(new { success = false, message = "Authentication required." }, JsonOptions, cancellationToken);
        }
        else
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            await Response.WriteAsJsonAsync(new { success = false, message = "Unknown zone." }, JsonOptions, cancellationToken);
        }
    }

    private IActionResult ServeSnapshot(LiveDisplaySnapshot? snapshot, string? lastError, bool privateMode)
    {
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;

        if (snapshot is null || snapshot.Envelope.Rates.Count == 0)
        {
            return FailClosed(null, nowUtc, "Live rates feed is initializing or unavailable.");
        }

        var ageSeconds = Math.Max(0, (nowUtc - snapshot.FetchedAtUtc).TotalSeconds);
        var hardExpire = Math.Max(5, _options.HardExpireAfterSeconds);

        Response.Headers["X-Snapshot-Age-Seconds"] = ((int)Math.Floor(ageSeconds)).ToString();
        Response.Headers["X-Fetched-At-Utc"] = snapshot.FetchedAtUtc.ToString("O");

        if (ageSeconds > hardExpire)
        {
            return FailClosed(snapshot, nowUtc, "Live rates feed expired; rates hidden until connection recovers.");
        }

        var staleAfter = Math.Max(3, _options.StaleAfterSeconds);
        var isStale = ageSeconds > staleAfter || lastError is not null;

        if (isStale)
        {
            Response.Headers.CacheControl = privateMode ? "private, no-store" : "no-store";
            var staleEnvelope = snapshot.Envelope with
            {
                Stale = true,
                Message = "Refreshing live rates feed..."
            };
            return Ok(staleEnvelope);
        }

        var edgeTtl = Math.Clamp(_options.EdgeCacheSeconds, 0, 30);
        Response.Headers.ETag = snapshot.ETag;
        Response.Headers.CacheControl = privateMode
            ? "private, no-store"
            : (edgeTtl > 0
                ? $"public, max-age=0, s-maxage={edgeTtl}, must-revalidate"
                : "no-store");

        var ifNoneMatch = Request.Headers.IfNoneMatch.ToString();
        if (!string.IsNullOrWhiteSpace(ifNoneMatch) &&
            ifNoneMatch.Split(',').Any(tag => tag.Trim().Equals(snapshot.ETag, StringComparison.Ordinal)))
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        return File(snapshot.JsonBytes, "application/json; charset=utf-8");
    }

    private IActionResult ServeHistory(LiveDisplaySnapshot? snapshot, byte[]? historyBytes, bool privateMode)
    {
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        if (snapshot is null || snapshot.Envelope.Rates.Count == 0)
        {
            return FailClosed(null, nowUtc, "Live rates history is initializing.");
        }

        var ageSeconds = Math.Max(0, (nowUtc - snapshot.FetchedAtUtc).TotalSeconds);
        var hardExpire = Math.Max(5, _options.HardExpireAfterSeconds);
        if (ageSeconds > hardExpire)
        {
            return FailClosed(snapshot, nowUtc, "Live rates feed expired.");
        }

        if (historyBytes is null || historyBytes.Length == 0)
        {
            return FailClosed(snapshot, nowUtc, "Live rates history is empty.");
        }

        Response.Headers.CacheControl = privateMode
            ? "private, no-store"
            : "public, max-age=0, s-maxage=10, must-revalidate";
        return File(historyBytes, "application/json; charset=utf-8");
    }

    private async Task StreamFeedAsync(int? zoneId, CancellationToken cancellationToken, bool corsApplied = false)
    {
        if (!corsApplied)
        {
            ApplyStaticCorsHeader();
        }

        if (_streamHub is null || !_streamHub.TrySubscribe(zoneId, out var subscriberId, out var reader))
        {
            Response.Headers.CacheControl = "private, no-store";
            Response.Headers["X-Fallback"] = "http-poll";
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await Response.WriteAsJsonAsync(new
            {
                success = false,
                fallback = "http-poll",
                message = "Stream capacity reached; falling back to CDN-cached HTTP display feed."
            }, JsonOptions, cancellationToken);
            return;
        }

        try
        {
            // Disable IIS / proxy buffering so every SSE frame flushes immediately through cloudflared.
            HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            Response.StatusCode = StatusCodes.Status200OK;
            Response.ContentType = "text/event-stream; charset=utf-8";
            Response.Headers.CacheControl = "private, no-cache, no-store, no-transform";
            Response.Headers["X-Accel-Buffering"] = "no";

            await Response.WriteAsync("retry: 4000\n\n", cancellationToken);

            var snapshot = zoneId.HasValue
                ? await _snapshotStore.GetZoneSnapshotAsync(zoneId.Value, cancellationToken)
                : await _snapshotStore.GetSnapshotAsync(cancellationToken);
            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            var hardExpire = Math.Max(5, _options.HardExpireAfterSeconds);

            if (snapshot is null || snapshot.Envelope.Rates.Count == 0)
            {
                var pausedJson = JsonSerializer.Serialize(new
                {
                    fetchedAtUtc = (DateTime?)null,
                    dataChangedAtUtc = (DateTime?)null,
                    serverTimeUtc = nowUtc,
                    message = "Live rates feed is initializing or unavailable."
                }, JsonOptions);
                await Response.WriteAsync(LiveDisplayStreamHub.FormatEvent("paused", pausedJson), cancellationToken);
            }
            else if ((nowUtc - snapshot.FetchedAtUtc).TotalSeconds > hardExpire)
            {
                var pausedJson = JsonSerializer.Serialize(new
                {
                    fetchedAtUtc = snapshot.FetchedAtUtc,
                    dataChangedAtUtc = snapshot.DataChangedAtUtc,
                    serverTimeUtc = nowUtc,
                    message = "Live rates feed expired; rates hidden until connection recovers."
                }, JsonOptions);
                await Response.WriteAsync(LiveDisplayStreamHub.FormatEvent("paused", pausedJson), cancellationToken);
            }
            else
            {
                var ratesJson = Encoding.UTF8.GetString(snapshot.JsonBytes);
                await Response.WriteAsync(LiveDisplayStreamHub.FormatEvent("rates", ratesJson), cancellationToken);
            }

            await Response.Body.FlushAsync(cancellationToken);

            var principal = AuthCookieHelper.GetPrincipal(HttpContext);
            var lastEpoch = _epochTracker is not null ? await _epochTracker.GetCurrentEpochAsync(cancellationToken) : 0;
            var lastRevalidatedUtc = _timeProvider.GetUtcNow().UtcDateTime;

            await foreach (var frame in reader.ReadAllAsync(cancellationToken))
            {
                if (principal is not null && _authRepo is not null && _epochTracker is not null)
                {
                    var curUtc = _timeProvider.GetUtcNow().UtcDateTime;
                    var curEpoch = await _epochTracker.GetCurrentEpochAsync(cancellationToken);
                    if (curEpoch != lastEpoch || (curUtc - lastRevalidatedUtc).TotalSeconds >= 30)
                    {
                        lastEpoch = curEpoch;
                        lastRevalidatedUtc = curUtc;
                        if (!await _authRepo.IsPrincipalActiveAsync(principal, cancellationToken))
                        {
                            var revokedJson = JsonSerializer.Serialize(new { reason = "revoked" }, JsonOptions);
                            await Response.WriteAsync(LiveDisplayStreamHub.FormatEvent("revoked", revokedJson), cancellationToken);
                            await Response.Body.FlushAsync(cancellationToken);
                            break;
                        }
                    }
                }

                await Response.WriteAsync(frame, cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected normally.
        }
        finally
        {
            _streamHub.Unsubscribe(subscriberId);
        }
    }

    private async Task<bool> EnsureKnownZoneAsync(int zoneId, CancellationToken cancellationToken)
    {
        if (zoneId <= 0) return false;
        if (_snapshotStore.IsKnownZone(zoneId)) return true;
        if (_snapshotStore.PeekZones().Count == 0)
        {
            await _snapshotStore.GetZonesAsync(cancellationToken);
        }
        return _snapshotStore.IsKnownZone(zoneId);
    }

    private IActionResult UnknownZone()
    {
        Response.Headers.CacheControl = "private, no-store";
        return NotFound(new { success = false, message = "Unknown zone." });
    }

    public sealed record ConfigPingPayload(string? Revision, string? UpdatedAt);

    /// <summary>
    /// Authenticated webhook called on config save to broadcast an instant event: config notification.
    /// </summary>
    [HttpPost("config-ping")]
    [DisableRateLimiting]
    public IActionResult NotifyConfigChanged([FromBody] ConfigPingPayload? payload)
    {
        Response.Headers.CacheControl = "private, no-store";

        var configuredKey = (_options.ConfigNotifyKey ?? string.Empty).Trim();
        var suppliedKey = Request.Headers["X-Config-Notify-Key"].FirstOrDefault()?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(configuredKey) ||
            !FixedTimeStringEquals(configuredKey, suppliedKey))
        {
            return Unauthorized(new { ok = false, error = "Unauthorized" });
        }

        var revision = SanitizeToken(payload?.Revision, 48) ?? $"sql-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
        var updatedAt = SanitizeToken(payload?.UpdatedAt, 48) ?? DateTime.UtcNow.ToString("O");
        var notified = _streamHub?.BroadcastConfigChanged(revision, updatedAt) ?? 0;

        return Ok(new { ok = true, revision, notified });
    }

    private static bool FixedTimeStringEquals(string expected, string actual)
    {
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(actual);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string? SanitizeToken(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Trim();
        return clean.Length <= maxLen ? clean : clean[..maxLen];
    }

    private IActionResult FailClosed(LiveDisplaySnapshot? snapshot, DateTime nowUtc, string message)
    {
        Response.Headers.CacheControl = "private, no-store";
        var payload = new DisplayRatesEnvelope(
            Success: false,
            Stale: true,
            FetchedAtUtc: snapshot?.FetchedAtUtc ?? DateTime.MinValue,
            DataChangedAtUtc: snapshot?.DataChangedAtUtc ?? DateTime.MinValue,
            RefreshIntervalSeconds: Math.Max(1, _options.RefreshIntervalSeconds),
            MaxStaleSeconds: Math.Max(5, _options.HardExpireAfterSeconds),
            Rates: [],
            Message: message);

        return StatusCode(StatusCodes.Status503ServiceUnavailable, payload);
    }

    private void ApplyStaticCorsHeader()
    {
        var origin = _options.AllowedOrigin;
        if (_environment.IsDevelopment())
        {
            var reqOrigin = Request.Headers.Origin.ToString();
            if (!string.IsNullOrWhiteSpace(reqOrigin) &&
                (reqOrigin.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase) ||
                 reqOrigin.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase)))
            {
                origin = reqOrigin;
            }
        }

        if (!string.IsNullOrWhiteSpace(origin))
        {
            Response.Headers.AccessControlAllowOrigin = origin;
            Response.Headers.AccessControlExposeHeaders = "X-Snapshot-Age-Seconds, X-Fetched-At-Utc, Date, ETag";
        }
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Models.Display;
using LiveExchangeRates.Services.Implementations;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Controllers;

/// <summary>
/// Parameterless, RAM-backed public display endpoint designed for 3-second PWA / TV polling.
/// Ignores all query parameters, emits a fixed single-origin CORS header (preventing Cloudflare Free
/// Vary: Origin cache poisoning), and fails closed with HTTP 503 when the SQL snapshot expires.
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

    public LiveDisplayController(
        ILiveDisplaySnapshotStore snapshotStore,
        IOptions<LiveDisplayOptions> options,
        IHostEnvironment environment,
        TimeProvider? timeProvider = null,
        ILiveDisplayStreamHub? streamHub = null)
    {
        _snapshotStore = snapshotStore ?? throw new ArgumentNullException(nameof(snapshotStore));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _streamHub = streamHub;
    }

    [HttpGet]
    [HttpHead]
    public async Task<IActionResult> GetDisplayRates(CancellationToken cancellationToken)
    {
        ApplyStaticCorsHeader();

        var snapshot = await _snapshotStore.GetSnapshotAsync(cancellationToken);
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
        var isStale = ageSeconds > staleAfter || _snapshotStore.LastError is not null;

        if (isStale)
        {
            Response.Headers.CacheControl = "no-store";
            var staleEnvelope = snapshot.Envelope with
            {
                Stale = true,
                Message = "Refreshing live rates feed..."
            };
            return Ok(staleEnvelope);
        }

        var edgeTtl = Math.Clamp(_options.EdgeCacheSeconds, 0, 30);
        Response.Headers.ETag = snapshot.ETag;
        Response.Headers.CacheControl = edgeTtl > 0
            ? $"public, max-age=0, s-maxage={edgeTtl}, must-revalidate"
            : "no-store";

        var ifNoneMatch = Request.Headers.IfNoneMatch.ToString();
        if (!string.IsNullOrWhiteSpace(ifNoneMatch) &&
            ifNoneMatch.Split(',').Any(tag => tag.Trim().Equals(snapshot.ETag, StringComparison.Ordinal)))
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        return File(snapshot.JsonBytes, "application/json; charset=utf-8");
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

        var snapshot = await _snapshotStore.GetSnapshotAsync(cancellationToken);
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

        var historyBytes = _snapshotStore.PeekHistoryJsonBytes();
        if (historyBytes is null || historyBytes.Length == 0)
        {
            return FailClosed(snapshot, nowUtc, "Live rates history is empty.");
        }

        Response.Headers.CacheControl = "public, max-age=0, s-maxage=10, must-revalidate";
        return File(historyBytes, "application/json; charset=utf-8");
    }

    /// <summary>
    /// Real-time Server-Sent Events (SSE) push stream for branch TVs &amp; desktop PWAs.
    /// Sends initial rates immediately, pushes rate JSON only when prices actually move, emits an 8s
    /// tiny liveness heartbeat on flat markets, and broadcasts instant CRM config-change notifications.
    /// Excess clients above MaxStreamSubscribers receive 503 with X-Fallback: http-poll.
    /// </summary>
    [HttpGet("stream")]
    [DisableRateLimiting]
    public async Task StreamDisplayRates(CancellationToken cancellationToken)
    {
        ApplyStaticCorsHeader();

        if (_streamHub is null || !_streamHub.TrySubscribe(out var subscriberId, out var reader))
        {
            Response.Headers.CacheControl = "no-store";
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
            Response.Headers.CacheControl = "no-cache, no-store, no-transform";
            Response.Headers["X-Accel-Buffering"] = "no";

            await Response.WriteAsync("retry: 4000\n\n", cancellationToken);

            var snapshot = await _snapshotStore.GetSnapshotAsync(cancellationToken);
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

            await foreach (var frame in reader.ReadAllAsync(cancellationToken))
            {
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

    public sealed record ConfigPingPayload(string? Revision, string? UpdatedAt);

    /// <summary>
    /// Authenticated webhook called by pakistancurrency CRM on save to broadcast an instant
    /// event: config notification to every SSE-connected branch TV (&lt; 1s propagation via R2 CDN).
    /// </summary>
    [HttpPost("config-ping")]
    [DisableRateLimiting]
    public IActionResult NotifyConfigChanged([FromBody] ConfigPingPayload? payload)
    {
        Response.Headers.CacheControl = "no-store";

        var configuredKey = (_options.ConfigNotifyKey ?? string.Empty).Trim();
        var suppliedKey = Request.Headers["X-Config-Notify-Key"].FirstOrDefault()?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(configuredKey) ||
            !FixedTimeStringEquals(configuredKey, suppliedKey))
        {
            return Unauthorized(new { ok = false, error = "Unauthorized" });
        }

        var revision = SanitizeToken(payload?.Revision, 48) ?? $"r2-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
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
        Response.Headers.CacheControl = "no-store";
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
        // Always emit one deterministic Access-Control-Allow-Origin (without Vary: Origin) in Production
        // so Cloudflare Free CDN can safely cache responses regardless of whether the first caller was curl or a browser.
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

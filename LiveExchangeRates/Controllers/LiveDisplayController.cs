using System.Text.Json;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Models.Display;
using LiveExchangeRates.Services.Interfaces;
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

    public LiveDisplayController(
        ILiveDisplaySnapshotStore snapshotStore,
        IOptions<LiveDisplayOptions> options,
        IHostEnvironment environment,
        TimeProvider? timeProvider = null)
    {
        _snapshotStore = snapshotStore ?? throw new ArgumentNullException(nameof(snapshotStore));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _timeProvider = timeProvider ?? TimeProvider.System;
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

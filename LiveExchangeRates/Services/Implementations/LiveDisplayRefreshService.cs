using System.Collections.Concurrent;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Services.Implementations;

/// <summary>
/// Periodically refreshes the singleton default and per-zone display snapshots on a fixed cadence so SQL Server
/// sees constant low load regardless of how many branch TVs or PWA clients are connected.
/// </summary>
public sealed class LiveDisplayRefreshService : BackgroundService
{
    private readonly ILiveDisplaySnapshotStore _store;
    private readonly LiveDisplayOptions _options;
    private readonly ILogger<LiveDisplayRefreshService> _logger;
    private readonly ILiveDisplayStreamHub? _streamHub;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<int, DateTime> _lastPausedBroadcastUtcByFeed = new();
    private DateTime _lastZonesRefreshUtc = DateTime.MinValue;

    public LiveDisplayRefreshService(
        ILiveDisplaySnapshotStore store,
        IOptions<LiveDisplayOptions> options,
        ILogger<LiveDisplayRefreshService> logger,
        ILiveDisplayStreamHub? streamHub = null,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _streamHub = streamHub;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(_options.RefreshIntervalSeconds, 1, 60));
        _logger.LogInformation("Starting live display snapshot poller (every {IntervalSeconds}s).", interval.TotalSeconds);

        await SafeRefreshZonesAsync(stoppingToken);
        await SafeRefreshAllAsync(stoppingToken);

        using var timer = new PeriodicTimer(interval);
        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
        {
            var zonesInterval = TimeSpan.FromSeconds(Math.Clamp(_options.ZonesRefreshIntervalSeconds, 30, 3600));
            if ((_timeProvider.GetUtcNow().UtcDateTime - _lastZonesRefreshUtc) >= zonesInterval)
            {
                await SafeRefreshZonesAsync(stoppingToken);
            }

            await SafeRefreshAllAsync(stoppingToken);
        }
    }

    private async Task SafeRefreshZonesAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _store.RefreshZonesAsync(stoppingToken);
            _lastZonesRefreshUtc = _timeProvider.GetUtcNow().UtcDateTime;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unhandled error during zone catalog refresh.");
        }
    }

    private async Task SafeRefreshAllAsync(CancellationToken stoppingToken)
    {
        await SafeRefreshDefaultAsync(stoppingToken);

        var zones = _store.PeekZones();
        for (var i = 0; i < zones.Count; i++)
        {
            if (stoppingToken.IsCancellationRequested) break;
            await SafeRefreshZoneAsync(zones[i].ZoneId, stoppingToken);
        }
    }

    private async Task SafeRefreshDefaultAsync(CancellationToken stoppingToken)
    {
        try
        {
            var snapshot = await _store.RefreshAsync(stoppingToken);
            EmitStreamLiveness(snapshot, _store.LastError, zoneId: null);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error during live display refresh tick.");
            EmitStreamLiveness(_store.PeekSnapshot(), _store.LastError, zoneId: null);
        }
    }

    private async Task SafeRefreshZoneAsync(int zoneId, CancellationToken stoppingToken)
    {
        try
        {
            var snapshot = await _store.RefreshZoneAsync(zoneId, stoppingToken);
            EmitStreamLiveness(snapshot, _store.GetZoneLastError(zoneId), zoneId);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error during live display refresh tick for zone {ZoneId}.", zoneId);
            EmitStreamLiveness(_store.PeekZoneSnapshot(zoneId), _store.GetZoneLastError(zoneId), zoneId);
        }
    }

    private void EmitStreamLiveness(Models.Display.LiveDisplaySnapshot? snapshot, string? lastError, int? zoneId)
    {
        if (_streamHub is null || _streamHub.GetSubscriberCount(zoneId) <= 0) return;

        var feedKey = zoneId ?? 0;
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var hardExpire = Math.Max(5, _options.HardExpireAfterSeconds);
        var staleAfter = Math.Max(3, _options.StaleAfterSeconds);
        var heartbeatInterval = Math.Clamp(_options.StreamHeartbeatSeconds, 3, Math.Max(4, hardExpire - 3));
        var lastPaused = _lastPausedBroadcastUtcByFeed.GetValueOrDefault(feedKey, DateTime.MinValue);

        if (snapshot is null || snapshot.Envelope.Rates.Count == 0)
        {
            if ((nowUtc - lastPaused).TotalSeconds >= 5)
            {
                _lastPausedBroadcastUtcByFeed[feedKey] = nowUtc;
                _streamHub.BroadcastPaused(null, null, nowUtc, "Live rates feed is initializing or unavailable.", zoneId);
            }
            return;
        }

        var ageSeconds = Math.Max(0, (nowUtc - snapshot.FetchedAtUtc).TotalSeconds);
        if (ageSeconds > hardExpire)
        {
            if ((nowUtc - lastPaused).TotalSeconds >= 5)
            {
                _lastPausedBroadcastUtcByFeed[feedKey] = nowUtc;
                _streamHub.BroadcastPaused(
                    snapshot.FetchedAtUtc,
                    snapshot.DataChangedAtUtc,
                    nowUtc,
                    "Live rates feed expired; rates hidden until connection recovers.",
                    zoneId);
            }
            return;
        }

        if ((nowUtc - _streamHub.GetLastBroadcastUtc(zoneId)).TotalSeconds >= heartbeatInterval)
        {
            var isStale = ageSeconds > staleAfter || lastError is not null;
            _streamHub.BroadcastHeartbeat(snapshot.FetchedAtUtc, snapshot.DataChangedAtUtc, nowUtc, isStale, zoneId);
        }
    }
}

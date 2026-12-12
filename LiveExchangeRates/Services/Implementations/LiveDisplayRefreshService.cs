using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Services.Implementations;

/// <summary>
/// Periodically refreshes the singleton display snapshot on a fixed cadence so SQL Server
/// sees constant low load regardless of how many branch TVs or PWA clients are connected.
/// </summary>
public sealed class LiveDisplayRefreshService : BackgroundService
{
    private readonly ILiveDisplaySnapshotStore _store;
    private readonly LiveDisplayOptions _options;
    private readonly ILogger<LiveDisplayRefreshService> _logger;
    private readonly ILiveDisplayStreamHub? _streamHub;
    private readonly TimeProvider _timeProvider;
    private DateTime _lastPausedBroadcastUtc = DateTime.MinValue;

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

        await SafeRefreshAsync(stoppingToken);

        using var timer = new PeriodicTimer(interval);
        while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
        {
            await SafeRefreshAsync(stoppingToken);
        }
    }

    private async Task SafeRefreshAsync(CancellationToken stoppingToken)
    {
        try
        {
            var snapshot = await _store.RefreshAsync(stoppingToken);
            EmitStreamLiveness(snapshot);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error during live display refresh tick.");
            EmitStreamLiveness(_store.PeekSnapshot());
        }
    }

    private void EmitStreamLiveness(Models.Display.LiveDisplaySnapshot? snapshot)
    {
        if (_streamHub is null || _streamHub.ActiveSubscriberCount <= 0) return;

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var hardExpire = Math.Max(5, _options.HardExpireAfterSeconds);
        var staleAfter = Math.Max(3, _options.StaleAfterSeconds);
        var heartbeatInterval = Math.Clamp(_options.StreamHeartbeatSeconds, 3, Math.Max(4, hardExpire - 3));

        if (snapshot is null || snapshot.Envelope.Rates.Count == 0)
        {
            if ((nowUtc - _lastPausedBroadcastUtc).TotalSeconds >= 5)
            {
                _lastPausedBroadcastUtc = nowUtc;
                _streamHub.BroadcastPaused(null, null, nowUtc, "Live rates feed is initializing or unavailable.");
            }
            return;
        }

        var ageSeconds = Math.Max(0, (nowUtc - snapshot.FetchedAtUtc).TotalSeconds);
        if (ageSeconds > hardExpire)
        {
            if ((nowUtc - _lastPausedBroadcastUtc).TotalSeconds >= 5)
            {
                _lastPausedBroadcastUtc = nowUtc;
                _streamHub.BroadcastPaused(
                    snapshot.FetchedAtUtc,
                    snapshot.DataChangedAtUtc,
                    nowUtc,
                    "Live rates feed expired; rates hidden until connection recovers.");
            }
            return;
        }

        if ((nowUtc - _streamHub.LastBroadcastUtc).TotalSeconds >= heartbeatInterval)
        {
            var isStale = ageSeconds > staleAfter || _store.LastError is not null;
            _streamHub.BroadcastHeartbeat(snapshot.FetchedAtUtc, snapshot.DataChangedAtUtc, nowUtc, isStale);
        }
    }
}

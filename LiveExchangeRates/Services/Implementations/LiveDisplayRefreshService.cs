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

    public LiveDisplayRefreshService(
        ILiveDisplaySnapshotStore store,
        IOptions<LiveDisplayOptions> options,
        ILogger<LiveDisplayRefreshService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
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
            await _store.RefreshAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error during live display refresh tick.");
        }
    }
}

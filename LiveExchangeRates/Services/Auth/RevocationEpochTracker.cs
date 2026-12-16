using LiveExchangeRates.Repositories.Interfaces;

namespace LiveExchangeRates.Services.Auth;

/// <summary>
/// Tracks auth.RevocationEpoch across worker processes (5-second cache TTL) so revoked human sessions
/// and TV devices disconnect from SSE streams cleanly even across multiple app pool processes.
/// </summary>
public interface IRevocationEpochTracker
{
    long CachedEpoch { get; }
    Task<long> GetCurrentEpochAsync(CancellationToken cancellationToken = default);
    void NotifyLocalBump(long newEpoch);
}

public sealed class RevocationEpochTracker : IRevocationEpochTracker
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private long _cachedEpoch = 1;
    private long _lastCheckedTicks;

    public RevocationEpochTracker(IServiceScopeFactory scopeFactory, TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public long CachedEpoch => Interlocked.Read(ref _cachedEpoch);

    public async Task<long> GetCurrentEpochAsync(CancellationToken cancellationToken = default)
    {
        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        var lastTicks = Interlocked.Read(ref _lastCheckedTicks);
        if (lastTicks > 0 && TimeSpan.FromTicks(nowTicks - lastTicks) < TimeSpan.FromSeconds(5))
        {
            return Interlocked.Read(ref _cachedEpoch);
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            lastTicks = Interlocked.Read(ref _lastCheckedTicks);
            if (lastTicks > 0 && TimeSpan.FromTicks(nowTicks - lastTicks) < TimeSpan.FromSeconds(5))
            {
                return Interlocked.Read(ref _cachedEpoch);
            }

            await using var scope = _scopeFactory.CreateAsyncScope();
            var repo = scope.ServiceProvider.GetRequiredService<IAuthRepository>();
            var epoch = await repo.GetRevocationEpochAsync(cancellationToken);
            Interlocked.Exchange(ref _cachedEpoch, epoch);
            Interlocked.Exchange(ref _lastCheckedTicks, nowTicks);
            return epoch;
        }
        finally
        {
            _lock.Release();
        }
    }

    public void NotifyLocalBump(long newEpoch)
    {
        Interlocked.Exchange(ref _cachedEpoch, newEpoch);
        Interlocked.Exchange(ref _lastCheckedTicks, _timeProvider.GetUtcNow().UtcTicks);
    }
}

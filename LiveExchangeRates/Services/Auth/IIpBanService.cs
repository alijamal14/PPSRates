namespace LiveExchangeRates.Services.Auth;

public sealed record IpBanStatus(
    bool IsBanned,
    TimeSpan? RetryAfter,
    int FailedAttemptCount = 0,
    string? LastReason = null);

public sealed record IpBanListEntry(
    string ClientIp,
    int FailedAttemptCount,
    DateTime WindowStartedAt,
    DateTime? BannedUntil,
    string? LastReason,
    DateTime UpdatedAt,
    bool IsBanned,
    int? RetryAfterSeconds);

public interface IIpBanService
{
    Task<IpBanStatus> GetStatusAsync(string clientIp, CancellationToken cancellationToken = default);

    Task RecordFailedAttemptAsync(string clientIp, string? reason = null, CancellationToken cancellationToken = default);

    Task ClearFailuresAsync(string clientIp, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IpBanListEntry>> ListAsync(CancellationToken cancellationToken = default);
}

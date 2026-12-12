namespace LiveExchangeRates.Models.Display;

/// <summary>
/// Publicly approved FX rate item projected from GetLiveRates (excludes internal margin fields like COMMISSION).
/// </summary>
public sealed record DisplayRateItem(
    string Symbol,
    decimal Bid,
    decimal Ask,
    decimal BidPkr,
    decimal AskPkr,
    decimal TtRate,
    decimal High,
    decimal Low,
    decimal Open,
    decimal? Change,
    decimal? ChangePct);

/// <summary>
/// Public display API response envelope with explicit freshness timestamps.
/// </summary>
public sealed record DisplayRatesEnvelope(
    bool Success,
    bool Stale,
    DateTime FetchedAtUtc,
    DateTime DataChangedAtUtc,
    int RefreshIntervalSeconds,
    int MaxStaleSeconds,
    IReadOnlyList<DisplayRateItem> Rates,
    string? Message = null);

/// <summary>
/// Immutable in-memory snapshot atomically swapped by the background poller.
/// </summary>
public sealed record LiveDisplaySnapshot(
    DisplayRatesEnvelope Envelope,
    byte[] JsonBytes,
    string ETag,
    string PayloadHash,
    DateTime FetchedAtUtc,
    DateTime DataChangedAtUtc,
    string? LastError);

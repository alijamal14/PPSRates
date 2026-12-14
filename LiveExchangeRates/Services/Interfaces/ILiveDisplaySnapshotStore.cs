using LiveExchangeRates.Models.Display;

namespace LiveExchangeRates.Services.Interfaces;

/// <summary>
/// Thread-safe singleton store holding the latest pre-serialized live display rates snapshot.
/// </summary>
public interface ILiveDisplaySnapshotStore
{
    /// <summary>Returns the current snapshot, triggering a single-flight cold-start refresh if none exists.</summary>
    Task<LiveDisplaySnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the current snapshot without triggering I/O (used by health probes).</summary>
    LiveDisplaySnapshot? PeekSnapshot();

    /// <summary>Returns pre-serialized intraday tick history JSON from RAM (0 SQL queries).</summary>
    byte[]? PeekHistoryJsonBytes();

    /// <summary>Executes a single-flight SQL refresh and swaps the in-memory snapshot if successful.</summary>
    Task<LiveDisplaySnapshot?> RefreshAsync(CancellationToken cancellationToken = default);

    /// <summary>Latest error message observed during refresh, or null when the last refresh succeeded.</summary>
    string? LastError { get; }
}

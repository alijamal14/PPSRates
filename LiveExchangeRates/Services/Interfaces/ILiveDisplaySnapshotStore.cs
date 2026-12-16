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

    IReadOnlyList<ZoneInfo> PeekZones();

    DateTime? ZonesFetchedAtUtc { get; }

    Task<IReadOnlyList<ZoneInfo>> GetZonesAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ZoneInfo>> RefreshZonesAsync(CancellationToken cancellationToken = default);

    bool IsKnownZone(int zoneId);

    Task<LiveDisplaySnapshot?> GetZoneSnapshotAsync(int zoneId, CancellationToken cancellationToken = default);

    LiveDisplaySnapshot? PeekZoneSnapshot(int zoneId);

    byte[]? PeekZoneHistoryJsonBytes(int zoneId);

    string? GetZoneLastError(int zoneId);

    Task<LiveDisplaySnapshot?> RefreshZoneAsync(int zoneId, CancellationToken cancellationToken = default);
}

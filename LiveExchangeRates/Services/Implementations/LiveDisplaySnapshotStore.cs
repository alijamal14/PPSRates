using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Models.Display;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Services.Implementations;

/// <summary>
/// Singleton in-memory snapshot cache with per-feed single-flight SQL refresh (SemaphoreSlim) so concurrent
/// viewers never stampede SQL Server and stale errors never overwrite the last verified timestamp.
/// </summary>
public sealed class LiveDisplaySnapshotStore : ILiveDisplaySnapshotStore
{
    private sealed class FeedState
    {
        public SemaphoreSlim RefreshLock { get; } = new(1, 1);
        public Dictionary<string, Queue<(long TsMs, decimal Bid, decimal Ask)>> History { get; } = new(StringComparer.OrdinalIgnoreCase);
        public volatile LiveDisplaySnapshot? Current;
        public volatile byte[]? HistoryJsonBytes;
        public volatile string? LastError;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const int MaxHistoryPointsPerSymbol = 120;
    private const long IdleHistorySampleIntervalMs = 60_000;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly LiveDisplayOptions _options;
    private readonly LiveRatesDatabaseOptions _dbOptions;
    private readonly ILogger<LiveDisplaySnapshotStore> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ILiveDisplayStreamHub? _streamHub;

    private readonly FeedState _defaultFeed = new();
    private readonly ConcurrentDictionary<int, FeedState> _zoneFeeds = new();
    private readonly SemaphoreSlim _zonesLock = new(1, 1);
    private volatile IReadOnlyList<ZoneInfo> _zones = [];
    private long _zonesFetchedAtTicks;

    public LiveDisplaySnapshotStore(
        IServiceScopeFactory scopeFactory,
        IOptions<LiveDisplayOptions> options,
        ILogger<LiveDisplaySnapshotStore> logger,
        TimeProvider? timeProvider = null,
        ILiveDisplayStreamHub? streamHub = null,
        IOptions<LiveRatesDatabaseOptions>? dbOptions = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _streamHub = streamHub;
        _dbOptions = dbOptions?.Value ?? new LiveRatesDatabaseOptions();
    }

    public string? LastError => _defaultFeed.LastError;

    public LiveDisplaySnapshot? PeekSnapshot() => _defaultFeed.Current;

    public byte[]? PeekHistoryJsonBytes() => _defaultFeed.HistoryJsonBytes;

    public IReadOnlyList<ZoneInfo> PeekZones() => _zones;

    public DateTime? ZonesFetchedAtUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _zonesFetchedAtTicks);
            return ticks > 0 ? new DateTime(ticks, DateTimeKind.Utc) : null;
        }
    }

    public bool IsKnownZone(int zoneId)
    {
        if (zoneId <= 0) return false;
        var zones = _zones;
        for (var i = 0; i < zones.Count; i++)
        {
            if (zones[i].ZoneId == zoneId) return true;
        }
        return false;
    }

    public async Task<IReadOnlyList<ZoneInfo>> GetZonesAsync(CancellationToken cancellationToken = default)
    {
        var existing = _zones;
        if (existing.Count > 0)
        {
            return existing;
        }

        return await RefreshZonesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ZoneInfo>> RefreshZonesAsync(CancellationToken cancellationToken = default)
    {
        await _zonesLock.WaitAsync(cancellationToken);
        try
        {
            var timeoutSeconds = Math.Clamp(_options.RefreshTimeoutSeconds, 1, 30);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            await using var scope = _scopeFactory.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<ILiveRatesRepository>();
            var zones = await repository.GetZonesAsync(timeoutCts.Token);

            _zones = zones;
            Interlocked.Exchange(ref _zonesFetchedAtTicks, _timeProvider.GetUtcNow().UtcDateTime.Ticks);
            foreach (var zone in zones)
            {
                _zoneFeeds.GetOrAdd(zone.ZoneId, _ => new FeedState());
            }

            return zones;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Background refresh of GetZones failed; preserving previous zone list.");
            return _zones;
        }
        finally
        {
            _zonesLock.Release();
        }
    }

    public Task<LiveDisplaySnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
        GetFeedSnapshotAsync(_defaultFeed, zoneId: null, cancellationToken);

    public Task<LiveDisplaySnapshot?> RefreshAsync(CancellationToken cancellationToken = default) =>
        RefreshFeedAsync(_defaultFeed, zoneId: null, cancellationToken);

    public Task<LiveDisplaySnapshot?> GetZoneSnapshotAsync(int zoneId, CancellationToken cancellationToken = default) =>
        GetFeedSnapshotAsync(_zoneFeeds.GetOrAdd(zoneId, _ => new FeedState()), zoneId, cancellationToken);

    public LiveDisplaySnapshot? PeekZoneSnapshot(int zoneId) =>
        _zoneFeeds.TryGetValue(zoneId, out var state) ? state.Current : null;

    public byte[]? PeekZoneHistoryJsonBytes(int zoneId) =>
        _zoneFeeds.TryGetValue(zoneId, out var state) ? state.HistoryJsonBytes : null;

    public string? GetZoneLastError(int zoneId) =>
        _zoneFeeds.TryGetValue(zoneId, out var state) ? state.LastError : null;

    public Task<LiveDisplaySnapshot?> RefreshZoneAsync(int zoneId, CancellationToken cancellationToken = default) =>
        RefreshFeedAsync(_zoneFeeds.GetOrAdd(zoneId, _ => new FeedState()), zoneId, cancellationToken);

    private async Task<LiveDisplaySnapshot?> GetFeedSnapshotAsync(
        FeedState state,
        int? zoneId,
        CancellationToken cancellationToken)
    {
        var existing = state.Current;
        if (existing is not null)
        {
            return existing;
        }

        // Cold-start single-flight populate: do not let one caller's abort cancel a shared refresh.
        return await RefreshFeedAsync(state, zoneId, CancellationToken.None);
    }

    private async Task<LiveDisplaySnapshot?> RefreshFeedAsync(
        FeedState state,
        int? zoneId,
        CancellationToken cancellationToken)
    {
        await state.RefreshLock.WaitAsync(cancellationToken);
        try
        {
            var timeoutSeconds = Math.Clamp(_options.RefreshTimeoutSeconds, 1, 30);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            await using var scope = _scopeFactory.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<ILiveRatesRepository>();

            IReadOnlyList<IReadOnlyDictionary<string, object?>> rawRows;
            if (zoneId.HasValue)
            {
                rawRows = await repository.GetLiveRatesByZoneAsync(zoneId.Value, timeoutCts.Token);
            }
            else if (_dbOptions.UseZoneRatesForDefaultDisplay && _dbOptions.DefaultZoneId > 0)
            {
                rawRows = await repository.GetLiveRatesByZoneAsync(_dbOptions.DefaultZoneId, timeoutCts.Token);
            }
            else
            {
                rawRows = await repository.GetLiveRatesAsync(parameters: null, timeoutCts.Token);
            }

            var items = ParseDisplayRates(rawRows);
            if (items.Count == 0)
            {
                state.LastError = "Stored procedure returned zero rate rows.";
                _logger.LogWarning(
                    "Live rates SP for {FeedLabel} returned zero displayable rows; preserving previous snapshot.",
                    zoneId.HasValue ? $"zone {zoneId.Value}" : "default");
                return state.Current;
            }

            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            var ratesJson = JsonSerializer.SerializeToUtf8Bytes(items, JsonOptions);
            var payloadHash = Convert.ToHexStringLower(SHA256.HashData(ratesJson))[..16];

            var previous = state.Current;
            var changed = previous is null || previous.PayloadHash != payloadHash;
            var dataChangedAtUtc = !changed && previous is not null
                ? previous.DataChangedAtUtc
                : nowUtc;

            var envelope = new DisplayRatesEnvelope(
                Success: true,
                Stale: false,
                FetchedAtUtc: nowUtc,
                DataChangedAtUtc: dataChangedAtUtc,
                RefreshIntervalSeconds: Math.Max(1, _options.RefreshIntervalSeconds),
                MaxStaleSeconds: Math.Max(5, _options.HardExpireAfterSeconds),
                Rates: items);

            var envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
            // Include the verified SQL fetch second in ETag so CDN/browser 304 REVALIDATED never
            // re-serves an older body's fetchedAtUtc when market prices are unchanged (e.g. weekends).
            var fetchedEpochSec = new DateTimeOffset(nowUtc, TimeSpan.Zero).ToUnixTimeSeconds();
            var etag = $"\"{payloadHash}-{fetchedEpochSec}\"";

            var next = new LiveDisplaySnapshot(
                Envelope: envelope,
                JsonBytes: envelopeBytes,
                ETag: etag,
                PayloadHash: payloadHash,
                FetchedAtUtc: nowUtc,
                DataChangedAtUtc: dataChangedAtUtc,
                LastError: null);

            state.Current = next;
            state.LastError = null;
            RecordHistoryPoints(state, items, nowUtc);
            if (changed)
            {
                _streamHub?.BroadcastRates(next, zoneId);
            }
            return next;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            state.LastError = ex.Message;
            _logger.LogError(
                ex,
                "Background refresh of {FeedLabel} failed; previous FetchedAtUtc preserved.",
                zoneId.HasValue ? $"zone {zoneId.Value}" : "default");
            return state.Current;
        }
        finally
        {
            state.RefreshLock.Release();
        }
    }

    private static void RecordHistoryPoints(FeedState state, IReadOnlyList<DisplayRateItem> items, DateTime nowUtc)
    {
        var tsMs = new DateTimeOffset(nowUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var updated = false;

        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Symbol)) continue;
            var bid = item.BidPkr > 0m ? item.BidPkr : item.Bid;
            var ask = item.AskPkr > 0m ? item.AskPkr : item.Ask;
            if (bid <= 0m && ask <= 0m) continue;

            if (!state.History.TryGetValue(item.Symbol, out var q))
            {
                q = new Queue<(long TsMs, decimal Bid, decimal Ask)>(MaxHistoryPointsPerSymbol + 1);
                state.History[item.Symbol] = q;
            }

            var shouldAppend = q.Count == 0;
            if (!shouldAppend)
            {
                (long TsMs, decimal Bid, decimal Ask) last = default;
                foreach (var entry in q) last = entry;
                if (last.Bid != bid || last.Ask != ask || (tsMs - last.TsMs) >= IdleHistorySampleIntervalMs)
                {
                    shouldAppend = true;
                }
            }

            if (shouldAppend)
            {
                q.Enqueue((tsMs, bid, ask));
                while (q.Count > MaxHistoryPointsPerSymbol)
                {
                    q.Dequeue();
                }
                updated = true;
            }
        }

        if (!updated && state.HistoryJsonBytes is not null) return;

        var points = new Dictionary<string, object[][]>(state.History.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in state.History)
        {
            var arr = new object[kv.Value.Count][];
            var idx = 0;
            foreach (var pt in kv.Value)
            {
                arr[idx++] = [pt.TsMs, pt.Bid, pt.Ask];
            }
            points[kv.Key] = arr;
        }

        var payload = new
        {
            success = true,
            updatedAtUtc = nowUtc,
            maxPoints = MaxHistoryPointsPerSymbol,
            points,
        };
        state.HistoryJsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
    }

    /// <summary>
    /// Parses either the single-row JSON payload (<c>JsonLiveRates</c>) or multi-row tabular output
    /// into a strictly allowlisted <see cref="DisplayRateItem"/> list (excluding internal fields like COMMISSION).
    /// </summary>
    public static IReadOnlyList<DisplayRateItem> ParseDisplayRates(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rawRows)
    {
        if (rawRows.Count == 0)
        {
            return [];
        }

        // Case 1: GetLiveRates returns a single row with a JSON string column (e.g. JsonLiveRates).
        if (rawRows.Count == 1 && rawRows[0].Count == 1)
        {
            var onlyValue = rawRows[0].Values.FirstOrDefault()?.ToString();
            if (!string.IsNullOrWhiteSpace(onlyValue) && onlyValue.TrimStart().StartsWith('['))
            {
                return ParseJsonArray(onlyValue);
            }
        }

        foreach (var row in rawRows)
        {
            foreach (var (key, value) in row)
            {
                if (key.Contains("Json", StringComparison.OrdinalIgnoreCase) &&
                    value is string s &&
                    s.TrimStart().StartsWith('['))
                {
                    return ParseJsonArray(s);
                }
            }
        }

        // Case 2: Fallback if SP ever returns tabular rows directly.
        var list = new List<DisplayRateItem>(rawRows.Count);
        foreach (var row in rawRows)
        {
            var symbol = GetString(row, "SYMBOL", "Currency", "Code")?.Trim();
            if (string.IsNullOrWhiteSpace(symbol)) continue;

            var bid = GetDecimal(row, "BID", "Buy", "BuyRate");
            var ask = GetDecimal(row, "ASK", "Sell", "SellRate");
            var bidPkr = GetDecimal(row, "BID PKR", "BidPkr");
            var askPkr = GetDecimal(row, "ASK PKR", "AskPkr");
            var ttRate = GetDecimal(row, "TT RATE", "TtRate");
            var high = GetDecimal(row, "HIGH");
            var low = GetDecimal(row, "LOW");
            var open = GetDecimal(row, "OPEN");

            list.Add(BuildItem(symbol, bid, ask, bidPkr, askPkr, ttRate, high, low, open));
        }

        return list;
    }

    private static IReadOnlyList<DisplayRateItem> ParseJsonArray(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<DisplayRateItem>(doc.RootElement.GetArrayLength());
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;

            var symbol = ReadJsonString(el, "SYMBOL")?.Trim();
            if (string.IsNullOrWhiteSpace(symbol)) continue;

            var bid = ReadJsonDecimal(el, "BID");
            var ask = ReadJsonDecimal(el, "ASK");
            var bidPkr = ReadJsonDecimal(el, "BID PKR");
            var askPkr = ReadJsonDecimal(el, "ASK PKR");
            var ttRate = ReadJsonDecimal(el, "TT RATE");
            var high = ReadJsonDecimal(el, "HIGH");
            var low = ReadJsonDecimal(el, "LOW");
            var open = ReadJsonDecimal(el, "OPEN");

            list.Add(BuildItem(symbol, bid, ask, bidPkr, askPkr, ttRate, high, low, open));
        }

        return list;
    }

    private static DisplayRateItem BuildItem(
        string symbol,
        decimal bid,
        decimal ask,
        decimal bidPkr,
        decimal askPkr,
        decimal ttRate,
        decimal high,
        decimal low,
        decimal open)
    {
        var effectiveBidPkr = bidPkr > 0 ? bidPkr : bid;
        var effectiveAskPkr = askPkr > 0 ? askPkr : ask;

        decimal? change = null;
        decimal? changePct = null;
        // HIGH, LOW, and OPEN share the same quote scale as BID/ASK.
        var reference = bid > 0 ? bid : ask;
        if (open > 0 && reference > 0)
        {
            change = Math.Round(reference - open, 6);
            changePct = Math.Round((reference - open) / open * 100m, 4);
        }

        return new DisplayRateItem(
            Symbol: symbol.ToUpperInvariant(),
            Bid: bid,
            Ask: ask,
            BidPkr: effectiveBidPkr,
            AskPkr: effectiveAskPkr,
            TtRate: ttRate,
            High: high,
            Low: low,
            Open: open,
            Change: change,
            ChangePct: changePct);
    }

    private static string? ReadJsonString(JsonElement el, string name)
    {
        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString()
                    : prop.Value.ToString();
            }
        }
        return null;
    }

    private static decimal ReadJsonDecimal(JsonElement el, string name)
    {
        foreach (var prop in el.EnumerateObject())
        {
            if (!prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDecimal(out var num))
            {
                return num;
            }
            if (prop.Value.ValueKind == JsonValueKind.String &&
                decimal.TryParse(prop.Value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }
        return 0m;
    }

    private static string? GetString(IReadOnlyDictionary<string, object?> row, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (row.TryGetValue(k, out var val) && val is not null)
            {
                return Convert.ToString(val, CultureInfo.InvariantCulture);
            }
        }
        return null;
    }

    private static decimal GetDecimal(IReadOnlyDictionary<string, object?> row, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (!row.TryGetValue(k, out var val) || val is null) continue;
            if (val is decimal d) return d;
            if (decimal.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }
        return 0m;
    }
}

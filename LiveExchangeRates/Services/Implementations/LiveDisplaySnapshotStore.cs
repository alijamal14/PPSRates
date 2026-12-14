using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Models.Display;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Services.Implementations;

/// <summary>
/// Singleton in-memory snapshot cache with single-flight SQL refresh (SemaphoreSlim) so concurrent
/// viewers never stampede SQL Server and stale errors never overwrite the last verified timestamp.
/// </summary>
public sealed class LiveDisplaySnapshotStore : ILiveDisplaySnapshotStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const int MaxHistoryPointsPerSymbol = 120;
    private const long IdleHistorySampleIntervalMs = 60_000;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly LiveDisplayOptions _options;
    private readonly ILogger<LiveDisplaySnapshotStore> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ILiveDisplayStreamHub? _streamHub;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly Dictionary<string, Queue<(long TsMs, decimal Bid, decimal Ask)>> _history = new(StringComparer.OrdinalIgnoreCase);

    private volatile LiveDisplaySnapshot? _current;
    private volatile byte[]? _historyJsonBytes;
    private volatile string? _lastError;

    public LiveDisplaySnapshotStore(
        IServiceScopeFactory scopeFactory,
        IOptions<LiveDisplayOptions> options,
        ILogger<LiveDisplaySnapshotStore> logger,
        TimeProvider? timeProvider = null,
        ILiveDisplayStreamHub? streamHub = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _streamHub = streamHub;
    }

    public string? LastError => _lastError;

    public LiveDisplaySnapshot? PeekSnapshot() => _current;

    public byte[]? PeekHistoryJsonBytes() => _historyJsonBytes;

    public async Task<LiveDisplaySnapshot?> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var existing = _current;
        if (existing is not null)
        {
            return existing;
        }

        // Cold-start single-flight populate: do not let one caller's abort cancel a shared refresh.
        return await RefreshAsync(CancellationToken.None);
    }

    public async Task<LiveDisplaySnapshot?> RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            var timeoutSeconds = Math.Clamp(_options.RefreshTimeoutSeconds, 1, 30);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            await using var scope = _scopeFactory.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<ILiveRatesRepository>();

            var rawRows = await repository.GetLiveRatesAsync(parameters: null, timeoutCts.Token);
            var items = ParseDisplayRates(rawRows);
            if (items.Count == 0)
            {
                _lastError = "Stored procedure returned zero rate rows.";
                _logger.LogWarning("GetLiveRates returned zero displayable rows; preserving previous snapshot.");
                return _current;
            }

            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            var ratesJson = JsonSerializer.SerializeToUtf8Bytes(items, JsonOptions);
            var payloadHash = Convert.ToHexStringLower(SHA256.HashData(ratesJson))[..16];

            var previous = _current;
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

            _current = next;
            _lastError = null;
            RecordHistoryPoints(items, nowUtc);
            if (changed)
            {
                _streamHub?.BroadcastRates(next);
            }
            return next;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _logger.LogError(ex, "Background refresh of GetLiveRates failed; previous FetchedAtUtc preserved.");
            return _current;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private void RecordHistoryPoints(IReadOnlyList<DisplayRateItem> items, DateTime nowUtc)
    {
        var tsMs = new DateTimeOffset(nowUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var updated = false;

        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Symbol)) continue;
            var bid = item.BidPkr > 0m ? item.BidPkr : item.Bid;
            var ask = item.AskPkr > 0m ? item.AskPkr : item.Ask;
            if (bid <= 0m && ask <= 0m) continue;

            if (!_history.TryGetValue(item.Symbol, out var q))
            {
                q = new Queue<(long TsMs, decimal Bid, decimal Ask)>(MaxHistoryPointsPerSymbol + 1);
                _history[item.Symbol] = q;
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

        if (!updated && _historyJsonBytes is not null) return;

        var points = new Dictionary<string, object[][]>(_history.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _history)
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
        _historyJsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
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

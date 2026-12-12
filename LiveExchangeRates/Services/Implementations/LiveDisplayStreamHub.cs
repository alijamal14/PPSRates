using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Models.Display;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Services.Implementations;

/// <summary>
/// Zero-dependency, bounded-channel SSE broadcaster for /api/v1/LiveRates/display/stream.
/// Formats each SSE frame once per broadcast and pushes it to all connected branch TVs without
/// blocking on slow consumers.
/// </summary>
public sealed class LiveDisplayStreamHub : ILiveDisplayStreamHub
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly LiveDisplayOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<Guid, Channel<string>> _subscribers = new();
    private int _activeCount;
    private long _lastBroadcastTicks;

    public LiveDisplayStreamHub(
        IOptions<LiveDisplayOptions> options,
        TimeProvider? timeProvider = null)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int ActiveSubscriberCount => Volatile.Read(ref _activeCount);

    public DateTime LastBroadcastUtc =>
        new(Volatile.Read(ref _lastBroadcastTicks), DateTimeKind.Utc);

    public bool TrySubscribe(out Guid subscriberId, out ChannelReader<string> reader)
    {
        var max = Math.Clamp(_options.MaxStreamSubscribers, 1, 5000);
        while (true)
        {
            var current = Volatile.Read(ref _activeCount);
            if (current >= max)
            {
                subscriberId = Guid.Empty;
                reader = default!;
                return false;
            }

            if (Interlocked.CompareExchange(ref _activeCount, current + 1, current) == current)
            {
                break;
            }
        }

        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(4)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        subscriberId = Guid.NewGuid();
        _subscribers[subscriberId] = channel;
        reader = channel.Reader;
        return true;
    }

    public void Unsubscribe(Guid subscriberId)
    {
        if (subscriberId == Guid.Empty) return;
        if (_subscribers.TryRemove(subscriberId, out var channel))
        {
            channel.Writer.TryComplete();
            Interlocked.Decrement(ref _activeCount);
        }
    }

    public void BroadcastRates(LiveDisplaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var json = Encoding.UTF8.GetString(snapshot.JsonBytes);
        BroadcastFrame(FormatEvent("rates", json));
    }

    public void BroadcastHeartbeat(
        DateTime fetchedAtUtc,
        DateTime dataChangedAtUtc,
        DateTime serverTimeUtc,
        bool stale)
    {
        var json = JsonSerializer.Serialize(new
        {
            fetchedAtUtc,
            dataChangedAtUtc,
            serverTimeUtc,
            stale
        }, JsonOptions);
        BroadcastFrame(FormatEvent("heartbeat", json));
    }

    public void BroadcastPaused(
        DateTime? fetchedAtUtc,
        DateTime? dataChangedAtUtc,
        DateTime serverTimeUtc,
        string message)
    {
        var json = JsonSerializer.Serialize(new
        {
            fetchedAtUtc,
            dataChangedAtUtc,
            serverTimeUtc,
            message
        }, JsonOptions);
        BroadcastFrame(FormatEvent("paused", json));
    }

    public int BroadcastConfigChanged(string revision, string updatedAtUtc)
    {
        var json = JsonSerializer.Serialize(new
        {
            revision,
            updatedAtUtc
        }, JsonOptions);
        return BroadcastFrame(FormatEvent("config", json));
    }

    public static string FormatEvent(string eventName, string jsonData) =>
        $"event: {eventName}\ndata: {jsonData}\n\n";

    private int BroadcastFrame(string frame)
    {
        Volatile.Write(ref _lastBroadcastTicks, _timeProvider.GetUtcNow().UtcDateTime.Ticks);
        var delivered = 0;
        foreach (var (_, channel) in _subscribers)
        {
            if (channel.Writer.TryWrite(frame))
            {
                delivered++;
            }
        }
        return delivered;
    }
}

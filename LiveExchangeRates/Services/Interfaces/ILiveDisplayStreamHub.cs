using System.Threading.Channels;
using LiveExchangeRates.Models.Display;

namespace LiveExchangeRates.Services.Interfaces;

/// <summary>
/// Thread-safe singleton broadcaster for Server-Sent Events (SSE) display subscribers.
/// Enforces a hard subscriber cap so surge traffic gracefully falls back to CDN-cached HTTP GET.
/// </summary>
public interface ILiveDisplayStreamHub
{
    int ActiveSubscriberCount { get; }

    DateTime LastBroadcastUtc { get; }

    int GetSubscriberCount(int? zoneId);

    DateTime GetLastBroadcastUtc(int? zoneId);

    bool TrySubscribe(out Guid subscriberId, out ChannelReader<string> reader);

    bool TrySubscribe(int? zoneId, out Guid subscriberId, out ChannelReader<string> reader);

    void Unsubscribe(Guid subscriberId);

    void BroadcastRates(LiveDisplaySnapshot snapshot, int? zoneId = null);

    void BroadcastHeartbeat(DateTime fetchedAtUtc, DateTime dataChangedAtUtc, DateTime serverTimeUtc, bool stale, int? zoneId = null);

    void BroadcastPaused(DateTime? fetchedAtUtc, DateTime? dataChangedAtUtc, DateTime serverTimeUtc, string message, int? zoneId = null);

    int BroadcastConfigChanged(string revision, string updatedAtUtc);
}

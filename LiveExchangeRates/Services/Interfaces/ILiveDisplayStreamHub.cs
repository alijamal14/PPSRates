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

    bool TrySubscribe(out Guid subscriberId, out ChannelReader<string> reader);

    void Unsubscribe(Guid subscriberId);

    void BroadcastRates(LiveDisplaySnapshot snapshot);

    void BroadcastHeartbeat(DateTime fetchedAtUtc, DateTime dataChangedAtUtc, DateTime serverTimeUtc, bool stale);

    void BroadcastPaused(DateTime? fetchedAtUtc, DateTime? dataChangedAtUtc, DateTime serverTimeUtc, string message);

    int BroadcastConfigChanged(string revision, string updatedAtUtc);
}

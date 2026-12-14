using System.Text.Json;
using LiveExchangeRates.Controllers;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Models.Display;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Implementations;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LiveExchangeRates.Tests;

public sealed class LiveDisplayTests
{
    private const string SampleJsonLiveRates =
        """[{"SYMBOL":"PKR","BID":"276.170900","ASK":"277.010000","BID PKR":"276.170900","ASK PKR":"277.010000","TT RATE":"277.250000","HIGH":"276.180000","LOW":"275.960000","OPEN":"275.960000","COMMISSION":99.50},{"SYMBOL":"EUR ","BID":"1.084450","ASK":"1.084480","BID PKR":"299.500000","ASK PKR":"301.250000","TT RATE":"302.100000","HIGH":"1.084530","LOW":"1.076030","OPEN":"1.076310","COMMISSION":42.0}]""";

    [Fact]
    public void ParseDisplayRates_TrimsSymbols_ComputesChange_AndExcludesCommission()
    {
        IReadOnlyList<IReadOnlyDictionary<string, object?>> raw =
        [
            new Dictionary<string, object?> { ["JsonLiveRates"] = SampleJsonLiveRates }
        ];

        var items = LiveDisplaySnapshotStore.ParseDisplayRates(raw);

        Assert.Equal(2, items.Count);
        Assert.Equal("PKR", items[0].Symbol);
        Assert.Equal(276.170900m, items[0].Bid);
        Assert.Equal(277.010000m, items[0].Ask);
        Assert.Equal(276.170900m, items[0].BidPkr);
        Assert.Equal(277.010000m, items[0].AskPkr);
        Assert.Equal(277.250000m, items[0].TtRate);
        Assert.Equal(0.210900m, items[0].Change);
        Assert.NotNull(items[0].ChangePct);

        Assert.Equal("EUR", items[1].Symbol); // trimmed trailing space
        Assert.Equal(299.500000m, items[1].BidPkr);
        Assert.Equal(301.250000m, items[1].AskPkr);
        Assert.Equal(302.100000m, items[1].TtRate);
        var serialized = JsonSerializer.Serialize(items);
        Assert.DoesNotContain("COMMISSION", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SnapshotStore_PreservesFetchedAtUtc_WhenSqlRefreshFails()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero));
        var repo = new FlakyLiveRatesRepository(SampleJsonLiveRates);
        var store = CreateStore(repo, clock);

        var first = await store.RefreshAsync();
        Assert.NotNull(first);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, first.FetchedAtUtc);
        Assert.Null(store.LastError);

        // Advance clock and simulate SQL outage
        clock.Advance(TimeSpan.FromSeconds(8));
        repo.ShouldThrow = true;

        var afterError = await store.RefreshAsync();
        Assert.NotNull(afterError);
        Assert.Equal(first.FetchedAtUtc, afterError.FetchedAtUtc); // NEVER lies about freshness
        Assert.NotNull(store.LastError);
    }

    [Fact]
    public async Task SnapshotStore_AdvancesETag_WhenFetchedAtAdvancesOnUnchangedRates()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 5, 0, 0, TimeSpan.Zero));
        var repo = new FlakyLiveRatesRepository(SampleJsonLiveRates);
        var store = CreateStore(repo, clock);

        var first = await store.RefreshAsync();
        Assert.NotNull(first);

        clock.Advance(TimeSpan.FromSeconds(4));
        var second = await store.RefreshAsync();
        Assert.NotNull(second);

        Assert.Equal(first.PayloadHash, second.PayloadHash);
        Assert.Equal(first.DataChangedAtUtc, second.DataChangedAtUtc);
        Assert.NotEqual(first.FetchedAtUtc, second.FetchedAtUtc);
        Assert.NotEqual(first.ETag, second.ETag); // prevents CDN 304 from pinning an old fetchedAtUtc
    }

    [Fact]
    public async Task LiveDisplayController_ReturnsCached200_304OnEtag_StaticCors_AndFailsClosed503WhenExpired()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero));
        var repo = new FlakyLiveRatesRepository(SampleJsonLiveRates);
        var options = Options.Create(new LiveDisplayOptions
        {
            RefreshIntervalSeconds = 2,
            StaleAfterSeconds = 10,
            HardExpireAfterSeconds = 15,
            EdgeCacheSeconds = 2,
            AllowedOrigin = "https://pakistancurrency.com"
        });
        var store = CreateStore(repo, clock, options);
        await store.RefreshAsync();

        var env = new FakeHostEnvironment(Environments.Production);
        var controller = new LiveDisplayController(store, options, env, clock)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        // Arbitrary query params must be ignored (no SQL call at all)
        controller.HttpContext.Request.QueryString = new QueryString("?bust=123&evil=1");
        var res1 = await controller.GetDisplayRates(CancellationToken.None);
        var fileResult = Assert.IsType<FileContentResult>(res1);
        Assert.Equal("application/json; charset=utf-8", fileResult.ContentType);
        Assert.Equal("https://pakistancurrency.com", controller.Response.Headers.AccessControlAllowOrigin.ToString());
        Assert.DoesNotContain("Origin", controller.Response.Headers.Vary.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, repo.CallCount); // still only the background refresh

        var etag = controller.Response.Headers.ETag.ToString();
        Assert.False(string.IsNullOrWhiteSpace(etag));

        // Conditional request returns 304 Not Modified
        var controller304 = new LiveDisplayController(store, options, env, clock)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller304.HttpContext.Request.Headers.IfNoneMatch = etag;
        var res304 = await controller304.GetDisplayRates(CancellationToken.None);
        var status304 = Assert.IsType<StatusCodeResult>(res304);
        Assert.Equal(StatusCodes.Status304NotModified, status304.StatusCode);

        // Advance past HardExpireAfterSeconds (15s) -> MUST fail closed with 503 and empty rates
        clock.Advance(TimeSpan.FromSeconds(16));
        var controller503 = new LiveDisplayController(store, options, env, clock)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var res503 = await controller503.GetDisplayRates(CancellationToken.None);
        var obj503 = Assert.IsType<ObjectResult>(res503);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, obj503.StatusCode);
        var env503 = Assert.IsType<DisplayRatesEnvelope>(obj503.Value);
        Assert.False(env503.Success);
        Assert.True(env503.Stale);
        Assert.Empty(env503.Rates);
        Assert.Equal("no-store", controller503.Response.Headers.CacheControl.ToString());
        Assert.Equal("https://pakistancurrency.com", controller503.Response.Headers.AccessControlAllowOrigin.ToString());
    }

    [Fact]
    public async Task StreamHub_EnforcesCap_AndBroadcastsConfigAndRates()
    {
        var opts = Options.Create(new LiveDisplayOptions { MaxStreamSubscribers = 2 });
        var hub = new LiveDisplayStreamHub(opts);

        Assert.True(hub.TrySubscribe(out var id1, out var reader1));
        Assert.True(hub.TrySubscribe(out var id2, out var reader2));
        Assert.Equal(2, hub.ActiveSubscriberCount);

        // Third subscriber must be rejected so overflow falls back to HTTP CDN polling
        Assert.False(hub.TrySubscribe(out var id3, out _));
        Assert.Equal(Guid.Empty, id3);

        var notified = hub.BroadcastConfigChanged("r2-abc123", "2026-12-13T00:00:00Z");
        Assert.Equal(2, notified);

        var frame1 = await reader1.ReadAsync(CancellationToken.None);
        var frame2 = await reader2.ReadAsync(CancellationToken.None);
        Assert.Contains("event: config\n", frame1);
        Assert.Contains("r2-abc123", frame1);
        Assert.Equal(frame1, frame2);

        hub.Unsubscribe(id1);
        Assert.Equal(1, hub.ActiveSubscriberCount);
        Assert.True(hub.TrySubscribe(out var id4, out _));
        hub.Unsubscribe(id2);
        hub.Unsubscribe(id4);
        Assert.Equal(0, hub.ActiveSubscriberCount);
    }

    [Fact]
    public async Task SnapshotStore_BroadcastsRatesOnlyWhenPayloadChanges()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero));
        var opts = Options.Create(new LiveDisplayOptions());
        var hub = new LiveDisplayStreamHub(opts, clock);
        Assert.True(hub.TrySubscribe(out var subId, out var reader));

        var repo = new MutableLiveRatesRepository(SampleJsonLiveRates);
        var store = CreateStore(repo, clock, opts, hub);

        // First refresh broadcasts initial rates
        await store.RefreshAsync();
        Assert.True(reader.TryRead(out var firstFrame));
        Assert.Contains("event: rates\n", firstFrame);

        // Identical second refresh must NOT re-broadcast full rates JSON
        clock.Advance(TimeSpan.FromSeconds(2));
        await store.RefreshAsync();
        Assert.False(reader.TryRead(out _));

        // Changed price MUST broadcast immediately
        repo.CurrentJson = SampleJsonLiveRates.Replace("276.170900", "276.550000");
        clock.Advance(TimeSpan.FromSeconds(2));
        await store.RefreshAsync();
        Assert.True(reader.TryRead(out var changedFrame));
        Assert.Contains("276.55", changedFrame);

        hub.Unsubscribe(subId);
    }

    [Fact]
    public async Task ConfigPing_RequiresExactSecret_AndNotifiesSubscribers()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero));
        var opts = Options.Create(new LiveDisplayOptions { ConfigNotifyKey = "super-secret-key-123" });
        var hub = new LiveDisplayStreamHub(opts, clock);
        Assert.True(hub.TrySubscribe(out var subId, out var reader));

        var repo = new FlakyLiveRatesRepository(SampleJsonLiveRates);
        var store = CreateStore(repo, clock, opts, hub);
        var env = new FakeHostEnvironment("Production");

        // Missing key -> 401 Unauthorized
        var badCtrl = new LiveDisplayController(store, opts, env, clock, hub)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var res401 = badCtrl.NotifyConfigChanged(new LiveDisplayController.ConfigPingPayload("r2-1", null));
        Assert.IsType<UnauthorizedObjectResult>(res401);
        Assert.False(reader.TryRead(out _));

        // Valid key -> 200 OK & broadcasts event: config
        var okCtrl = new LiveDisplayController(store, opts, env, clock, hub)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        okCtrl.HttpContext.Request.Headers["X-Config-Notify-Key"] = "super-secret-key-123";
        var res200 = okCtrl.NotifyConfigChanged(new LiveDisplayController.ConfigPingPayload("r2-live99", "2026-12-13T00:05:00Z"));
        Assert.IsType<OkObjectResult>(res200);
        var frame = await reader.ReadAsync(CancellationToken.None);
        Assert.Contains("event: config\n", frame);
        Assert.Contains("r2-live99", frame);

        hub.Unsubscribe(subId);
    }

    [Fact]
    public async Task SnapshotStore_RecordsHistoryRingBuffer_AndServesHistoryEndpoint()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero));
        var opts = Options.Create(new LiveDisplayOptions());
        var repo = new MutableLiveRatesRepository(SampleJsonLiveRates);
        var store = CreateStore(repo, clock, opts);

        // Initial snapshot records point 1
        await store.RefreshAsync();
        // Identical refresh 2s later must NOT add duplicate point
        clock.Advance(TimeSpan.FromSeconds(2));
        await store.RefreshAsync();
        // Changed price adds point 2
        repo.CurrentJson = SampleJsonLiveRates.Replace("276.170900", "276.420000");
        clock.Advance(TimeSpan.FromSeconds(2));
        await store.RefreshAsync();
        // Idle refresh 65s later adds heartbeat timeline point 3
        clock.Advance(TimeSpan.FromSeconds(65));
        await store.RefreshAsync();

        var env = new FakeHostEnvironment("Production");
        var ctrl = new LiveDisplayController(store, opts, env, clock)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var result = await ctrl.GetDisplayHistory(CancellationToken.None);
        var fileRes = Assert.IsType<FileContentResult>(result);
        using var doc = System.Text.Json.JsonDocument.Parse(fileRes.FileContents);
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        var pkrPts = doc.RootElement.GetProperty("points").GetProperty("PKR");
        Assert.Equal(3, pkrPts.GetArrayLength());
        Assert.Equal(276.420000m, pkrPts[1][1].GetDecimal());
    }

    private static LiveDisplaySnapshotStore CreateStore(
        ILiveRatesRepository repo,
        TimeProvider clock,
        IOptions<LiveDisplayOptions>? options = null,
        ILiveDisplayStreamHub? streamHub = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => repo);
        var provider = services.BuildServiceProvider();
        return new LiveDisplaySnapshotStore(
            provider.GetRequiredService<IServiceScopeFactory>(),
            options ?? Options.Create(new LiveDisplayOptions()),
            NullLogger<LiveDisplaySnapshotStore>.Instance,
            clock,
            streamHub);
    }

    private sealed class MutableLiveRatesRepository(string json) : ILiveRatesRepository
    {
        public string CurrentJson { get; set; } = json;

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesAsync(
            IReadOnlyDictionary<string, string?>? parameters = null,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<IReadOnlyDictionary<string, object?>> data =
            [
                new Dictionary<string, object?> { ["JsonLiveRates"] = CurrentJson }
            ];
            return Task.FromResult(data);
        }
    }

    private sealed class FlakyLiveRatesRepository(string json) : ILiveRatesRepository
    {
        public bool ShouldThrow { get; set; }
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesAsync(
            IReadOnlyDictionary<string, string?>? parameters = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (ShouldThrow)
            {
                throw new InvalidOperationException("Simulated SQL outage");
            }

            IReadOnlyList<IReadOnlyDictionary<string, object?>> data =
            [
                new Dictionary<string, object?> { ["JsonLiveRates"] = json }
            ];
            return Task.FromResult(data);
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class FakeHostEnvironment(string envName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = envName;
        public string ApplicationName { get; set; } = "LiveExchangeRates";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

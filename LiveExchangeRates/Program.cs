using System.Net;
using System.Threading.RateLimiting;
using LiveExchangeRates.Middleware;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Repositories.Implementations;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using LiveExchangeRates.Services.Implementations;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// Configuration
builder.Services.Configure<LiveRatesDatabaseOptions>(
    builder.Configuration.GetSection(LiveRatesDatabaseOptions.SectionName));
builder.Services.Configure<LiveDisplayOptions>(
    builder.Configuration.GetSection(LiveDisplayOptions.SectionName));

var displayOptions = builder.Configuration
    .GetSection(LiveDisplayOptions.SectionName)
    .Get<LiveDisplayOptions>() ?? new LiveDisplayOptions();

// Reverse proxy / Cloudflare Tunnel forwarded headers (trust loopback only)
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    options.KnownProxies.Add(IPAddress.Loopback);
    options.KnownProxies.Add(IPAddress.IPv6Loopback);
});

// Rate limiting (keyed on CF-Connecting-IP when behind Cloudflare, else RemoteIpAddress)
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("LiveDisplayPolicy", context =>
    {
        var ip = context.Request.Headers["CF-Connecting-IP"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(ip))
        {
            ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        }

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: ip,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(30, displayOptions.RateLimitPerMinute),
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

// Presentation layer (MVC Controllers + OpenAPI)
builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options =>
    {
        options.InvalidModelStateResponseFactory = context =>
        {
            var firstError = context.ModelState.Values
                .SelectMany(v => v.Errors)
                .Select(e => string.IsNullOrWhiteSpace(e.ErrorMessage) ? e.Exception?.Message : e.ErrorMessage)
                .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m))
                ?? "The request payload is invalid.";
            return new BadRequestObjectResult(new
            {
                ok = false,
                code = "VALIDATION_ERROR",
                error = firstError
            });
        };
    });
builder.Services.AddOpenApi();

// Data layer (Repository Pattern)
builder.Services.AddSingleton<ISqlConnectionFactory, SqlConnectionFactory>();
builder.Services.AddScoped<ILiveRatesRepository, SqlLiveRatesRepository>();
builder.Services.AddScoped<IAuthRepository, SqlAuthRepository>();

// Auth & business logic layer
builder.Services.AddSingleton<TotpService>();
builder.Services.AddSingleton<IRevocationEpochTracker, RevocationEpochTracker>();
builder.Services.AddScoped<IIpBanService, SqlIpBanService>();
builder.Services.AddHttpClient<ICloudflareTurnstileVerifier, CloudflareTurnstileVerifier>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddScoped<ILiveRatesService, LiveRatesService>();
builder.Services.AddSingleton<ILiveDisplayStreamHub, LiveDisplayStreamHub>();
builder.Services.AddSingleton<ILiveDisplaySnapshotStore, LiveDisplaySnapshotStore>();
builder.Services.AddHostedService<LiveDisplayRefreshService>();

var app = builder.Build();

app.UseForwardedHeaders();

// Static single-origin CORS before exception handling and rate limiting so 429/502/503/OPTIONS
// always carry Access-Control-Allow-Origin without emitting Vary: Origin (prevents CF Free cache poisoning).
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/v1/LiveRates/display", StringComparison.OrdinalIgnoreCase))
    {
        var allowedOrigin = displayOptions.AllowedOrigin;
        if (app.Environment.IsDevelopment())
        {
            var reqOrigin = context.Request.Headers.Origin.ToString();
            if (!string.IsNullOrWhiteSpace(reqOrigin) &&
                (reqOrigin.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase) ||
                 reqOrigin.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase)))
            {
                allowedOrigin = reqOrigin;
            }
        }

        if (!string.IsNullOrWhiteSpace(allowedOrigin))
        {
            context.Response.Headers.AccessControlAllowOrigin = allowedOrigin;
            context.Response.Headers.AccessControlAllowMethods = "GET, HEAD, OPTIONS";
            context.Response.Headers.AccessControlExposeHeaders = "X-Snapshot-Age-Seconds, X-Fetched-At-Utc, Date, ETag";
            context.Response.Headers.AccessControlMaxAge = "7200";
        }

        if (HttpMethods.IsOptions(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
    }

    await next();
});

app.UseMiddleware<ExceptionHandlingMiddleware>();
app.UseRateLimiter();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/openapi/v1.json", "LiveExchangeRates API v1");
    });
}
else if (!displayOptions.DisableHttpsRedirection)
{
    app.UseHttpsRedirection();
}

app.UseMiddleware<PpsAuthMiddleware>();
app.UseAuthorization();

app.MapControllers();

app.MapGet("/health", (ILiveDisplaySnapshotStore store, ILiveDisplayStreamHub streamHub) =>
{
    var snapshot = store.PeekSnapshot()
        ?? store.PeekZones().Select(z => store.PeekZoneSnapshot(z.ZoneId)).FirstOrDefault(s => s is not null);
    var nowUtc = DateTime.UtcNow;
    if (snapshot is null)
    {
        return Results.Json(
            new { status = "initializing", activeStreams = streamHub.ActiveSubscriberCount, lastError = store.LastError, serverTimeUtc = nowUtc },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var ageSeconds = Math.Max(0, (nowUtc - snapshot.FetchedAtUtc).TotalSeconds);
    var healthy = ageSeconds <= Math.Max(5, displayOptions.HardExpireAfterSeconds) && snapshot.Envelope.Rates.Count > 0;
    var zoneHealth = store.PeekZones().Select(z =>
    {
        var zs = store.PeekZoneSnapshot(z.ZoneId);
        return new
        {
            zoneId = z.ZoneId,
            zoneName = z.ZoneName,
            rateCount = zs?.Envelope.Rates.Count ?? 0,
            ageSeconds = zs is null ? (double?)null : Math.Round(Math.Max(0, (nowUtc - zs.FetchedAtUtc).TotalSeconds), 1),
            lastError = store.GetZoneLastError(z.ZoneId)
        };
    }).ToArray();

    return Results.Json(
        new
        {
            status = healthy ? "healthy" : "degraded",
            fetchedAtUtc = snapshot.FetchedAtUtc,
            dataChangedAtUtc = snapshot.DataChangedAtUtc,
            ageSeconds = Math.Round(ageSeconds, 1),
            rateCount = snapshot.Envelope.Rates.Count,
            activeStreams = streamHub.ActiveSubscriberCount,
            zones = zoneHealth,
            lastError = store.LastError,
            serverTimeUtc = nowUtc
        },
        statusCode: healthy ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
});

app.Run();

// Expose Program class for integration testing if needed.
public partial class Program;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Models.Display;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Controllers;

/// <summary>
/// Authenticated RBAC / admin endpoints for reading and updating internal per-zone pricing settings
/// with optimistic concurrency (If-Match / RowVersion) and append-only SQL audit logging.
/// </summary>
[ApiController]
[Route("api/v1/LiveRates/zones")]
[Produces("application/json")]
public sealed class ZoneSettingsController : ControllerBase
{
    private readonly ILiveRatesRepository _repository;
    private readonly ILiveDisplaySnapshotStore _snapshotStore;
    private readonly LiveDisplayOptions _displayOptions;
    private readonly LiveRatesDatabaseOptions _dbOptions;
    private readonly IAuthRepository? _authRepo;

    public ZoneSettingsController(
        ILiveRatesRepository repository,
        ILiveDisplaySnapshotStore snapshotStore,
        IOptions<LiveDisplayOptions> displayOptions,
        IOptions<LiveRatesDatabaseOptions> dbOptions,
        IAuthRepository? authRepo = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _snapshotStore = snapshotStore ?? throw new ArgumentNullException(nameof(snapshotStore));
        _displayOptions = displayOptions?.Value ?? throw new ArgumentNullException(nameof(displayOptions));
        _dbOptions = dbOptions?.Value ?? throw new ArgumentNullException(nameof(dbOptions));
        _authRepo = authRepo;
    }

    [HttpGet("{zoneId:int}/settings")]
    public async Task<IActionResult> GetZoneSettings(int zoneId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!TryAuthorizeZoneSettings(zoneId, isWrite: false, out var deniedResult))
        {
            return deniedResult!;
        }

        if (zoneId <= 0)
        {
            return BadRequest(new { ok = false, error = "ZoneId must be a positive integer." });
        }

        var rawJson = await _repository.GetZoneSettingsJsonAsync(zoneId, cancellationToken);
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return NotFound(new { ok = false, error = $"No settings found for zone {zoneId}." });
        }

        var settings = JsonSerializer.Deserialize<ZoneSettingsDocument>(rawJson, ZoneSettingsJson.SerializerOptions);
        if (settings is null)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { ok = false, error = "Invalid ZoneSettings JSON returned from database." });
        }

        string? etag = null;
        if (_authRepo is not null)
        {
            var rowVersion = await _authRepo.GetZoneRowVersionAsync(zoneId, cancellationToken);
            if (rowVersion is not null)
            {
                etag = AuthCookieHelper.FormatRowVersionETag(rowVersion);
                Response.Headers.ETag = etag;
            }
        }

        return Ok(new { ok = true, zoneId, etag, settings });
    }

    private const decimal MinCommission = -20m;
    private const decimal MaxCommission = 20m;
    private const decimal MinMargin = -500m;
    private const decimal MaxMargin = 500m;
    private const decimal MaxAedBase = 100m;
    private const decimal MaxPkrBase = 10000m;

    [HttpPut("{zoneId:int}/settings")]
    public async Task<IActionResult> UpdateZoneSettings(
        int zoneId,
        [FromBody] ZoneSettingsDocument? settings,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!TryAuthorizeZoneSettings(zoneId, isWrite: true, out var deniedResult))
        {
            return deniedResult!;
        }

        if (zoneId <= 0)
        {
            return BadRequest(new { ok = false, error = "ZoneId must be a positive integer." });
        }

        if (!AuthCookieHelper.TryParseIfMatchRowVersion(HttpContext, out var expectedRowVersion))
        {
            return BadRequest(new { ok = false, error = "Malformed If-Match ETag header." });
        }

        if (!TryValidateSettings(settings, out var errors))
        {
            return BadRequest(new { ok = false, error = errors[0], errors });
        }

        if (!await EnsureKnownZoneAsync(zoneId, cancellationToken))
        {
            return NotFound(new { ok = false, error = $"Unknown zone {zoneId}." });
        }

        var serialized = ZoneSettingsJson.SerializeForSql(settings!);
        string? newEtag = null;

        if (_authRepo is not null)
        {
            var principal = AuthCookieHelper.GetPrincipal(HttpContext);
            var res = await _authRepo.UpdateZonePricingAuditedAsync(
                zoneId,
                serialized,
                expectedRowVersion,
                principal?.LoginGuid,
                principal?.Username ?? "api-key",
                AuthCookieHelper.GetClientIp(HttpContext),
                HttpContext.TraceIdentifier,
                cancellationToken);

            if (res.StatusCode == StatusCodes.Status412PreconditionFailed)
            {
                return StatusCode(StatusCodes.Status412PreconditionFailed, new { ok = false, error = res.Message });
            }

            if (res.StatusCode == StatusCodes.Status404NotFound)
            {
                return NotFound(new { ok = false, error = res.Message });
            }

            if (res.StatusCode != StatusCodes.Status200OK)
            {
                return BadRequest(new { ok = false, error = res.Message });
            }

            if (res.NewRowVersion is not null)
            {
                newEtag = AuthCookieHelper.FormatRowVersionETag(res.NewRowVersion);
                Response.Headers.ETag = newEtag;
            }
        }
        else
        {
            await _repository.UpdateZoneSettingsJsonAsync(zoneId, serialized, cancellationToken);
        }

        var refreshed = await _snapshotStore.RefreshZoneAsync(zoneId, cancellationToken);
        if (zoneId == _dbOptions.DefaultZoneId)
        {
            await _snapshotStore.RefreshAsync(cancellationToken);
        }

        return Ok(new
        {
            ok = true,
            zoneId,
            etag = newEtag,
            refreshedAtUtc = refreshed?.FetchedAtUtc,
            message = "Zone settings updated and live rates refreshed."
        });
    }

    private async Task<bool> EnsureKnownZoneAsync(int zoneId, CancellationToken cancellationToken)
    {
        if (_snapshotStore.IsKnownZone(zoneId)) return true;
        if (_snapshotStore.PeekZones().Count == 0)
        {
            await _snapshotStore.GetZonesAsync(cancellationToken);
        }
        return _snapshotStore.IsKnownZone(zoneId);
    }

    private bool TryAuthorizeZoneSettings(int zoneId, bool isWrite, out IActionResult? denied)
    {
        denied = null;
        if (!_displayOptions.DisableLegacyPricingKey && HasValidLegacyAdminKey())
        {
            return true;
        }

        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice)
        {
            denied = Unauthorized(new { ok = false, error = "Unauthorized" });
            return false;
        }

        if (isWrite)
        {
            if (principal.CanManageZonePricing(zoneId)) return true;
            denied = principal.IsInRole(RoleNames.ZoneManager)
                ? NotFound(new { ok = false, error = $"Unknown zone {zoneId}." })
                : Forbid();
            return false;
        }

        if (principal.Allows("pricing.read",zoneId) || principal.IsInRole(RoleNames.SuperAdmin, RoleNames.TreasuryAdmin, RoleNames.Auditor) ||
            (principal.IsInRole(RoleNames.ZoneManager) && principal.CanManageZonePricing(zoneId)))
        {
            return true;
        }

        denied = principal.IsInRole(RoleNames.ZoneManager)
            ? NotFound(new { ok = false, error = $"Unknown zone {zoneId}." })
            : Forbid();
        return false;
    }

    private bool HasValidLegacyAdminKey()
    {
        var configuredKey = (_displayOptions.ZoneSettingsAdminKey ?? string.Empty).Trim();
        var suppliedKey = Request.Headers["X-Zone-Settings-Key"].FirstOrDefault()?.Trim() ?? string.Empty;
        return !string.IsNullOrEmpty(configuredKey) && FixedTimeEquals(configuredKey, suppliedKey);
    }

    private static bool TryValidateSettings(ZoneSettingsDocument? settings, out List<string> errors)
    {
        errors = [];
        if (settings is null)
        {
            errors.Add("Request body must be a valid ZoneSettings JSON document.");
            return false;
        }

        ValidateBaseRate(errors, "BIDAED", settings.BidAed, MaxAedBase);
        ValidateBaseRate(errors, "ASKAED", settings.AskAed, MaxAedBase);
        ValidateBaseRate(errors, "BIDPKR", settings.BidPkr, MaxPkrBase);
        ValidateBaseRate(errors, "ASKPKR", settings.AskPkr, MaxPkrBase);
        ValidateBaseRate(errors, "TTRATE", settings.TtRate, MaxPkrBase);

        if (settings.RateSettings?.RateSettings is null || settings.RateSettings.RateSettings.Count == 0)
        {
            errors.Add("RateSettings.RateSettings must contain at least one currency row.");
            return false;
        }

        var seenSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < settings.RateSettings.RateSettings.Count; i++)
        {
            var item = settings.RateSettings.RateSettings[i];
            if (item is null || string.IsNullOrWhiteSpace(item.Symbol))
            {
                errors.Add($"Row {i + 1}: Symbol must not be empty.");
                continue;
            }

            var cleanSymbol = item.Symbol.Trim();
            if (!seenSymbols.Add(cleanSymbol))
            {
                errors.Add($"Duplicate currency symbol '{cleanSymbol}'.");
            }

            ValidateBounded(errors, $"{cleanSymbol} Commission", item.Commission, MinCommission, MaxCommission);
            ValidateBounded(errors, $"{cleanSymbol} BIDMargin", item.BidMargin, MinMargin, MaxMargin);
            ValidateBounded(errors, $"{cleanSymbol} ASKMargin", item.AskMargin, MinMargin, MaxMargin);
            ValidateBounded(errors, $"{cleanSymbol} TTCommission", item.TtCommission, MinCommission, MaxCommission);
        }

        return errors.Count == 0;
    }

    private static void ValidateBaseRate(List<string> errors, string name, decimal value, decimal max)
    {
        if (value <= 0m || value > max)
        {
            errors.Add($"{name} must be greater than 0 and at most {max}.");
            return;
        }

        if (!HasAtMostSixDecimals(value))
        {
            errors.Add($"{name} can have at most 6 decimal places.");
        }
    }

    private static void ValidateBounded(List<string> errors, string name, decimal value, decimal min, decimal max)
    {
        if (value < min || value > max)
        {
            errors.Add($"{name} must be between {min} and {max}.");
            return;
        }

        if (!HasAtMostSixDecimals(value))
        {
            errors.Add($"{name} can have at most 6 decimal places.");
        }
    }

    private static bool HasAtMostSixDecimals(decimal value) =>
        decimal.Round(value, 6, MidpointRounding.AwayFromZero) == value;

    private static bool FixedTimeEquals(string expected, string actual)
    {
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(actual);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}

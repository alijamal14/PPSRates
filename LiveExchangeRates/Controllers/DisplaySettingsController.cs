using System.Text.Json;
using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Controllers;

[ApiController]
[Route("api/v1/display-settings")]
[Produces("application/json")]
public sealed class DisplaySettingsController : ControllerBase
{
    private readonly IAuthRepository _authRepo;
    private readonly ILiveDisplayStreamHub _streamHub;
    private readonly LiveDisplayOptions _options;
    private readonly TimeProvider _timeProvider;

    public DisplaySettingsController(
        IAuthRepository authRepo,
        ILiveDisplayStreamHub streamHub,
        IOptions<LiveDisplayOptions> options,
        TimeProvider? timeProvider = null)
    {
        _authRepo = authRepo ?? throw new ArgumentNullException(nameof(authRepo));
        _streamHub = streamHub ?? throw new ArgumentNullException(nameof(streamHub));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    [HttpGet]
    public async Task<IActionResult> GetEffective(
        [FromQuery] int? zoneId,
        [FromQuery] int? locationId,
        CancellationToken cancellationToken)
    {
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        if (_options.IsAuthRequired(nowUtc) && principal is null)
        {
            Response.Headers.CacheControl = "private, no-store";
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }

        Response.Headers.CacheControl = "private, no-store";

        var resolvedZoneId = principal?.IsDevice == true ? principal.DeviceZoneId : zoneId;
        var resolvedLocationId = principal?.IsDevice == true ? principal.DeviceLocationId : locationId;

        if (principal is not null && !principal.IsDevice && resolvedZoneId.HasValue && !principal.CanViewZone(resolvedZoneId.Value))
        {
            return NotFound(new { ok = false, error = "Unknown zone." });
        }

        var record = await _authRepo.GetEffectiveDisplaySettingsAsync(resolvedZoneId, resolvedLocationId, cancellationToken);
        if (record is null)
        {
            return NotFound(new { ok = false, error = "Display settings not found." });
        }

        Response.Headers.ETag = AuthCookieHelper.FormatRowVersionETag(record.RowVersion);
        using var doc = JsonDocument.Parse(record.ConfigJson);
        return Ok(new
        {
            ok = true,
            settingId = record.SettingId,
            scopeType = record.ScopeType,
            scopeId = record.ScopeId,
            revision = record.Revision,
            updatedAtUtc = record.UpdatedAtUtc,
            config = doc.RootElement.Clone()
        });
    }

    [HttpGet("all")]
    public async Task<IActionResult> GetAll(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }

        if (!principal.IsInRole(RoleNames.SuperAdmin, RoleNames.DisplayEditor, RoleNames.ZoneManager, RoleNames.Auditor, RoleNames.TreasuryAdmin))
        {
            return Forbid();
        }

        var all = await _authRepo.GetAllDisplaySettingsAsync(cancellationToken);
        var items = all.Select(r =>
        {
            using var doc = JsonDocument.Parse(r.ConfigJson);
            return new
            {
                settingId = r.SettingId,
                scopeType = r.ScopeType,
                scopeId = r.ScopeId,
                revision = r.Revision,
                updatedAtUtc = r.UpdatedAtUtc,
                etag = AuthCookieHelper.FormatRowVersionETag(r.RowVersion),
                config = doc.RootElement.Clone()
            };
        }).ToArray();

        return Ok(new { ok = true, settings = items });
    }

    [HttpPut]
    public async Task<IActionResult> Upsert(
        [FromBody] UpsertDisplaySettingsRequest? request,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }

        if (request is null || string.IsNullOrWhiteSpace(request.ScopeType) || request.Config is null)
        {
            return BadRequest(new { ok = false, error = "ScopeType and Config are required." });
        }

        var scopeType = request.ScopeType.Trim().ToUpperInvariant();
        if (!principal.CanEditDisplaySettings(scopeType, request.ScopeId))
        {
            return Forbid();
        }

        if (!AuthCookieHelper.TryParseIfMatchRowVersion(HttpContext, out var expectedRowVersion))
        {
            return BadRequest(new { ok = false, error = "Malformed If-Match ETag header." });
        }

        var configJson = JsonSerializer.Serialize(request.Config);
        var revision = $"sql-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

        var (statusCode, message, saved) = await _authRepo.UpsertDisplaySettingsAsync(
            scopeType,
            request.ScopeId,
            revision,
            configJson,
            expectedRowVersion,
            principal.LoginGuid,
            principal.Username,
            AuthCookieHelper.GetClientIp(HttpContext),
            cancellationToken);

        if (statusCode == StatusCodes.Status412PreconditionFailed)
        {
            return StatusCode(StatusCodes.Status412PreconditionFailed, new { ok = false, error = message });
        }

        if (statusCode != StatusCodes.Status200OK || saved is null)
        {
            return BadRequest(new { ok = false, error = message });
        }

        Response.Headers.ETag = AuthCookieHelper.FormatRowVersionETag(saved.RowVersion);
        var notified = _streamHub.BroadcastConfigChanged(saved.Revision, saved.UpdatedAtUtc.ToString("O"));

        return Ok(new
        {
            ok = true,
            settingId = saved.SettingId,
            scopeType = saved.ScopeType,
            scopeId = saved.ScopeId,
            revision = saved.Revision,
            updatedAtUtc = saved.UpdatedAtUtc,
            etag = AuthCookieHelper.FormatRowVersionETag(saved.RowVersion),
            notifiedStreams = notified
        });
    }
}

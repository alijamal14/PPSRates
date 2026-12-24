using LiveExchangeRates.Models.Display;
using System.Text.Json;
using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace LiveExchangeRates.Controllers;

[ApiController]
[Route("api/v1/display-settings")]
[Produces("application/json")]
public sealed class DisplaySettingsController : ControllerBase
{
    private readonly IAuthRepository _authRepo;
    private readonly ILiveDisplayStreamHub _streamHub;

    public DisplaySettingsController(
        IAuthRepository authRepo,
        ILiveDisplayStreamHub streamHub)
    {
        _authRepo = authRepo ?? throw new ArgumentNullException(nameof(authRepo));
        _streamHub = streamHub ?? throw new ArgumentNullException(nameof(streamHub));
    }

    [HttpGet]
    public async Task<IActionResult> GetEffective(
        [FromQuery] int? zoneId,
        [FromQuery] int? locationId,
        CancellationToken cancellationToken)
    {
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null)
        {
            Response.Headers.CacheControl = "private, no-store";
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }

        Response.Headers.CacheControl = "private, no-store";

        var resolvedZoneId = principal.IsDevice ? principal.DeviceZoneId : zoneId;
        var resolvedLocationId = principal.IsDevice ? principal.DeviceLocationId : locationId;

        if (!principal.IsDevice && resolvedZoneId.HasValue && (resolvedZoneId.Value <= 0 || !principal.CanViewZone(resolvedZoneId.Value)))
        {
            return NotFound(new { ok = false, error = "Unknown zone." });
        }

        if (!principal.IsDevice && resolvedLocationId is int loc && !PermissionCatalogue.CanReadDisplayScope(principal, "LOCATION", loc))
            return NotFound();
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

        if (!principal.Has("display.read") && !principal.IsInRole(RoleNames.SuperAdmin))
        {
            return StatusCode(403);
        }

        var all = await _authRepo.GetAllDisplaySettingsAsync(cancellationToken);
        var items = all.Where(r => PermissionCatalogue.CanReadDisplayScope(principal, r.ScopeType, r.ScopeId)).Select(r =>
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

    [HttpGet("history")]
    public async Task<IActionResult> History(string scopeType, int scopeId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var p = AuthCookieHelper.GetPrincipal(HttpContext);
        if (p is null || p.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!PermissionCatalogue.IsValidDisplayScope(scopeType, scopeId)) return BadRequest(new { ok = false, error = "Invalid display scope." });
        if (!PermissionCatalogue.CanReadDisplayScope(p, scopeType, scopeId)) return StatusCode(403);
        var normalized = scopeType.Trim().ToUpperInvariant();
        var rows = await _authRepo.GetAuditLogAsync(500, "DISPLAY_SETTINGS", cancellationToken, $"{normalized}:{scopeId}");
        return Ok(new { history = rows.Where(r => r.EntityId == $"{normalized}:{scopeId}")
            .Select(r => new { r.AuditId, r.OccurredAtUtc, r.ActorUsername, r.BeforeJson, r.AfterJson }) });
    }

    public record RestoreRequest(string ScopeType, int ScopeId, long AuditId);

    [HttpPost("restore")]
    public async Task<IActionResult> Restore(RestoreRequest request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!PermissionCatalogue.IsValidDisplayScope(request.ScopeType, request.ScopeId)) return BadRequest(new { ok = false, error = "Invalid display scope." });
        if (!PermissionCatalogue.CanRestoreDisplayScope(principal, request.ScopeType, request.ScopeId))
            return StatusCode(403);
        var normalized = request.ScopeType.Trim().ToUpperInvariant();
        var rows = await _authRepo.GetAuditLogAsync(500, "DISPLAY_SETTINGS", cancellationToken, $"{normalized}:{request.ScopeId}");
        var target = rows.FirstOrDefault(r => r.AuditId == request.AuditId &&
            r.EntityId == $"{normalized}:{request.ScopeId}");
        if (target?.BeforeJson is null) return NotFound();
        return await Upsert(new(normalized, request.ScopeId,
            JsonSerializer.Deserialize<JsonElement>(target.BeforeJson)), cancellationToken);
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
        if (!PermissionCatalogue.IsValidDisplayScope(scopeType, request.ScopeId)) return BadRequest();
        var announcementsOnly = !PermissionCatalogue.CanPublishDisplayScope(principal, scopeType, request.ScopeId);
        if (announcementsOnly && !PermissionCatalogue.CanEditAnnouncementsScope(principal, scopeType, request.ScopeId))
        {
            return StatusCode(403);
        }

        if (!AuthCookieHelper.TryParseIfMatchRowVersion(HttpContext, out var expectedRowVersion))
        {
            return BadRequest(new { ok = false, error = "Malformed If-Match ETag header." });
        }

        var configJson = JsonSerializer.Serialize(request.Config);
        if (Request.Headers.ContainsKey("If-Match") && Request.Headers.ContainsKey("If-None-Match"))
            return BadRequest(new { error = "Use just one revision precondition." });
        if (expectedRowVersion is null && Request.Headers.IfNoneMatch != "*")
            return StatusCode(428, new { error = "Supply If-Match to edit or If-None-Match: * to create." });
        var error = DisplayConfiguration.Validate(configJson, scopeType == "GLOBAL");
        if (error is not null) return BadRequest(new { error });
        if (announcementsOnly)
        {
            var existing=(await _authRepo.GetAllDisplaySettingsAsync(cancellationToken))
                .FirstOrDefault(row=>row.ScopeType==scopeType && row.ScopeId==request.ScopeId);
            if (existing is null ? expectedRowVersion is not null :
                expectedRowVersion is null || !existing.RowVersion.SequenceEqual(expectedRowVersion)) return StatusCode(412);
            var before=System.Text.Json.Nodes.JsonNode.Parse(existing?.ConfigJson??"{}")!.AsObject();
            var after=System.Text.Json.Nodes.JsonNode.Parse(configJson)!.AsObject();
            before.Remove("announcements");
            after.Remove("announcements");
            if(!System.Text.Json.Nodes.JsonNode.DeepEquals(before,after)) return StatusCode(403);
        }
        if (!principal.IsInRole(RoleNames.SuperAdmin))
        {
            var existingRow = (await _authRepo.GetAllDisplaySettingsAsync(cancellationToken))
                .FirstOrDefault(row => row.ScopeType == scopeType && row.ScopeId == request.ScopeId);
            var beforeObj = System.Text.Json.Nodes.JsonNode.Parse(existingRow?.ConfigJson ?? "{}")!.AsObject();
            var afterObj = System.Text.Json.Nodes.JsonNode.Parse(configJson)!.AsObject();
            string[] superAdminOnlyKeys = ["showFooterCredit", "footerCreditText", "footerCreditPhone", "ppsSupportPhones", "softwareName", "softwareSubtitle", "softwareMaker", "softwareLogoUrl"];
            foreach (var protectedKey in superAdminOnlyKeys)
            {
                if (!System.Text.Json.Nodes.JsonNode.DeepEquals(beforeObj[protectedKey], afterObj[protectedKey]))
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        ok = false,
                        error = "Only SuperAdmin can change software-owner credit or support contact settings."
                    });
                }
            }
        }
        var revision = $"sql-{Guid.NewGuid():N}";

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

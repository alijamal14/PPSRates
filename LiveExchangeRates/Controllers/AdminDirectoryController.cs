using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using LiveExchangeRates.Services.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Controllers;

[ApiController]
[Route("api/v1/admin")]
[Produces("application/json")]
public sealed class AdminDirectoryController : ControllerBase
{
    private readonly IAuthRepository _authRepo;
    private readonly IRevocationEpochTracker _epochTracker;
    private readonly LiveDisplayOptions _options;
    private readonly ILiveDisplaySnapshotStore? _snapshotStore;

    public AdminDirectoryController(
        IAuthRepository authRepo,
        IRevocationEpochTracker epochTracker,
        IOptions<LiveDisplayOptions>? options = null,
        ILiveDisplaySnapshotStore? snapshotStore = null)
    {
        _authRepo = authRepo ?? throw new ArgumentNullException(nameof(authRepo));
        _epochTracker = epochTracker ?? throw new ArgumentNullException(nameof(epochTracker));
        _options = options?.Value ?? new LiveDisplayOptions();
        _snapshotStore = snapshotStore;
    }

    private IActionResult? ReadOnlyPausedResult() =>
        _options.AdminAccessReadOnly
            ? StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                ok = false,
                code = "ADMIN_WRITE_PAUSED",
                error = "Administration changes are temporarily in read-only mode. Reload later or contact the recovery owner."
            })
            : null;

    [HttpGet("company")]
    public async Task<IActionResult> GetCompany(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });

        var companies = await _authRepo.GetCompaniesAsync(cancellationToken);
        return Ok(new { ok = true, canEdit = principal.IsInRole(RoleNames.SuperAdmin) && !_options.AdminAccessReadOnly, companies });
    }

    [HttpPut("company/{companyId:int}")]
    public async Task<IActionResult> UpdateCompany(int companyId, [FromBody] UpdateCompanyRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();
        if (ReadOnlyPausedResult() is { } paused) return paused;
        if (request is null) return BadRequest(new { ok = false, error = "Company update payload is required." });

        var res = await _authRepo.UpdateCompanyAsync(companyId, request, principal.LoginGuid, principal.Username, AuthCookieHelper.GetClientIp(HttpContext), cancellationToken);
        if (res.StatusCode != 200)
        {
            return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message });
        }

        return Ok(new { ok = true, company = res.Company });
    }

    [HttpGet("locations")]
    public async Task<IActionResult> GetLocations(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }

        if (!principal.Has("devices.read") && !principal.Has("display.read") && !principal.IsInRole(RoleNames.SuperAdmin, RoleNames.Admin))
        {
            return Forbid();
        }

        var all = await _authRepo.GetLocationsAsync(cancellationToken);
        var isGlobalReader = principal.IsInRole(RoleNames.SuperAdmin, RoleNames.Admin) || principal.HasGlobalScope;
        var filtered = isGlobalReader
            ? all
            : all.Where(l => principal.AllowedLocationIds.Contains(l.Id)
                || principal.Allows("devices.read", location: l.Id) || principal.Allows("display.read", location: l.Id)
                || l.Zones.Any(z => principal.Allows("devices.read", z.ZoneId)
                    || principal.Scopes.Any(sc => sc.ScopeType == "ZONE" && sc.ZoneId == z.ZoneId))).ToArray();

        IReadOnlyList<ZoneCatalogItem> zoneCatalog;
        try
        {
            var allZones = await _authRepo.GetZoneCatalogAsync(cancellationToken);
            zoneCatalog = isGlobalReader
                ? allZones
                : allZones.Where(z => principal.CanViewZone(z.ZoneId) || filtered.Any(l => l.Zones.Any(lz => lz.ZoneId == z.ZoneId))).ToArray();
        }
        catch (NotSupportedException)
        {
            zoneCatalog = [];
        }

        return Ok(new { ok = true, readOnly = _options.AdminAccessReadOnly, locations = filtered, zoneCatalog });
    }

    [HttpPut("locations")]
    public async Task<IActionResult> UpsertLocation([FromBody] UpsertLocationRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();
        if (ReadOnlyPausedResult() is { } paused) return paused;

        if (request is null || string.IsNullOrWhiteSpace(request.Location))
        {
            return BadRequest(new { ok = false, error = "Location is required." });
        }

        var res = await _authRepo.CreateLocationSafelyAsync(request, principal.LoginGuid, principal.Username, AuthCookieHelper.GetClientIp(HttpContext), cancellationToken);
        if (res.StatusCode != 200)
        {
            return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message });
        }

        return Ok(new { ok = true, location = res.Location });
    }

    [HttpPut("locations/{locationId:int}/zones")]
    public async Task<IActionResult> AssignLocationZone(
        int locationId,
        [FromBody] AssignLocationZoneRequest? request,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();
        if (ReadOnlyPausedResult() is { } paused) return paused;

        if (request is null || request.ZoneId <= 0)
        {
            return BadRequest(new { ok = false, error = "ZoneId is required." });
        }

        var res = await _authRepo.AssignLocationZoneSafelyAsync(locationId, request, principal.LoginGuid, principal.Username, AuthCookieHelper.GetClientIp(HttpContext), cancellationToken);
        if (res.StatusCode != 200)
        {
            return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message });
        }

        return Ok(new { ok = true, noOp = res.NoOp, message = res.Message });
    }

    [HttpDelete("locations/{locationId:int}/zones/{zoneId:int}")]
    public async Task<IActionResult> RemoveLocationZone(int locationId, int zoneId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();
        if (ReadOnlyPausedResult() is { } paused) return paused;

        var res = await _authRepo.RemoveLocationZoneSafelyAsync(locationId, zoneId, principal.LoginGuid, principal.Username, AuthCookieHelper.GetClientIp(HttpContext), cancellationToken);
        if (res.StatusCode != 200)
        {
            return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message });
        }

        return Ok(new { ok = true, message = res.Message });
    }

    [HttpPost("zones")]
    public async Task<IActionResult> CreateZone([FromBody] CreateZoneRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();
        if (ReadOnlyPausedResult() is { } paused) return paused;

        if (request is null || string.IsNullOrWhiteSpace(request.ZoneName))
        {
            return BadRequest(new { ok = false, error = "ZoneName is required." });
        }

        var res = await _authRepo.CreateZoneAsync(request, principal.LoginGuid, principal.Username, AuthCookieHelper.GetClientIp(HttpContext), cancellationToken);
        if (res.StatusCode != 200)
        {
            return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message });
        }

        if (_snapshotStore is not null)
        {
            await _snapshotStore.RefreshZonesAsync(cancellationToken);
            if (res.Zone is not null)
            {
                await _snapshotStore.RefreshZoneAsync(res.Zone.ZoneId, cancellationToken);
            }
        }

        return Ok(new { ok = true, message = res.Message, zone = res.Zone });
    }

    [HttpPut("zones/{zoneId:int}")]
    public async Task<IActionResult> UpdateZone(int zoneId, [FromBody] UpdateZoneRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();
        if (ReadOnlyPausedResult() is { } paused) return paused;

        if (request is null || string.IsNullOrWhiteSpace(request.ZoneName))
        {
            return BadRequest(new { ok = false, error = "ZoneName is required." });
        }

        var res = await _authRepo.UpdateZoneAsync(zoneId, request, principal.LoginGuid, principal.Username, AuthCookieHelper.GetClientIp(HttpContext), cancellationToken);
        if (res.StatusCode != 200)
        {
            return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message });
        }

        if (_snapshotStore is not null)
        {
            await _snapshotStore.RefreshZonesAsync(cancellationToken);
            await _snapshotStore.RefreshZoneAsync(zoneId, cancellationToken);
        }

        return Ok(new { ok = true, message = res.Message, zone = res.Zone });
    }

    [HttpDelete("zones/{zoneId:int}")]
    public async Task<IActionResult> DeleteZone(int zoneId, [FromQuery] string? confirmName = null, CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();
        if (ReadOnlyPausedResult() is { } paused) return paused;

        var res = await _authRepo.DeleteZoneAsync(zoneId, confirmName, principal.LoginGuid, principal.Username, AuthCookieHelper.GetClientIp(HttpContext), cancellationToken);
        if (res.StatusCode != 200)
        {
            return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message });
        }

        if (_snapshotStore is not null)
        {
            await _snapshotStore.RefreshZonesAsync(cancellationToken);
        }

        return Ok(new { ok = true, message = res.Message });
    }

    [HttpGet("users")]
    public async Task<IActionResult> GetUsers(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();

        var users = await _authRepo.GetUsersAsync(cancellationToken);
        var allRoles = await _authRepo.GetAllRolesCatalogAsync(includeDistinctCounts: false, cancellationToken);
        var availableRoles = allRoles.Where(r => r.IsSystem && r.Enabled).Select(r => r.Name).ToArray();
        return Ok(new { ok = true, readOnly = _options.AdminAccessReadOnly, users, availableRoles = availableRoles.Length > 0 ? availableRoles : RoleNames.AllHumanRoles });
    }

    [HttpPost("users")]
    public async Task<IActionResult> CreateUser([FromBody] CreateUserRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();
        if (ReadOnlyPausedResult() is { } paused) return paused;

        if (request is null || string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrEmpty(request.Password))
        {
            return BadRequest(new { ok = false, error = "Username and password are required." });
        }
        if (request.Password.Length < 10)
        {
            return BadRequest(new { ok = false, error = "Password must be at least 10 characters long." });
        }

        if (request.Roles is not { Count: > 0 } || request.Roles.Any(r => !RoleNames.AllHumanRoles.Contains(r)))
            return BadRequest(new { ok = false, error = "Choose a built-in role before creating an account." });
        var derived = RoleScopeRules.Derive(request.Roles, request.LocationsId);
        if (derived is null) return BadRequest(new { ok = false, error = "Branch users need a branch." });
        request = request with { Scopes = derived };

        var hash = PasswordHasher.Hash(request.Password);
        var (ok, error, user) = await _authRepo.CreateUserAsync(request, hash, principal.LoginGuid, principal.Username, AuthCookieHelper.GetClientIp(HttpContext), cancellationToken);
        if (!ok) return BadRequest(new { ok = false, error });
        return Ok(new { ok = true, user });
    }

    [HttpPut("users/{loginGuid:guid}/roles")]
    public async Task<IActionResult> UpdateUserRolesAndScopes(
        Guid loginGuid,
        [FromBody] UpdateUserRolesScopesRequest? request,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();
        if (ReadOnlyPausedResult() is { } paused) return paused;

        if (request is null) return BadRequest(new { ok = false, error = "Request body required." });

        var preStatus = AuthCookieHelper.TryParseStrongIfMatch(HttpContext, "acc-", out var token);
        if (preStatus == PreconditionStatus.Missing)
        {
            var code = _options.RejectLegacyUnversionedAdminWrites ? "CLIENT_RELOAD_REQUIRED" : "PRECONDITION_REQUIRED";
            return StatusCode(StatusCodes.Status428PreconditionRequired, new
            {
                ok = false,
                code,
                error = "This portal tab is out of date. Reload the page to get the latest version before editing user access."
            });
        }
        if (preStatus != PreconditionStatus.Valid || token is null)
        {
            return BadRequest(new { ok = false, code = "MALFORMED_ETAG", error = "Supply a single strong If-Match ETag header." });
        }

        if (request.Roles is not { Count: > 0 } || request.Roles.Any(r => !RoleNames.AllHumanRoles.Contains(r))
            || request.Status is not (0 or 1))
            return BadRequest(new { ok = false, error = "Invalid role or status." });
        var derived = RoleScopeRules.Derive(request.Roles, request.LocationsId);
        if (derived is null) return BadRequest(new { ok = false, error = "Branch users need a branch." });
        request = request with { Scopes = derived };

        var res = await _authRepo.UpdateUserRolesLegacyAsync(
            loginGuid,
            request,
            AuthCookieHelper.FormatStrongETag("acc-", token),
            principal.LoginGuid!.Value,
            principal.Username ?? "unknown",
            AuthCookieHelper.GetClientIp(HttpContext),
            cancellationToken);

        if (res.StatusCode == 200)
        {
            if (res.NewEpoch.HasValue) _epochTracker.NotifyLocalBump(res.NewEpoch.Value);
            if (res.Snapshot is not null) Response.Headers.ETag = res.Snapshot.AccessEtag;
            return Ok(new { ok = true, noOp = res.NoOp });
        }

        return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message });
    }

    [HttpPost("users/{loginGuid:guid}/revoke")]
    public async Task<IActionResult> RevokeUserSessions(Guid loginGuid, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();
        if (ReadOnlyPausedResult() is { } paused) return paused;

        var epoch = await _authRepo.RevokeAllUserSessionsAsync(loginGuid, cancellationToken);
        _epochTracker.NotifyLocalBump(epoch);
        await _authRepo.WriteAuditAsync(principal.LoginGuid, principal.Username, "USER_SESSIONS_REVOKED", "USER", loginGuid.ToString(), null, null, AuthCookieHelper.GetClientIp(HttpContext), null, cancellationToken);
        return Ok(new { ok = true, revocationEpoch = epoch });
    }

    [HttpGet("audit")]
    public async Task<IActionResult> GetAudit([FromQuery] int limit = 100, [FromQuery] string? entityType = null, CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin, RoleNames.Admin)) return Forbid();

        var entries = await _authRepo.GetAuditLogAsync(limit, entityType, cancellationToken);
        return Ok(new { ok = true, entries });
    }
}

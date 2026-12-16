using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using Microsoft.AspNetCore.Mvc;

namespace LiveExchangeRates.Controllers;

[ApiController]
[Route("api/v1/admin")]
[Produces("application/json")]
public sealed class AdminDirectoryController : ControllerBase
{
    private readonly IAuthRepository _authRepo;
    private readonly IRevocationEpochTracker _epochTracker;

    public AdminDirectoryController(IAuthRepository authRepo, IRevocationEpochTracker epochTracker)
    {
        _authRepo = authRepo ?? throw new ArgumentNullException(nameof(authRepo));
        _epochTracker = epochTracker ?? throw new ArgumentNullException(nameof(epochTracker));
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

        if (!principal.IsInRole(RoleNames.SuperAdmin, RoleNames.TreasuryAdmin, RoleNames.ZoneManager, RoleNames.DisplayEditor, RoleNames.Auditor))
        {
            return Forbid();
        }

        var all = await _authRepo.GetLocationsAsync(cancellationToken);
        var filtered = principal.IsInRole(RoleNames.SuperAdmin, RoleNames.TreasuryAdmin, RoleNames.DisplayEditor, RoleNames.Auditor) || principal.HasGlobalScope
            ? all
            : all.Where(l => principal.AllowedLocationIds.Contains(l.Id) || (l.PrimaryZoneId.HasValue && principal.AllowedZoneIds.Contains(l.PrimaryZoneId.Value)) || l.Zones.Any(z => principal.AllowedZoneIds.Contains(z.ZoneId))).ToArray();

        return Ok(new { ok = true, locations = filtered });
    }

    [HttpPut("locations")]
    public async Task<IActionResult> UpsertLocation([FromBody] UpsertLocationRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();

        if (request is null || string.IsNullOrWhiteSpace(request.Location) || string.IsNullOrWhiteSpace(request.Company))
        {
            return BadRequest(new { ok = false, error = "Location and Company are required." });
        }

        var saved = await _authRepo.UpsertLocationAsync(request, principal.LoginGuid, principal.Username, AuthCookieHelper.GetClientIp(HttpContext), cancellationToken);
        return Ok(new { ok = true, location = saved });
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

        if (request is null || request.ZoneId <= 0 || string.IsNullOrWhiteSpace(request.DisplayType))
        {
            return BadRequest(new { ok = false, error = "ZoneId and DisplayType are required." });
        }

        var (ok, error) = await _authRepo.AssignLocationZoneAsync(locationId, request, principal.LoginGuid, principal.Username, AuthCookieHelper.GetClientIp(HttpContext), cancellationToken);
        if (!ok) return BadRequest(new { ok = false, error });
        return Ok(new { ok = true });
    }

    [HttpDelete("locations/{locationId:int}/zones/{zoneId:int}")]
    public async Task<IActionResult> RemoveLocationZone(int locationId, int zoneId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();

        var (ok, error) = await _authRepo.RemoveLocationZoneAsync(locationId, zoneId, principal.LoginGuid, principal.Username, AuthCookieHelper.GetClientIp(HttpContext), cancellationToken);
        if (!ok) return NotFound(new { ok = false, error });
        return Ok(new { ok = true });
    }

    [HttpGet("users")]
    public async Task<IActionResult> GetUsers(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin, RoleNames.Auditor)) return Forbid();

        var users = await _authRepo.GetUsersAsync(cancellationToken);
        return Ok(new { ok = true, users, availableRoles = RoleNames.AllHumanRoles });
    }

    [HttpPost("users")]
    public async Task<IActionResult> CreateUser([FromBody] CreateUserRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();

        if (request is null || string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrEmpty(request.Password))
        {
            return BadRequest(new { ok = false, error = "Username and password are required." });
        }
        if (request.Password.Length < 10)
        {
            return BadRequest(new { ok = false, error = "Password must be at least 10 characters long." });
        }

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

        if (request is null) return BadRequest(new { ok = false, error = "Request body required." });

        var (ok, error) = await _authRepo.UpdateUserRolesAndScopesAsync(loginGuid, request, principal.LoginGuid, principal.Username, AuthCookieHelper.GetClientIp(HttpContext), cancellationToken);
        if (!ok) return NotFound(new { ok = false, error });
        var epoch = await _authRepo.GetRevocationEpochAsync(cancellationToken);
        _epochTracker.NotifyLocalBump(epoch);
        return Ok(new { ok = true });
    }

    [HttpPost("users/{loginGuid:guid}/revoke")]
    public async Task<IActionResult> RevokeUserSessions(Guid loginGuid, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice) return Unauthorized(new { ok = false, error = "Authentication required." });
        if (!principal.IsInRole(RoleNames.SuperAdmin)) return Forbid();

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
        if (!principal.IsInRole(RoleNames.SuperAdmin, RoleNames.TreasuryAdmin, RoleNames.Auditor)) return Forbid();

        var entries = await _authRepo.GetAuditLogAsync(limit, entityType, cancellationToken);
        return Ok(new { ok = true, entries });
    }
}

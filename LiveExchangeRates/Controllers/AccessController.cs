using System.Data;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Controllers;

[ApiController, Route("api/v1/admin")]
public sealed class AccessController(
    ISqlConnectionFactory db,
    IAuthRepository auth,
    IRevocationEpochTracker epoch,
    TotpService totp,
    IIpBanService ipBan,
    IOptions<LiveDisplayOptions>? options = null) : ControllerBase
{
    private readonly LiveDisplayOptions _options = options?.Value ?? new LiveDisplayOptions();

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public record RoleEdit(int Id, string Name, string? Description, bool Enabled, string[] Permissions);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public record Assignment(Guid UserId, int RoleId, string Scope, int ScopeId, bool Remove);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public record Reset(string CurrentPassword, string? Code, string NewPassword, bool MustChangePassword = true);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public record AccountOptions(bool MustChangePassword, bool CannotChangePassword, bool PasswordNeverExpires);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public record PasswordPolicyInput(int MaxAgeDays);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public record Profile(string Username, string DisplayName);

    private bool TryRequireHumanRoles(out PpsPrincipal actor, out IActionResult? denied, params string[] allowedRoles)
    {
        Response.Headers.CacheControl = "private, no-store";
        var p = AuthCookieHelper.GetPrincipal(HttpContext);
        if (p is null)
        {
            actor = null!;
            denied = Unauthorized(new { ok = false, error = "Authentication required." });
            return false;
        }

        if (p.IsDevice || p.LoginGuid is null || !p.IsInRole(allowedRoles))
        {
            actor = null!;
            denied = StatusCode(403, new { ok = false, error = "Forbidden." });
            return false;
        }

        actor = p;
        denied = null;
        return true;
    }

    private bool TryRequireAuditRead(out PpsPrincipal actor, out IActionResult? denied)
    {
        Response.Headers.CacheControl = "private, no-store";
        var p = AuthCookieHelper.GetPrincipal(HttpContext);
        if (p is null)
        {
            actor = null!;
            denied = Unauthorized(new { ok = false, error = "Authentication required." });
            return false;
        }

        if (p.IsDevice || p.LoginGuid is null || (!p.IsInRole(RoleNames.SuperAdmin, RoleNames.Admin) && !p.Has("audit.read")))
        {
            actor = null!;
            denied = StatusCode(403, new { ok = false, error = "Forbidden." });
            return false;
        }

        actor = p;
        denied = null;
        return true;
    }

    private IActionResult? ReadOnlyPausedResult() =>
        _options.AdminAccessReadOnly
            ? StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                ok = false,
                code = "ADMIN_WRITE_PAUSED",
                error = "Administration changes are temporarily in read-only mode. Please reload later or contact the recovery owner."
            })
            : null;

    private IActionResult PreconditionErrorResult(PreconditionStatus status, string missingCode, string missingMessage) =>
        status == PreconditionStatus.Missing
            ? StatusCode(StatusCodes.Status428PreconditionRequired, new { ok = false, code = missingCode, error = missingMessage })
            : BadRequest(new { ok = false, code = "MALFORMED_ETAG", error = "Supply a single strong If-Match ETag header." });

    private static DbCommand Query(DbConnection c, DbTransaction? tx, string sql, params (string key, object value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (key, value) in args)
        {
            var param = cmd.CreateParameter();
            param.ParameterName = "@" + key;
            param.Value = value;
            cmd.Parameters.Add(param);
        }
        return cmd;
    }

    [HttpGet("events")]
    public async Task<IActionResult> Events(
        [FromQuery] string? entity,
        [FromQuery] string? action,
        [FromQuery(Name = "actor")] string? actorFilter,
        [FromQuery] string? scope,
        [FromQuery] DateTime? fromUtc,
        [FromQuery] DateTime? toUtc,
        [FromQuery] string? search,
        [FromQuery] int offset,
        [FromQuery] int size,
        [FromQuery] bool oldest,
        CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var currentActor = AuthCookieHelper.GetPrincipal(HttpContext);
        if (currentActor is null)
            return Unauthorized(new { ok = false, error = "Authentication required." });
        if (currentActor.IsDevice || currentActor.LoginGuid is null)
            return StatusCode(403, new { ok = false, error = "Forbidden." });

        if (offset < 0 || size is not (10 or 25 or 50 or 100)) return BadRequest();

        var canViewAll = currentActor.IsInRole(RoleNames.SuperAdmin, RoleNames.Admin) || currentActor.Has("audit.read");
        var normalizedScope = canViewAll ? (scope ?? "all").Trim().ToLowerInvariant() : "mine";
        if (normalizedScope is not ("all" or "mine" or "others"))
            return BadRequest(new { ok = false, error = "Invalid scope. Use all, mine, or others." });

        DateTime? normFrom = fromUtc.HasValue
            ? (fromUtc.Value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(fromUtc.Value, DateTimeKind.Utc) : fromUtc.Value.ToUniversalTime())
            : null;
        DateTime? normTo = toUtc.HasValue
            ? (toUtc.Value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(toUtc.Value, DateTimeKind.Utc) : toUtc.Value.ToUniversalTime())
            : null;

        var currentUserId = currentActor.LoginGuid.Value;
        await using var c = await db.CreateOpenConnectionAsync(ct);
        var order = oldest ? "ASC" : "DESC";

        var ownRestriction = canViewAll ? "" : " AND ActorLoginGUID = @CurrentUser";
        var baseWhere = $@"
WHERE (@Entity = N'' OR EntityType = @Entity)
  AND (@Action = N'' OR Action = @Action)
  AND (@Actor = N'' OR ActorUsername = @Actor)
  AND (@FromUtc IS NULL OR OccurredAtUtc >= @FromUtc)
  AND (@ToUtc IS NULL OR OccurredAtUtc <= @ToUtc)
  AND (@Search = N'' OR CHARINDEX(@Search, CONCAT(ISNULL(ActorUsername, N''), N' ', Action, N' ', EntityType, N':', EntityId, N' ', ISNULL(IpAddress, N''))) > 0){ownRestriction}";

        var scopeClause = normalizedScope switch
        {
            "mine" => " AND ActorLoginGUID = @CurrentUser",
            "others" => " AND (ActorLoginGUID IS NULL OR ActorLoginGUID <> @CurrentUser)",
            _ => ""
        };

        await using var cmd = Query(c, null, $@"
SELECT OccurredAtUtc, ActorLoginGUID, ActorUsername, Action, EntityType, EntityId, IpAddress, COUNT(*) OVER()
FROM audit.ChangeLog
{baseWhere}
{scopeClause}
ORDER BY AuditId {order} OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;

SELECT
    COUNT(*) AS AllCount,
    SUM(CASE WHEN ActorLoginGUID = @CurrentUser THEN 1 ELSE 0 END) AS OwnCount,
    SUM(CASE WHEN ActorLoginGUID IS NULL OR ActorLoginGUID <> @CurrentUser THEN 1 ELSE 0 END) AS OthersCount
FROM audit.ChangeLog
{baseWhere};",
            ("Entity", entity?.Trim() ?? ""),
            ("Action", action?.Trim() ?? ""),
            ("Actor", canViewAll ? (actorFilter?.Trim() ?? "") : ""),
            ("FromUtc", (object?)normFrom ?? DBNull.Value),
            ("ToUtc", (object?)normTo ?? DBNull.Value),
            ("Search", search?.Trim() ?? ""),
            ("CurrentUser", currentUserId),
            ("Skip", offset),
            ("Take", size));

        var entries = new List<object>();
        int total = 0;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            total = reader.GetInt32(7);
            Guid? actorGuid = reader.IsDBNull(1) ? null : reader.GetGuid(1);
            var isOwn = actorGuid.HasValue && actorGuid.Value == currentUserId;
            entries.Add(new
            {
                occurredAtUtc = DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc),
                actorUsername = reader.IsDBNull(2) ? null : reader.GetString(2),
                action = reader.GetString(3),
                entityType = reader.GetString(4),
                entityId = reader.GetString(5),
                ipAddress = reader.IsDBNull(6) ? null : reader.GetString(6),
                isOwn
            });
        }

        int allCount = total, ownCount = 0, othersCount = 0;
        if (await reader.NextResultAsync(ct) && await reader.ReadAsync(ct))
        {
            allCount = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
            ownCount = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
            othersCount = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
        }

        return Ok(new { total, allCount, ownCount, othersCount, scope = normalizedScope, ownOnly = !canViewAll, entries });
    }

    /// <summary>Everything a user did, or that was done to them or their sessions (SuperAdmin only).</summary>
    [HttpGet("users/{id:guid}/activity")]
    public async Task<IActionResult> UserActivity(Guid id, [FromQuery] int offset, [FromQuery] int size, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out _, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (offset < 0 || size is not (10 or 25 or 50 or 100)) return BadRequest();
        await using var c = await db.CreateOpenConnectionAsync(ct);
        await using var cmd = Query(c, null, @"
SELECT A.OccurredAtUtc, A.ActorUsername, A.Action, A.EntityType, A.EntityId, A.IpAddress,
       CASE WHEN A.ActorLoginGUID = @User THEN 1 ELSE 0 END AS ByUser, COUNT(*) OVER()
FROM audit.ChangeLog AS A
WHERE A.ActorLoginGUID = @User
   OR (A.EntityType = N'USER' AND A.EntityId = @UserText)
   OR (A.EntityType = N'SESSION' AND EXISTS (SELECT 1 FROM auth.Sessions AS S WHERE S.LoginGUID = @User AND CONVERT(nvarchar(36), S.SessionId) = A.EntityId))
ORDER BY A.AuditId DESC OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;",
            ("User", id), ("UserText", id.ToString()), ("Skip", offset), ("Take", size));
        var entries = new List<object>();
        int total = 0;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            total = reader.GetInt32(7);
            entries.Add(new
            {
                occurredAtUtc = DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc),
                actorUsername = reader[1].ToString(),
                action = reader.GetString(2),
                entityType = reader.GetString(3),
                entityId = reader.GetString(4),
                ipAddress = reader[5].ToString(),
                byUser = reader.GetInt32(6) == 1
            });
        }
        return Ok(new { ok = true, total, entries });
    }

    /// <summary>Sign out one session of another user (SuperAdmin only).</summary>
    [HttpDelete("users/{id:guid}/sessions/{sessionId:guid}")]
    public async Task<IActionResult> RevokeUserSession(Guid id, Guid sessionId, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (ReadOnlyPausedResult() is { } paused) return paused;

        var (revoked, newEpoch) = await auth.RevokeUserSessionByIdAsync(id, sessionId, ct);
        if (!revoked) return NotFound(new { ok = false, error = "Session not found or already signed out." });

        epoch.NotifyLocalBump(newEpoch);
        await auth.WriteAuditAsync(actor.LoginGuid, actor.Username, "SESSION_REVOKED", "SESSION", sessionId.ToString(), null,
            JsonSerializer.Serialize(new { userId = id, byAdmin = true }), AuthCookieHelper.GetClientIp(HttpContext), null, ct);
        return Ok(new { ok = true, signedOutCurrent = actor.SessionId == sessionId });
    }

    [HttpGet("permissions")]
    public async Task<IActionResult> PermissionsCatalogue(CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out _, out var denied, RoleNames.SuperAdmin))
            return denied!;

        var customRoles = await auth.GetCustomRolesCatalogAsync(includeDistinctCounts: false, ct);
        return Ok(new
        {
            ok = true,
            keys = PermissionCatalogue.Keys,
            builtInRoles = PermissionCatalogue.BuiltInRoles,
            customRoles = customRoles.Select(r => new
            {
                id = r.Id,
                name = r.Name,
                description = r.Description,
                enabled = r.Enabled,
                permissions = r.Permissions
            }).ToArray(),
            adminPages = new[]
            {
                new { id = "users", label = "Users", allowedRoles = new[] { RoleNames.SuperAdmin }, readOnlyFor = Array.Empty<string>() },
                new { id = "roles", label = "Roles", allowedRoles = new[] { RoleNames.SuperAdmin }, readOnlyFor = Array.Empty<string>() },
                new { id = "permissions", label = "Permissions", allowedRoles = new[] { RoleNames.SuperAdmin }, readOnlyFor = Array.Empty<string>() },
                new { id = "branches", label = "Branches", allowedRoles = new[] { RoleNames.SuperAdmin }, readOnlyFor = Array.Empty<string>() },
                new { id = "zones", label = "Zones", allowedRoles = new[] { RoleNames.SuperAdmin }, readOnlyFor = Array.Empty<string>() }
            }
        });
    }

    [HttpGet("roles")]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out _, out var denied, RoleNames.SuperAdmin))
            return denied!;

        var roleCatalog = await auth.GetAllRolesCatalogAsync(includeDistinctCounts: true, ct);
        await using var c = await db.CreateOpenConnectionAsync(ct);
        await using var cmd = Query(c, null, @"
SELECT UR.LoginGUID, UR.RoleId, 'ALL' AS ScopeType, 0 AS ScopeId
FROM auth.UserRoles AS UR
JOIN auth.Roles AS R ON R.RoleId = UR.RoleId
WHERE R.IsSystem = 0;
SELECT S.LoginGUID,S.LastSeenAtUtc,S.IpAddress,S.SessionId,S.CreatedAtUtc,S.UserAgent FROM auth.Sessions S JOIN dbo.LoginUsers U ON S.LoginGUID=U.LoginGUID
WHERE S.SecurityStamp=U.SecurityStamp AND S.RevokedAtUtc IS NULL AND S.ExpiresAtUtc>SYSUTCDATETIME()
AND S.AbsoluteExpiresAtUtc>SYSUTCDATETIME() ORDER BY S.LastSeenAtUtc DESC;
");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var assignments = new List<Assignment>();
        while (await reader.ReadAsync(ct))
            assignments.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt32(3), false));
        await reader.NextResultAsync(ct);
        var sessions = new List<object>();
        while (await reader.ReadAsync(ct))
        {
            var rawUa = reader.IsDBNull(5) ? null : reader.GetString(5);
            string? loc = null;
            string? ua = rawUa;
            if (!string.IsNullOrEmpty(rawUa))
            {
                var idx = rawUa.IndexOf(" || ", StringComparison.Ordinal);
                if (idx >= 0) { loc = rawUa[..idx].Trim(); ua = rawUa[(idx + 4)..].Trim(); }
            }
            sessions.Add(new
            {
                userId = reader.GetGuid(0),
                lastSeen = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                ip = reader[2].ToString(),
                sessionId = reader.GetGuid(3),
                createdAtUtc = DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc),
                location = loc,
                userAgent = ua
            });
        }
        var sessionLimits = (await auth.GetAllUserSessionLimitsAsync(ct)).ToDictionary(kv => kv.Key.ToString(), kv => new { maxSessions = kv.Value.MaxSessions, policy = kv.Value.Policy });
        return Ok(new
        {
            keys = PermissionCatalogue.AllKeys,
            readOnly = _options.AdminAccessReadOnly,
            roles = roleCatalog.Select(r => new
            {
                id = r.Id,
                name = r.Name,
                description = r.Description,
                enabled = r.Enabled,
                isSystem = r.IsSystem,
                permissions = r.Permissions,
                revision = r.Revision,
                distinctAssigneeCount = r.DistinctAssigneeCount
            }).ToArray(),
            assignments,
            sessions,
            sessionLimits
        });
    }

    [HttpGet("users/{id:guid}/access")]
    public async Task<IActionResult> GetUserAccess(Guid id, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out _, out var denied, RoleNames.SuperAdmin))
            return denied!;

        var snapshot = await auth.GetUserAccessSnapshotAsync(id, ct);
        if (snapshot is null)
            return NotFound(new { ok = false, code = "USER_NOT_FOUND", error = "User not found." });

        Response.Headers.ETag = snapshot.AccessEtag;
        return Ok(new
        {
            ok = true,
            user = snapshot,
            capabilities = new
            {
                permanentUserDeletion = _options.AllowPermanentUserDeletion,
                adminAccessReadOnly = _options.AdminAccessReadOnly
            }
        });
    }

    [HttpPut("users/{id:guid}/access")]
    public async Task<IActionResult> UpdateUserAccess(Guid id, [FromBody] UpdateUserAccessRequest? request, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (ReadOnlyPausedResult() is { } paused) return paused;

        var preStatus = AuthCookieHelper.TryParseStrongIfMatch(HttpContext, "acc-", out var token);
        if (preStatus != PreconditionStatus.Valid || token is null)
            return PreconditionErrorResult(preStatus, "PRECONDITION_REQUIRED", "Supply If-Match with the user's current access ETag.");

        if (request is null || request.Roles is null)
            return BadRequest(new { ok = false, error = "Roles are required." });

        var grants = request.CustomGrants ?? [];
        if (request.Roles.Count == 0 || request.Roles.Any(r => !RoleNames.AllHumanRoles.Contains(r.Trim(), StringComparer.Ordinal)))
            return BadRequest(new { ok = false, error = "Choose at least one valid built-in role." });

        if (grants.Any(g => g.RoleId <= 0))
            return BadRequest(new { ok = false, error = "Each custom grant must specify a valid role." });

        var derived = RoleScopeRules.Derive(request.Roles.Select(r => r.Trim()), request.LocationsId);
        if (derived is null)
            return BadRequest(new { ok = false, error = "Branch users need a branch." });
        request = request with { Scopes = derived, CustomGrants = RoleScopeRules.GlobalGrants(grants) };

        var res = await auth.UpdateUserAccessAsync(
            id,
            request,
            AuthCookieHelper.FormatStrongETag("acc-", token),
            actor.LoginGuid!.Value,
            actor.Username ?? "unknown",
            AuthCookieHelper.GetClientIp(HttpContext),
            ct);

        if (res.StatusCode == 200 && res.Snapshot is not null)
        {
            if (res.NewEpoch.HasValue) epoch.NotifyLocalBump(res.NewEpoch.Value);
            Response.Headers.ETag = res.Snapshot.AccessEtag;
            return Ok(new { ok = true, noOp = res.NoOp, user = res.Snapshot });
        }

        return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message, user = res.Snapshot });
    }

    [HttpPut("users/{id:guid}/status")]
    public async Task<IActionResult> UpdateUserStatus(Guid id, [FromBody] UpdateUserStatusRequest? request, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (ReadOnlyPausedResult() is { } paused) return paused;

        var preStatus = AuthCookieHelper.TryParseStrongIfMatch(HttpContext, "acc-", out var token);
        if (preStatus != PreconditionStatus.Valid || token is null)
            return PreconditionErrorResult(preStatus, "PRECONDITION_REQUIRED", "Supply If-Match with the user's current access ETag.");

        if (request is null || request.Status is not (0 or 1))
            return BadRequest(new { ok = false, error = "Status must be 0 or 1." });

        var res = await auth.UpdateUserStatusAsync(
            id,
            request.Status,
            AuthCookieHelper.FormatStrongETag("acc-", token),
            actor.LoginGuid!.Value,
            actor.Username ?? "unknown",
            AuthCookieHelper.GetClientIp(HttpContext),
            ct);

        if (res.StatusCode == 200 && res.Snapshot is not null)
        {
            if (res.NewEpoch.HasValue) epoch.NotifyLocalBump(res.NewEpoch.Value);
            Response.Headers.ETag = res.Snapshot.AccessEtag;
            return Ok(new { ok = true, noOp = res.NoOp, user = res.Snapshot });
        }

        return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message, user = res.Snapshot });
    }

    [HttpPut("users/{id:guid}/session-limit")]
    public async Task<IActionResult> SetSessionLimit(Guid id, SessionLimitRequest input, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (ReadOnlyPausedResult() is { } paused) return paused;

        if (input.MaxSessions < 0 || input.MaxSessions > 20)
            return BadRequest(new { error = "Max sessions must be between 0 (unlimited) and 20." });
        var policy = string.Equals(input.Policy, "block_new", StringComparison.OrdinalIgnoreCase) ? "block_new" : "evict_oldest";
        await auth.SetUserSessionLimitAuditedAsync(
            id,
            input.MaxSessions,
            policy,
            actor.LoginGuid!.Value,
            actor.Username ?? "unknown",
            AuthCookieHelper.GetClientIp(HttpContext),
            ct);
        return Ok(new { ok = true, maxSessions = input.MaxSessions, policy });
    }

    [HttpGet("security-overview")]
    public async Task<IActionResult> SecurityOverview(CancellationToken ct)
    {
        if (!TryRequireAuditRead(out var currentActor, out var denied))
            return denied!;

        var limits = await auth.GetAllUserSessionLimitsAsync(ct);
        await using var c = await db.CreateOpenConnectionAsync(ct);
        await using var cmd = Query(c, null, @"
SELECT S.SessionId, S.LoginGUID, U.LoginUser, U.LoginName, ISNULL(U.TotpEnabled, 0) AS TotpEnabled,
       S.IpAddress, S.UserAgent, S.CreatedAtUtc, S.LastSeenAtUtc,
       (SELECT STRING_AGG(R.RoleName, ',') FROM auth.UserRoles UR JOIN auth.Roles R ON R.RoleId = UR.RoleId WHERE UR.LoginGUID = U.LoginGUID) AS Roles
FROM auth.Sessions S
JOIN dbo.LoginUsers U ON U.LoginGUID = S.LoginGUID
WHERE S.SecurityStamp = U.SecurityStamp
  AND S.RevokedAtUtc IS NULL
  AND S.ExpiresAtUtc > SYSUTCDATETIME()
  AND S.AbsoluteExpiresAtUtc > SYSUTCDATETIME()
  AND ISNULL(U.Status, 1) = 1
ORDER BY S.LastSeenAtUtc DESC;

SELECT COUNT(*) FROM dbo.LoginUsers WHERE ISNULL(Status, 1) = 1;
SELECT COUNT(*) FROM dbo.LoginUsers WHERE ISNULL(Status, 1) = 1 AND ISNULL(TotpEnabled, 0) = 1;
SELECT COUNT(*) FROM audit.ChangeLog WHERE Action = 'LOGIN_FAILED' AND OccurredAtUtc >= DATEADD(hour, -24, SYSUTCDATETIME());
SELECT COUNT(*) FROM audit.ChangeLog WHERE Action = 'SESSION_LIMIT_EXCEEDED' AND OccurredAtUtc >= DATEADD(hour, -24, SYSUTCDATETIME());
");
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var activeSessions = new List<object>();
        var distinctUsers = new HashSet<Guid>();
        while (await reader.ReadAsync(ct))
        {
            var userId = reader.GetGuid(1);
            distinctUsers.Add(userId);
            var rawUa = reader.IsDBNull(6) ? null : reader.GetString(6);
            string? loc = null; string? ua = rawUa;
            if (!string.IsNullOrEmpty(rawUa))
            {
                var idx = rawUa.IndexOf(" || ", StringComparison.Ordinal);
                if (idx >= 0) { loc = rawUa[..idx].Trim(); ua = rawUa[(idx + 4)..].Trim(); }
            }
            var rolesArr = reader.IsDBNull(9) ? Array.Empty<string>() : reader.GetString(9).Split(',', StringSplitOptions.RemoveEmptyEntries);
            limits.TryGetValue(userId, out var lim);
            var sessionId = reader.GetGuid(0);
            activeSessions.Add(new
            {
                sessionId,
                userId,
                username = reader[2].ToString(),
                displayName = reader[3].ToString(),
                totpEnabled = Convert.ToInt32(reader[4]) == 1,
                ipAddress = reader.IsDBNull(5) ? null : reader.GetString(5),
                location = loc,
                userAgent = ua,
                createdAtUtc = DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc),
                lastSeenAtUtc = DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc),
                roles = rolesArr,
                maxSessions = (lim ?? UserSessionLimit.Default).MaxSessions,
                sessionPolicy = (lim ?? UserSessionLimit.Default).Policy,
                isCurrentUser = userId == currentActor.LoginGuid!.Value,
                isCurrentSession = currentActor.SessionId.HasValue && sessionId == currentActor.SessionId.Value
            });
        }
        await reader.NextResultAsync(ct); int totalActiveUsers = await reader.ReadAsync(ct) ? reader.GetInt32(0) : 0;
        await reader.NextResultAsync(ct); int usersWith2FA = await reader.ReadAsync(ct) ? reader.GetInt32(0) : 0;
        await reader.NextResultAsync(ct); int failedLogins24h = await reader.ReadAsync(ct) ? reader.GetInt32(0) : 0;
        await reader.NextResultAsync(ct); int limitEvents24h = await reader.ReadAsync(ct) ? reader.GetInt32(0) : 0;

        var ipBans = await ipBan.ListAsync(ct);
        var activeIpBans = ipBans.Count(b => b.IsBanned);

        return Ok(new
        {
            summary = new
            {
                totalActiveSessions = activeSessions.Count,
                uniqueActiveUsers = distinctUsers.Count,
                usersWith2FA,
                totalActiveUsers,
                failedLogins24h,
                limitEvents24h,
                activeIpBans
            },
            activeSessions,
            ipBans
        });
    }

    [HttpGet("ip-bans")]
    public async Task<IActionResult> ListIpBans(CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out _, out var denied, RoleNames.SuperAdmin))
            return denied!;

        var bans = await ipBan.ListAsync(ct);
        return Ok(new { ok = true, bans });
    }

    [HttpDelete("ip-bans/{*ip}")]
    public async Task<IActionResult> ClearIpBan(string ip, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;

        if (string.IsNullOrWhiteSpace(ip))
            return BadRequest(new { ok = false, error = "IP address is required." });

        var clientIp = ip.Trim();
        if (!System.Net.IPAddress.TryParse(clientIp, out var parsed))
            return BadRequest(new { ok = false, error = "Invalid IP address." });

        clientIp = parsed.ToString();
        await ipBan.ClearFailuresAsync(clientIp, ct);
        await auth.WriteAuditAsync(
            actor.LoginGuid,
            actor.Username,
            "IP_BAN_CLEARED",
            "IP",
            clientIp,
            null,
            null,
            AuthCookieHelper.GetClientIp(HttpContext),
            null,
            ct);
        return Ok(new { ok = true, ip = clientIp });
    }

    async Task<IActionResult> Mutate(PpsPrincipal actor, string action, Guid? user, int role, string sql, object detail, CancellationToken ct, params (string, object)[] args)
    {
        await using var c = await db.CreateOpenWriteConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            await using var cmd = Query(c, tx, sql + @"
UPDATE U SET SecurityStamp=NEWID() FROM dbo.LoginUsers U
WHERE U.LoginGUID=@User OR (@User IS NULL AND EXISTS(SELECT 1 FROM auth.UserRoles A WHERE A.RoleId=@Role AND A.LoginGUID=U.LoginGUID));
UPDATE auth.RevocationEpoch SET Epoch=Epoch+1,UpdatedAtUtc=SYSUTCDATETIME() WHERE Id=1;
INSERT audit.ChangeLog(ActorLoginGUID,ActorUsername,Action,EntityType,EntityId,AfterJson,IpAddress)
VALUES(@Actor,@Name,@Action,CASE WHEN @User IS NULL THEN 'ROLE' ELSE 'USER' END,
COALESCE(CONVERT(nvarchar(36),@User),CONVERT(nvarchar(20),@Role)),@Detail,@Ip);",
                ("Actor", actor.LoginGuid!.Value), ("Name", actor.Username!), ("Action", action),
                ("User", (object?)user ?? DBNull.Value), ("Role", role), ("Detail", JsonSerializer.Serialize(detail)),
                ("Ip", AuthCookieHelper.GetClientIp(HttpContext) ?? ""));
            cmd.Parameters["@User"].DbType = DbType.Guid;
            foreach (var (key, value) in args)
            {
                var p = cmd.CreateParameter(); p.ParameterName = "@" + key; p.Value = value; cmd.Parameters.Add(p);
            }
            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbException)
        {
            return Conflict(new { error = "Change failed. Check for duplicate names, invalid assignments or records in use." });
        }
        epoch.NotifyLocalBump(await auth.GetRevocationEpochAsync(ct));
        return Ok(new { ok = true });
    }

    [HttpPut("roles")]
    public async Task<IActionResult> Save(RoleEdit r, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (ReadOnlyPausedResult() is { } paused) return paused;

        if (string.IsNullOrWhiteSpace(r.Name)
            || r.Description?.Length > 256
            || RoleNames.AllHumanRoles.Append(RoleNames.DisplayDevice).Contains(r.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            || r.Name.Trim().Length > 64
            || !PermissionCatalogue.ValidateCustomRolePermissions(r.Permissions, out _))
        {
            return BadRequest(new { ok = false, error = "Use a unique role name and include read access for each selected module." });
        }

        byte[]? expectedRev = null;
        if (r.Id > 0)
        {
            var preStatus = AuthCookieHelper.TryParseRoleRevisionIfMatch(HttpContext, out expectedRev);
            if (preStatus != PreconditionStatus.Valid || expectedRev is null)
                return PreconditionErrorResult(preStatus, "PRECONDITION_REQUIRED", "Supply If-Match with the role's current revision ETag.");
        }
        else if (Request.Headers.ContainsKey("If-Match"))
        {
            return BadRequest(new { ok = false, code = "MALFORMED_ETAG", error = "Do not supply If-Match when creating a new role." });
        }

        var res = await auth.SaveCustomRoleAsync(
            r.Id,
            r.Name,
            r.Description ?? "",
            r.Enabled,
            r.Permissions,
            expectedRev,
            actor.LoginGuid!.Value,
            actor.Username ?? "unknown",
            AuthCookieHelper.GetClientIp(HttpContext),
            ct);

        if (res.StatusCode == 200 && res.Role is not null)
        {
            if (res.NewEpoch.HasValue) epoch.NotifyLocalBump(res.NewEpoch.Value);
            Response.Headers.ETag = res.Role.Revision;
            return Ok(new { ok = true, noOp = res.NoOp, role = res.Role });
        }

        return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message });
    }

    [HttpDelete("roles/{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (ReadOnlyPausedResult() is { } paused) return paused;

        var preStatus = AuthCookieHelper.TryParseRoleRevisionIfMatch(HttpContext, out var expectedRev);
        if (preStatus != PreconditionStatus.Valid || expectedRev is null)
            return PreconditionErrorResult(preStatus, "PRECONDITION_REQUIRED", "Supply If-Match with the role's current revision ETag.");

        var res = await auth.DeleteCustomRoleAsync(
            id,
            expectedRev,
            actor.LoginGuid!.Value,
            actor.Username ?? "unknown",
            AuthCookieHelper.GetClientIp(HttpContext),
            ct);

        if (res.StatusCode == 200)
        {
            if (res.NewEpoch.HasValue) epoch.NotifyLocalBump(res.NewEpoch.Value);
            return Ok(new { ok = true });
        }

        return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message });
    }

    [HttpPut("assignments")]
    public async Task<IActionResult> Assign(Assignment a, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (ReadOnlyPausedResult() is { } paused) return paused;

        if (a.Scope == "ALL" ? a.ScopeId != 0 : a.Scope is not ("LOCATION" or "ZONE") || a.ScopeId <= 0)
            return BadRequest(new { ok = false, error = "Invalid scope or target ID." });

        var preStatus = AuthCookieHelper.TryParseStrongIfMatch(HttpContext, "acc-", out var token);
        if (preStatus == PreconditionStatus.Missing)
        {
            var code = _options.RejectLegacyUnversionedAdminWrites ? "CLIENT_RELOAD_REQUIRED" : "PRECONDITION_REQUIRED";
            return StatusCode(StatusCodes.Status428PreconditionRequired, new { ok = false, code, error = "Your admin session is out of date. Reload the page before saving." });
        }
        if (preStatus != PreconditionStatus.Valid || token is null)
            return PreconditionErrorResult(preStatus, "PRECONDITION_REQUIRED", "Supply If-Match.");

        var res = await auth.AssignCustomRoleLegacyAsync(
            a.UserId,
            a.RoleId,
            a.Scope,
            a.ScopeId,
            a.Remove,
            AuthCookieHelper.FormatStrongETag("acc-", token),
            actor.LoginGuid!.Value,
            actor.Username ?? "unknown",
            AuthCookieHelper.GetClientIp(HttpContext),
            ct);

        if (res.StatusCode == 200)
        {
            if (res.NewEpoch.HasValue) epoch.NotifyLocalBump(res.NewEpoch.Value);
            if (!string.IsNullOrEmpty(res.ETag)) Response.Headers.ETag = res.ETag;
            return Ok(new { ok = true, noOp = res.NoOp });
        }

        return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message });
    }

    [HttpPut("users/{id:guid}")]
    public async Task<IActionResult> Edit(Guid id, Profile profile, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (ReadOnlyPausedResult() is { } paused) return paused;

        if (string.IsNullOrWhiteSpace(profile.Username) || string.IsNullOrWhiteSpace(profile.DisplayName))
            return BadRequest(new { ok = false, error = "Username and display name are required." });

        var preStatus = AuthCookieHelper.TryParseStrongIfMatch(HttpContext, "prof-", out var token);
        if (preStatus != PreconditionStatus.Valid || token is null)
            return PreconditionErrorResult(preStatus, "PRECONDITION_REQUIRED", "Supply If-Match with the user's current profile ETag.");

        var res = await auth.UpdateUserProfileAsync(
            id,
            new UpdateUserProfileRequest(profile.Username, profile.DisplayName),
            AuthCookieHelper.FormatStrongETag("prof-", token),
            actor.LoginGuid!.Value,
            actor.Username ?? "unknown",
            AuthCookieHelper.GetClientIp(HttpContext),
            ct);

        if (res.StatusCode == 200 && res.Snapshot is not null)
        {
            if (res.NewEpoch.HasValue) epoch.NotifyLocalBump(res.NewEpoch.Value);
            Response.Headers.ETag = res.Snapshot.ProfileEtag;
            return Ok(new { ok = true, noOp = res.NoOp, user = res.Snapshot });
        }

        return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message, user = res.Snapshot });
    }

    [HttpPost("users/{id:guid}/password"), EnableRateLimiting("LiveDisplayPolicy")]
    public async Task<IActionResult> Password(Guid id, Reset input, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (actor.LoginGuid == id) return StatusCode(403, new { ok = false, error = "Use My security to change your own password." });
        if (ReadOnlyPausedResult() is { } paused) return paused;

        var admin = await auth.GetUserByIdAsync(actor.LoginGuid!.Value, ct);
        if (admin == null || string.IsNullOrWhiteSpace(input.CurrentPassword) || !PasswordHasher.Verify(input.CurrentPassword, admin.PasswordHashV2) ||
            admin.TotpEnabled && (totp.UnprotectSecret(admin.TotpSecretEnc) is not string secret || !TotpService.VerifyCode(secret, input.Code)))
            return StatusCode(403, new { ok = false, error = "Administrator password or authenticator code is invalid." });
        if (string.IsNullOrWhiteSpace(input.NewPassword) || input.NewPassword.Length < 10)
            return BadRequest(new { ok = false, error = "New password must be at least 10 characters." });
        return await Mutate(actor, "PASSWORD_RESET", id, 0, @"UPDATE dbo.LoginUsers SET PasswordHashV2=@Hash,PendingTotp=NULL,PendingUntil=NULL,FailedLoginCount=0,LockoutEndUtc=NULL,
    PasswordChangedAtUtc=SYSUTCDATETIME(),MustChangePassword=CASE WHEN CannotChangePassword=1 THEN 0 ELSE @Must END WHERE LoginGUID=@User;
IF @@ROWCOUNT<>1 THROW 51000,'Unknown user',1;", new { id, mustChangePassword = input.MustChangePassword }, ct, ("Hash", PasswordHasher.Hash(input.NewPassword)), ("Must", input.MustChangePassword));
    }

    [HttpGet("users/{id:guid}/account-options")]
    public async Task<IActionResult> GetAccountOptions(Guid id, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out _, out var denied, RoleNames.SuperAdmin))
            return denied!;
        await using var c = await db.CreateOpenConnectionAsync(ct);
        await using var cmd = Query(c, null, @"
SELECT U.MustChangePassword, U.CannotChangePassword, U.PasswordNeverExpires, U.PasswordChangedAtUtc, ISNULL(C.PasswordMaxAgeDays, 0)
FROM dbo.LoginUsers AS U LEFT JOIN dbo.Companies AS C ON C.CompanyId = 1
WHERE U.LoginGUID = @User;", ("User", id));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return NotFound(new { ok = false, error = "Unknown user." });
        DateTime? changedAt = r.IsDBNull(3) ? null : DateTime.SpecifyKind(r.GetDateTime(3), DateTimeKind.Utc);
        var maxAge = r.GetInt32(4);
        var neverExpires = r.GetBoolean(2) || r.GetBoolean(1);
        DateTime? expiresAt = !neverExpires && maxAge > 0 && changedAt.HasValue ? changedAt.Value.AddDays(maxAge) : null;
        return Ok(new
        {
            ok = true,
            options = new AccountOptions(r.GetBoolean(0), r.GetBoolean(1), r.GetBoolean(2)),
            passwordChangedAtUtc = changedAt,
            passwordExpiresAtUtc = expiresAt,
            maxAgeDays = maxAge
        });
    }

    [HttpPut("users/{id:guid}/account-options")]
    public async Task<IActionResult> SetAccountOptions(Guid id, AccountOptions input, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (ReadOnlyPausedResult() is { } paused) return paused;
        if (input.MustChangePassword && input.CannotChangePassword)
            return BadRequest(new { ok = false, error = "\"User must change password\" and \"User cannot change password\" cannot both be ticked." });
        if (actor.LoginGuid == id && (input.MustChangePassword || input.CannotChangePassword))
            return BadRequest(new { ok = false, error = "Use My security to manage your own password." });

        await using (var c = await db.CreateOpenWriteConnectionAsync(ct))
        {
            await using var tx = await c.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await using var cmd = Query(c, tx, @"
DECLARE @Before NVARCHAR(400) = (SELECT MustChangePassword AS mustChangePassword, CannotChangePassword AS cannotChangePassword, PasswordNeverExpires AS passwordNeverExpires
    FROM dbo.LoginUsers WITH (UPDLOCK, HOLDLOCK) WHERE LoginGUID = @User FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);
IF @Before IS NULL THROW 51000, 'Unknown user', 1;
UPDATE dbo.LoginUsers SET MustChangePassword = @Must, CannotChangePassword = @Cannot, PasswordNeverExpires = @Never WHERE LoginGUID = @User;
INSERT audit.ChangeLog(ActorLoginGUID, ActorUsername, Action, EntityType, EntityId, BeforeJson, AfterJson, IpAddress)
VALUES(@Actor, @Name, N'USER_ACCOUNT_OPTIONS_UPDATED', N'USER', CONVERT(nvarchar(36), @User), @Before, @After, @Ip);",
                ("User", id), ("Must", input.MustChangePassword), ("Cannot", input.CannotChangePassword), ("Never", input.PasswordNeverExpires),
                ("Actor", actor.LoginGuid!.Value), ("Name", actor.Username ?? "unknown"),
                ("After", JsonSerializer.Serialize(new { mustChangePassword = input.MustChangePassword, cannotChangePassword = input.CannotChangePassword, passwordNeverExpires = input.PasswordNeverExpires })),
                ("Ip", AuthCookieHelper.GetClientIp(HttpContext) ?? ""));
            try
            {
                await cmd.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
            }
            catch (DbException)
            {
                return NotFound(new { ok = false, error = "Unknown user." });
            }
        }
        return await GetAccountOptions(id, ct);
    }

    [HttpGet("password-policy")]
    public async Task<IActionResult> GetPasswordPolicy(CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out _, out var denied, RoleNames.SuperAdmin))
            return denied!;
        await using var c = await db.CreateOpenConnectionAsync(ct);
        await using var cmd = Query(c, null, "SELECT ISNULL((SELECT PasswordMaxAgeDays FROM dbo.Companies WHERE CompanyId = 1), 0);");
        return Ok(new { ok = true, maxAgeDays = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) });
    }

    [HttpPut("password-policy")]
    public async Task<IActionResult> SetPasswordPolicy(PasswordPolicyInput input, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (ReadOnlyPausedResult() is { } paused) return paused;
        if (input.MaxAgeDays is < 0 or > 3650)
            return BadRequest(new { ok = false, error = "Password expiry must be between 0 (never) and 3650 days." });

        await using var c = await db.CreateOpenWriteConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await using var cmd = Query(c, tx, @"
DECLARE @Before INT = (SELECT PasswordMaxAgeDays FROM dbo.Companies WITH (UPDLOCK, HOLDLOCK) WHERE CompanyId = 1);
UPDATE dbo.Companies SET PasswordMaxAgeDays = @Days, UpdatedOn = SYSUTCDATETIME() WHERE CompanyId = 1;
INSERT audit.ChangeLog(ActorLoginGUID, ActorUsername, Action, EntityType, EntityId, BeforeJson, AfterJson, IpAddress)
VALUES(@Actor, @Name, N'PASSWORD_POLICY_UPDATED', N'COMPANY', N'1',
       CASE WHEN @Before IS NULL THEN NULL ELSE CONCAT(N'{""passwordMaxAgeDays"":', @Before, N'}') END,
       CONCAT(N'{""passwordMaxAgeDays"":', @Days, N'}'), @Ip);",
            ("Days", input.MaxAgeDays), ("Actor", actor.LoginGuid!.Value), ("Name", actor.Username ?? "unknown"),
            ("Ip", AuthCookieHelper.GetClientIp(HttpContext) ?? ""));
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Ok(new { ok = true, maxAgeDays = input.MaxAgeDays });
    }

    [HttpPost("users/{id:guid}/totp/reset")]
    public async Task<IActionResult> ResetUserTotp(Guid id, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (ReadOnlyPausedResult() is { } paused) return paused;
        return await Mutate(actor, "TOTP_RESET", id, 0, @"UPDATE dbo.LoginUsers SET TotpEnabled=0,TotpSecretEnc=NULL,PendingTotp=NULL,PendingUntil=NULL WHERE LoginGUID=@User;
IF @@ROWCOUNT<>1 THROW 51000,'Unknown user',1;
DELETE auth.Sessions WHERE LoginGUID=@User;", new { id }, ct);
    }

    [HttpDelete("users/{id:guid}")]
    public async Task<IActionResult> DeleteUser(Guid id, [FromQuery] string? confirmUsername, CancellationToken ct)
    {
        if (!TryRequireHumanRoles(out var actor, out var denied, RoleNames.SuperAdmin))
            return denied!;
        if (ReadOnlyPausedResult() is { } paused) return paused;

        if (!_options.AllowPermanentUserDeletion)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                ok = false,
                code = "USER_DELETE_DISABLED",
                error = "Permanent user deletion is unavailable until database deletion checks are enabled."
            });
        }

        if (actor.LoginGuid == id)
            return StatusCode(403, new { ok = false, code = "SELF_DELETE_BLOCKED", error = "You cannot delete your own account." });

        var preStatus = AuthCookieHelper.TryParseStrongIfMatch(HttpContext, "acct-", out var token);
        if (preStatus != PreconditionStatus.Valid || token is null)
            return PreconditionErrorResult(preStatus, "PRECONDITION_REQUIRED", "Supply If-Match with the account's current deletion ETag.");

        var confirmation = Request.Headers["X-Confirm-Username"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(confirmation)) confirmation = confirmUsername;
        if (string.IsNullOrWhiteSpace(confirmation))
            return BadRequest(new { ok = false, code = "CONFIRMATION_REQUIRED", error = "Type the target username to confirm permanent deletion." });

        var res = await auth.DeleteUserAtomicallyAsync(
            id,
            confirmation,
            AuthCookieHelper.FormatStrongETag("acct-", token),
            actor.LoginGuid!.Value,
            actor.Username ?? "unknown",
            AuthCookieHelper.GetClientIp(HttpContext),
            ct);

        if (res.StatusCode == 200)
        {
            if (res.NewEpoch.HasValue) epoch.NotifyLocalBump(res.NewEpoch.Value);
            return Ok(new { ok = true, message = res.Message });
        }

        return StatusCode(res.StatusCode, new { ok = false, code = res.Code, error = res.Message });
    }
}

using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Services.Auth;

namespace LiveExchangeRates.Repositories.Implementations;

public sealed partial class SqlAuthRepository
{
    private static string HashToken(string raw)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToBase64String(bytes, 0, 16)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    public static string ComputeAccessEtag(Guid loginGuid, long accessVersion) =>
        AuthCookieHelper.FormatStrongETag("acc-", HashToken($"acc|{loginGuid:N}|{accessVersion}"));

    public static string ComputeProfileEtag(Guid loginGuid, long profileVersion) =>
        AuthCookieHelper.FormatStrongETag("prof-", HashToken($"prof|{loginGuid:N}|{profileVersion}"));

    public static string ComputeAccountEtag(Guid loginGuid, long profileVersion, long accessVersion, string username) =>
        AuthCookieHelper.FormatStrongETag("acct-", HashToken($"acct|{loginGuid:N}|{profileVersion}|{accessVersion}|{username.Trim().ToLowerInvariant()}"));

    private static async Task<bool> LocationExistsAsync(DbConnection conn, DbTransaction? tx, int locationId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(1) FROM dbo.Locations WHERE Id = @Id;";
        AddIntParam(cmd, "@Id", locationId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0;
    }

    private static async Task<bool> ZoneExistsAsync(DbConnection conn, DbTransaction? tx, int zoneId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(1) FROM dbo.Zones WHERE ZoneID = @Id;";
        AddIntParam(cmd, "@Id", zoneId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0;
    }

    private static async Task<string?> ValidateScopeTargetsAsync(
        DbConnection conn,
        DbTransaction tx,
        IReadOnlyList<UserScopeEntry> scopes,
        CancellationToken ct)
    {
        foreach (var scope in scopes)
        {
            var st = scope.ScopeType.Trim().ToUpperInvariant();
            if (st == "ZONE")
            {
                if (!scope.ZoneId.HasValue || scope.ZoneId.Value <= 0 || !await ZoneExistsAsync(conn, tx, scope.ZoneId.Value, ct))
                {
                    return $"Zone #{scope.ZoneId} does not exist.";
                }
            }
            else if (st == "LOCATION")
            {
                if (!scope.LocationId.HasValue || scope.LocationId.Value <= 0 || !await LocationExistsAsync(conn, tx, scope.LocationId.Value, ct))
                {
                    return $"Branch location #{scope.LocationId} does not exist.";
                }
            }
        }
        return null;
    }

    private static async Task MutateSessionPolicyMapAsync(
        DbConnection conn,
        DbTransaction tx,
        Guid loginGuid,
        UserSessionLimit? newLimit,
        Guid updatedBy,
        CancellationToken ct)
    {
        string? existingJson = null;
        await using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT TOP (1) ConfigJson FROM display.Settings WITH (UPDLOCK, HOLDLOCK) WHERE ScopeType = N'GLOBAL' AND ScopeId = 999;";
            existingJson = await sel.ExecuteScalarAsync(ct) as string;
        }

        var map = new Dictionary<Guid, UserSessionLimit>();
        if (!string.IsNullOrWhiteSpace(existingJson))
        {
            try
            {
                var doc = JsonSerializer.Deserialize<SessionPolicyEnvelope>(existingJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (doc?.Users is not null)
                {
                    foreach (var (k, v) in doc.Users)
                    {
                        if (Guid.TryParse(k, out var gid) && v is not null && v.MaxSessions > 0)
                        {
                            var pol = string.Equals(v.Policy, "block_new", StringComparison.OrdinalIgnoreCase) ? "block_new" : "evict_oldest";
                            map[gid] = new UserSessionLimit(Math.Clamp(v.MaxSessions, 1, 20), pol);
                        }
                    }
                }
            }
            catch
            {
                // Preserve clean map if existing JSON was corrupted
            }
        }

        if (newLimit is null || newLimit.MaxSessions <= 0)
        {
            if (!map.Remove(loginGuid))
            {
                return;
            }
        }
        else
        {
            var pol = string.Equals(newLimit.Policy, "block_new", StringComparison.OrdinalIgnoreCase) ? "block_new" : "evict_oldest";
            map[loginGuid] = new UserSessionLimit(Math.Clamp(newLimit.MaxSessions, 1, 20), pol);
        }

        var usersDict = map.ToDictionary(kv => kv.Key.ToString(), kv => new { maxSessions = kv.Value.MaxSessions, policy = kv.Value.Policy });
        var json = JsonSerializer.Serialize(new { users = usersDict });

        await using var upsert = conn.CreateCommand();
        upsert.Transaction = tx;
        upsert.CommandText = @"
MERGE display.Settings AS dst
USING (SELECT N'GLOBAL' AS ScopeType, 999 AS ScopeId) AS src
   ON dst.ScopeType = src.ScopeType AND dst.ScopeId = src.ScopeId
WHEN MATCHED THEN
    UPDATE SET ConfigJson = @Json, UpdatedBy = @UpdatedBy, UpdatedAtUtc = SYSUTCDATETIME()
WHEN NOT MATCHED THEN
    INSERT (ScopeType, ScopeId, Revision, ConfigJson, UpdatedBy)
    VALUES (N'GLOBAL', 999, N'session-policies', @Json, @UpdatedBy);";
        AddParam(upsert, "@Json", json);
        AddGuidParam(upsert, "@UpdatedBy", updatedBy);
        await upsert.ExecuteNonQueryAsync(ct);
    }

    public async Task SetUserSessionLimitAuditedAsync(
        Guid loginGuid,
        int maxSessions,
        string policy,
        Guid updatedBy,
        string? updatedByUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        var normalizedPolicy = string.Equals(policy, "block_new", StringComparison.OrdinalIgnoreCase) ? "block_new" : "evict_oldest";
        var targetLimit = maxSessions <= 0 ? null : new UserSessionLimit(Math.Clamp(maxSessions, 1, 20), normalizedPolicy);

        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            await MutateSessionPolicyMapAsync(conn, tx, loginGuid, targetLimit, updatedBy, cancellationToken);
            if (!string.IsNullOrWhiteSpace(updatedByUsername))
            {
                await InsertAuditAsync(
                    conn,
                    tx,
                    updatedBy,
                    updatedByUsername,
                    "SESSION_LIMIT_UPDATED",
                    "USER",
                    loginGuid.ToString(),
                    null,
                    JsonSerializer.Serialize(new { maxSessions = targetLimit?.MaxSessions ?? 0, policy = normalizedPolicy }),
                    ipAddress,
                    null,
                    cancellationToken);
            }
            await tx.CommitAsync(cancellationToken);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private async Task<UserAccessSnapshot?> ReadUserAccessSnapshotInTxAsync(
        DbConnection conn,
        DbTransaction tx,
        Guid loginGuid,
        bool lockUserRow,
        CancellationToken ct)
    {
        string username;
        string displayName;
        int? locationsId;
        int status;
        bool totpEnabled;
        long profileVersion;
        long accessVersion;

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            var hints = lockUserRow ? "WITH (UPDLOCK, HOLDLOCK)" : string.Empty;
            cmd.CommandText = $@"
SELECT LoginUser, ISNULL(LoginName, LoginUser), LocationsId, ISNULL(Status, 1), ISNULL(TotpEnabled, 0),
       ISNULL(ProfileVersion, 1), ISNULL(AccessVersion, 1)
FROM dbo.LoginUsers {hints}
WHERE LoginGUID = @LoginGUID;";
            AddGuidParam(cmd, "@LoginGUID", loginGuid);

            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct))
            {
                return null;
            }

            username = r.GetString(0).Trim();
            displayName = r.GetString(1).Trim();
            locationsId = r.IsDBNull(2) ? null : r.GetInt32(2);
            status = r.GetInt32(3);
            totpEnabled = r.GetBoolean(4);
            profileVersion = r.GetInt64(5);
            accessVersion = r.GetInt64(6);
        }

        var builtInRoles = new List<string>();
        await using (var rCmd = conn.CreateCommand())
        {
            rCmd.Transaction = tx;
            rCmd.CommandText = @"
SELECT R.RoleName
FROM auth.UserRoles AS UR
JOIN auth.Roles AS R ON R.RoleId = UR.RoleId
WHERE UR.LoginGUID = @LoginGUID
  AND NOT EXISTS (SELECT 1 FROM auth.CustomRoles AS C WHERE C.RoleId = R.RoleId)
ORDER BY R.RoleName;";
            AddGuidParam(rCmd, "@LoginGUID", loginGuid);
            await using var rr = await rCmd.ExecuteReaderAsync(ct);
            while (await rr.ReadAsync(ct))
            {
                builtInRoles.Add(rr.GetString(0).Trim());
            }
        }

        var scopes = new List<UserScopeEntry>();
        await using (var sCmd = conn.CreateCommand())
        {
            sCmd.Transaction = tx;
            sCmd.CommandText = @"
SELECT ScopeType, ZoneId, LocationId
FROM auth.UserScopes
WHERE LoginGUID = @LoginGUID
ORDER BY ScopeType, ZoneId, LocationId;";
            AddGuidParam(sCmd, "@LoginGUID", loginGuid);
            await using var sr = await sCmd.ExecuteReaderAsync(ct);
            while (await sr.ReadAsync(ct))
            {
                scopes.Add(new UserScopeEntry(
                    sr.GetString(0).Trim().ToUpperInvariant(),
                    sr.IsDBNull(1) ? null : sr.GetInt32(1),
                    sr.IsDBNull(2) ? null : sr.GetInt32(2)));
            }
        }

        var customGrants = new List<UserCustomGrantEntry>();
        await using (var gCmd = conn.CreateCommand())
        {
            gCmd.Transaction = tx;
            gCmd.CommandText = @"
SELECT RS.RoleId, R.RoleName, C.Enabled, C.Revision, RS.ScopeType, RS.ScopeId
FROM auth.RoleScopes AS RS
JOIN auth.Roles AS R ON R.RoleId = RS.RoleId
JOIN auth.CustomRoles AS C ON C.RoleId = RS.RoleId
WHERE RS.LoginGUID = @LoginGUID
ORDER BY R.RoleName, RS.ScopeType, RS.ScopeId;";
            AddGuidParam(gCmd, "@LoginGUID", loginGuid);
            await using var gr = await gCmd.ExecuteReaderAsync(ct);
            while (await gr.ReadAsync(ct))
            {
                var revBytes = (byte[])gr.GetValue(3);
                customGrants.Add(new UserCustomGrantEntry(
                    gr.GetInt32(0),
                    gr.GetString(1).Trim(),
                    gr.GetBoolean(2),
                    AuthCookieHelper.FormatRoleRevisionETag(revBytes),
                    gr.GetString(4).Trim().ToUpperInvariant(),
                    gr.GetInt32(5)));
            }
        }

        var sessions = new List<UserSessionSummary>();
        await using (var sesCmd = conn.CreateCommand())
        {
            sesCmd.Transaction = tx;
            sesCmd.CommandText = @"
SELECT S.SessionId, S.CreatedAtUtc, S.LastSeenAtUtc, S.ExpiresAtUtc, S.IpAddress, S.UserAgent
FROM auth.Sessions AS S
JOIN dbo.LoginUsers AS U ON U.LoginGUID = S.LoginGUID
WHERE S.LoginGUID = @LoginGUID
  AND S.SecurityStamp = U.SecurityStamp
  AND S.RevokedAtUtc IS NULL
  AND S.ExpiresAtUtc > SYSUTCDATETIME()
  AND S.AbsoluteExpiresAtUtc > SYSUTCDATETIME()
ORDER BY S.LastSeenAtUtc DESC;";
            AddGuidParam(sesCmd, "@LoginGUID", loginGuid);
            await using var sr = await sesCmd.ExecuteReaderAsync(ct);
            while (await sr.ReadAsync(ct))
            {
                sessions.Add(new UserSessionSummary(
                    sr.GetGuid(0),
                    DateTime.SpecifyKind(sr.GetDateTime(1), DateTimeKind.Utc),
                    DateTime.SpecifyKind(sr.GetDateTime(2), DateTimeKind.Utc),
                    DateTime.SpecifyKind(sr.GetDateTime(3), DateTimeKind.Utc),
                    sr.IsDBNull(4) ? null : sr.GetString(4),
                    sr.IsDBNull(5) ? null : sr.GetString(5)));
            }
        }

        var sessionLimit = new UserSessionLimit(0, "evict_oldest");
        await using (var limCmd = conn.CreateCommand())
        {
            limCmd.Transaction = tx;
            limCmd.CommandText = "SELECT TOP (1) ConfigJson FROM display.Settings WHERE ScopeType = N'GLOBAL' AND ScopeId = 999;";
            var json = await limCmd.ExecuteScalarAsync(ct) as string;
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    var doc = JsonSerializer.Deserialize<SessionPolicyEnvelope>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (doc?.Users is not null && doc.Users.TryGetValue(loginGuid.ToString(), out var entry) && entry is not null && entry.MaxSessions > 0)
                    {
                        var pol = string.Equals(entry.Policy, "block_new", StringComparison.OrdinalIgnoreCase) ? "block_new" : "evict_oldest";
                        sessionLimit = new UserSessionLimit(Math.Clamp(entry.MaxSessions, 1, 20), pol);
                    }
                }
                catch { }
            }
        }

        return new UserAccessSnapshot(
            loginGuid,
            username,
            displayName,
            status,
            locationsId,
            totpEnabled,
            profileVersion,
            accessVersion,
            ComputeAccessEtag(loginGuid, accessVersion),
            ComputeProfileEtag(loginGuid, profileVersion),
            ComputeAccountEtag(loginGuid, profileVersion, accessVersion, username),
            builtInRoles,
            scopes,
            customGrants,
            sessions,
            sessionLimit);
    }

    public async Task<UserAccessSnapshot?> GetUserAccessSnapshotAsync(Guid loginGuid, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var snapshot = await ReadUserAccessSnapshotInTxAsync(conn, tx, loginGuid, lockUserRow: false, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return snapshot;
    }

    public async Task<UserAccessMutationResult> UpdateUserAccessAsync(
        Guid loginGuid,
        UpdateUserAccessRequest request,
        string expectedAccessEtag,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        var normalizedRoles = request.Roles.Select(r => r.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var normalizedScopes = request.Scopes
            .Select(s => new UserScopeEntry(s.ScopeType.Trim().ToUpperInvariant(), s.ZoneId, s.LocationId))
            .Distinct()
            .ToList();
        var normalizedGrants = request.CustomGrants
            .Select(g => new UserCustomGrantInput(g.RoleId, g.Scope.Trim().ToUpperInvariant(), g.ScopeId, g.ExpectedRoleRevision?.Trim()))
            .GroupBy(g => (g.RoleId, g.Scope, g.ScopeId))
            .Select(grp => grp.First())
            .ToList();

        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            var current = await ReadUserAccessSnapshotInTxAsync(conn, tx, loginGuid, lockUserRow: true, cancellationToken);
            if (current is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return new UserAccessMutationResult(404, "USER_NOT_FOUND", "User not found.");
            }

            if (!string.Equals(current.AccessEtag, expectedAccessEtag, StringComparison.Ordinal))
            {
                await tx.RollbackAsync(cancellationToken);
                return new UserAccessMutationResult(412, "STALE_ACCESS", "Access changed since you loaded this user. Reload and review before saving.", current);
            }

            if (request.LocationsId.HasValue)
            {
                if (request.LocationsId.Value <= 0 || !await LocationExistsAsync(conn, tx, request.LocationsId.Value, cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new UserAccessMutationResult(400, "UNKNOWN_LOCATION", $"Primary branch #{request.LocationsId.Value} does not exist.");
                }
            }

            var scopeErr = await ValidateScopeTargetsAsync(conn, tx, normalizedScopes, cancellationToken);
            if (scopeErr is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return new UserAccessMutationResult(400, "UNKNOWN_SCOPE_TARGET", scopeErr);
            }

            foreach (var grant in normalizedGrants)
            {
                if (grant.Scope == "ZONE" && !await ZoneExistsAsync(conn, tx, grant.ScopeId, cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new UserAccessMutationResult(400, "UNKNOWN_ZONE", $"Zone #{grant.ScopeId} does not exist.");
                }
                if (grant.Scope == "LOCATION" && !await LocationExistsAsync(conn, tx, grant.ScopeId, cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new UserAccessMutationResult(400, "UNKNOWN_LOCATION", $"Branch #{grant.ScopeId} does not exist.");
                }
            }

            // Lock custom roles and validate newly added grants (enabled + revision check; existing disabled grants may remain or be removed).
            var existingGrantKeys = current.CustomGrants
                .Select(g => (g.RoleId, g.Scope, g.ScopeId))
                .ToHashSet();

            var lockedRoles = new Dictionary<int, (bool Enabled, string RevisionEtag)>();
            foreach (var roleId in normalizedGrants.Select(g => g.RoleId).Distinct())
            {
                await using var rCmd = conn.CreateCommand();
                rCmd.Transaction = tx;
                rCmd.CommandText = "SELECT Enabled, Revision FROM auth.CustomRoles WITH (UPDLOCK, HOLDLOCK) WHERE RoleId = @RoleId;";
                AddIntParam(rCmd, "@RoleId", roleId);
                await using var rr = await rCmd.ExecuteReaderAsync(cancellationToken);
                if (!await rr.ReadAsync(cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new UserAccessMutationResult(400, "UNKNOWN_CUSTOM_ROLE", $"Custom role #{roleId} does not exist.");
                }
                lockedRoles[roleId] = (rr.GetBoolean(0), AuthCookieHelper.FormatRoleRevisionETag((byte[])rr.GetValue(1)));
            }

            foreach (var grant in normalizedGrants)
            {
                var isNew = !existingGrantKeys.Contains((grant.RoleId, grant.Scope, grant.ScopeId));
                var (enabled, revEtag) = lockedRoles[grant.RoleId];
                if (isNew && !enabled)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new UserAccessMutationResult(409, "ROLE_DISABLED", "Cannot grant a disabled custom role. Reload and choose an enabled role.", current);
                }
                if (!string.IsNullOrEmpty(grant.ExpectedRoleRevision) && !string.Equals(grant.ExpectedRoleRevision, revEtag, StringComparison.Ordinal))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new UserAccessMutationResult(412, "STALE_ROLE_REVISION", "A selected custom role was modified since you loaded this user. Reload and review before granting.", current);
                }
            }

            // Check no-op
            var sameLocations = current.LocationsId == request.LocationsId;
            var sameRoles = new HashSet<string>(current.BuiltInRoles, StringComparer.OrdinalIgnoreCase).SetEquals(normalizedRoles);
            var sameScopes = current.Scopes
                .Select(s => (s.ScopeType, s.ZoneId, s.LocationId))
                .ToHashSet()
                .SetEquals(normalizedScopes.Select(s => (s.ScopeType, s.ZoneId, s.LocationId)));
            var sameGrants = existingGrantKeys.SetEquals(normalizedGrants.Select(g => (g.RoleId, g.Scope, g.ScopeId)));

            if (sameLocations && sameRoles && sameScopes && sameGrants)
            {
                await tx.CommitAsync(cancellationToken);
                return new UserAccessMutationResult(200, "NO_OP", "No access changes detected.", current, NoOp: true);
            }

            // Guard last active SuperAdmin
            if (current.Status == 1
                && current.BuiltInRoles.Contains(RoleNames.SuperAdmin, StringComparer.OrdinalIgnoreCase)
                && !normalizedRoles.Contains(RoleNames.SuperAdmin, StringComparer.OrdinalIgnoreCase))
            {
                await using var guard = conn.CreateCommand();
                guard.Transaction = tx;
                guard.CommandText = @"
SELECT COUNT(1)
FROM dbo.LoginUsers AS U WITH (UPDLOCK, HOLDLOCK)
JOIN auth.UserRoles AS UR WITH (UPDLOCK, HOLDLOCK) ON U.LoginGUID = UR.LoginGUID
JOIN auth.Roles AS R ON R.RoleId = UR.RoleId
WHERE R.RoleName = N'SuperAdmin'
  AND ISNULL(U.Status, 1) = 1
  AND U.LoginGUID <> @Guid;";
                AddGuidParam(guard, "@Guid", loginGuid);
                if (Convert.ToInt32(await guard.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new UserAccessMutationResult(409, "LAST_SUPERADMIN", "Cannot remove SuperAdmin from the last active SuperAdmin.", current);
                }
            }

            await using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = @"
UPDATE dbo.LoginUsers
SET LocationsId = @LocId,
    AccessVersion = AccessVersion + 1,
    SecurityStamp = NEWID()
WHERE LoginGUID = @Guid;";
                AddGuidParam(upd, "@Guid", loginGuid);
                AddNullableIntParam(upd, "@LocId", request.LocationsId);
                await upd.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = @"
DELETE FROM auth.RoleScopes WHERE LoginGUID = @Guid;
DELETE FROM auth.UserRoles WHERE LoginGUID = @Guid;
DELETE FROM auth.UserScopes WHERE LoginGUID = @Guid;";
                AddGuidParam(del, "@Guid", loginGuid);
                await del.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var roleName in normalizedRoles)
            {
                await using var insRole = conn.CreateCommand();
                insRole.Transaction = tx;
                insRole.CommandText = @"
INSERT INTO auth.UserRoles (LoginGUID, RoleId, AssignedBy)
SELECT @Guid, RoleId, @AssignedBy FROM auth.Roles WHERE RoleName = @RoleName;";
                AddGuidParam(insRole, "@Guid", loginGuid);
                AddParam(insRole, "@RoleName", roleName);
                AddGuidParam(insRole, "@AssignedBy", actorGuid);
                if (await insRole.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new InvalidOperationException($"Missing built-in role '{roleName}'.");
                }
            }

            foreach (var scope in normalizedScopes)
            {
                await using var insScope = conn.CreateCommand();
                insScope.Transaction = tx;
                insScope.CommandText = @"
INSERT INTO auth.UserScopes (LoginGUID, ScopeType, ZoneId, LocationId)
VALUES (@Guid, @ScopeType, @ZoneId, @LocationId);";
                AddGuidParam(insScope, "@Guid", loginGuid);
                AddParam(insScope, "@ScopeType", scope.ScopeType);
                AddNullableIntParam(insScope, "@ZoneId", scope.ScopeType == "ZONE" ? scope.ZoneId : null);
                AddNullableIntParam(insScope, "@LocationId", scope.ScopeType == "LOCATION" ? scope.LocationId : null);
                await insScope.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var customRoleId in normalizedGrants.Select(g => g.RoleId).Distinct())
            {
                await using var insCr = conn.CreateCommand();
                insCr.Transaction = tx;
                insCr.CommandText = "INSERT INTO auth.UserRoles (LoginGUID, RoleId, AssignedBy) VALUES (@Guid, @RoleId, @AssignedBy);";
                AddGuidParam(insCr, "@Guid", loginGuid);
                AddIntParam(insCr, "@RoleId", customRoleId);
                AddGuidParam(insCr, "@AssignedBy", actorGuid);
                await insCr.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var grant in normalizedGrants)
            {
                await using var insGrant = conn.CreateCommand();
                insGrant.Transaction = tx;
                insGrant.CommandText = "INSERT INTO auth.RoleScopes (LoginGUID, RoleId, ScopeType, ScopeId) VALUES (@Guid, @RoleId, @ScopeType, @ScopeId);";
                AddGuidParam(insGrant, "@Guid", loginGuid);
                AddIntParam(insGrant, "@RoleId", grant.RoleId);
                AddParam(insGrant, "@ScopeType", grant.Scope);
                AddIntParam(insGrant, "@ScopeId", grant.ScopeId);
                await insGrant.ExecuteNonQueryAsync(cancellationToken);
            }

            long newEpoch;
            await using (var ep = conn.CreateCommand())
            {
                ep.Transaction = tx;
                ep.CommandText = "UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() OUTPUT INSERTED.Epoch WHERE Id = 1;";
                newEpoch = Convert.ToInt64(await ep.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }

            var beforeJson = JsonSerializer.Serialize(new
            {
                locationsId = current.LocationsId,
                roles = current.BuiltInRoles,
                scopes = current.Scopes,
                customGrants = current.CustomGrants.Select(g => new { g.RoleId, g.Scope, g.ScopeId })
            });
            var afterJson = JsonSerializer.Serialize(new
            {
                locationsId = request.LocationsId,
                roles = normalizedRoles,
                scopes = normalizedScopes,
                customGrants = normalizedGrants.Select(g => new { g.RoleId, g.Scope, g.ScopeId })
            });

            await InsertAuditAsync(conn, tx, actorGuid, actorUsername, "USER_ACCESS_UPDATED", "USER", loginGuid.ToString(), beforeJson, afterJson, ipAddress, null, cancellationToken);

            var updated = await ReadUserAccessSnapshotInTxAsync(conn, tx, loginGuid, lockUserRow: false, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new UserAccessMutationResult(200, "OK", "Access updated.", updated, NoOp: false, NewEpoch: newEpoch);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<UserAccessMutationResult> UpdateUserStatusAsync(
        Guid loginGuid,
        int status,
        string expectedAccessEtag,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        if (loginGuid == actorGuid && status == 0)
        {
            return new UserAccessMutationResult(403, "SELF_DISABLE_BLOCKED", "You cannot disable your own account.");
        }

        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            var current = await ReadUserAccessSnapshotInTxAsync(conn, tx, loginGuid, lockUserRow: true, cancellationToken);
            if (current is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return new UserAccessMutationResult(404, "USER_NOT_FOUND", "User not found.");
            }

            if (!string.Equals(current.AccessEtag, expectedAccessEtag, StringComparison.Ordinal))
            {
                await tx.RollbackAsync(cancellationToken);
                return new UserAccessMutationResult(412, "STALE_ACCESS", "Account access or status changed since you loaded it. Reload before continuing.", current);
            }

            if (current.Status == status)
            {
                await tx.CommitAsync(cancellationToken);
                return new UserAccessMutationResult(200, "NO_OP", "Status unchanged.", current, NoOp: true);
            }

            if (status == 0 && current.BuiltInRoles.Contains(RoleNames.SuperAdmin, StringComparer.OrdinalIgnoreCase))
            {
                await using var guard = conn.CreateCommand();
                guard.Transaction = tx;
                guard.CommandText = @"
SELECT COUNT(1)
FROM dbo.LoginUsers AS U WITH (UPDLOCK, HOLDLOCK)
JOIN auth.UserRoles AS UR WITH (UPDLOCK, HOLDLOCK) ON U.LoginGUID = UR.LoginGUID
JOIN auth.Roles AS R ON R.RoleId = UR.RoleId
WHERE R.RoleName = N'SuperAdmin'
  AND ISNULL(U.Status, 1) = 1
  AND U.LoginGUID <> @Guid;";
                AddGuidParam(guard, "@Guid", loginGuid);
                if (Convert.ToInt32(await guard.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new UserAccessMutationResult(409, "LAST_SUPERADMIN", "Cannot disable the last active SuperAdmin.", current);
                }
            }

            await using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = @"
UPDATE dbo.LoginUsers
SET Status = @Status,
    AccessVersion = AccessVersion + 1,
    SecurityStamp = NEWID()
WHERE LoginGUID = @Guid;";
                AddGuidParam(upd, "@Guid", loginGuid);
                AddIntParam(upd, "@Status", status);
                await upd.ExecuteNonQueryAsync(cancellationToken);
            }

            if (status == 0)
            {
                await using var revSes = conn.CreateCommand();
                revSes.Transaction = tx;
                revSes.CommandText = "UPDATE auth.Sessions SET RevokedAtUtc = SYSUTCDATETIME() WHERE LoginGUID = @Guid AND RevokedAtUtc IS NULL;";
                AddGuidParam(revSes, "@Guid", loginGuid);
                await revSes.ExecuteNonQueryAsync(cancellationToken);
            }

            long newEpoch;
            await using (var ep = conn.CreateCommand())
            {
                ep.Transaction = tx;
                ep.CommandText = "UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() OUTPUT INSERTED.Epoch WHERE Id = 1;";
                newEpoch = Convert.ToInt64(await ep.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }

            await InsertAuditAsync(
                conn,
                tx,
                actorGuid,
                actorUsername,
                "USER_STATUS_UPDATED",
                "USER",
                loginGuid.ToString(),
                JsonSerializer.Serialize(new { status = current.Status }),
                JsonSerializer.Serialize(new { status }),
                ipAddress,
                null,
                cancellationToken);

            var updated = await ReadUserAccessSnapshotInTxAsync(conn, tx, loginGuid, lockUserRow: false, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new UserAccessMutationResult(200, "OK", status == 1 ? "User enabled." : "User disabled.", updated, NoOp: false, NewEpoch: newEpoch);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<UserAccessMutationResult> UpdateUserProfileAsync(
        Guid loginGuid,
        UpdateUserProfileRequest request,
        string expectedProfileEtag,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        var nextUser = request.Username.Trim();
        var nextDisplay = request.DisplayName.Trim();

        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            var current = await ReadUserAccessSnapshotInTxAsync(conn, tx, loginGuid, lockUserRow: true, cancellationToken);
            if (current is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return new UserAccessMutationResult(404, "USER_NOT_FOUND", "User not found.");
            }

            if (!string.Equals(current.ProfileEtag, expectedProfileEtag, StringComparison.Ordinal))
            {
                await tx.RollbackAsync(cancellationToken);
                return new UserAccessMutationResult(412, "STALE_PROFILE", "Profile changed since you loaded this user. Reload before saving.", current);
            }

            if (string.Equals(current.Username, nextUser, StringComparison.Ordinal)
                && string.Equals(current.DisplayName, nextDisplay, StringComparison.Ordinal))
            {
                await tx.CommitAsync(cancellationToken);
                return new UserAccessMutationResult(200, "NO_OP", "No profile changes detected.", current, NoOp: true);
            }

            await using (var dup = conn.CreateCommand())
            {
                dup.Transaction = tx;
                dup.CommandText = "SELECT COUNT(1) FROM dbo.LoginUsers WITH (UPDLOCK, HOLDLOCK) WHERE LOWER(LTRIM(RTRIM(LoginUser))) = LOWER(@Login) AND LoginGUID <> @Guid;";
                AddParam(dup, "@Login", nextUser);
                AddGuidParam(dup, "@Guid", loginGuid);
                if (Convert.ToInt32(await dup.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new UserAccessMutationResult(409, "USERNAME_CONFLICT", $"Username '{nextUser}' is already in use.");
                }
            }

            await using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = @"
UPDATE dbo.LoginUsers
SET LoginUser = @Login,
    LoginName = @Display,
    ProfileVersion = ProfileVersion + 1,
    SecurityStamp = NEWID()
WHERE LoginGUID = @Guid;";
                AddParam(upd, "@Login", nextUser);
                AddParam(upd, "@Display", nextDisplay);
                AddGuidParam(upd, "@Guid", loginGuid);
                await upd.ExecuteNonQueryAsync(cancellationToken);
            }

            long newEpoch;
            await using (var ep = conn.CreateCommand())
            {
                ep.Transaction = tx;
                ep.CommandText = "UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() OUTPUT INSERTED.Epoch WHERE Id = 1;";
                newEpoch = Convert.ToInt64(await ep.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }

            await InsertAuditAsync(
                conn,
                tx,
                actorGuid,
                actorUsername,
                "PROFILE_EDITED",
                "USER",
                loginGuid.ToString(),
                JsonSerializer.Serialize(new { username = current.Username, displayName = current.DisplayName }),
                JsonSerializer.Serialize(new { username = nextUser, displayName = nextDisplay }),
                ipAddress,
                null,
                cancellationToken);

            var updated = await ReadUserAccessSnapshotInTxAsync(conn, tx, loginGuid, lockUserRow: false, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new UserAccessMutationResult(200, "OK", "Profile updated.", updated, NoOp: false, NewEpoch: newEpoch);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<DeleteUserResult> DeleteUserAtomicallyAsync(
        Guid loginGuid,
        string confirmUsername,
        string expectedAccountEtag,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        if (loginGuid == actorGuid)
        {
            return new DeleteUserResult(403, "SELF_DELETE_BLOCKED", "You cannot delete your own account.");
        }

        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            string currentUsername;
            long profileVersion;
            long accessVersion;

            await using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = @"
SELECT LTRIM(RTRIM(LoginUser)), ISNULL(ProfileVersion, 1), ISNULL(AccessVersion, 1)
FROM dbo.LoginUsers WITH (UPDLOCK, HOLDLOCK)
WHERE LoginGUID = @Guid;";
                AddGuidParam(sel, "@Guid", loginGuid);
                await using var r = await sel.ExecuteReaderAsync(cancellationToken);
                if (!await r.ReadAsync(cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new DeleteUserResult(404, "USER_NOT_FOUND", "User not found.");
                }
                currentUsername = r.GetString(0);
                profileVersion = r.GetInt64(1);
                accessVersion = r.GetInt64(2);
            }

            var currentAccountEtag = ComputeAccountEtag(loginGuid, profileVersion, accessVersion, currentUsername);
            if (!string.Equals(currentAccountEtag, expectedAccountEtag, StringComparison.Ordinal))
            {
                await tx.RollbackAsync(cancellationToken);
                return new DeleteUserResult(412, "STALE_ACCOUNT", "Account changed since you loaded it. Reload and review before deleting.");
            }

            // Clean up any session-limit policy entry in GLOBAL:999 inside the same serialized transaction.
            await MutateSessionPolicyMapAsync(conn, tx, loginGuid, null, actorGuid, cancellationToken);

            int spStatus;
            string spCode;
            string spMessage;
            long? newEpoch;

            await using (var sp = conn.CreateCommand())
            {
                sp.Transaction = tx;
                sp.CommandText = "admin.DeleteUser";
                sp.CommandType = CommandType.StoredProcedure;
                AddGuidParam(sp, "@TargetLoginGUID", loginGuid);
                AddParam(sp, "@ExpectedUsername", confirmUsername.Trim());
                var pProf = sp.CreateParameter(); pProf.ParameterName = "@ExpectedProfileVersion"; pProf.DbType = DbType.Int64; pProf.Value = profileVersion; sp.Parameters.Add(pProf);
                var pAcc = sp.CreateParameter(); pAcc.ParameterName = "@ExpectedAccessVersion"; pAcc.DbType = DbType.Int64; pAcc.Value = accessVersion; sp.Parameters.Add(pAcc);
                AddGuidParam(sp, "@ActorLoginGUID", actorGuid);
                AddParam(sp, "@ActorUsername", actorUsername);
                AddParam(sp, "@IpAddress", ipAddress);

                await using var sr = await sp.ExecuteReaderAsync(cancellationToken);
                if (!await sr.ReadAsync(cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new DeleteUserResult(500, "DELETE_FAILED", "Unexpected empty response from admin.DeleteUser.");
                }
                spStatus = sr.GetInt32(0);
                spCode = sr.GetString(1);
                spMessage = sr.GetString(2);
                newEpoch = sr.IsDBNull(3) ? null : sr.GetInt64(3);
            }

            if (spStatus != 200)
            {
                await tx.RollbackAsync(cancellationToken);
                return new DeleteUserResult(spStatus, spCode, spMessage);
            }

            await tx.CommitAsync(cancellationToken);
            return new DeleteUserResult(200, spCode, spMessage, newEpoch);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<IReadOnlyList<CustomRoleCatalogItem>> GetCustomRolesCatalogAsync(bool includeDistinctCounts, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = includeDistinctCounts
            ? @"
SELECT R.RoleId, R.RoleName, ISNULL(R.Description, N''), C.Enabled, C.Revision,
       (SELECT STRING_AGG(P.PermissionKey, ',') FROM auth.RolePermissions AS P WHERE P.RoleId = R.RoleId) AS Perms,
       (SELECT COUNT(DISTINCT LoginGUID) FROM (
            SELECT RS.LoginGUID FROM auth.RoleScopes AS RS WHERE RS.RoleId = R.RoleId
            UNION
            SELECT UR.LoginGUID FROM auth.UserRoles AS UR WHERE UR.RoleId = R.RoleId
       ) AS Assigned) AS AssigneeCount
FROM auth.Roles AS R
JOIN auth.CustomRoles AS C ON C.RoleId = R.RoleId
ORDER BY R.RoleName;"
            : @"
SELECT R.RoleId, R.RoleName, ISNULL(R.Description, N''), C.Enabled, C.Revision,
       (SELECT STRING_AGG(P.PermissionKey, ',') FROM auth.RolePermissions AS P WHERE P.RoleId = R.RoleId) AS Perms,
       0 AS AssigneeCount
FROM auth.Roles AS R
JOIN auth.CustomRoles AS C ON C.RoleId = R.RoleId
ORDER BY R.RoleName;";

        var list = new List<CustomRoleCatalogItem>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            var revBytes = (byte[])r.GetValue(4);
            var perms = r.IsDBNull(5)
                ? Array.Empty<string>()
                : r.GetString(5).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).OrderBy(k => k, StringComparer.Ordinal).ToArray();
            list.Add(new CustomRoleCatalogItem(
                r.GetInt32(0),
                r.GetString(1).Trim(),
                r.GetString(2).Trim(),
                r.GetBoolean(3),
                perms,
                AuthCookieHelper.FormatRoleRevisionETag(revBytes),
                r.GetInt32(6)));
        }
        return list;
    }

    public async Task<CustomRoleMutationResult> SaveCustomRoleAsync(
        int roleId,
        string name,
        string description,
        bool enabled,
        IReadOnlyList<string> permissions,
        byte[]? expectedRevision,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        var cleanName = name.Trim();
        var cleanDesc = description.Trim();
        var cleanPerms = permissions.Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray();

        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            int targetRoleId = roleId;
            string? currentName = null;
            string? currentDesc = null;
            bool currentEnabled = false;
            byte[]? currentRev = null;
            var currentPerms = new List<string>();

            if (roleId > 0)
            {
                await using (var sel = conn.CreateCommand())
                {
                    sel.Transaction = tx;
                    sel.CommandText = @"
SELECT R.RoleName, ISNULL(R.Description, N''), C.Enabled, C.Revision
FROM auth.Roles AS R WITH (UPDLOCK, HOLDLOCK)
LEFT JOIN auth.CustomRoles AS C WITH (UPDLOCK, HOLDLOCK) ON C.RoleId = R.RoleId
WHERE R.RoleId = @RoleId;";
                    AddIntParam(sel, "@RoleId", roleId);
                    await using var r = await sel.ExecuteReaderAsync(cancellationToken);
                    if (!await r.ReadAsync(cancellationToken))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return new CustomRoleMutationResult(404, "ROLE_NOT_FOUND", "Custom role not found.");
                    }
                    if (r.IsDBNull(2))
                    {
                        await tx.RollbackAsync(cancellationToken);
                        return new CustomRoleMutationResult(403, "PROTECTED_ROLE", "Built-in roles cannot be edited.");
                    }
                    currentName = r.GetString(0).Trim();
                    currentDesc = r.GetString(1).Trim();
                    currentEnabled = r.GetBoolean(2);
                    currentRev = (byte[])r.GetValue(3);
                }

                if (expectedRevision is null || !currentRev.AsSpan().SequenceEqual(expectedRevision))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new CustomRoleMutationResult(412, "STALE_ROLE_REVISION", "This role changed since you loaded it. Reload before saving.");
                }

                await using (var pCmd = conn.CreateCommand())
                {
                    pCmd.Transaction = tx;
                    pCmd.CommandText = "SELECT PermissionKey FROM auth.RolePermissions WHERE RoleId = @RoleId ORDER BY PermissionKey;";
                    AddIntParam(pCmd, "@RoleId", roleId);
                    await using var pr = await pCmd.ExecuteReaderAsync(cancellationToken);
                    while (await pr.ReadAsync(cancellationToken))
                    {
                        currentPerms.Add(pr.GetString(0).Trim());
                    }
                }

                if (string.Equals(currentName, cleanName, StringComparison.Ordinal)
                    && string.Equals(currentDesc, cleanDesc, StringComparison.Ordinal)
                    && currentEnabled == enabled
                    && currentPerms.SequenceEqual(cleanPerms, StringComparer.Ordinal))
                {
                    var noOpItem = new CustomRoleCatalogItem(
                        targetRoleId,
                        currentName!,
                        currentDesc!,
                        currentEnabled,
                        currentPerms,
                        AuthCookieHelper.FormatRoleRevisionETag(currentRev!),
                        0);
                    await tx.CommitAsync(cancellationToken);
                    return new CustomRoleMutationResult(200, "NO_OP", "No role changes detected.", noOpItem, NoOp: true);
                }
            }

            await using (var dup = conn.CreateCommand())
            {
                dup.Transaction = tx;
                dup.CommandText = "SELECT COUNT(1) FROM auth.Roles WITH (UPDLOCK, HOLDLOCK) WHERE LOWER(LTRIM(RTRIM(RoleName))) = LOWER(@Name) AND RoleId <> @RoleId;";
                AddParam(dup, "@Name", cleanName);
                AddIntParam(dup, "@RoleId", targetRoleId);
                if (Convert.ToInt32(await dup.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new CustomRoleMutationResult(409, "ROLE_NAME_CONFLICT", $"Role name '{cleanName}' is already in use.");
                }
            }

            if (targetRoleId == 0)
            {
                await using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = @"
INSERT INTO auth.Roles (RoleName, Description) VALUES (@Name, @Desc);
DECLARE @NewId INT = CONVERT(int, SCOPE_IDENTITY());
INSERT INTO auth.CustomRoles (RoleId, Enabled) VALUES (@NewId, @Enabled);
SELECT @NewId;";
                AddParam(ins, "@Name", cleanName);
                AddParam(ins, "@Desc", cleanDesc);
                var pEn = ins.CreateParameter(); pEn.ParameterName = "@Enabled"; pEn.DbType = DbType.Boolean; pEn.Value = enabled; ins.Parameters.Add(pEn);
                targetRoleId = Convert.ToInt32(await ins.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }
            else
            {
                await using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = @"
UPDATE auth.Roles SET RoleName = @Name, Description = @Desc WHERE RoleId = @RoleId;
UPDATE auth.CustomRoles SET Enabled = @Enabled WHERE RoleId = @RoleId;";
                AddIntParam(upd, "@RoleId", targetRoleId);
                AddParam(upd, "@Name", cleanName);
                AddParam(upd, "@Desc", cleanDesc);
                var pEn = upd.CreateParameter(); pEn.ParameterName = "@Enabled"; pEn.DbType = DbType.Boolean; pEn.Value = enabled; upd.Parameters.Add(pEn);
                await upd.ExecuteNonQueryAsync(cancellationToken);

                await using var delPerm = conn.CreateCommand();
                delPerm.Transaction = tx;
                delPerm.CommandText = "DELETE FROM auth.RolePermissions WHERE RoleId = @RoleId;";
                AddIntParam(delPerm, "@RoleId", targetRoleId);
                await delPerm.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var key in cleanPerms)
            {
                await using var insPerm = conn.CreateCommand();
                insPerm.Transaction = tx;
                insPerm.CommandText = "INSERT INTO auth.RolePermissions (RoleId, PermissionKey) VALUES (@RoleId, @Key);";
                AddIntParam(insPerm, "@RoleId", targetRoleId);
                AddParam(insPerm, "@Key", key);
                await insPerm.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var stamp = conn.CreateCommand())
            {
                stamp.Transaction = tx;
                stamp.CommandText = @"
UPDATE U SET SecurityStamp = NEWID()
FROM dbo.LoginUsers AS U
WHERE EXISTS (SELECT 1 FROM auth.UserRoles AS UR WHERE UR.RoleId = @RoleId AND UR.LoginGUID = U.LoginGUID);";
                AddIntParam(stamp, "@RoleId", targetRoleId);
                await stamp.ExecuteNonQueryAsync(cancellationToken);
            }

            long newEpoch;
            await using (var ep = conn.CreateCommand())
            {
                ep.Transaction = tx;
                ep.CommandText = "UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() OUTPUT INSERTED.Epoch WHERE Id = 1;";
                newEpoch = Convert.ToInt64(await ep.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }

            byte[] savedRev;
            int assigneeCount;
            await using (var readBack = conn.CreateCommand())
            {
                readBack.Transaction = tx;
                readBack.CommandText = @"
SELECT C.Revision,
       (SELECT COUNT(DISTINCT LoginGUID) FROM (
            SELECT RS.LoginGUID FROM auth.RoleScopes AS RS WHERE RS.RoleId = @RoleId
            UNION
            SELECT UR.LoginGUID FROM auth.UserRoles AS UR WHERE UR.RoleId = @RoleId
       ) AS A)
FROM auth.CustomRoles AS C WHERE C.RoleId = @RoleId;";
                AddIntParam(readBack, "@RoleId", targetRoleId);
                await using var rr = await readBack.ExecuteReaderAsync(cancellationToken);
                await rr.ReadAsync(cancellationToken);
                savedRev = (byte[])rr.GetValue(0);
                assigneeCount = rr.GetInt32(1);
            }

            await InsertAuditAsync(
                conn,
                tx,
                actorGuid,
                actorUsername,
                roleId == 0 ? "ROLE_CREATED" : "ROLE_SAVED",
                "ROLE",
                targetRoleId.ToString(CultureInfo.InvariantCulture),
                roleId == 0 ? null : JsonSerializer.Serialize(new { name = currentName, description = currentDesc, enabled = currentEnabled, permissions = currentPerms }),
                JsonSerializer.Serialize(new { name = cleanName, description = cleanDesc, enabled, permissions = cleanPerms }),
                ipAddress,
                null,
                cancellationToken);

            await tx.CommitAsync(cancellationToken);
            var item = new CustomRoleCatalogItem(targetRoleId, cleanName, cleanDesc, enabled, cleanPerms, AuthCookieHelper.FormatRoleRevisionETag(savedRev), assigneeCount);
            return new CustomRoleMutationResult(200, "OK", "Role saved.", item, NoOp: false, NewEpoch: newEpoch);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<CustomRoleMutationResult> DeleteCustomRoleAsync(
        int roleId,
        byte[] expectedRevision,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            string roleName;
            byte[] currentRev;

            await using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = @"
SELECT R.RoleName, C.Revision
FROM auth.Roles AS R WITH (UPDLOCK, HOLDLOCK)
LEFT JOIN auth.CustomRoles AS C WITH (UPDLOCK, HOLDLOCK) ON C.RoleId = R.RoleId
WHERE R.RoleId = @RoleId;";
                AddIntParam(sel, "@RoleId", roleId);
                await using var r = await sel.ExecuteReaderAsync(cancellationToken);
                if (!await r.ReadAsync(cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new CustomRoleMutationResult(404, "ROLE_NOT_FOUND", "Custom role not found.");
                }
                if (r.IsDBNull(1))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new CustomRoleMutationResult(403, "PROTECTED_ROLE", "Built-in roles cannot be deleted.");
                }
                roleName = r.GetString(0).Trim();
                currentRev = (byte[])r.GetValue(1);
            }

            if (!currentRev.AsSpan().SequenceEqual(expectedRevision))
            {
                await tx.RollbackAsync(cancellationToken);
                return new CustomRoleMutationResult(412, "STALE_ROLE_REVISION", "This role changed since you loaded it. Reload before deleting.");
            }

            await using (var usedCmd = conn.CreateCommand())
            {
                usedCmd.Transaction = tx;
                usedCmd.CommandText = @"
SELECT (SELECT COUNT(1) FROM auth.UserRoles WITH (UPDLOCK, HOLDLOCK) WHERE RoleId = @RoleId)
     + (SELECT COUNT(1) FROM auth.RoleScopes WITH (UPDLOCK, HOLDLOCK) WHERE RoleId = @RoleId);";
                AddIntParam(usedCmd, "@RoleId", roleId);
                if (Convert.ToInt32(await usedCmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new CustomRoleMutationResult(409, "ROLE_IN_USE", "Assigned custom roles cannot be deleted. Remove all user assignments first.");
                }
            }

            await using (var delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = @"
DELETE FROM auth.RolePermissions WHERE RoleId = @RoleId;
DELETE FROM auth.CustomRoles WHERE RoleId = @RoleId;
DELETE FROM auth.Roles WHERE RoleId = @RoleId;";
                AddIntParam(delCmd, "@RoleId", roleId);
                await delCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            long newEpoch;
            await using (var ep = conn.CreateCommand())
            {
                ep.Transaction = tx;
                ep.CommandText = "UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() OUTPUT INSERTED.Epoch WHERE Id = 1;";
                newEpoch = Convert.ToInt64(await ep.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }

            await InsertAuditAsync(
                conn,
                tx,
                actorGuid,
                actorUsername,
                "ROLE_DELETED",
                "ROLE",
                roleId.ToString(CultureInfo.InvariantCulture),
                JsonSerializer.Serialize(new { roleId, roleName }),
                null,
                ipAddress,
                null,
                cancellationToken);

            await tx.CommitAsync(cancellationToken);
            return new CustomRoleMutationResult(200, "OK", "Role deleted.", NewEpoch: newEpoch);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<OperationResult> AssignCustomRoleLegacyAsync(
        Guid userId,
        int roleId,
        string scope,
        int scopeId,
        bool remove,
        string expectedAccessEtag,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetUserAccessSnapshotAsync(userId, cancellationToken);
        if (snapshot is null)
        {
            return new OperationResult(404, "USER_NOT_FOUND", "User not found.");
        }

        var nextGrants = snapshot.CustomGrants
            .Select(g => new UserCustomGrantInput(g.RoleId, g.Scope, g.ScopeId, g.RoleRevision))
            .ToList();

        var normScope = scope.Trim().ToUpperInvariant();
        if (remove)
        {
            var removedCount = nextGrants.RemoveAll(g => g.RoleId == roleId && g.Scope == normScope && g.ScopeId == scopeId);
            if (removedCount == 0)
            {
                return new OperationResult(404, "GRANT_NOT_FOUND", "Custom role assignment not found.");
            }
        }
        else
        {
            if (nextGrants.Any(g => g.RoleId == roleId && g.Scope == normScope && g.ScopeId == scopeId))
            {
                return new OperationResult(200, "NO_OP", "Grant already exists.", snapshot.AccessEtag, NoOp: true);
            }
            nextGrants.Add(new UserCustomGrantInput(roleId, normScope, scopeId, null));
        }

        var req = new UpdateUserAccessRequest(snapshot.BuiltInRoles, snapshot.Scopes, snapshot.LocationsId, nextGrants);
        var res = await UpdateUserAccessAsync(userId, req, expectedAccessEtag, actorGuid, actorUsername, ipAddress, cancellationToken);
        return new OperationResult(res.StatusCode, res.Code, res.Message, res.Snapshot?.AccessEtag, res.NoOp, res.NewEpoch);
    }

    public async Task<UserAccessMutationResult> UpdateUserRolesLegacyAsync(
        Guid loginGuid,
        UpdateUserRolesScopesRequest request,
        string expectedAccessEtag,
        Guid actorGuid,
        string actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        if (loginGuid == actorGuid && request.Status == 0)
        {
            return new UserAccessMutationResult(403, "SELF_DISABLE_BLOCKED", "You cannot disable your own account.");
        }

        var snapshot = await GetUserAccessSnapshotAsync(loginGuid, cancellationToken);
        if (snapshot is null)
        {
            return new UserAccessMutationResult(404, "USER_NOT_FOUND", "User not found.");
        }

        if (!string.Equals(snapshot.AccessEtag, expectedAccessEtag, StringComparison.Ordinal))
        {
            return new UserAccessMutationResult(412, "STALE_ACCESS", "Access changed since you loaded this user. Reload before saving.", snapshot);
        }

        var existingGrants = snapshot.CustomGrants
            .Select(g => new UserCustomGrantInput(g.RoleId, g.Scope, g.ScopeId, g.RoleRevision))
            .ToList();

        var accessRes = await UpdateUserAccessAsync(
            loginGuid,
            new UpdateUserAccessRequest(request.Roles, request.Scopes, request.LocationsId, existingGrants),
            expectedAccessEtag,
            actorGuid,
            actorUsername,
            ipAddress,
            cancellationToken);

        if (accessRes.StatusCode != 200 || accessRes.Snapshot is null)
        {
            return accessRes;
        }

        if (accessRes.Snapshot.Status != request.Status)
        {
            return await UpdateUserStatusAsync(loginGuid, request.Status, accessRes.Snapshot.AccessEtag, actorGuid, actorUsername, ipAddress, cancellationToken);
        }

        return accessRes;
    }

    public async Task<IReadOnlyList<ZoneCatalogItem>> GetZoneCatalogAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ZoneID, ISNULL(ZoneName, N''), DisplayType, ISNULL(Status, 1) FROM dbo.Zones ORDER BY ZoneID;";
        var list = new List<ZoneCatalogItem>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(new ZoneCatalogItem(r.GetInt32(0), r.GetString(1).Trim(), r.GetString(2).Trim(), r.GetInt32(3)));
        }
        return list;
    }

    public async Task<CreateBranchResult> CreateLocationSafelyAsync(
        UpsertLocationRequest request,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        if (request.Id.HasValue && request.Id.Value > 0)
        {
            return new CreateBranchResult(409, "BRANCH_EDIT_LOCKED", "Renaming existing branches or changing their primary zone is locked in this release.");
        }

        if (!request.PrimaryZoneId.HasValue || request.PrimaryZoneId.Value <= 0)
        {
            return new CreateBranchResult(400, "PRIMARY_ZONE_REQUIRED", "A valid primary zone is required when creating a branch.");
        }

        var cleanName = request.Location.Trim();
        var cleanCompany = request.Company.Trim();
        var primaryZoneId = request.PrimaryZoneId.Value;

        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            string? displayType;
            await using (var zCmd = conn.CreateCommand())
            {
                zCmd.Transaction = tx;
                zCmd.CommandText = "SELECT DisplayType FROM dbo.Zones WITH (HOLDLOCK) WHERE ZoneID = @ZoneId;";
                AddIntParam(zCmd, "@ZoneId", primaryZoneId);
                displayType = await zCmd.ExecuteScalarAsync(cancellationToken) as string;
            }

            if (string.IsNullOrWhiteSpace(displayType))
            {
                await tx.RollbackAsync(cancellationToken);
                return new CreateBranchResult(400, "UNKNOWN_PRIMARY_ZONE", $"Zone #{primaryZoneId} does not exist.");
            }

            await using (var dup = conn.CreateCommand())
            {
                dup.Transaction = tx;
                dup.CommandText = "SELECT COUNT(1) FROM dbo.Locations WITH (UPDLOCK, HOLDLOCK) WHERE LOWER(LTRIM(RTRIM(Location))) = LOWER(@Name);";
                AddParam(dup, "@Name", cleanName);
                if (Convert.ToInt32(await dup.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new CreateBranchResult(409, "DUPLICATE_BRANCH", $"Branch '{cleanName}' already exists.");
                }
            }

            int locId;
            await using (var nextCmd = conn.CreateCommand())
            {
                nextCmd.Transaction = tx;
                nextCmd.CommandText = "SELECT ISNULL(MAX(Id), 0) + 1 FROM dbo.Locations WITH (UPDLOCK, HOLDLOCK);";
                locId = Convert.ToInt32(await nextCmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }

            await using (var insLoc = conn.CreateCommand())
            {
                insLoc.Transaction = tx;
                insLoc.CommandText = @"
INSERT INTO dbo.Locations (Id, Location, Company, ZoneId, CreatedOn, Status)
VALUES (@Id, @Location, @Company, @ZoneId, SYSUTCDATETIME(), @Status);";
                AddIntParam(insLoc, "@Id", locId);
                AddParam(insLoc, "@Location", cleanName);
                AddParam(insLoc, "@Company", cleanCompany);
                AddIntParam(insLoc, "@ZoneId", primaryZoneId);
                AddIntParam(insLoc, "@Status", request.Status == 0 ? 0 : 1);
                await insLoc.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var insLink = conn.CreateCommand())
            {
                insLink.Transaction = tx;
                insLink.CommandText = "INSERT INTO dbo.LocationZones (LocationId, ZoneId, DisplayType) VALUES (@LocId, @ZoneId, @Dt);";
                AddIntParam(insLink, "@LocId", locId);
                AddIntParam(insLink, "@ZoneId", primaryZoneId);
                AddParam(insLink, "@Dt", displayType.Trim());
                await insLink.ExecuteNonQueryAsync(cancellationToken);
            }

            var afterJson = JsonSerializer.Serialize(new { locId, location = cleanName, company = cleanCompany, primaryZoneId, displayType = displayType.Trim(), status = request.Status == 0 ? 0 : 1 });
            await InsertAuditAsync(conn, tx, actorGuid, actorUsername, "LOCATION_CREATED", "LOCATION", locId.ToString(CultureInfo.InvariantCulture), null, afterJson, ipAddress, null, cancellationToken);
            await tx.CommitAsync(cancellationToken);

            var all = await GetLocationsAsync(cancellationToken);
            return new CreateBranchResult(200, "OK", "Branch created.", all.First(l => l.Id == locId));
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<BranchLinkResult> AssignLocationZoneSafelyAsync(
        int locationId,
        AssignLocationZoneRequest request,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        var displayType = request.DisplayType.Trim();

        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            int? primaryZoneId;
            await using (var locCmd = conn.CreateCommand())
            {
                locCmd.Transaction = tx;
                locCmd.CommandText = "SELECT ZoneId FROM dbo.Locations WITH (UPDLOCK, HOLDLOCK) WHERE Id = @LocationId;";
                AddIntParam(locCmd, "@LocationId", locationId);
                var val = await locCmd.ExecuteScalarAsync(cancellationToken);
                if (val is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new BranchLinkResult(404, "LOCATION_NOT_FOUND", $"Branch #{locationId} not found.");
                }
                primaryZoneId = val == DBNull.Value ? null : Convert.ToInt32(val, CultureInfo.InvariantCulture);
            }

            await using (var zCmd = conn.CreateCommand())
            {
                zCmd.Transaction = tx;
                zCmd.CommandText = "SELECT COUNT(1) FROM dbo.Zones WITH (HOLDLOCK) WHERE ZoneID = @ZoneId AND DisplayType = @DisplayType;";
                AddIntParam(zCmd, "@ZoneId", request.ZoneId);
                AddParam(zCmd, "@DisplayType", displayType);
                if (Convert.ToInt32(await zCmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) == 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new BranchLinkResult(400, "INVALID_ZONE_TYPE", "Invalid ZoneId and DisplayType combination.");
                }
            }

            int? existingZoneId = null;
            await using (var curCmd = conn.CreateCommand())
            {
                curCmd.Transaction = tx;
                curCmd.CommandText = "SELECT ZoneId FROM dbo.LocationZones WITH (UPDLOCK, HOLDLOCK) WHERE LocationId = @LocationId AND DisplayType = @DisplayType;";
                AddIntParam(curCmd, "@LocationId", locationId);
                AddParam(curCmd, "@DisplayType", displayType);
                var val = await curCmd.ExecuteScalarAsync(cancellationToken);
                if (val is not null && val != DBNull.Value)
                {
                    existingZoneId = Convert.ToInt32(val, CultureInfo.InvariantCulture);
                }
            }

            if (existingZoneId is null)
            {
                if (request.ExpectedZoneId.HasValue)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new BranchLinkResult(409, "STALE_BRANCH_LINK", "This display type no longer has a linked zone. Reload and try adding a link.");
                }

                await using (var ins = conn.CreateCommand())
                {
                    ins.Transaction = tx;
                    ins.CommandText = "INSERT INTO dbo.LocationZones (LocationId, ZoneId, DisplayType) VALUES (@LocationId, @ZoneId, @DisplayType);";
                    AddIntParam(ins, "@LocationId", locationId);
                    AddIntParam(ins, "@ZoneId", request.ZoneId);
                    AddParam(ins, "@DisplayType", displayType);
                    await ins.ExecuteNonQueryAsync(cancellationToken);
                }

                await InsertAuditAsync(
                    conn,
                    tx,
                    actorGuid,
                    actorUsername,
                    "LOCATION_ZONE_LINKED",
                    "LOCATION",
                    locationId.ToString(CultureInfo.InvariantCulture),
                    null,
                    JsonSerializer.Serialize(new { zoneId = request.ZoneId, displayType }),
                    ipAddress,
                    null,
                    cancellationToken);

                await tx.CommitAsync(cancellationToken);
                return new BranchLinkResult(200, "OK", "Branch zone link added.");
            }

            if (existingZoneId.Value == request.ZoneId)
            {
                if (request.ExpectedZoneId.HasValue && request.ExpectedZoneId.Value != existingZoneId.Value)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new BranchLinkResult(409, "STALE_BRANCH_LINK", "Branch link changed since you loaded it. Reload before retrying.");
                }

                await tx.CommitAsync(cancellationToken);
                return new BranchLinkResult(200, "NO_OP", "Zone is already linked to this branch.", NoOp: true);
            }

            // Replacing an existing link
            if (!request.ExpectedZoneId.HasValue)
            {
                await tx.RollbackAsync(cancellationToken);
                return new BranchLinkResult(409, "IMPLICIT_REPLACE_BLOCKED", "A zone is already linked for this display type. Use Replace and confirm the existing zone.");
            }

            if (request.ExpectedZoneId.Value != existingZoneId.Value)
            {
                await tx.RollbackAsync(cancellationToken);
                return new BranchLinkResult(409, "STALE_BRANCH_LINK", "Another change modified this branch link. Reload and review before replacing.");
            }

            if (primaryZoneId.HasValue && primaryZoneId.Value == existingZoneId.Value)
            {
                await tx.RollbackAsync(cancellationToken);
                return new BranchLinkResult(409, "PRIMARY_LINK_LOCKED", "The primary zone link for this branch is locked and cannot be replaced in this release.");
            }

            if (await LinkHasDeviceOrPairingReferenceAsync(conn, tx, locationId, existingZoneId.Value, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return new BranchLinkResult(409, "LINK_REFERENCED_BY_DEVICES", "This branch link is referenced by active or revoked TV devices and cannot be replaced.");
            }

            await using (var rep = conn.CreateCommand())
            {
                rep.Transaction = tx;
                rep.CommandText = @"
DELETE FROM dbo.LocationZones WHERE LocationId = @LocationId AND DisplayType = @DisplayType;
INSERT INTO dbo.LocationZones (LocationId, ZoneId, DisplayType) VALUES (@LocationId, @ZoneId, @DisplayType);";
                AddIntParam(rep, "@LocationId", locationId);
                AddIntParam(rep, "@ZoneId", request.ZoneId);
                AddParam(rep, "@DisplayType", displayType);
                await rep.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertAuditAsync(
                conn,
                tx,
                actorGuid,
                actorUsername,
                "LOCATION_ZONE_REPLACED",
                "LOCATION",
                locationId.ToString(CultureInfo.InvariantCulture),
                JsonSerializer.Serialize(new { zoneId = existingZoneId.Value, displayType }),
                JsonSerializer.Serialize(new { zoneId = request.ZoneId, displayType }),
                ipAddress,
                null,
                cancellationToken);

            await tx.CommitAsync(cancellationToken);
            return new BranchLinkResult(200, "OK", "Branch zone link replaced.");
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<BranchLinkResult> RemoveLocationZoneSafelyAsync(
        int locationId,
        int zoneId,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            int? primaryZoneId;
            await using (var locCmd = conn.CreateCommand())
            {
                locCmd.Transaction = tx;
                locCmd.CommandText = "SELECT ZoneId FROM dbo.Locations WITH (UPDLOCK, HOLDLOCK) WHERE Id = @LocationId;";
                AddIntParam(locCmd, "@LocationId", locationId);
                var val = await locCmd.ExecuteScalarAsync(cancellationToken);
                if (val is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new BranchLinkResult(404, "LOCATION_NOT_FOUND", $"Branch #{locationId} not found.");
                }
                primaryZoneId = val == DBNull.Value ? null : Convert.ToInt32(val, CultureInfo.InvariantCulture);
            }

            string? existingDisplayType;
            await using (var linkCmd = conn.CreateCommand())
            {
                linkCmd.Transaction = tx;
                linkCmd.CommandText = "SELECT DisplayType FROM dbo.LocationZones WITH (UPDLOCK, HOLDLOCK) WHERE LocationId = @LocationId AND ZoneId = @ZoneId;";
                AddIntParam(linkCmd, "@LocationId", locationId);
                AddIntParam(linkCmd, "@ZoneId", zoneId);
                existingDisplayType = await linkCmd.ExecuteScalarAsync(cancellationToken) as string;
            }

            if (string.IsNullOrEmpty(existingDisplayType))
            {
                await tx.RollbackAsync(cancellationToken);
                return new BranchLinkResult(404, "LINK_NOT_FOUND", "Branch-zone link not found.");
            }

            if (primaryZoneId.HasValue && primaryZoneId.Value == zoneId)
            {
                await tx.RollbackAsync(cancellationToken);
                return new BranchLinkResult(409, "PRIMARY_LINK_LOCKED", "The primary zone link for this branch is locked and cannot be unlinked.");
            }

            if (await LinkHasDeviceOrPairingReferenceAsync(conn, tx, locationId, zoneId, cancellationToken))
            {
                await tx.RollbackAsync(cancellationToken);
                return new BranchLinkResult(409, "LINK_REFERENCED_BY_DEVICES", "This branch link is referenced by active or revoked TV devices and cannot be unlinked.");
            }

            await using (var delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM dbo.LocationZones WHERE LocationId = @LocationId AND ZoneId = @ZoneId;";
                AddIntParam(delCmd, "@LocationId", locationId);
                AddIntParam(delCmd, "@ZoneId", zoneId);
                if (await delCmd.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new BranchLinkResult(404, "LINK_NOT_FOUND", "Branch-zone link not found.");
                }
            }

            await InsertAuditAsync(
                conn,
                tx,
                actorGuid,
                actorUsername,
                "LOCATION_ZONE_REMOVED",
                "LOCATION",
                locationId.ToString(CultureInfo.InvariantCulture),
                JsonSerializer.Serialize(new { zoneId, displayType = existingDisplayType.Trim() }),
                null,
                ipAddress,
                null,
                cancellationToken);

            await tx.CommitAsync(cancellationToken);
            return new BranchLinkResult(200, "OK", "Branch zone link removed.");
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private static async Task<bool> LinkHasDeviceOrPairingReferenceAsync(
        DbConnection conn,
        DbTransaction tx,
        int locationId,
        int zoneId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
SELECT
    (SELECT COUNT(1) FROM auth.Devices WITH (UPDLOCK, HOLDLOCK) WHERE LocationId = @LocationId AND ZoneId = @ZoneId)
  + (SELECT COUNT(1) FROM auth.DevicePairings WITH (UPDLOCK, HOLDLOCK) WHERE LocationId = @LocationId AND ZoneId = @ZoneId AND Status IN (N'PENDING', N'APPROVED'));";
        AddIntParam(cmd, "@LocationId", locationId);
        AddIntParam(cmd, "@ZoneId", zoneId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0;
    }

    public async Task<ZoneMutationResult> CreateZoneAsync(
        CreateZoneRequest request,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var sp = conn.CreateCommand();
        sp.CommandText = "admin.CreateZone";
        sp.CommandType = CommandType.StoredProcedure;
        AddParam(sp, "@ZoneName", request.ZoneName.Trim());
        AddParam(sp, "@DisplayType", request.DisplayType.Trim().ToUpperInvariant());
        AddIntParam(sp, "@Status", request.Status == 0 ? 0 : 1);
        AddNullableIntParam(sp, "@CopyFromZoneId", request.CopyFromZoneId);
        AddNullableGuidParam(sp, "@ActorLoginGUID", actorGuid);
        AddParam(sp, "@ActorUsername", actorUsername);
        AddParam(sp, "@IpAddress", ipAddress);

        await using var r = await sp.ExecuteReaderAsync(cancellationToken);
        if (!await r.ReadAsync(cancellationToken))
        {
            return new ZoneMutationResult(500, "ZONE_CREATE_FAILED", "Unexpected empty response from admin.CreateZone.");
        }

        var statusCode = r.GetInt32(0);
        var code = r.GetString(1);
        var message = r.GetString(2);
        if (statusCode != 200)
        {
            return new ZoneMutationResult(statusCode, code, message);
        }

        var zone = new ZoneCatalogItem(
            r.GetInt32(3),
            r.GetString(4).Trim(),
            r.GetString(5).Trim(),
            r.GetInt32(6));
        return new ZoneMutationResult(200, code, message, zone);
    }

    public async Task<ZoneMutationResult> UpdateZoneAsync(
        int zoneId,
        UpdateZoneRequest request,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var sp = conn.CreateCommand();
        sp.CommandText = "admin.UpdateZone";
        sp.CommandType = CommandType.StoredProcedure;
        AddIntParam(sp, "@ZoneId", zoneId);
        AddParam(sp, "@ZoneName", request.ZoneName.Trim());
        AddParam(sp, "@DisplayType", string.IsNullOrWhiteSpace(request.DisplayType) ? null : request.DisplayType.Trim().ToUpperInvariant());
        AddIntParam(sp, "@Status", request.Status == 0 ? 0 : 1);
        AddNullableGuidParam(sp, "@ActorLoginGUID", actorGuid);
        AddParam(sp, "@ActorUsername", actorUsername);
        AddParam(sp, "@IpAddress", ipAddress);

        await using var r = await sp.ExecuteReaderAsync(cancellationToken);
        if (!await r.ReadAsync(cancellationToken))
        {
            return new ZoneMutationResult(500, "ZONE_UPDATE_FAILED", "Unexpected empty response from admin.UpdateZone.");
        }

        var statusCode = r.GetInt32(0);
        var code = r.GetString(1);
        var message = r.GetString(2);
        if (statusCode != 200)
        {
            return new ZoneMutationResult(statusCode, code, message);
        }

        var zone = new ZoneCatalogItem(
            r.GetInt32(3),
            r.GetString(4).Trim(),
            r.GetString(5).Trim(),
            r.GetInt32(6));
        return new ZoneMutationResult(200, code, message, zone);
    }

    public async Task<ZoneMutationResult> DeleteZoneAsync(
        int zoneId,
        string? expectedZoneName,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var sp = conn.CreateCommand();
        sp.CommandText = "admin.DeleteZone";
        sp.CommandType = CommandType.StoredProcedure;
        AddIntParam(sp, "@ZoneId", zoneId);
        AddParam(sp, "@ExpectedZoneName", string.IsNullOrWhiteSpace(expectedZoneName) ? null : expectedZoneName.Trim());
        AddNullableGuidParam(sp, "@ActorLoginGUID", actorGuid);
        AddParam(sp, "@ActorUsername", actorUsername);
        AddParam(sp, "@IpAddress", ipAddress);

        await using var r = await sp.ExecuteReaderAsync(cancellationToken);
        if (!await r.ReadAsync(cancellationToken))
        {
            return new ZoneMutationResult(500, "ZONE_DELETE_FAILED", "Unexpected empty response from admin.DeleteZone.");
        }

        return new ZoneMutationResult(r.GetInt32(0), r.GetString(1), r.GetString(2));
    }
}

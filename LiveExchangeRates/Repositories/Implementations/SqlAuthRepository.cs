using LiveExchangeRates.Models.Display;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Repositories.Interfaces;

namespace LiveExchangeRates.Repositories.Implementations;

public sealed partial class SqlAuthRepository : IAuthRepository
{
    private readonly ISqlConnectionFactory _connectionFactory;

    public SqlAuthRepository(ISqlConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public async Task<UserAuthRecord?> GetUserByUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT TOP 1 U.LoginGUID, U.LoginUser, U.LoginName, U.LocationsId, ISNULL(U.Status, 1) AS Status,
       U.PasswordHashV2, U.TotpSecretEnc, ISNULL(U.TotpEnabled, 0) AS TotpEnabled,
       U.SecurityStamp, ISNULL(U.FailedLoginCount, 0) AS FailedLoginCount, U.LockoutEndUtc,
       CAST(CASE WHEN ISNULL(U.MustChangePassword, 0) = 1 THEN 1
                 WHEN ISNULL(U.CannotChangePassword, 0) = 0 AND ISNULL(U.PasswordNeverExpires, 0) = 0
                      AND ISNULL(C.PasswordMaxAgeDays, 0) > 0
                      AND DATEADD(day, C.PasswordMaxAgeDays, ISNULL(U.PasswordChangedAtUtc, SYSUTCDATETIME())) <= SYSUTCDATETIME() THEN 1
                 ELSE 0 END AS bit) AS PasswordChangeRequired,
       ISNULL(U.CannotChangePassword, 0) AS CannotChangePassword
FROM dbo.LoginUsers AS U
LEFT JOIN dbo.Companies AS C ON C.CompanyId = 1
WHERE LOWER(LTRIM(RTRIM(U.LoginUser))) = LOWER(LTRIM(RTRIM(@Username)));";
        AddParam(cmd, "@Username", username);

        return await ReadUserAuthRecordAsync(conn, cmd, cancellationToken);
    }

    public async Task<UserAuthRecord?> GetUserByIdAsync(Guid loginGuid, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT TOP 1 U.LoginGUID, U.LoginUser, U.LoginName, U.LocationsId, ISNULL(U.Status, 1) AS Status,
       U.PasswordHashV2, U.TotpSecretEnc, ISNULL(U.TotpEnabled, 0) AS TotpEnabled,
       U.SecurityStamp, ISNULL(U.FailedLoginCount, 0) AS FailedLoginCount, U.LockoutEndUtc,
       CAST(CASE WHEN ISNULL(U.MustChangePassword, 0) = 1 THEN 1
                 WHEN ISNULL(U.CannotChangePassword, 0) = 0 AND ISNULL(U.PasswordNeverExpires, 0) = 0
                      AND ISNULL(C.PasswordMaxAgeDays, 0) > 0
                      AND DATEADD(day, C.PasswordMaxAgeDays, ISNULL(U.PasswordChangedAtUtc, SYSUTCDATETIME())) <= SYSUTCDATETIME() THEN 1
                 ELSE 0 END AS bit) AS PasswordChangeRequired,
       ISNULL(U.CannotChangePassword, 0) AS CannotChangePassword
FROM dbo.LoginUsers AS U
LEFT JOIN dbo.Companies AS C ON C.CompanyId = 1
WHERE U.LoginGUID = @LoginGUID;";
        AddGuidParam(cmd, "@LoginGUID", loginGuid);

        return await ReadUserAuthRecordAsync(conn, cmd, cancellationToken);
    }

    private async Task<UserAuthRecord?> ReadUserAuthRecordAsync(DbConnection conn, DbCommand cmd, CancellationToken cancellationToken)
    {
        Guid loginGuid;
        string username;
        string displayName;
        int? locationsId;
        int status;
        string? passwordHashV2;
        string? totpSecretEnc;
        bool totpEnabled;
        Guid securityStamp;
        int failedCount;
        DateTime? lockoutEndUtc;
        bool passwordChangeRequired;
        bool cannotChangePassword;

        await using (var r = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (!await r.ReadAsync(cancellationToken))
            {
                return null;
            }

            loginGuid = r.GetGuid(0);
            username = r.GetString(1).Trim();
            displayName = r.IsDBNull(2) ? username : r.GetString(2).Trim();
            locationsId = r.IsDBNull(3) ? null : r.GetInt32(3);
            status = r.GetInt32(4);
            passwordHashV2 = r.IsDBNull(5) ? null : r.GetString(5);
            totpSecretEnc = r.IsDBNull(6) ? null : r.GetString(6);
            totpEnabled = r.GetBoolean(7);
            securityStamp = r.GetGuid(8);
            failedCount = r.GetInt32(9);
            lockoutEndUtc = r.IsDBNull(10) ? null : DateTime.SpecifyKind(r.GetDateTime(10), DateTimeKind.Utc);
            passwordChangeRequired = r.GetBoolean(11);
            cannotChangePassword = r.GetBoolean(12);
        }

        var (roles, scopes, hasGlobal, zoneIds, locationIds) =
            await LoadRolesAndScopesAsync(conn, loginGuid, locationsId, cancellationToken);

        return new UserAuthRecord(
            loginGuid,
            username,
            displayName,
            locationsId,
            status,
            passwordHashV2,
            totpSecretEnc,
            totpEnabled,
            securityStamp,
            failedCount,
            lockoutEndUtc,
            roles,
            scopes,
            hasGlobal,
            zoneIds,
            locationIds,await LoadGrants(conn,loginGuid,cancellationToken),
            passwordChangeRequired,
            cannotChangePassword);
    }

    private static async Task<(IReadOnlySet<string> Roles, IReadOnlyList<UserScopeEntry> Scopes, bool HasGlobal, IReadOnlySet<int> ZoneIds, IReadOnlySet<int> LocationIds)>
        LoadRolesAndScopesAsync(DbConnection conn, Guid loginGuid, int? primaryLocationId, CancellationToken cancellationToken)
    {
        var roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var roleCmd = conn.CreateCommand())
        {
            roleCmd.CommandText = @"
SELECT R.RoleName
FROM auth.UserRoles AS UR
JOIN auth.Roles AS R ON UR.RoleId = R.RoleId
WHERE NOT EXISTS(SELECT 1 FROM auth.CustomRoles C WHERE C.RoleId=R.RoleId) AND UR.LoginGUID = @LoginGUID;";
            AddGuidParam(roleCmd, "@LoginGUID", loginGuid);
            await using var rr = await roleCmd.ExecuteReaderAsync(cancellationToken);
            while (await rr.ReadAsync(cancellationToken))
            {
                roles.Add(rr.GetString(0).Trim());
            }
        }

        var scopes = new List<UserScopeEntry>();
        var hasGlobal = false;
        var zoneIds = new HashSet<int>();
        var locationIds = new HashSet<int>();

        await using (var scopeCmd = conn.CreateCommand())
        {
            scopeCmd.CommandText = @"
SELECT US.ScopeType, US.ZoneId, US.LocationId, LZ.ZoneId AS ResolvedLocZoneId
FROM auth.UserScopes AS US
LEFT JOIN dbo.LocationZones AS LZ ON US.ScopeType = 'LOCATION' AND US.LocationId = LZ.LocationId
WHERE US.LoginGUID = @LoginGUID;";
            AddGuidParam(scopeCmd, "@LoginGUID", loginGuid);
            await using var sr = await scopeCmd.ExecuteReaderAsync(cancellationToken);
            var seenScopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (await sr.ReadAsync(cancellationToken))
            {
                var st = sr.GetString(0).Trim().ToUpperInvariant();
                int? zId = sr.IsDBNull(1) ? null : sr.GetInt32(1);
                int? lId = sr.IsDBNull(2) ? null : sr.GetInt32(2);
                int? resolvedLocZone = sr.IsDBNull(3) ? null : sr.GetInt32(3);

                var dedupKey = $"{st}:{zId}:{lId}";
                if (seenScopes.Add(dedupKey))
                {
                    scopes.Add(new UserScopeEntry(st, zId, lId));
                }

                if (st == "ALL")
                {
                    hasGlobal = true;
                }
                else if (st == "ZONE" && zId.HasValue)
                {
                    zoneIds.Add(zId.Value);
                }
                else if (st == "LOCATION" && lId.HasValue)
                {
                    locationIds.Add(lId.Value);
                    if (resolvedLocZone.HasValue)
                    {
                        zoneIds.Add(resolvedLocZone.Value);
                    }
                }
            }
        }

        if (primaryLocationId.HasValue && !hasGlobal)
        {
            locationIds.Add(primaryLocationId.Value);
            await using var locZoneCmd = conn.CreateCommand();
            locZoneCmd.CommandText = "SELECT ZoneId FROM dbo.LocationZones WHERE LocationId = @LocationId;";
            AddIntParam(locZoneCmd, "@LocationId", primaryLocationId.Value);
            await using var lzr = await locZoneCmd.ExecuteReaderAsync(cancellationToken);
            while (await lzr.ReadAsync(cancellationToken))
            {
                zoneIds.Add(lzr.GetInt32(0));
            }
        }

        return (roles, scopes, hasGlobal, zoneIds, locationIds);
    }

    public async Task RecordLoginFailureAsync(Guid loginGuid, int failedCount, DateTime? lockoutEndUtc, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE dbo.LoginUsers SET FailedLoginCount = @Count, LockoutEndUtc = @Lockout WHERE LoginGUID = @LoginGUID;";
        AddIntParam(cmd, "@Count", failedCount);
        AddNullableDateTimeParam(cmd, "@Lockout", lockoutEndUtc);
        AddGuidParam(cmd, "@LoginGUID", loginGuid);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ResetLoginFailuresAndTouchAsync(Guid loginGuid, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE dbo.LoginUsers SET FailedLoginCount = 0, LockoutEndUtc = NULL, LoginOn = SYSUTCDATETIME() WHERE LoginGUID = @LoginGUID;";
        AddGuidParam(cmd, "@LoginGUID", loginGuid);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Guid> CreateSessionAsync(
        Guid loginGuid,
        byte[] tokenHash,
        string csrfToken,
        Guid securityStamp,
        DateTime expiresAtUtc,
        DateTime absoluteExpiresAtUtc,
        string? ipAddress,
        string? userAgent,
        CancellationToken cancellationToken = default)
    {
        var sessionId = Guid.NewGuid();
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO auth.Sessions (SessionId, LoginGUID, TokenHash, CsrfToken, SecurityStamp, ExpiresAtUtc, AbsoluteExpiresAtUtc, IpAddress, UserAgent)
VALUES (@SessionId, @LoginGUID, @TokenHash, @CsrfToken, @SecurityStamp, @ExpiresAtUtc, @AbsoluteExpiresAtUtc, @Ip, @Ua);";
        AddGuidParam(cmd, "@SessionId", sessionId);
        AddGuidParam(cmd, "@LoginGUID", loginGuid);
        AddBytesParam(cmd, "@TokenHash", tokenHash);
        AddParam(cmd, "@CsrfToken", csrfToken);
        AddGuidParam(cmd, "@SecurityStamp", securityStamp);
        AddDateTimeParam(cmd, "@ExpiresAtUtc", expiresAtUtc);
        AddDateTimeParam(cmd, "@AbsoluteExpiresAtUtc", absoluteExpiresAtUtc);
        AddParam(cmd, "@Ip", ipAddress);
        AddParam(cmd, "@Ua", userAgent is null ? null : (userAgent.Length > 250 ? userAgent[..250] : userAgent));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return sessionId;
    }

    public async Task<SessionValidationResult?> ValidateAndTouchSessionAsync(
        byte[] tokenHash,
        DateTime slidingExpiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        Guid sessionId;
        Guid loginGuid;
        string csrfToken;
        DateTime expiresAtUtc;
        DateTime absExpiresAtUtc;
        string username;
        string displayName;
        int? locationsId;
        bool totpEnabled;
        bool passwordChangeRequired;

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
SELECT TOP 1 S.SessionId, S.LoginGUID, S.CsrfToken, S.ExpiresAtUtc, S.AbsoluteExpiresAtUtc,
       U.LoginUser, U.LoginName, U.LocationsId, ISNULL(U.TotpEnabled, 0) AS TotpEnabled,
       CAST(CASE WHEN ISNULL(U.MustChangePassword, 0) = 1 THEN 1
                 WHEN ISNULL(U.CannotChangePassword, 0) = 0 AND ISNULL(U.PasswordNeverExpires, 0) = 0
                      AND ISNULL(C.PasswordMaxAgeDays, 0) > 0
                      AND DATEADD(day, C.PasswordMaxAgeDays, ISNULL(U.PasswordChangedAtUtc, SYSUTCDATETIME())) <= SYSUTCDATETIME() THEN 1
                 ELSE 0 END AS bit) AS PasswordChangeRequired
FROM auth.Sessions AS S
JOIN dbo.LoginUsers AS U ON S.LoginGUID = U.LoginGUID
LEFT JOIN dbo.Companies AS C ON C.CompanyId = 1
WHERE S.TokenHash = @TokenHash
  AND S.RevokedAtUtc IS NULL
  AND S.SecurityStamp = U.SecurityStamp
  AND ISNULL(U.Status, 1) = 1
  AND S.ExpiresAtUtc > SYSUTCDATETIME()
  AND S.AbsoluteExpiresAtUtc > SYSUTCDATETIME();";
            AddBytesParam(cmd, "@TokenHash", tokenHash);

            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await r.ReadAsync(cancellationToken))
            {
                return null;
            }

            sessionId = r.GetGuid(0);
            loginGuid = r.GetGuid(1);
            csrfToken = r.GetString(2);
            expiresAtUtc = DateTime.SpecifyKind(r.GetDateTime(3), DateTimeKind.Utc);
            absExpiresAtUtc = DateTime.SpecifyKind(r.GetDateTime(4), DateTimeKind.Utc);
            username = r.GetString(5).Trim();
            displayName = r.IsDBNull(6) ? username : r.GetString(6).Trim();
            locationsId = r.IsDBNull(7) ? null : r.GetInt32(7);
            totpEnabled = r.GetBoolean(8);
            passwordChangeRequired = r.GetBoolean(9);
        }

        var nextSliding = slidingExpiresAtUtc <= absExpiresAtUtc ? slidingExpiresAtUtc : absExpiresAtUtc;
        await using (var touchCmd = conn.CreateCommand())
        {
            touchCmd.CommandText = "UPDATE auth.Sessions SET LastSeenAtUtc = SYSUTCDATETIME(), ExpiresAtUtc = @NextExpires WHERE SessionId = @SessionId;";
            AddDateTimeParam(touchCmd, "@NextExpires", nextSliding);
            AddGuidParam(touchCmd, "@SessionId", sessionId);
            await touchCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        var (roles, scopes, hasGlobal, zoneIds, locationIds) =
            await LoadRolesAndScopesAsync(conn, loginGuid, locationsId, cancellationToken);

        var grants = await LoadGrants(conn,loginGuid,cancellationToken);

        var principal = new PpsPrincipal

        {
            IsDevice = false,
            LoginGuid = loginGuid,
            Username = username,
            DisplayName = displayName,
            SessionId = sessionId,
            CsrfToken = csrfToken,
            TotpEnabled = totpEnabled,
            PasswordChangeRequired = passwordChangeRequired,
            Grants = grants,
            Roles = roles,
            Scopes = scopes,
            HasGlobalScope = hasGlobal,
            AllowedZoneIds = zoneIds,
            AllowedLocationIds = locationIds
        };

        return new SessionValidationResult(sessionId, principal, nextSliding, absExpiresAtUtc);
    }

    static async Task<List<Grant>> LoadGrants(DbConnection conn,Guid loginGuid,CancellationToken cancellationToken)
    {
        var grants=new List<Grant>();
        await using (var grantCmd = conn.CreateCommand())
        {
            grantCmd.CommandText = @"SELECT DISTINCT P.PermissionKey,S.ScopeType,S.ScopeId
FROM auth.RoleScopes S JOIN auth.CustomRoles R ON R.RoleId=S.RoleId AND R.Enabled=1
JOIN auth.RolePermissions P ON P.RoleId=S.RoleId WHERE S.LoginGUID=@Guid";
            AddGuidParam(grantCmd,"@Guid",loginGuid);
            await using var reader = await grantCmd.ExecuteReaderAsync(cancellationToken);
            while(await reader.ReadAsync(cancellationToken))
                grants.Add(new(reader.GetString(0),reader.GetString(1),reader.GetInt32(2)));
        }

        return grants;
    }

    public async Task<bool> IsPrincipalActiveAsync(PpsPrincipal principal, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        if (principal.IsDevice && principal.DeviceId.HasValue)
        {
            cmd.CommandText = "SELECT COUNT(1) FROM auth.Devices WHERE DeviceId = @Id AND Status = 'ACTIVE';";
            AddGuidParam(cmd, "@Id", principal.DeviceId.Value);
        }
        else if (principal.SessionId.HasValue)
        {
            cmd.CommandText = @"
SELECT COUNT(1)
FROM auth.Sessions AS S
JOIN dbo.LoginUsers AS U ON S.LoginGUID = U.LoginGUID
WHERE S.SessionId = @Id
  AND S.RevokedAtUtc IS NULL
  AND S.SecurityStamp = U.SecurityStamp
  AND ISNULL(U.Status, 1) = 1
  AND S.ExpiresAtUtc > SYSUTCDATETIME()
  AND S.AbsoluteExpiresAtUtc > SYSUTCDATETIME();";
            AddGuidParam(cmd, "@Id", principal.SessionId.Value);
        }
        else
        {
            return false;
        }

        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        return count > 0;
    }

    public async Task RevokeSessionAsync(byte[] tokenHash, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
UPDATE auth.Sessions SET RevokedAtUtc = SYSUTCDATETIME() WHERE TokenHash = @TokenHash AND RevokedAtUtc IS NULL;
UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() WHERE Id = 1;";
        AddBytesParam(cmd, "@TokenHash", tokenHash);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> RevokeAllUserSessionsAsync(Guid loginGuid, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
UPDATE dbo.LoginUsers SET SecurityStamp = NEWID() WHERE LoginGUID = @LoginGUID;
UPDATE auth.Sessions SET RevokedAtUtc = SYSUTCDATETIME() WHERE LoginGUID = @LoginGUID AND RevokedAtUtc IS NULL;
UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() OUTPUT INSERTED.Epoch WHERE Id = 1;";
        AddGuidParam(cmd, "@LoginGUID", loginGuid);
        var res = await cmd.ExecuteScalarAsync(cancellationToken);
        return res is null ? 1 : Convert.ToInt64(res, CultureInfo.InvariantCulture);
    }

    public async Task UpdatePasswordHashAsync(Guid loginGuid, string passwordHashV2, bool rotateSecurityStamp, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = rotateSecurityStamp
            ? @"UPDATE dbo.LoginUsers SET PasswordHashV2 = @Hash, PasswordChangedAtUtc = SYSUTCDATETIME(), MustChangePassword = 0, SecurityStamp = NEWID(), FailedLoginCount = 0, LockoutEndUtc = NULL WHERE LoginGUID = @LoginGUID;
                UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() WHERE Id = 1;"
            : "UPDATE dbo.LoginUsers SET PasswordHashV2 = @Hash, PasswordChangedAtUtc = SYSUTCDATETIME(), MustChangePassword = 0, FailedLoginCount = 0, LockoutEndUtc = NULL WHERE LoginGUID = @LoginGUID;";
        AddParam(cmd, "@Hash", passwordHashV2);
        AddGuidParam(cmd, "@LoginGUID", loginGuid);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SavePendingTotpSecretAsync(Guid loginGuid, string totpSecretEnc, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE dbo.LoginUsers SET PendingTotp = @Secret,PendingUntil=DATEADD(minute,10,SYSUTCDATETIME()) WHERE LoginGUID = @LoginGUID;";
        AddParam(cmd, "@Secret", totpSecretEnc);
        AddGuidParam(cmd, "@LoginGUID", loginGuid);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<string?> GetPendingAsync(Guid id,CancellationToken ct)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct);
        await using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT PendingTotp FROM dbo.LoginUsers WHERE LoginGUID=@Id AND PendingUntil>SYSUTCDATETIME()";
        AddGuidParam(cmd,"@Id",id);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public async Task<bool> ConfirmPendingAsync(Guid id,string secret,CancellationToken ct)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText=@"UPDATE dbo.LoginUsers SET TotpSecretEnc=PendingTotp,TotpEnabled=1,PendingTotp=NULL,PendingUntil=NULL
WHERE LoginGUID=@Id AND PendingUntil>SYSUTCDATETIME() AND PendingTotp COLLATE Latin1_General_BIN2=@Secret";
        AddGuidParam(cmd,"@Id",id);
        AddParam(cmd,"@Secret",secret);
        return await cmd.ExecuteNonQueryAsync(ct)==1;
    }

    public async Task<IReadOnlyList<UserSessionSummary>> GetActiveUserSessionsAsync(Guid loginGuid, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT S.SessionId, S.CreatedAtUtc, S.LastSeenAtUtc, S.ExpiresAtUtc, S.IpAddress, S.UserAgent
FROM auth.Sessions AS S
JOIN dbo.LoginUsers AS U ON U.LoginGUID = S.LoginGUID
WHERE S.LoginGUID = @LoginGUID
  AND S.SecurityStamp = U.SecurityStamp
  AND S.RevokedAtUtc IS NULL
  AND S.ExpiresAtUtc > SYSUTCDATETIME()
  AND S.AbsoluteExpiresAtUtc > SYSUTCDATETIME()
ORDER BY S.LastSeenAtUtc DESC;";
        AddGuidParam(cmd, "@LoginGUID", loginGuid);
        var list = new List<UserSessionSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(new UserSessionSummary(
                reader.GetGuid(0),
                DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc),
                DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }
        return list;
    }

    public async Task<(bool Revoked, long Epoch)> RevokeUserSessionByIdAsync(Guid loginGuid, Guid sessionId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
UPDATE auth.Sessions SET RevokedAtUtc = SYSUTCDATETIME()
WHERE SessionId = @SessionId AND LoginGUID = @LoginGUID AND RevokedAtUtc IS NULL;
DECLARE @Rows INT = @@ROWCOUNT;
IF @Rows > 0
    UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() WHERE Id = 1;
SELECT @Rows, ISNULL((SELECT Epoch FROM auth.RevocationEpoch WHERE Id = 1), 1);";
        AddGuidParam(cmd, "@LoginGUID", loginGuid);
        AddGuidParam(cmd, "@SessionId", sessionId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            return (reader.GetInt32(0) > 0, reader.GetInt64(1));
        }
        return (false, 1);
    }

    public async Task<(int RevokedCount, long Epoch)> RevokeOtherUserSessionsAsync(Guid loginGuid, Guid keepSessionId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
UPDATE auth.Sessions SET RevokedAtUtc = SYSUTCDATETIME()
WHERE LoginGUID = @LoginGUID AND SessionId <> @KeepSessionId AND RevokedAtUtc IS NULL;
DECLARE @Rows INT = @@ROWCOUNT;
IF @Rows > 0
    UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() WHERE Id = 1;
SELECT @Rows, ISNULL((SELECT Epoch FROM auth.RevocationEpoch WHERE Id = 1), 1);";
        AddGuidParam(cmd, "@LoginGUID", loginGuid);
        AddGuidParam(cmd, "@KeepSessionId", keepSessionId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            return (reader.GetInt32(0), reader.GetInt64(1));
        }
        return (0, 1);
    }

    public async Task<long> DisableTotpAsync(Guid loginGuid, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
UPDATE dbo.LoginUsers
SET TotpEnabled = 0, TotpSecretEnc = NULL, PendingTotp = NULL, PendingUntil = NULL, SecurityStamp = NEWID()
WHERE LoginGUID = @LoginGUID;
UPDATE auth.Sessions SET RevokedAtUtc = SYSUTCDATETIME()
WHERE LoginGUID = @LoginGUID AND RevokedAtUtc IS NULL;
UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() OUTPUT INSERTED.Epoch WHERE Id = 1;";
        AddGuidParam(cmd, "@LoginGUID", loginGuid);
        var res = await cmd.ExecuteScalarAsync(cancellationToken);
        return res is null ? 1 : Convert.ToInt64(res, CultureInfo.InvariantCulture);
    }

    private sealed class SessionPolicyEnvelope
    {
        public Dictionary<string, SessionPolicyEntry>? Users { get; set; }
    }

    private sealed class SessionPolicyEntry
    {
        public int MaxSessions { get; set; }
        public string? Policy { get; set; }
    }

    public async Task<Dictionary<Guid, UserSessionLimit>> GetAllUserSessionLimitsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT TOP (1) ConfigJson FROM display.Settings WHERE ScopeType = N'GLOBAL' AND ScopeId = 999;";
        var json = await cmd.ExecuteScalarAsync(cancellationToken) as string;
        var map = new Dictionary<Guid, UserSessionLimit>();
        if (string.IsNullOrWhiteSpace(json)) return map;
        try
        {
            var doc = JsonSerializer.Deserialize<SessionPolicyEnvelope>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (doc?.Users is null) return map;
            foreach (var (k, v) in doc.Users)
            {
                if (Guid.TryParse(k, out var gid) && v is not null && v.MaxSessions >= 0)
                {
                    var pol = string.Equals(v.Policy, "block_new", StringComparison.OrdinalIgnoreCase) ? "block_new" : "evict_oldest";
                    map[gid] = new UserSessionLimit(Math.Clamp(v.MaxSessions, 0, 20), pol);
                }
            }
        }
        catch { }
        return map;
    }

    public async Task<UserSessionLimit> GetUserSessionLimitAsync(Guid loginGuid, CancellationToken cancellationToken = default)
    {
        var all = await GetAllUserSessionLimitsAsync(cancellationToken);
        return all.TryGetValue(loginGuid, out var lim) ? lim : UserSessionLimit.Default;
    }

    public Task SetUserSessionLimitAsync(Guid loginGuid, int maxSessions, string policy, Guid updatedBy, CancellationToken cancellationToken = default) =>
        SetUserSessionLimitAuditedAsync(loginGuid, maxSessions, policy, updatedBy, null, null, cancellationToken);

    public async Task<(IReadOnlyList<Guid> EvictedSessionIds, long Epoch)> EvictOldestUserSessionsAsync(Guid loginGuid, int keepCount, CancellationToken cancellationToken = default)
    {
        var safeKeep = Math.Max(0, keepCount);
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
;WITH Ordered AS (
    SELECT S.SessionId,
           ROW_NUMBER() OVER (ORDER BY S.LastSeenAtUtc DESC, S.CreatedAtUtc DESC) AS rn
    FROM auth.Sessions AS S
    JOIN dbo.LoginUsers AS U ON U.LoginGUID = S.LoginGUID
    WHERE S.LoginGUID = @LoginGUID
      AND S.SecurityStamp = U.SecurityStamp
      AND S.RevokedAtUtc IS NULL
      AND S.ExpiresAtUtc > SYSUTCDATETIME()
      AND S.AbsoluteExpiresAtUtc > SYSUTCDATETIME()
)
UPDATE S SET RevokedAtUtc = SYSUTCDATETIME()
OUTPUT INSERTED.SessionId
FROM auth.Sessions AS S
JOIN Ordered AS O ON O.SessionId = S.SessionId
WHERE O.rn > @KeepCount;";
        AddGuidParam(cmd, "@LoginGUID", loginGuid);
        AddIntParam(cmd, "@KeepCount", safeKeep);

        var evicted = new List<Guid>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                evicted.Add(reader.GetGuid(0));
        }

        if (evicted.Count == 0)
            return (evicted, await GetRevocationEpochAsync(cancellationToken));

        var epoch = await IncrementRevocationEpochAsync(cancellationToken);
        return (evicted, epoch);
    }

    public async Task<long> GetRevocationEpochAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ISNULL((SELECT Epoch FROM auth.RevocationEpoch WHERE Id = 1), 1);";
        var res = await cmd.ExecuteScalarAsync(cancellationToken);
        return res is null ? 1 : Convert.ToInt64(res, CultureInfo.InvariantCulture);
    }

    public async Task<long> IncrementRevocationEpochAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() OUTPUT INSERTED.Epoch WHERE Id = 1;";
        var res = await cmd.ExecuteScalarAsync(cancellationToken);
        return res is null ? 1 : Convert.ToInt64(res, CultureInfo.InvariantCulture);
    }

    public async Task<(Guid PairingId, string Code, DateTime ExpiresAtUtc)> StartDevicePairingAsync(
        string? requestedName,
        Guid? existingDeviceId,
        DateTime expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        var pairingId = Guid.NewGuid();
        var code = GenerateHumanPairingCode();
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO auth.DevicePairings (PairingId, Code, DeviceId, RequestedName, Status, ExpiresAtUtc)
VALUES (@PairingId, @Code, @DeviceId, @RequestedName, 'PENDING', @ExpiresAtUtc);";
        AddGuidParam(cmd, "@PairingId", pairingId);
        AddParam(cmd, "@Code", code);
        AddNullableGuidParam(cmd, "@DeviceId", existingDeviceId);
        AddParam(cmd, "@RequestedName", string.IsNullOrWhiteSpace(requestedName) ? null : requestedName.Trim());
        AddDateTimeParam(cmd, "@ExpiresAtUtc", expiresAtUtc);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return (pairingId, code, expiresAtUtc);
    }

    private static string GenerateHumanPairingCode()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<char> chars = stackalloc char[6];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }
        return new string(chars);
    }

    public async Task<(string Status, string? IssuedToken, DeviceAuthRecord? Device, DateTime? ExpiresAtUtc)> PollDevicePairingAsync(
        Guid pairingId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT P.Status, P.IssuedTokenPlain, P.DeviceId, P.ExpiresAtUtc,
       D.Name, D.LocationId, D.ZoneId, D.Status AS DeviceStatus, D.PairedAtUtc, D.LastSeenAtUtc, D.LastIp, D.AppliedRevision, D.AppVersion, D.HeartbeatAtUtc
FROM auth.DevicePairings AS P
LEFT JOIN auth.Devices AS D ON P.DeviceId = D.DeviceId
WHERE P.PairingId = @PairingId;";
        AddGuidParam(cmd, "@PairingId", pairingId);

        string status;
        string? issuedToken;
        Guid? deviceId;
        DateTime expiresAtUtc;
        DeviceAuthRecord? device = null;

        await using (var r = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (!await r.ReadAsync(cancellationToken))
            {
                return ("NOT_FOUND", null, null, null);
            }

            status = r.GetString(0);
            issuedToken = r.IsDBNull(1) ? null : r.GetString(1);
            deviceId = r.IsDBNull(2) ? null : r.GetGuid(2);
            expiresAtUtc = DateTime.SpecifyKind(r.GetDateTime(3), DateTimeKind.Utc);

            if (deviceId.HasValue && !r.IsDBNull(4))
            {
                device = new DeviceAuthRecord(
                    deviceId.Value,
                    r.GetString(4),
                    r.GetInt32(5),
                    r.GetInt32(6),
                    r.GetString(7),
                    DateTime.SpecifyKind(r.GetDateTime(8), DateTimeKind.Utc),
                    r.IsDBNull(9) ? null : DateTime.SpecifyKind(r.GetDateTime(9), DateTimeKind.Utc),
                    r.IsDBNull(10) ? null : r.GetString(10));
            }
        }

        if (status == "PENDING" && expiresAtUtc <= DateTime.UtcNow)
        {
            await using var expCmd = conn.CreateCommand();
            expCmd.CommandText = "UPDATE auth.DevicePairings SET Status = 'EXPIRED' WHERE PairingId = @PairingId AND Status = 'PENDING';";
            AddGuidParam(expCmd, "@PairingId", pairingId);
            await expCmd.ExecuteNonQueryAsync(cancellationToken);
            return ("EXPIRED", null, null, expiresAtUtc);
        }

        if (status == "APPROVED" && !string.IsNullOrWhiteSpace(issuedToken))
        {
            await using var claimCmd = conn.CreateCommand();
            claimCmd.CommandText = "UPDATE auth.DevicePairings SET Status = 'CLAIMED', IssuedTokenPlain = NULL WHERE PairingId = @PairingId AND Status = 'APPROVED';";
            AddGuidParam(claimCmd, "@PairingId", pairingId);
            var rows = await claimCmd.ExecuteNonQueryAsync(cancellationToken);
            if (rows > 0)
            {
                return ("CLAIMED", issuedToken, device, expiresAtUtc);
            }
        }

        return (status, null, device, expiresAtUtc);
    }

    public async Task<IReadOnlyList<DevicePairingSummary>> GetPendingPairingsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT PairingId, Code, DeviceId, RequestedName, Status, LocationId, ZoneId, CreatedAtUtc, ExpiresAtUtc
FROM auth.DevicePairings
WHERE (Status = 'PENDING' AND ExpiresAtUtc > SYSUTCDATETIME())
   OR (Status = 'APPROVED' AND ExpiresAtUtc > DATEADD(MINUTE, -5, SYSUTCDATETIME()))
ORDER BY CreatedAtUtc DESC;";
        var list = new List<DevicePairingSummary>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(new DevicePairingSummary(
                r.GetGuid(0),
                r.GetString(1),
                r.IsDBNull(2) ? null : r.GetGuid(2),
                r.IsDBNull(3) ? null : r.GetString(3),
                r.GetString(4),
                r.IsDBNull(5) ? null : r.GetInt32(5),
                r.IsDBNull(6) ? null : r.GetInt32(6),
                DateTime.SpecifyKind(r.GetDateTime(7), DateTimeKind.Utc),
                DateTime.SpecifyKind(r.GetDateTime(8), DateTimeKind.Utc)));
        }
        return list;
    }

    public async Task<bool> RejectPairingAsync(
        Guid pairingId,
        Guid rejectedBy,
        string rejectedByUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE auth.DevicePairings SET Status = 'REJECTED' WHERE PairingId = @PairingId AND Status = 'PENDING';";
            AddGuidParam(cmd, "@PairingId", pairingId);
            if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return false;
            }
        }

        await InsertAuditAsync(conn, tx, rejectedBy, rejectedByUsername, "DEVICE_PAIRING_REJECTED", "DEVICE_PAIRING", pairingId.ToString(), null, null, ipAddress, null, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<(bool Ok, string? Error, DeviceSummary? Device)> ApprovePairingAsync(
        Guid pairingId,
        ApprovePairingRequest request,
        Guid approvedBy,
        string approvedByUsername,
        string plainToken,
        byte[] tokenHash,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        try
        {
            string? existingReqName = null;
            Guid? pairingDeviceId = null;
            string currentStatus;
            DateTime expiresAtUtc;

            await using (var pCmd = conn.CreateCommand())
            {
                pCmd.Transaction = tx;
                pCmd.CommandText = "SELECT Status, RequestedName, DeviceId, ExpiresAtUtc FROM auth.DevicePairings WITH (UPDLOCK, HOLDLOCK) WHERE PairingId = @PairingId;";
                AddGuidParam(pCmd, "@PairingId", pairingId);
                await using var pr = await pCmd.ExecuteReaderAsync(cancellationToken);
                if (!await pr.ReadAsync(cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return (false, "Pairing request not found.", null);
                }

                currentStatus = pr.GetString(0);
                existingReqName = pr.IsDBNull(1) ? null : pr.GetString(1);
                pairingDeviceId = pr.IsDBNull(2) ? null : pr.GetGuid(2);
                expiresAtUtc = DateTime.SpecifyKind(pr.GetDateTime(3), DateTimeKind.Utc);
            }

            if (currentStatus != "PENDING")
            {
                await tx.RollbackAsync(cancellationToken);
                return (false, $"Pairing request is already {currentStatus}.", null);
            }

            if (expiresAtUtc <= DateTime.UtcNow)
            {
                await tx.RollbackAsync(cancellationToken);
                return (false, "Pairing code has expired.", null);
            }

            // Lock the branch row so concurrent pairing and branch link edits serialize cleanly.
            await using (var locLock = conn.CreateCommand())
            {
                locLock.Transaction = tx;
                locLock.CommandText = "SELECT Id FROM dbo.Locations WITH (UPDLOCK, HOLDLOCK) WHERE Id = @LocationId;";
                AddIntParam(locLock, "@LocationId", request.LocationId);
                if (await locLock.ExecuteScalarAsync(cancellationToken) is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return (false, "Branch location not found.", null);
                }
            }

            // The branch must exist and belong to the requested zone.
            string locationName;
            string zoneName;
            await using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.Transaction = tx;
                checkCmd.CommandText = @"
SELECT L.Location, Z.ZoneName
FROM dbo.Locations AS L
JOIN dbo.Zones AS Z ON Z.ZoneID = @ZoneId
WHERE L.Id = @LocationId;";
                AddIntParam(checkCmd, "@LocationId", request.LocationId);
                AddIntParam(checkCmd, "@ZoneId", request.ZoneId);
                await using var cr = await checkCmd.ExecuteReaderAsync(cancellationToken);
                if (!await cr.ReadAsync(cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return (false, "LocationId + ZoneId combination does not exist.", null);
                }

                locationName = cr.IsDBNull(0) ? $"Location {request.LocationId}" : cr.GetString(0).Trim();
                zoneName = cr.IsDBNull(1) ? $"Zone {request.ZoneId}" : cr.GetString(1).Trim();
            }

            // Pairing cannot modify a branch's pricing assignment.
            await using (var binding = conn.CreateCommand())
            {
                binding.Transaction = tx;
                binding.CommandText = @"SELECT COUNT(*) FROM dbo.LocationZones WITH (HOLDLOCK)
WHERE LocationId=@Loc AND ZoneId=@Zone";
                AddIntParam(binding,"@Loc",request.LocationId);
                AddIntParam(binding,"@Zone",request.ZoneId);
                if ((int)(await binding.ExecuteScalarAsync(cancellationToken))! == 0)
                    return (false,"This zone is not the branch's zone.",null);
            }

            var targetDeviceId = request.ExistingDeviceId ?? pairingDeviceId ?? Guid.NewGuid();
            await using (var prior = conn.CreateCommand())
            {
                prior.Transaction = tx;
                prior.CommandText = @"SELECT COUNT(*) FROM auth.Devices WITH (UPDLOCK,HOLDLOCK)
WHERE DeviceId=@Id AND (LocationId<>@Loc OR ZoneId<>@Zone)";
                AddGuidParam(prior,"@Id",targetDeviceId);
                AddIntParam(prior,"@Loc",request.LocationId);
                AddIntParam(prior,"@Zone",request.ZoneId);
                if ((int)(await prior.ExecuteScalarAsync(cancellationToken))! != 0)
                    return (false,"Use a new pairing for a different branch or zone.",null);
            }
            var deviceName = string.IsNullOrWhiteSpace(request.DeviceName)
                ? (existingReqName ?? $"{locationName} TV")
                : request.DeviceName.Trim();

            await using (var devCmd = conn.CreateCommand())
            {
                devCmd.Transaction = tx;
                devCmd.CommandText = @"
IF EXISTS (SELECT 1 FROM auth.Devices WHERE DeviceId = @DeviceId)
BEGIN
    UPDATE auth.Devices
    SET Name = @Name, LocationId = @LocationId, ZoneId = @ZoneId,
        AppliedRevision = NULL, AppVersion = NULL, HeartbeatAtUtc = NULL,
        TokenHash = @TokenHash, Status = 'ACTIVE', PairedBy = @PairedBy, PairedAtUtc = SYSUTCDATETIME()
    WHERE DeviceId = @DeviceId;
END
ELSE
BEGIN
    INSERT INTO auth.Devices (DeviceId, Name, LocationId, ZoneId, TokenHash, Status, PairedBy)
    VALUES (@DeviceId, @Name, @LocationId, @ZoneId, @TokenHash, 'ACTIVE', @PairedBy);
END";
                AddGuidParam(devCmd, "@DeviceId", targetDeviceId);
                AddParam(devCmd, "@Name", deviceName);
                AddIntParam(devCmd, "@LocationId", request.LocationId);
                AddIntParam(devCmd, "@ZoneId", request.ZoneId);
                AddBytesParam(devCmd, "@TokenHash", tokenHash);
                AddGuidParam(devCmd, "@PairedBy", approvedBy);
                await devCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var updPair = conn.CreateCommand())
            {
                updPair.Transaction = tx;
                updPair.CommandText = @"
UPDATE auth.DevicePairings
SET DeviceId = @DeviceId,
    Status = 'APPROVED',
    LocationId = @LocationId,
    ZoneId = @ZoneId,
    ApprovedBy = @ApprovedBy,
    ApprovedAtUtc = SYSUTCDATETIME(),
    IssuedTokenPlain = @IssuedToken
WHERE PairingId = @PairingId;";
                AddGuidParam(updPair, "@PairingId", pairingId);
                AddGuidParam(updPair, "@DeviceId", targetDeviceId);
                AddIntParam(updPair, "@LocationId", request.LocationId);
                AddIntParam(updPair, "@ZoneId", request.ZoneId);
                AddGuidParam(updPair, "@ApprovedBy", approvedBy);
                AddParam(updPair, "@IssuedToken", plainToken);
                await updPair.ExecuteNonQueryAsync(cancellationToken);
            }

            var afterJson = JsonSerializer.Serialize(new { deviceId = targetDeviceId, deviceName, request.LocationId, request.ZoneId });
            await InsertAuditAsync(conn, tx, approvedBy, approvedByUsername, "DEVICE_PAIRED", "DEVICE", targetDeviceId.ToString(), null, afterJson, ipAddress, null, cancellationToken);

            await tx.CommitAsync(cancellationToken);

            return (true, null, new DeviceSummary(
                targetDeviceId,
                deviceName,
                request.LocationId,
                locationName,
                request.ZoneId,
                zoneName,
                "ACTIVE",
                DateTime.UtcNow,
                null,
                null,
                false));
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<DeviceAuthRecord?> ValidateDeviceTokenAsync(byte[] tokenHash, string? ipAddress, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        DeviceAuthRecord? record = null;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
SELECT TOP 1 DeviceId, Name, LocationId, ZoneId, Status, PairedAtUtc, LastSeenAtUtc, LastIp
FROM auth.Devices
WHERE TokenHash = @TokenHash AND Status = 'ACTIVE';";
            AddBytesParam(cmd, "@TokenHash", tokenHash);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await r.ReadAsync(cancellationToken))
            {
                return null;
            }

            record = new DeviceAuthRecord(
                r.GetGuid(0),
                r.GetString(1),
                r.GetInt32(2),
                r.GetInt32(3),
                r.GetString(4),
                DateTime.SpecifyKind(r.GetDateTime(5), DateTimeKind.Utc),
                r.IsDBNull(6) ? null : DateTime.SpecifyKind(r.GetDateTime(6), DateTimeKind.Utc),
                r.IsDBNull(7) ? null : r.GetString(7));
        }

        // Throttle SQL LastSeenAtUtc updates to at most once every 30s
        if (record.LastSeenAtUtc is null || DateTime.UtcNow - record.LastSeenAtUtc.Value > TimeSpan.FromSeconds(30))
        {
            await using var touchCmd = conn.CreateCommand();
            touchCmd.CommandText = "UPDATE auth.Devices SET LastSeenAtUtc = SYSUTCDATETIME(), LastIp = @Ip WHERE DeviceId = @DeviceId;";
            AddGuidParam(touchCmd, "@DeviceId", record.DeviceId);
            AddParam(touchCmd, "@Ip", ipAddress);
            await touchCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        return record;
    }

    public async Task<bool> RecordHeartbeatAsync(Guid deviceId, string revision, string version, CancellationToken cancellationToken)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"UPDATE auth.Devices SET AppliedRevision = @Revision,
            AppVersion = @Version, HeartbeatAtUtc = SYSUTCDATETIME()
            WHERE DeviceId = @DeviceId AND Status = 'ACTIVE'";
        AddGuidParam(cmd, "@DeviceId", deviceId);
        AddParam(cmd, "@Revision", revision);
        AddParam(cmd, "@Version", version);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<IReadOnlyList<DeviceSummary>> GetDevicesAsync(int staleAlertMinutes, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT D.DeviceId, D.Name, D.LocationId, ISNULL(L.Location, ''), D.ZoneId, ISNULL(Z.ZoneName, ''),
       D.Status, D.PairedAtUtc, D.LastSeenAtUtc, D.LastIp, D.AppliedRevision, D.AppVersion, D.HeartbeatAtUtc
FROM auth.Devices AS D
LEFT JOIN dbo.Locations AS L ON D.LocationId = L.Id
LEFT JOIN dbo.Zones AS Z ON D.ZoneId = Z.ZoneID
ORDER BY D.Status ASC, D.PairedAtUtc DESC;";

        var now = DateTime.UtcNow;
        var list = new List<DeviceSummary>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            var lastSeen = r.IsDBNull(8) ? (DateTime?)null : DateTime.SpecifyKind(r.GetDateTime(8), DateTimeKind.Utc);
            var pairedAt = DateTime.SpecifyKind(r.GetDateTime(7), DateTimeKind.Utc);
            var status = r.GetString(6);
            var isStale = status == "ACTIVE" && ((lastSeen ?? pairedAt) < now.AddMinutes(-Math.Max(1, staleAlertMinutes)));

            list.Add(new DeviceSummary(
                r.GetGuid(0),
                r.GetString(1),
                r.GetInt32(2),
                r.GetString(3).Trim(),
                r.GetInt32(4),
                r.GetString(5).Trim(),
                status,
                pairedAt,
                lastSeen,
                r.IsDBNull(9) ? null : r.GetString(9),
                isStale,
                r.IsDBNull(10) ? null : r.GetString(10),
                r.IsDBNull(11) ? null : r.GetString(11),
                r.IsDBNull(12) ? null : DateTime.SpecifyKind(r.GetDateTime(12), DateTimeKind.Utc)));
        }
        return list;
    }

    public async Task<(bool Found, long NewEpoch)> RevokeDeviceAsync(Guid deviceId, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        try
        {
            int rows;
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE auth.Devices SET AppliedRevision = NULL, AppVersion = NULL, HeartbeatAtUtc = NULL, Status = 'REVOKED' WHERE DeviceId = @DeviceId;";
                AddGuidParam(cmd, "@DeviceId", deviceId);
                rows = await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            if (rows == 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return (false, 0);
            }

            long newEpoch;
            await using (var epCmd = conn.CreateCommand())
            {
                epCmd.Transaction = tx;
                epCmd.CommandText = "UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() OUTPUT INSERTED.Epoch WHERE Id = 1;";
                newEpoch = Convert.ToInt64(await epCmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            }

            await InsertAuditAsync(conn, tx, actorGuid, actorUsername, "DEVICE_REVOKED", "DEVICE", deviceId.ToString(), null, "{\"status\":\"REVOKED\"}", ipAddress, null, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return (true, newEpoch);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<DisplaySettingsRecord?> GetEffectiveDisplaySettingsAsync(int? zoneId, int? locationId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT SettingId, ScopeType, ScopeId, Revision, ConfigJson, UpdatedAtUtc, RowVersion
FROM display.Settings
WHERE (ScopeType = 'LOCATION' AND @LocationId IS NOT NULL AND ScopeId = @LocationId)
   OR (ScopeType = 'ZONE'     AND @ZoneId IS NOT NULL     AND ScopeId = @ZoneId)
   OR (ScopeType = 'GLOBAL'   AND ScopeId = 0)
ORDER BY CASE ScopeType WHEN 'GLOBAL' THEN 1 WHEN 'ZONE' THEN 2 ELSE 3 END;";
        AddNullableIntParam(cmd, "@ZoneId", zoneId);
        AddNullableIntParam(cmd, "@LocationId", locationId);

        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        var layers = new List<DisplaySettingsRecord>();
        while (await r.ReadAsync(cancellationToken))
            layers.Add(new DisplaySettingsRecord(r.GetInt32(0), r.GetString(1), r.GetInt32(2),
                r.GetString(3), r.GetString(4), DateTime.SpecifyKind(r.GetDateTime(5), DateTimeKind.Utc),
                (byte[])r.GetValue(6)));
        return DisplayConfiguration.Resolve(layers);
    }

    public async Task<IReadOnlyList<DisplaySettingsRecord>> GetAllDisplaySettingsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT SettingId, ScopeType, ScopeId, Revision, ConfigJson, UpdatedAtUtc, RowVersion
FROM display.Settings
WHERE (ScopeType = N'GLOBAL' AND ScopeId = 0)
   OR (ScopeType IN (N'ZONE', N'LOCATION') AND ScopeId > 0)
ORDER BY CASE ScopeType WHEN 'GLOBAL' THEN 1 WHEN 'ZONE' THEN 2 ELSE 3 END, ScopeId;";

        var list = new List<DisplaySettingsRecord>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(new DisplaySettingsRecord(
                r.GetInt32(0),
                r.GetString(1),
                r.GetInt32(2),
                r.GetString(3),
                r.GetString(4),
                DateTime.SpecifyKind(r.GetDateTime(5), DateTimeKind.Utc),
                (byte[])r.GetValue(6)));
        }
        return list;
    }

    public async Task<(int StatusCode, string Message, DisplaySettingsRecord? Record)> UpsertDisplaySettingsAsync(
        string scopeType,
        int scopeId,
        string revision,
        string configJson,
        byte[]? expectedRowVersion,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        var normalizedScope = scopeType.Trim().ToUpperInvariant();
        if (normalizedScope is not ("GLOBAL" or "ZONE" or "LOCATION"))
        {
            return (400, "ScopeType must be GLOBAL, ZONE, or LOCATION.", null);
        }

        if (normalizedScope == "GLOBAL") scopeId = 0;

        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        try
        {
            if (normalizedScope != "GLOBAL")
            {
                await using var check = conn.CreateCommand();
                check.Transaction = tx;
                check.CommandText = normalizedScope == "ZONE"
                    ? "SELECT ZoneID FROM dbo.Zones WHERE ZoneID = @ScopeId"
                    : "SELECT Id FROM dbo.Locations WHERE Id = @ScopeId";
                AddIntParam(check, "@ScopeId", scopeId);
                if (await check.ExecuteScalarAsync(cancellationToken) is null)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return (400, "Unknown configuration scope.", null);
                }
            }
            byte[]? currentVersion = null;
            string? beforeJson = null;

            await using (var selCmd = conn.CreateCommand())
            {
                selCmd.Transaction = tx;
                selCmd.CommandText = "SELECT RowVersion, ConfigJson FROM display.Settings WITH (UPDLOCK, HOLDLOCK) WHERE ScopeType = @ScopeType AND ScopeId = @ScopeId;";
                AddParam(selCmd, "@ScopeType", normalizedScope);
                AddIntParam(selCmd, "@ScopeId", scopeId);
                await using var sr = await selCmd.ExecuteReaderAsync(cancellationToken);
                if (await sr.ReadAsync(cancellationToken))
                {
                    currentVersion = (byte[])sr.GetValue(0);
                    beforeJson = sr.GetString(1);
                }
            }

            if (!currentVersion.AsSpan().SequenceEqual(expectedRowVersion))
            {
                await tx.RollbackAsync(cancellationToken);
                return (412, "Concurrent display settings update detected; reload before saving.", null);
            }

            DisplaySettingsRecord? saved = null;
            await using (var upCmd = conn.CreateCommand())
            {
                upCmd.Transaction = tx;
                upCmd.CommandText = currentVersion is null
                    ? @"
INSERT INTO display.Settings (ScopeType, ScopeId, Revision, ConfigJson, UpdatedBy, UpdatedAtUtc)
OUTPUT INSERTED.SettingId, INSERTED.ScopeType, INSERTED.ScopeId, INSERTED.Revision, INSERTED.ConfigJson, INSERTED.UpdatedAtUtc, INSERTED.RowVersion
VALUES (@ScopeType, @ScopeId, @Revision, @ConfigJson, @UpdatedBy, SYSUTCDATETIME());"
                    : @"
UPDATE display.Settings
SET Revision = @Revision, ConfigJson = @ConfigJson, UpdatedBy = @UpdatedBy, UpdatedAtUtc = SYSUTCDATETIME()
OUTPUT INSERTED.SettingId, INSERTED.ScopeType, INSERTED.ScopeId, INSERTED.Revision, INSERTED.ConfigJson, INSERTED.UpdatedAtUtc, INSERTED.RowVersion
WHERE ScopeType = @ScopeType AND ScopeId = @ScopeId;";

                AddParam(upCmd, "@ScopeType", normalizedScope);
                AddIntParam(upCmd, "@ScopeId", scopeId);
                AddParam(upCmd, "@Revision", revision);
                AddParam(upCmd, "@ConfigJson", configJson);
                AddNullableGuidParam(upCmd, "@UpdatedBy", actorGuid);

                await using var ur = await upCmd.ExecuteReaderAsync(cancellationToken);
                if (await ur.ReadAsync(cancellationToken))
                {
                    saved = new DisplaySettingsRecord(
                        ur.GetInt32(0),
                        ur.GetString(1),
                        ur.GetInt32(2),
                        ur.GetString(3),
                        ur.GetString(4),
                        DateTime.SpecifyKind(ur.GetDateTime(5), DateTimeKind.Utc),
                        (byte[])ur.GetValue(6));
                }
            }

            await InsertAuditAsync(
                conn,
                tx,
                actorGuid,
                actorUsername,
                "DISPLAY_SETTINGS_UPDATED",
                "DISPLAY_SETTINGS",
                $"{normalizedScope}:{scopeId}",
                beforeJson,
                configJson,
                ipAddress,
                null,
                cancellationToken);

            await tx.CommitAsync(cancellationToken);
            return (200, "Display settings saved.", saved);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<byte[]?> GetZoneRowVersionAsync(int zoneId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT RowVersion FROM dbo.Zones WITH (NOLOCK) WHERE ZoneID = @ZoneId;";
        AddIntParam(cmd, "@ZoneId", zoneId);
        var val = await cmd.ExecuteScalarAsync(cancellationToken);
        return val as byte[];
    }

    public async Task<PricingUpdateResult> UpdateZonePricingAuditedAsync(
        int zoneId,
        string zoneSettingsFlatJson,
        byte[]? expectedRowVersion,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        string? correlationId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "admin.UpdateZonePricing";
        cmd.CommandType = CommandType.StoredProcedure;
        AddIntParam(cmd, "@ZoneId", zoneId);
        AddParam(cmd, "@ZoneSettings", zoneSettingsFlatJson);
        AddNullableBytesParam(cmd, "@ExpectedRowVersion", expectedRowVersion, 8);
        AddNullableGuidParam(cmd, "@ActorLoginGUID", actorGuid);
        AddParam(cmd, "@ActorUsername", actorUsername);
        AddParam(cmd, "@IpAddress", ipAddress);
        AddParam(cmd, "@CorrelationId", correlationId);

        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await r.ReadAsync(cancellationToken))
        {
            return new PricingUpdateResult(500, "Unexpected empty response from admin.UpdateZonePricing.", null);
        }

        var statusCode = r.GetInt32(0);
        var message = r.IsDBNull(1) ? string.Empty : r.GetString(1);
        var newVersion = r.IsDBNull(2) ? null : (byte[])r.GetValue(2);
        return new PricingUpdateResult(statusCode, message, newVersion);
    }

    public async Task<IReadOnlyList<LocationSummary>> GetLocationsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        var locations = new Dictionary<int, (string Name, string Company, int? PrimaryZoneId, int Status, List<LocationZoneBinding> Zones)>();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
SELECT L.Id, ISNULL(L.Location, ''), ISNULL(C.Name, ''), L.ZoneId, ISNULL(L.Status, 1)
FROM dbo.Locations AS L
LEFT JOIN dbo.Zones AS Z ON Z.ZoneID = L.ZoneId
LEFT JOIN dbo.Companies AS C ON C.CompanyId = Z.CompanyId
ORDER BY L.Id;";
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                locations[r.GetInt32(0)] = (
                    r.GetString(1).Trim(),
                    r.GetString(2).Trim(),
                    r.IsDBNull(3) ? null : r.GetInt32(3),
                    r.GetInt32(4),
                    []);
            }
        }

        var deviceCounts = new Dictionary<(int LocationId, int ZoneId), (int Active, int Revoked)>();
        await using (var dCmd = conn.CreateCommand())
        {
            dCmd.CommandText = @"
SELECT LocationId, ZoneId,
       SUM(CASE WHEN Status = N'ACTIVE' THEN 1 ELSE 0 END) AS ActiveCount,
       SUM(CASE WHEN Status = N'REVOKED' THEN 1 ELSE 0 END) AS RevokedCount
FROM auth.Devices
GROUP BY LocationId, ZoneId;";
            await using var dr = await dCmd.ExecuteReaderAsync(cancellationToken);
            while (await dr.ReadAsync(cancellationToken))
            {
                deviceCounts[(dr.GetInt32(0), dr.GetInt32(1))] = (dr.GetInt32(2), dr.GetInt32(3));
            }
        }

        await using (var zCmd = conn.CreateCommand())
        {
            zCmd.CommandText = @"
SELECT LZ.LocationId, LZ.ZoneId, ISNULL(Z.ZoneName, '')
FROM dbo.LocationZones AS LZ
JOIN dbo.Zones AS Z ON LZ.ZoneId = Z.ZoneID
ORDER BY LZ.LocationId, LZ.ZoneId;";
            await using var zr = await zCmd.ExecuteReaderAsync(cancellationToken);
            while (await zr.ReadAsync(cancellationToken))
            {
                var locId = zr.GetInt32(0);
                var zoneId = zr.GetInt32(1);
                if (locations.TryGetValue(locId, out var entry))
                {
                    deviceCounts.TryGetValue((locId, zoneId), out var counts);
                    var isPrimary = entry.PrimaryZoneId.HasValue && entry.PrimaryZoneId.Value == zoneId;
                    entry.Zones.Add(new LocationZoneBinding(locId, zoneId, zr.GetString(2).Trim(), isPrimary, counts.Active, counts.Revoked));
                }
            }
        }

        return locations
            .OrderBy(kv => kv.Key)
            .Select(kv => new LocationSummary(
                kv.Key,
                kv.Value.Name,
                kv.Value.Company,
                kv.Value.PrimaryZoneId,
                kv.Value.Status,
                kv.Value.Zones,
                PrimaryLinkLocked: true,
                HasPrimaryInconsistency: !kv.Value.PrimaryZoneId.HasValue || !kv.Value.Zones.Any(z => z.ZoneId == kv.Value.PrimaryZoneId.Value)))
            .ToArray();
    }

    public async Task<LocationSummary> UpsertLocationAsync(UpsertLocationRequest request, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        try
        {
            int locId;
            if (request.Id.HasValue && request.Id.Value > 0)
            {
                locId = request.Id.Value;
                await using var upCmd = conn.CreateCommand();
                upCmd.Transaction = tx;
                upCmd.CommandText = @"
UPDATE dbo.Locations
SET Location = @Location, ZoneId = @ZoneId, Status = @Status
WHERE Id = @Id;";
                AddIntParam(upCmd, "@Id", locId);
                AddParam(upCmd, "@Location", request.Location.Trim());
                AddNullableIntParam(upCmd, "@ZoneId", request.PrimaryZoneId);
                AddIntParam(upCmd, "@Status", request.Status);
                await upCmd.ExecuteNonQueryAsync(cancellationToken);
            }
            else
            {
                await using var nextCmd = conn.CreateCommand();
                nextCmd.Transaction = tx;
                nextCmd.CommandText = "SELECT ISNULL(MAX(Id), 0) + 1 FROM dbo.Locations WITH (UPDLOCK, HOLDLOCK);";
                locId = Convert.ToInt32(await nextCmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);

                await using var insCmd = conn.CreateCommand();
                insCmd.Transaction = tx;
                insCmd.CommandText = @"
INSERT INTO dbo.Locations (Id, Location, ZoneId, CreatedOn, Status)
VALUES (@Id, @Location, @ZoneId, SYSUTCDATETIME(), @Status);";
                AddIntParam(insCmd, "@Id", locId);
                AddParam(insCmd, "@Location", request.Location.Trim());
                AddNullableIntParam(insCmd, "@ZoneId", request.PrimaryZoneId);
                AddIntParam(insCmd, "@Status", request.Status);
                await insCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            if (request.PrimaryZoneId.HasValue)
            {
                await using var syncCmd = conn.CreateCommand();
                syncCmd.Transaction = tx;
                syncCmd.CommandText = @"
IF EXISTS (SELECT 1 FROM dbo.Zones WHERE ZoneID = @ZoneId) AND NOT EXISTS (SELECT 1 FROM dbo.LocationZones WHERE LocationId = @LocationId)
BEGIN
    INSERT INTO dbo.LocationZones (LocationId, ZoneId) VALUES (@LocationId, @ZoneId);
END
ELSE IF EXISTS (SELECT 1 FROM dbo.Zones WHERE ZoneID = @ZoneId) AND NOT EXISTS (SELECT 1 FROM dbo.LocationZones WHERE LocationId = @LocationId AND ZoneId = @ZoneId)
BEGIN
    THROW 50020, N'Use Change zone to move a branch to another zone.', 1;
END";
                AddIntParam(syncCmd, "@LocationId", locId);
                AddIntParam(syncCmd, "@ZoneId", request.PrimaryZoneId.Value);
                await syncCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            var afterJson = JsonSerializer.Serialize(new { locId, request.Location, request.PrimaryZoneId, request.Status });
            await InsertAuditAsync(conn, tx, actorGuid, actorUsername, "LOCATION_UPSERTED", "LOCATION", locId.ToString(CultureInfo.InvariantCulture), null, afterJson, ipAddress, null, cancellationToken);
            await tx.CommitAsync(cancellationToken);

            var all = await GetLocationsAsync(cancellationToken);
            return all.First(l => l.Id == locId);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<(bool Ok, string? Error)> AssignLocationZoneAsync(int locationId, AssignLocationZoneRequest request, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default)
    {
        var result = await AssignLocationZoneSafelyAsync(locationId, request, actorGuid, actorUsername, ipAddress, cancellationToken);
        return result.StatusCode == 200 ? (true, null) : (false, result.Message);
    }

    public Task<(bool Ok, string? Error)> RemoveLocationZoneAsync(int locationId, int zoneId, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default)
        => Task.FromResult<(bool Ok, string? Error)>((false, "A branch must keep exactly one zone. Change its zone instead."));

    public async Task<IReadOnlyList<AdminUserSummary>> GetUsersAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        var users = new List<(Guid Guid, string Username, string DisplayName, int? LocationsId, int Status, bool HasPassword, bool TotpEnabled)>();

        await using (var uCmd = conn.CreateCommand())
        {
            uCmd.CommandText = @"
SELECT LoginGUID, LoginUser, ISNULL(LoginName, LoginUser), LocationsId, ISNULL(Status, 1),
       CASE WHEN PasswordHashV2 IS NOT NULL AND LEN(PasswordHashV2) > 0 THEN 1 ELSE 0 END,
       ISNULL(TotpEnabled, 0)
FROM dbo.LoginUsers
ORDER BY LoginUser;";
            await using var ur = await uCmd.ExecuteReaderAsync(cancellationToken);
            while (await ur.ReadAsync(cancellationToken))
            {
                users.Add((
                    ur.GetGuid(0),
                    ur.GetString(1).Trim(),
                    ur.GetString(2).Trim(),
                    ur.IsDBNull(3) ? null : ur.GetInt32(3),
                    ur.GetInt32(4),
                    ur.GetInt32(5) == 1,
                    ur.GetBoolean(6)));
            }
        }

        var rolesByUser = new Dictionary<Guid, List<string>>();
        await using (var rCmd = conn.CreateCommand())
        {
            rCmd.CommandText = @"
SELECT UR.LoginGUID, R.RoleName
FROM auth.UserRoles AS UR
JOIN auth.Roles AS R ON UR.RoleId = R.RoleId;";
            await using var rr = await rCmd.ExecuteReaderAsync(cancellationToken);
            while (await rr.ReadAsync(cancellationToken))
            {
                var g = rr.GetGuid(0);
                if (!rolesByUser.TryGetValue(g, out var list))
                {
                    list = [];
                    rolesByUser[g] = list;
                }
                list.Add(rr.GetString(1));
            }
        }

        var scopesByUser = new Dictionary<Guid, List<UserScopeEntry>>();
        await using (var sCmd = conn.CreateCommand())
        {
            sCmd.CommandText = "SELECT LoginGUID, ScopeType, ZoneId, LocationId FROM auth.UserScopes;";
            await using var sr = await sCmd.ExecuteReaderAsync(cancellationToken);
            while (await sr.ReadAsync(cancellationToken))
            {
                var g = sr.GetGuid(0);
                if (!scopesByUser.TryGetValue(g, out var list))
                {
                    list = [];
                    scopesByUser[g] = list;
                }
                list.Add(new UserScopeEntry(sr.GetString(1), sr.IsDBNull(2) ? null : sr.GetInt32(2), sr.IsDBNull(3) ? null : sr.GetInt32(3)));
            }
        }

        return users
            .Select(u => new AdminUserSummary(
                u.Guid,
                u.Username,
                u.DisplayName,
                u.LocationsId,
                u.Status,
                u.HasPassword,
                u.TotpEnabled,
                rolesByUser.TryGetValue(u.Guid, out var rl) ? rl : [],
                scopesByUser.TryGetValue(u.Guid, out var sc) ? sc : []))
            .ToArray();
    }

    public async Task<(bool Ok, string? Error, AdminUserSummary? User)> CreateUserAsync(
        CreateUserRequest request,
        string passwordHashV2,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        var username = request.Username.Trim();
        var displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? username : request.DisplayName.Trim();

        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var chk = conn.CreateCommand())
            {
                chk.Transaction = tx;
                chk.CommandText = "SELECT COUNT(1) FROM dbo.LoginUsers WHERE LOWER(LTRIM(RTRIM(LoginUser))) = LOWER(@U);";
                AddParam(chk, "@U", username);
                if (Convert.ToInt32(await chk.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return (false, $"Username '{username}' already exists.", null);
                }
            }

            if (request.LocationsId.HasValue)
            {
                if (request.LocationsId.Value <= 0 || !await LocationExistsAsync(conn, tx, request.LocationsId.Value, cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return (false, $"Branch location #{request.LocationsId.Value} does not exist.", null);
                }
            }

            var scopeError = await ValidateScopeTargetsAsync(conn, tx, request.Scopes, cancellationToken);
            if (scopeError is not null)
            {
                await tx.RollbackAsync(cancellationToken);
                return (false, scopeError, null);
            }

            var newGuid = Guid.NewGuid();
            await using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = @"
INSERT INTO dbo.LoginUsers (LoginGUID, LoginUser, LoginName, LocationsId, DisplayPass, PasswordHashV2, Status, CreatedOn, SecurityStamp)
VALUES (@Guid, @U, @Name, @LocId, N'', @Hash, 1, SYSUTCDATETIME(), NEWID());";
                AddGuidParam(ins, "@Guid", newGuid);
                AddParam(ins, "@U", username);
                AddParam(ins, "@Name", displayName);
                AddNullableIntParam(ins, "@LocId", request.LocationsId);
                AddParam(ins, "@Hash", passwordHashV2);
                await ins.ExecuteNonQueryAsync(cancellationToken);
            }

            await ReplaceUserRolesAndScopesAsync(conn, tx, newGuid, request.Roles, request.Scopes, actorGuid, cancellationToken);
            await InsertAuditAsync(conn, tx, actorGuid, actorUsername, "USER_CREATED", "USER", newGuid.ToString(), null, JsonSerializer.Serialize(new { username, displayName, request.LocationsId, request.Roles, request.Scopes }), ipAddress, null, cancellationToken);
            await tx.CommitAsync(cancellationToken);

            var created = (await GetUsersAsync(cancellationToken)).FirstOrDefault(u => u.LoginGuid == newGuid);
            return (true, null, created);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<(bool Ok, string? Error)> UpdateUserRolesAndScopesAsync(
        Guid loginGuid,
        UpdateUserRolesScopesRequest request,
        Guid? actorGuid,
        string? actorUsername,
        string? ipAddress,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        try
        {
            await using (var guard = conn.CreateCommand())
            {
                guard.Transaction = tx;
                guard.CommandText = @"SELECT COUNT(*) FROM dbo.LoginUsers U WITH (UPDLOCK,HOLDLOCK)
JOIN auth.UserRoles UR WITH (UPDLOCK,HOLDLOCK) ON U.LoginGUID=UR.LoginGUID
JOIN auth.Roles R ON UR.RoleId=R.RoleId WHERE R.RoleName='SuperAdmin' AND U.Status=1 AND U.LoginGUID<>@Guid";
                AddGuidParam(guard,"@Guid",loginGuid);
                if ((int)(await guard.ExecuteScalarAsync(cancellationToken))! == 0 &&
                    (request.Status!=1 || !request.Roles.Contains(RoleNames.SuperAdmin)))
                    return (false,"Cannot remove the last active SuperAdmin.");
            }
            await using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = @"
UPDATE dbo.LoginUsers
SET LocationsId = @LocId, Status = @Status, SecurityStamp = NEWID()
WHERE LoginGUID = @Guid;
IF @@ROWCOUNT<>1 THROW 51000, 'Unknown user', 1;
UPDATE auth.RevocationEpoch SET Epoch = Epoch + 1, UpdatedAtUtc = SYSUTCDATETIME() WHERE Id = 1;";
                AddGuidParam(upd, "@Guid", loginGuid);
                AddNullableIntParam(upd, "@LocId", request.LocationsId);
                AddIntParam(upd, "@Status", request.Status);
                var rows = await upd.ExecuteNonQueryAsync(cancellationToken);
                if (rows == 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return (false, "User not found.");
                }
            }

            await ReplaceUserRolesAndScopesAsync(conn, tx, loginGuid, request.Roles, request.Scopes, actorGuid, cancellationToken);
            await InsertAuditAsync(conn, tx, actorGuid, actorUsername, "USER_ROLES_UPDATED", "USER", loginGuid.ToString(), null, JsonSerializer.Serialize(request), ipAddress, null, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return (true, null);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private static async Task ReplaceUserRolesAndScopesAsync(
        DbConnection conn,
        DbTransaction tx,
        Guid loginGuid,
        IReadOnlyList<string> roles,
        IReadOnlyList<UserScopeEntry> scopes,
        Guid? actorGuid,
        CancellationToken cancellationToken)
    {
        await using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM auth.UserRoles WHERE LoginGUID = @Guid AND RoleId NOT IN (SELECT RoleId FROM auth.CustomRoles); DELETE FROM auth.UserScopes WHERE LoginGUID = @Guid;";
            AddGuidParam(del, "@Guid", loginGuid);
            await del.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var roleName in roles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await using var insRole = conn.CreateCommand();
            insRole.Transaction = tx;
            insRole.CommandText = @"
INSERT INTO auth.UserRoles (LoginGUID, RoleId, AssignedBy)
SELECT @Guid, RoleId, @AssignedBy FROM auth.Roles WHERE RoleName = @RoleName;";
            AddGuidParam(insRole, "@Guid", loginGuid);
            AddParam(insRole, "@RoleName", roleName.Trim());
            AddNullableGuidParam(insRole, "@AssignedBy", actorGuid);
            if(await insRole.ExecuteNonQueryAsync(cancellationToken)!=1) throw new InvalidOperationException("Missing built-in role.");
        }

        foreach (var scope in scopes)
        {
            var st = scope.ScopeType.Trim().ToUpperInvariant();
            if (st is not ("ALL" or "ZONE" or "LOCATION")) continue;

            await using var insScope = conn.CreateCommand();
            insScope.Transaction = tx;
            insScope.CommandText = @"
INSERT INTO auth.UserScopes (LoginGUID, ScopeType, ZoneId, LocationId)
VALUES (@Guid, @ScopeType, @ZoneId, @LocationId);";
            AddGuidParam(insScope, "@Guid", loginGuid);
            AddParam(insScope, "@ScopeType", st);
            AddNullableIntParam(insScope, "@ZoneId", st == "ZONE" ? scope.ZoneId : null);
            AddNullableIntParam(insScope, "@LocationId", st == "LOCATION" ? scope.LocationId : null);
            await insScope.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task WriteAuditAsync(
        Guid? actorGuid,
        string? actorUsername,
        string action,
        string entityType,
        string entityId,
        string? beforeJson,
        string? afterJson,
        string? ipAddress,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await InsertAuditAsync(conn, null, actorGuid, actorUsername, action, entityType, entityId, beforeJson, afterJson, ipAddress, correlationId, cancellationToken);
    }

    public async Task<bool> IsDevicePairingEnabledAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ISNULL((SELECT TOP (1) AllowDevicePairing FROM dbo.Companies WHERE CompanyId = 1), CAST(1 AS BIT));";
        var raw = await cmd.ExecuteScalarAsync(cancellationToken);
        return raw is null || raw is DBNull || Convert.ToBoolean(raw, CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<CompanySummary>> GetCompaniesAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        return await ReadCompaniesAsync(conn, null, null, cancellationToken);
    }

    private static async Task<IReadOnlyList<CompanySummary>> ReadCompaniesAsync(DbConnection conn, DbTransaction? tx, int? companyId, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        if (tx is not null) cmd.Transaction = tx;
        cmd.CommandText = @"
SELECT C.CompanyId, C.Name, C.Status, (SELECT COUNT(1) FROM dbo.Zones AS Z WHERE Z.CompanyId = C.CompanyId), C.AllowDevicePairing, C.PasswordMaxAgeDays, C.LogoUrl
FROM dbo.Companies AS C
WHERE @Id IS NULL OR C.CompanyId = @Id
ORDER BY C.CompanyId;";
        AddNullableIntParam(cmd, "@Id", companyId);
        var list = new List<CompanySummary>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(new CompanySummary(r.GetInt32(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetBoolean(4), r.GetInt32(5), r.IsDBNull(6) ? null : r.GetString(6)));
        }
        return list;
    }

    private static bool IsValidCompanyLogoUrl(string value)
    {
        if (value.Length > 350_000) return false;
        if (value.StartsWith("/", StringComparison.Ordinal) && !value.StartsWith("//", StringComparison.Ordinal))
            return value.Length <= 500;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            return value.Length <= 500;
        return value.StartsWith("data:image/png;base64,", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("data:image/webp;base64,", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("data:image/svg+xml;base64,", StringComparison.OrdinalIgnoreCase);
    }

    private static string? AuditLogoValue(string? logo) =>
        logo is null ? null
        : logo.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? $"data-uri({logo.Length} chars)"
        : logo;

    public async Task<UpdateCompanyResult> UpdateCompanyAsync(int companyId, UpdateCompanyRequest request, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default)
    {
        var hasLogoChange = request.ClearLogo || request.LogoUrl is not null;
        if (request.Name is null && !request.AllowDevicePairing.HasValue && !request.PasswordMaxAgeDays.HasValue && !hasLogoChange)
        {
            return new UpdateCompanyResult(400, "INVALID_REQUEST", "Provide a company name or setting to update.");
        }

        string? requestedName = null;
        if (request.Name is not null)
        {
            requestedName = request.Name.Trim();
            if (requestedName.Length == 0 || requestedName.Length > 200)
            {
                return new UpdateCompanyResult(400, "INVALID_NAME", "Company name is required and must be 200 characters or fewer.");
            }
        }

        if (request.PasswordMaxAgeDays is < 0 or > 3650)
        {
            return new UpdateCompanyResult(400, "INVALID_PASSWORD_MAX_AGE", "Password expiry must be between 0 (never) and 3650 days.");
        }

        string? requestedLogo = null;
        if (!request.ClearLogo && request.LogoUrl is not null)
        {
            var trimmedLogo = request.LogoUrl.Trim();
            if (trimmedLogo.Length == 0)
            {
                requestedLogo = null;
            }
            else if (!IsValidCompanyLogoUrl(trimmedLogo))
            {
                return new UpdateCompanyResult(400, "INVALID_LOGO", "Logo must be a relative path, https:// URL, or PNG/JPEG/WebP/SVG image under 250 KB.");
            }
            else
            {
                requestedLogo = trimmedLogo;
            }
        }

        await using var conn = await _connectionFactory.CreateOpenWriteConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            string? beforeName = null;
            bool beforeAllowPairing = true;
            int beforePasswordMaxAgeDays = 90;
            string? beforeLogoUrl = null;
            await using (var get = conn.CreateCommand())
            {
                get.Transaction = tx;
                get.CommandText = "SELECT Name, AllowDevicePairing, PasswordMaxAgeDays, LogoUrl FROM dbo.Companies WITH (UPDLOCK, HOLDLOCK) WHERE CompanyId = @Id;";
                AddIntParam(get, "@Id", companyId);
                await using var r = await get.ExecuteReaderAsync(cancellationToken);
                if (await r.ReadAsync(cancellationToken))
                {
                    beforeName = r.GetString(0);
                    beforeAllowPairing = r.GetBoolean(1);
                    beforePasswordMaxAgeDays = r.GetInt32(2);
                    beforeLogoUrl = r.IsDBNull(3) ? null : r.GetString(3);
                }
            }
            if (beforeName is null)
            {
                await tx.RollbackAsync(cancellationToken);
                return new UpdateCompanyResult(404, "NOT_FOUND", $"Company #{companyId} does not exist.");
            }

            var nextName = requestedName ?? beforeName;
            var nextAllowPairing = request.AllowDevicePairing ?? beforeAllowPairing;
            var nextPasswordMaxAgeDays = request.PasswordMaxAgeDays ?? beforePasswordMaxAgeDays;
            var nextLogoUrl = request.ClearLogo ? null : (request.LogoUrl is not null ? requestedLogo : beforeLogoUrl);

            if (requestedName is not null)
            {
                await using var dup = conn.CreateCommand();
                dup.Transaction = tx;
                dup.CommandText = "SELECT COUNT(1) FROM dbo.Companies WHERE CompanyId <> @Id AND LOWER(Name) = LOWER(@Name);";
                AddIntParam(dup, "@Id", companyId);
                AddParam(dup, "@Name", nextName);
                if (Convert.ToInt32(await dup.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) > 0)
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new UpdateCompanyResult(409, "DUPLICATE_COMPANY", $"Company '{nextName}' already exists.");
                }
            }

            if (!string.Equals(beforeName, nextName, StringComparison.Ordinal)
                || beforeAllowPairing != nextAllowPairing
                || beforePasswordMaxAgeDays != nextPasswordMaxAgeDays
                || !string.Equals(beforeLogoUrl, nextLogoUrl, StringComparison.Ordinal))
            {
                await using (var up = conn.CreateCommand())
                {
                    up.Transaction = tx;
                    up.CommandText = "UPDATE dbo.Companies SET Name = @Name, AllowDevicePairing = @AllowDevicePairing, PasswordMaxAgeDays = @PasswordMaxAgeDays, LogoUrl = @LogoUrl, UpdatedOn = SYSUTCDATETIME() WHERE CompanyId = @Id;";
                    AddIntParam(up, "@Id", companyId);
                    AddParam(up, "@Name", nextName);
                    var pairingParam = up.CreateParameter();
                    pairingParam.ParameterName = "@AllowDevicePairing";
                    pairingParam.DbType = DbType.Boolean;
                    pairingParam.Value = nextAllowPairing;
                    up.Parameters.Add(pairingParam);
                    AddIntParam(up, "@PasswordMaxAgeDays", nextPasswordMaxAgeDays);
                    AddParam(up, "@LogoUrl", nextLogoUrl);
                    await up.ExecuteNonQueryAsync(cancellationToken);
                }

                await InsertAuditAsync(conn, tx, actorGuid, actorUsername, "COMPANY_UPDATED", "COMPANY", companyId.ToString(CultureInfo.InvariantCulture),
                    JsonSerializer.Serialize(new { companyId, name = beforeName, allowDevicePairing = beforeAllowPairing, passwordMaxAgeDays = beforePasswordMaxAgeDays, logoUrl = AuditLogoValue(beforeLogoUrl) }),
                    JsonSerializer.Serialize(new { companyId, name = nextName, allowDevicePairing = nextAllowPairing, passwordMaxAgeDays = nextPasswordMaxAgeDays, logoUrl = AuditLogoValue(nextLogoUrl) }),
                    ipAddress, null, cancellationToken);
            }

            var company = (await ReadCompaniesAsync(conn, tx, companyId, cancellationToken))[0];
            await tx.CommitAsync(cancellationToken);
            return new UpdateCompanyResult(200, "OK", "Company updated.", company);
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private static async Task InsertAuditAsync(
        DbConnection conn,
        DbTransaction? tx,
        Guid? actorGuid,
        string? actorUsername,
        string action,
        string entityType,
        string entityId,
        string? beforeJson,
        string? afterJson,
        string? ipAddress,
        string? correlationId,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        if (tx is not null) cmd.Transaction = tx;
        cmd.CommandText = @"
INSERT INTO audit.ChangeLog (ActorLoginGUID, ActorUsername, Action, EntityType, EntityId, BeforeJson, AfterJson, IpAddress, CorrelationId)
VALUES (@ActorGuid, @ActorUsername, @Action, @EntityType, @EntityId, @BeforeJson, @AfterJson, @Ip, @Corr);";
        AddNullableGuidParam(cmd, "@ActorGuid", actorGuid);
        AddParam(cmd, "@ActorUsername", actorUsername);
        AddParam(cmd, "@Action", action);
        AddParam(cmd, "@EntityType", entityType);
        AddParam(cmd, "@EntityId", entityId);
        AddParam(cmd, "@BeforeJson", beforeJson);
        AddParam(cmd, "@AfterJson", afterJson);
        AddParam(cmd, "@Ip", ipAddress);
        AddParam(cmd, "@Corr", correlationId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AuditLogEntry>> GetAuditLogAsync(int limit = 100, string? entityType = null, CancellationToken cancellationToken = default, string? entityId = null)
    {
        var boundedLimit = Math.Clamp(limit, 1, 500);
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT TOP (@Limit) AuditId, OccurredAtUtc, ActorLoginGUID, ActorUsername, Action, EntityType, EntityId, BeforeJson, AfterJson, IpAddress, CorrelationId
FROM audit.ChangeLog
WHERE (@EntityType IS NULL OR EntityType = @EntityType)
  AND (@EntityId IS NULL OR EntityId = @EntityId)
ORDER BY AuditId DESC;";
        AddIntParam(cmd, "@Limit", boundedLimit);
        AddParam(cmd, "@EntityType", string.IsNullOrWhiteSpace(entityType) ? null : entityType.Trim().ToUpperInvariant());

        AddParam(cmd, "@EntityId", entityId);
        var list = new List<AuditLogEntry>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(new AuditLogEntry(
                r.GetInt64(0),
                DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc),
                r.IsDBNull(2) ? null : r.GetGuid(2),
                r.IsDBNull(3) ? null : r.GetString(3),
                r.GetString(4),
                r.GetString(5),
                r.GetString(6),
                r.IsDBNull(7) ? null : r.GetString(7),
                r.IsDBNull(8) ? null : r.GetString(8),
                r.IsDBNull(9) ? null : r.GetString(9),
                r.IsDBNull(10) ? null : r.GetString(10)));
        }
        return list;
    }

    private static void AddParam(DbCommand cmd, string name, string? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.String;
        p.Value = value is null ? DBNull.Value : value;
        cmd.Parameters.Add(p);
    }

    private static void AddIntParam(DbCommand cmd, string name, int value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.Int32;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static void AddNullableIntParam(DbCommand cmd, string name, int? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.Int32;
        p.Value = value.HasValue ? value.Value : DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private static void AddGuidParam(DbCommand cmd, string name, Guid value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.Guid;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static void AddNullableGuidParam(DbCommand cmd, string name, Guid? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.Guid;
        p.Value = value.HasValue ? value.Value : DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private static void AddDateTimeParam(DbCommand cmd, string name, DateTime value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.DateTime2;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static void AddNullableDateTimeParam(DbCommand cmd, string name, DateTime? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.DateTime2;
        p.Value = value.HasValue ? value.Value : DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private static void AddBytesParam(DbCommand cmd, string name, byte[] value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.Binary;
        p.Size = value.Length;
        p.Value = value;
        cmd.Parameters.Add(p);
    }

    private static void AddNullableBytesParam(DbCommand cmd, string name, byte[]? value, int fixedSize)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.DbType = DbType.Binary;
        p.Size = fixedSize;
        p.Value = value is null ? DBNull.Value : value;
        cmd.Parameters.Add(p);
    }
}

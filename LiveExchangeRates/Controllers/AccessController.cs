using System.Data;
using System.Data.Common;
using System.Text.Json;
using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace LiveExchangeRates.Controllers;

[ApiController, Route("api/v1/admin")]
public sealed class AccessController(ISqlConnectionFactory db, IAuthRepository auth, IRevocationEpochTracker epoch, TotpService totp) : ControllerBase
{
    static readonly string[] Keys = ["pricing.read","pricing.write","devices.read","devices.pair","devices.revoke","display.read","display.draft","display.publish","display.restore","display.announcements"];
    public record RoleEdit(int Id,string Name,string Description,bool Enabled,string[] Permissions);
    public record Assignment(Guid UserId,int RoleId,string Scope,int ScopeId,bool Remove);
    public record Reset(string CurrentPassword,string Code,string NewPassword);
    public record Profile(string Username,string DisplayName);

    PpsPrincipal? Admin()
    {
        Response.Headers.CacheControl="private, no-store";
        var p=AuthCookieHelper.GetPrincipal(HttpContext);
        return p is { IsDevice:false,LoginGuid:not null } && p.IsInRole(RoleNames.SuperAdmin) ? p : null;
    }

    static DbCommand Query(DbConnection c, DbTransaction? tx,string sql,params (string key,object value)[] args)
    {
        var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=sql;
        foreach(var (key,value) in args){
            var param=cmd.CreateParameter();
            param.ParameterName="@"+key;
            param.Value=value;
            cmd.Parameters.Add(param);
        }
        return cmd;
    }

    [HttpGet("events")]
    public async Task<IActionResult> Events([FromQuery] string? entity,[FromQuery] string? search,
        [FromQuery] int offset,[FromQuery] int size,[FromQuery] bool oldest,CancellationToken ct)
    {
        Response.Headers.CacheControl="private, no-store";
        var actor=AuthCookieHelper.GetPrincipal(HttpContext);
        if(actor is null || actor.IsDevice || !actor.IsInRole(RoleNames.SuperAdmin,RoleNames.Auditor,RoleNames.TreasuryAdmin))
            return StatusCode(403);
        if(offset<0 || size is not (10 or 25 or 50 or 100))return BadRequest();
        await using var c=await db.CreateOpenConnectionAsync(ct);
        var order=oldest?"ASC":"DESC";
        await using var cmd=Query(c,null,$@"SELECT OccurredAtUtc,ActorUsername,Action,EntityType,EntityId,IpAddress,COUNT(*) OVER()
FROM audit.ChangeLog WHERE (@Entity='' OR EntityType=@Entity)
AND (@Search='' OR CHARINDEX(@Search,CONCAT(ActorUsername,' ',Action,' ',EntityType,':',EntityId))>0)
ORDER BY AuditId {order} OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY",
            ("Entity",entity??""),("Search",search?.Trim()??""),("Skip",offset),("Take",size));
        var entries=new List<object>();int total=0;
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct)){
            total=reader.GetInt32(6);
            entries.Add(new {occurredAtUtc=DateTime.SpecifyKind(reader.GetDateTime(0),DateTimeKind.Utc),
                actorUsername=reader[1].ToString(),action=reader.GetString(2),entityType=reader.GetString(3),
                entityId=reader.GetString(4),ipAddress=reader[5].ToString()});
        }
        return Ok(new {total,entries});
    }

    [HttpGet("roles")]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if(Admin()==null)return StatusCode(403);
        await using var c=await db.CreateOpenConnectionAsync(ct);
        await using var cmd=Query(c,null,@"SELECT R.RoleId,R.RoleName,R.Description,C.Enabled,
(SELECT STRING_AGG(P.PermissionKey,',') FROM auth.RolePermissions P WHERE P.RoleId=R.RoleId)
FROM auth.Roles R JOIN auth.CustomRoles C ON C.RoleId=R.RoleId ORDER BY R.RoleName;
SELECT LoginGUID,RoleId,ScopeType,ScopeId FROM auth.RoleScopes;
SELECT S.LoginGUID,S.LastSeenAtUtc,S.IpAddress,S.SessionId,S.CreatedAtUtc,S.UserAgent FROM auth.Sessions S JOIN dbo.LoginUsers U ON S.LoginGUID=U.LoginGUID
WHERE S.SecurityStamp=U.SecurityStamp AND S.RevokedAtUtc IS NULL AND S.ExpiresAtUtc>SYSUTCDATETIME()
AND S.AbsoluteExpiresAtUtc>SYSUTCDATETIME() ORDER BY S.LastSeenAtUtc DESC;
");
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        var roles=new List<object>();
        while(await reader.ReadAsync(ct))
            roles.Add(new {id=reader.GetInt32(0),name=reader.GetString(1),description=reader[2].ToString(),enabled=reader.GetBoolean(3),permissions=reader[4].ToString()!.Split(',',StringSplitOptions.RemoveEmptyEntries)});
        await reader.NextResultAsync(ct);
        var assignments=new List<Assignment>();
        while(await reader.ReadAsync(ct))
            assignments.Add(new(reader.GetGuid(0),reader.GetInt32(1),reader.GetString(2),reader.GetInt32(3),false));
        await reader.NextResultAsync(ct);
        var sessions=new List<object>();
        while(await reader.ReadAsync(ct)){
            var rawUa=reader.IsDBNull(5)?null:reader.GetString(5);
            string? loc=null;string? ua=rawUa;
            if(!string.IsNullOrEmpty(rawUa)){
                var idx=rawUa.IndexOf(" || ",StringComparison.Ordinal);
                if(idx>=0){loc=rawUa[..idx].Trim();ua=rawUa[(idx+4)..].Trim();}
            }
            sessions.Add(new {userId=reader.GetGuid(0),lastSeen=DateTime.SpecifyKind(reader.GetDateTime(1),DateTimeKind.Utc),ip=reader[2].ToString(),sessionId=reader.GetGuid(3),createdAtUtc=DateTime.SpecifyKind(reader.GetDateTime(4),DateTimeKind.Utc),location=loc,userAgent=ua});
        }
        var sessionLimits = (await auth.GetAllUserSessionLimitsAsync(ct)).ToDictionary(kv => kv.Key.ToString(), kv => new { maxSessions = kv.Value.MaxSessions, policy = kv.Value.Policy });
        return Ok(new {keys=Keys,roles,assignments,sessions,sessionLimits});
    }

    [HttpPut("users/{id:guid}/session-limit")]
    public async Task<IActionResult> SetSessionLimit(Guid id, SessionLimitRequest input, CancellationToken ct)
    {
        var actor = Admin(); if (actor == null) return StatusCode(403);
        if (input.MaxSessions < 0 || input.MaxSessions > 20)
            return BadRequest(new { error = "Max sessions must be between 0 (unlimited) and 20." });
        var policy = string.Equals(input.Policy, "block_new", StringComparison.OrdinalIgnoreCase) ? "block_new" : "evict_oldest";
        await auth.SetUserSessionLimitAsync(id, input.MaxSessions, policy, actor.LoginGuid!.Value, ct);
        await auth.WriteAuditAsync(actor.LoginGuid, actor.Username, "SESSION_LIMIT_UPDATED", "USER", id.ToString(), null, JsonSerializer.Serialize(new { maxSessions = input.MaxSessions, policy }), AuthCookieHelper.GetClientIp(HttpContext), null, ct);
        return Ok(new { ok = true, maxSessions = input.MaxSessions, policy });
    }

    [HttpGet("security-overview")]
    public async Task<IActionResult> SecurityOverview(CancellationToken ct)
    {
        Response.Headers.CacheControl = "private, no-store";
        var actor = AuthCookieHelper.GetPrincipal(HttpContext);
        if (actor is null || actor.IsDevice || !actor.IsInRole(RoleNames.SuperAdmin, RoleNames.TreasuryAdmin, RoleNames.Auditor))
            return StatusCode(403);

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
            activeSessions.Add(new
            {
                sessionId = reader.GetGuid(0),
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
                maxSessions = lim?.MaxSessions ?? 0,
                sessionPolicy = lim?.Policy ?? "evict_oldest"
            });
        }
        await reader.NextResultAsync(ct); int totalActiveUsers = await reader.ReadAsync(ct) ? reader.GetInt32(0) : 0;
        await reader.NextResultAsync(ct); int usersWith2FA = await reader.ReadAsync(ct) ? reader.GetInt32(0) : 0;
        await reader.NextResultAsync(ct); int failedLogins24h = await reader.ReadAsync(ct) ? reader.GetInt32(0) : 0;
        await reader.NextResultAsync(ct); int limitEvents24h = await reader.ReadAsync(ct) ? reader.GetInt32(0) : 0;

        return Ok(new
        {
            summary = new
            {
                totalActiveSessions = activeSessions.Count,
                uniqueActiveUsers = distinctUsers.Count,
                usersWith2FA,
                totalActiveUsers,
                failedLogins24h,
                limitEvents24h
            },
            activeSessions
        });
    }

    async Task<IActionResult> Mutate(PpsPrincipal actor,string action,Guid? user,int role,string sql,object detail,CancellationToken ct,params (string,object)[] args)
    {
        await using var c=await db.CreateOpenWriteConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        try {
            await using var cmd=Query(c,tx,sql+@"
UPDATE U SET SecurityStamp=NEWID() FROM dbo.LoginUsers U
WHERE U.LoginGUID=@User OR (@User IS NULL AND EXISTS(SELECT 1 FROM auth.UserRoles A WHERE A.RoleId=@Role AND A.LoginGUID=U.LoginGUID));
UPDATE auth.RevocationEpoch SET Epoch=Epoch+1,UpdatedAtUtc=SYSUTCDATETIME() WHERE Id=1;
INSERT audit.ChangeLog(ActorLoginGUID,ActorUsername,Action,EntityType,EntityId,AfterJson,IpAddress)
VALUES(@Actor,@Name,@Action,CASE WHEN @User IS NULL THEN 'ROLE' ELSE 'USER' END,
COALESCE(CONVERT(nvarchar(36),@User),CONVERT(nvarchar(20),@Role)),@Detail,@Ip);",
                ("Actor",actor.LoginGuid!.Value),("Name",actor.Username!),("Action",action),
                ("User",(object?)user??DBNull.Value),("Role",role),("Detail",JsonSerializer.Serialize(detail)),
                ("Ip",AuthCookieHelper.GetClientIp(HttpContext)??""));
            cmd.Parameters["@User"].DbType=DbType.Guid;
            foreach(var (key,value) in args){
                var p=cmd.CreateParameter(); p.ParameterName="@"+key;p.Value=value;cmd.Parameters.Add(p);
            }
            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        } catch(DbException){
            return Conflict(new {error="Change failed. Check for duplicate names, invalid assignments or records in use."});
        }
        epoch.NotifyLocalBump(await auth.GetRevocationEpochAsync(ct));
        return Ok(new {ok=true});
    }

    [HttpPut("roles")]
    public async Task<IActionResult> Save(RoleEdit r,CancellationToken ct)
    {
        var actor=Admin();if(actor==null)return StatusCode(403);
        if(string.IsNullOrWhiteSpace(r.Name)||r.Description?.Length>256||RoleNames.AllHumanRoles.Append(RoleNames.DisplayDevice).Contains(r.Name.Trim(),StringComparer.OrdinalIgnoreCase)||r.Name.Trim().Length>64||r.Permissions==null||
            r.Permissions.Except(Keys).Any()||r.Permissions.Any(k=>!r.Permissions.Contains(k.Split('.')[0]+".read")))
            return BadRequest(new {error="Use a unique role name and include read access for each selected module."});
        return await Mutate(actor,"ROLE_SAVED",null,r.Id,@"IF @Role=0 BEGIN
INSERT auth.Roles(RoleName,Description) VALUES(@Title,@Description);
SET @Role=CONVERT(int,SCOPE_IDENTITY());
INSERT auth.CustomRoles(RoleId,Enabled) VALUES(@Role,@Enabled);
END ELSE BEGIN
UPDATE auth.CustomRoles SET Enabled=@Enabled WHERE RoleId=@Role;
IF @@ROWCOUNT<>1 THROW 51000,'Protected role',1;
UPDATE auth.Roles SET RoleName=@Title,Description=@Description WHERE RoleId=@Role;
END;
DELETE auth.RolePermissions WHERE RoleId=@Role;
INSERT auth.RolePermissions SELECT DISTINCT @Role,value FROM STRING_SPLIT(@Keys,',') WHERE value<>'';",
            r,ct,("Title",r.Name.Trim()),("Description",r.Description??""),("Enabled",r.Enabled),("Keys",string.Join(",",r.Permissions)));
    }

    [HttpDelete("roles/{id:int}")]
    public async Task<IActionResult> Delete(int id,CancellationToken ct)
    {
        var actor=Admin();if(actor==null)return StatusCode(403);
        return await Mutate(actor,"ROLE_DELETED",null,id,@"DELETE auth.RolePermissions WHERE RoleId=@Role;
DELETE auth.CustomRoles WHERE RoleId=@Role;
IF @@ROWCOUNT<>1 THROW 51000,'Protected role',1;
DELETE auth.Roles WHERE RoleId=@Role;",new {id},ct);
    }

    [HttpPut("assignments")]
    public async Task<IActionResult> Assign(Assignment a,CancellationToken ct)
    {
        var actor=Admin();if(actor==null)return StatusCode(403);
        if(a.Scope=="ALL"?a.ScopeId!=0:a.Scope is not ("LOCATION" or "ZONE")||a.ScopeId<=0)return BadRequest();
        return await Mutate(actor,"ROLE_ASSIGNED",a.UserId,a.RoleId,a.Remove?@"
DELETE auth.RoleScopes WHERE LoginGUID=@User AND RoleId=@Role AND ScopeType=@Scope AND ScopeId=@Id;
IF @@ROWCOUNT<>1 THROW 51000,'Missing grant',1;
IF NOT EXISTS(SELECT 1 FROM auth.RoleScopes WHERE LoginGUID=@User AND RoleId=@Role)
DELETE auth.UserRoles WHERE LoginGUID=@User AND RoleId=@Role;":@"
IF @Scope='LOCATION' AND NOT EXISTS(SELECT 1 FROM dbo.Locations WHERE Id=@Id) THROW 51000,'Unknown branch',1;
IF @Scope='ZONE' AND NOT EXISTS(SELECT 1 FROM dbo.Zones WHERE ZoneId=@Id) THROW 51000,'Unknown zone',1;
IF NOT EXISTS(SELECT 1 FROM auth.UserRoles WHERE LoginGUID=@User AND RoleId=@Role)
INSERT auth.UserRoles(LoginGUID,RoleId,AssignedBy) VALUES(@User,@Role,@Actor);
INSERT auth.RoleScopes VALUES(@User,@Role,@Scope,@Id);",a,ct,("Scope",a.Scope),("Id",a.ScopeId));
    }

    [HttpPut("users/{id:guid}")]
    public async Task<IActionResult> Edit(Guid id,Profile profile,CancellationToken ct)
    {
        var actor=Admin();if(actor==null)return StatusCode(403);
        if(string.IsNullOrWhiteSpace(profile.Username)||string.IsNullOrWhiteSpace(profile.DisplayName))return BadRequest();
        return await Mutate(actor,"PROFILE_EDITED",id,0,@"IF EXISTS(SELECT 1 FROM dbo.LoginUsers WHERE LOWER(LTRIM(RTRIM(LoginUser)))=LOWER(@Login) AND LoginGUID<>@User) THROW 51000,'Duplicate',1;
UPDATE dbo.LoginUsers SET LoginUser=@Login,LoginName=@Display WHERE LoginGUID=@User;
IF @@ROWCOUNT<>1 THROW 51000,'Unknown user',1;",profile,ct,("Login",profile.Username.Trim()),("Display",profile.DisplayName.Trim()));
    }

    [HttpPost("users/{id:guid}/password"),EnableRateLimiting("LiveDisplayPolicy")]
    public async Task<IActionResult> Password(Guid id,Reset input,CancellationToken ct)
    {
        var actor=Admin();if(actor==null||actor.LoginGuid==id)return StatusCode(403);
        var admin=await auth.GetUserByIdAsync(actor.LoginGuid!.Value,ct);
        if(admin==null||string.IsNullOrWhiteSpace(input.CurrentPassword)||!PasswordHasher.Verify(input.CurrentPassword,admin.PasswordHashV2)||
            admin.TotpEnabled && (totp.UnprotectSecret(admin.TotpSecretEnc) is not string secret || !TotpService.VerifyCode(secret,input.Code)))
            return StatusCode(403);
        if(string.IsNullOrWhiteSpace(input.NewPassword)||input.NewPassword.Length<10)return BadRequest();
        return await Mutate(actor,"PASSWORD_RESET",id,0,@"UPDATE dbo.LoginUsers SET PasswordHashV2=@Hash,PendingTotp=NULL,PendingUntil=NULL,FailedLoginCount=0,LockoutEndUtc=NULL WHERE LoginGUID=@User;
IF @@ROWCOUNT<>1 THROW 51000,'Unknown user',1;",new {id},ct,("Hash",PasswordHasher.Hash(input.NewPassword)));
    }

    [HttpPost("users/{id:guid}/totp/reset")]
    public async Task<IActionResult> ResetUserTotp(Guid id,CancellationToken ct)
    {
        var actor=Admin();if(actor==null)return StatusCode(403);
        return await Mutate(actor,"TOTP_RESET",id,0,@"UPDATE dbo.LoginUsers SET TotpEnabled=0,TotpSecretEnc=NULL,PendingTotp=NULL,PendingUntil=NULL WHERE LoginGUID=@User;
IF @@ROWCOUNT<>1 THROW 51000,'Unknown user',1;
DELETE auth.Sessions WHERE LoginGUID=@User;",new {id},ct);
    }

    [HttpDelete("users/{id:guid}")]
    public async Task<IActionResult> DeleteUser(Guid id,CancellationToken ct)
    {
        var actor=Admin();if(actor==null)return StatusCode(403);
        if(actor.LoginGuid==id)return StatusCode(403,new {error="You cannot delete your own account."});
        return await Mutate(actor,"USER_DELETED",id,0,@"DELETE auth.Sessions WHERE LoginGUID=@User;
DELETE auth.RoleScopes WHERE LoginGUID=@User;
DELETE auth.UserRoles WHERE LoginGUID=@User;
DELETE auth.UserScopes WHERE LoginGUID=@User;
DELETE dbo.LoginUsers WHERE LoginGUID=@User;
IF @@ROWCOUNT<>1 THROW 51000,'Unknown user',1;",new {id},ct);
    }
}

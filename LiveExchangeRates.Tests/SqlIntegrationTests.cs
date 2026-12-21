using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Repositories.Implementations;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using Microsoft.Data.SqlClient;
using Xunit;

namespace LiveExchangeRates.Tests;

public sealed class SqlIntegrationTests : IAsyncLifetime
{
    private const string LocalDbMaster = @"Server=(localdb)\MSSQLLocalDB;Database=master;Integrated Security=True;TrustServerCertificate=True;Connect Timeout=15;";
    private readonly string _dbName = $"PpsRates_Test_{Guid.NewGuid():N}";
    private readonly string _appUserName = $"pps_user_{Guid.NewGuid():N}"[..24];
    private string _adminConnStr = string.Empty;
    private string _leastPrivConnStr = string.Empty;
    private SqlAuthRepository _repo = null!;

    private Guid _superAdminId;
    private Guid _operatorId;

    public async Task InitializeAsync()
    {
        _adminConnStr = $@"Server=(localdb)\MSSQLLocalDB;Database={_dbName};Integrated Security=True;TrustServerCertificate=True;Pooling=False;Connect Timeout=15;";

        await using (var master = new SqlConnection(LocalDbMaster))
        {
            await master.OpenAsync();
            await ExecAsync(master, $"CREATE DATABASE [{_dbName}];");
        }

        await using (var db = new SqlConnection(_adminConnStr))
        {
            await db.OpenAsync();

            // Seed minimal baseline schema matching DBRatesLiveApi before 002..010 migrations.
            await ExecAsync(db, @"
CREATE TABLE dbo.Zones (
    ZoneID INT NOT NULL PRIMARY KEY,
    ZoneName NVARCHAR(100) NOT NULL,
    DisplayType NVARCHAR(100) NULL,
    Status INT NOT NULL DEFAULT 1,
    BIDAED DECIMAL(18, 6) NOT NULL DEFAULT 3.67,
    ASKAED DECIMAL(18, 6) NOT NULL DEFAULT 3.63,
    BIDPKR DECIMAL(18, 6) NOT NULL DEFAULT 76.1,
    ASKPKR DECIMAL(18, 6) NOT NULL DEFAULT 76.3,
    TTRATE DECIMAL(18, 6) NOT NULL DEFAULT 286.0,
    RateSettings NVARCHAR(MAX) NULL,
    UpdatTime DATETIME NULL
);
CREATE TABLE dbo.Locations (
    Id INT NOT NULL PRIMARY KEY,
    Location NVARCHAR(200) NOT NULL,
    Company NVARCHAR(200) NULL,
    ZoneId INT NULL,
    CreatedOn DATETIME2(3) NULL,
    Status INT NULL
);
CREATE TABLE dbo.LoginUsers (
    LoginGUID UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    LoginUser NVARCHAR(100) NOT NULL,
    LoginName NVARCHAR(200) NULL,
    LocationsId INT NULL,
    DisplayPass NVARCHAR(200) NULL,
    Status INT NULL,
    CreatedOn DATETIME2(3) NULL,
    LoginOn DATETIME2(3) NULL
);");

            foreach (var sp in new[] { "GetLiveRates", "GetZones", "GetLiveRatesByZoneid", "GetZoneSettingsByZoneid", "UpdateSettingsByZoneid" })
            {
                await ExecAsync(db, $"CREATE PROCEDURE dbo.{sp} AS BEGIN SET NOCOUNT ON; SELECT 1; END;");
            }

            // Seed 3 zones across display types + 1 branch + 1 initial SuperAdmin
            await ExecAsync(db, @"
INSERT INTO dbo.Zones (ZoneID, ZoneName, DisplayType) VALUES
(1, N'PUNJAB', N'CUSTOMER-DISPLAY'),
(2, N'KARACHI', N'LOCATION-DISPLAY'),
(3, N'ISLAMABAD', N'LOCATION-DISPLAY'),
(4, N'LAHORE', N'CUSTOMER-DISPLAY');
INSERT INTO dbo.Locations (Id, Location, Company, ZoneId, CreatedOn, Status)
VALUES (1, N'Islamabad Blue Area', N'Pakistan Currency Exchange', 1, SYSUTCDATETIME(), 1);");

            var migrationsDir = FindMigrationsDir();
            foreach (var file in Directory.GetFiles(migrationsDir, "*.sql").OrderBy(Path.GetFileName, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith("000_", StringComparison.Ordinal) || name.StartsWith("001_", StringComparison.Ordinal))
                    continue;
                var sql = await File.ReadAllTextAsync(file);
                await ExecBatchesAsync(db, sql);
            }

            // Create least-privilege database user (NO db_owner, NO direct DELETE on dbo.LoginUsers)
            await ExecAsync(db, $@"
CREATE USER [{_appUserName}] WITHOUT LOGIN;
ALTER ROLE pps_read_role ADD MEMBER [{_appUserName}];
ALTER ROLE pps_write_role ADD MEMBER [{_appUserName}];");
        }

        _leastPrivConnStr = _adminConnStr;
        _repo = new SqlAuthRepository(new ImpersonatedLocalDbFactory(_adminConnStr, _appUserName));

        // Seed SuperAdmin + Operator via SqlAuthRepository / SQL
        _superAdminId = await SeedUserAsync("SPCE_SUPER", "Super Admin", [RoleNames.SuperAdmin], [new("ALL", null, null)], null);
        _operatorId = await SeedUserAsync("OP_ALICE", "Alice Operator", [RoleNames.Admin], [new("ZONE", 1, null)], 1);
    }

    public async Task DisposeAsync()
    {
        try
        {
            await using var master = new SqlConnection(LocalDbMaster);
            await master.OpenAsync();
            await ExecAsync(master, $@"
IF DB_ID(N'{_dbName}') IS NOT NULL
BEGIN
    ALTER DATABASE [{_dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE [{_dbName}];
END");
        }
        catch
        {
            // Ignore cleanup errors on disposable LocalDB
        }
    }

    [Fact]
    public async Task LeastPrivilegeIdentity_CannotDeleteLoginUsersDirectly_ButDeletesViaStoredProcedure()
    {
        // Direct DELETE on dbo.LoginUsers MUST fail under pps_read_role + pps_write_role
        await using (var conn = await new ImpersonatedLocalDbFactory(_leastPrivConnStr, _appUserName).CreateOpenWriteConnectionAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM dbo.LoginUsers WHERE LoginGUID = @Id;";
            var p = cmd.CreateParameter(); p.ParameterName = "@Id"; p.DbType = DbType.Guid; p.Value = _operatorId; cmd.Parameters.Add(p);
            await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteNonQueryAsync());
        }

        // Seed disposable user with session, limit in GLOBAL:999, custom role grant, and prior audit log
        var tempUserId = await SeedUserAsync("TEMP_DEL", "Temp Delete", [RoleNames.Admin], [new("ALL", null, null)], null);
        await _repo.SetUserSessionLimitAuditedAsync(tempUserId, 2, "evict_oldest", _superAdminId, "SPCE_SUPER", "127.0.0.1");
        await _repo.SetUserSessionLimitAuditedAsync(_operatorId, 3, "block_new", _superAdminId, "SPCE_SUPER", "127.0.0.1");
        await _repo.CreateSessionAsync(tempUserId, new byte[32], "csrf-temp", Guid.NewGuid(), DateTime.UtcNow.AddHours(1), DateTime.UtcNow.AddHours(4), "127.0.0.1", "TestUA");

        var snap = await _repo.GetUserAccessSnapshotAsync(tempUserId);
        Assert.NotNull(snap);

        // Wrong confirmation username -> 400
        var badConfirm = await _repo.DeleteUserAtomicallyAsync(tempUserId, "WRONG_USER", snap!.AccountEtag, _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(400, badConfirm.StatusCode);

        // Self-delete -> 403
        var superSnap = await _repo.GetUserAccessSnapshotAsync(_superAdminId);
        var selfDel = await _repo.DeleteUserAtomicallyAsync(_superAdminId, "SPCE_SUPER", superSnap!.AccountEtag, _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(403, selfDel.StatusCode);

        // Last active SuperAdmin cannot be deleted -> 409
        var lastAdminDel = await _repo.DeleteUserAtomicallyAsync(_superAdminId, "SPCE_SUPER", superSnap.AccountEtag, _operatorId, "OP_ALICE", "127.0.0.1");
        Assert.Equal(409, lastAdminDel.StatusCode);

        // Valid least-privilege delete succeeds, cleans up GLOBAL:999 for tempUser only, and keeps audit history
        var okDel = await _repo.DeleteUserAtomicallyAsync(tempUserId, "TEMP_DEL", snap.AccountEtag, _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, okDel.StatusCode);
        Assert.Null(await _repo.GetUserAccessSnapshotAsync(tempUserId));

        var limits = await _repo.GetAllUserSessionLimitsAsync();
        Assert.False(limits.ContainsKey(tempUserId));
        Assert.True(limits.ContainsKey(_operatorId));

        var audits = await _repo.GetAuditLogAsync(50, "USER", default, tempUserId.ToString());
        Assert.Contains(audits, a => a.Action == "USER_DELETED");
        Assert.Contains(audits, a => a.Action == "SESSION_LIMIT_UPDATED");
    }

    [Fact]
    public async Task ConcurrentUserEdits_SerializeConflicts_AndPreserveIndependentProfileAndLimits()
    {
        var snap = await _repo.GetUserAccessSnapshotAsync(_operatorId);
        Assert.NotNull(snap);

        // 1. Parallel UpdateUserAccessAsync with same ETag -> 1 succeeds (200), 1 fails (412)
        var t1 = _repo.UpdateUserAccessAsync(
            _operatorId,
            new UpdateUserAccessRequest([RoleNames.Admin], [new("ZONE", 1, null), new("ZONE", 2, null)], 1, []),
            snap!.AccessEtag,
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        var t2 = _repo.UpdateUserAccessAsync(
            _operatorId,
            new UpdateUserAccessRequest([RoleNames.Admin], [new("ALL", null, null)], null, []),
            snap.AccessEtag,
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        var results = await Task.WhenAll(t1, t2);
        Assert.Single(results, r => r.StatusCode == 200);
        Assert.Single(results, r => r.StatusCode == 412);

        // 2. Parallel Access vs Status with same ETag -> 1 succeeds (200), 1 fails (412)
        var fresh = await _repo.GetUserAccessSnapshotAsync(_operatorId);
        var accTask = _repo.UpdateUserAccessAsync(
            _operatorId,
            new UpdateUserAccessRequest([RoleNames.Branch], [new("LOCATION", null, 1)], 1, []),
            fresh!.AccessEtag,
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        var statusTask = _repo.UpdateUserStatusAsync(
            _operatorId,
            0,
            fresh.AccessEtag,
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        var accStatusResults = await Task.WhenAll(accTask, statusTask);
        Assert.Single(accStatusResults, r => r.StatusCode == 200);
        Assert.Single(accStatusResults, r => r.StatusCode == 412);

        // 3. Profile save uses independent ProfileEtag and preserves assignments
        var afterAccess = await _repo.GetUserAccessSnapshotAsync(_operatorId);
        var profSave = await _repo.UpdateUserProfileAsync(
            _operatorId,
            new UpdateUserProfileRequest("OP_ALICE_RENAMED", "Alice Renamed"),
            afterAccess!.ProfileEtag,
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        Assert.Equal(200, profSave.StatusCode);
        Assert.Equal(afterAccess.AccessVersion, profSave.Snapshot!.AccessVersion);
        Assert.Equal(afterAccess.BuiltInRoles, profSave.Snapshot.BuiltInRoles);

        // 4. Parallel session limits for two different users do not overwrite each other in GLOBAL:999
        var u2 = await SeedUserAsync("OP_BOB", "Bob", [RoleNames.Branch], [new("LOCATION", null, 1)], 1);
        await Task.WhenAll(
            _repo.SetUserSessionLimitAuditedAsync(_operatorId, 4, "evict_oldest", _superAdminId, "SPCE_SUPER", "127.0.0.1"),
            _repo.SetUserSessionLimitAuditedAsync(u2, 2, "block_new", _superAdminId, "SPCE_SUPER", "127.0.0.1"));
        var limits = await _repo.GetAllUserSessionLimitsAsync();
        Assert.Equal(4, limits[_operatorId].MaxSessions);
        Assert.Equal(2, limits[u2].MaxSessions);

        // 5. GLOBAL:999 never leaks from GetAllDisplaySettingsAsync
        var displayRows = await _repo.GetAllDisplaySettingsAsync();
        Assert.DoesNotContain(displayRows, r => r.ScopeType == "GLOBAL" && r.ScopeId == 999);
    }

    [Fact]
    public async Task CustomRoleRevisions_EnforceConcurrencyDisabledChecksAndInUseDelete()
    {
        var created = await _repo.SaveCustomRoleAsync(0, "DeskViewer", "Read only", true, ["pricing.read"], null, _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, created.StatusCode);
        var role = created.Role!;

        // Edit role -> revision changes
        var edited = await _repo.SaveCustomRoleAsync(role.Id, "DeskViewer", "Updated", true, ["pricing.read", "devices.read"], Convert.FromBase64String(role.Revision.Trim('"')[5..]), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, edited.StatusCode);

        // Attaching grant with stale revision -> 412
        var snap = await _repo.GetUserAccessSnapshotAsync(_operatorId);
        var staleAttach = await _repo.UpdateUserAccessAsync(
            _operatorId,
            new UpdateUserAccessRequest(snap!.BuiltInRoles, snap.Scopes, snap.LocationsId, [new(role.Id, "ZONE", 1, role.Revision)]),
            snap.AccessEtag,
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        Assert.Equal(412, staleAttach.StatusCode);

        // Attach with current revision -> 200
        var freshAttach = await _repo.UpdateUserAccessAsync(
            _operatorId,
            new UpdateUserAccessRequest(snap.BuiltInRoles, snap.Scopes, snap.LocationsId, [new(role.Id, "ZONE", 1, edited.Role!.Revision)]),
            snap.AccessEtag,
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        Assert.Equal(200, freshAttach.StatusCode);

        // Deleting assigned role -> 409 ROLE_IN_USE
        var delAssigned = await _repo.DeleteCustomRoleAsync(role.Id, Convert.FromBase64String(edited.Role.Revision.Trim('"')[5..]), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, delAssigned.StatusCode);

        // Disable role -> cannot add to another user (409), but existing user can remove disabled grant (200)
        var disabled = await _repo.SaveCustomRoleAsync(role.Id, "DeskViewer", "Updated", false, ["pricing.read", "devices.read"], Convert.FromBase64String(edited.Role.Revision.Trim('"')[5..]), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, disabled.StatusCode);

        var superSnap = await _repo.GetUserAccessSnapshotAsync(_superAdminId);
        var addDisabled = await _repo.UpdateUserAccessAsync(
            _superAdminId,
            new UpdateUserAccessRequest(superSnap!.BuiltInRoles, superSnap.Scopes, superSnap.LocationsId, [new(role.Id, "ALL", 0, disabled.Role!.Revision)]),
            superSnap.AccessEtag,
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        Assert.Equal(409, addDisabled.StatusCode);

        var opSnap = await _repo.GetUserAccessSnapshotAsync(_operatorId);
        var removeDisabled = await _repo.UpdateUserAccessAsync(
            _operatorId,
            new UpdateUserAccessRequest(opSnap!.BuiltInRoles, opSnap.Scopes, opSnap.LocationsId, []),
            opSnap.AccessEtag,
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        Assert.Equal(200, removeDisabled.StatusCode);

        // Now unassigned role can be deleted
        var delUnassigned = await _repo.DeleteCustomRoleAsync(role.Id, Convert.FromBase64String(disabled.Role.Revision.Trim('"')[5..]), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, delUnassigned.StatusCode);
    }

    [Fact]
    public async Task BranchLinks_OneZonePerBranch_ChangeZoneAndRemoveRules()
    {
        var created = await _repo.CreateLocationSafelyAsync(new UpsertLocationRequest(null, "Lahore Mall", 1, 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, created.StatusCode);
        var branchId = created.Location!.Id;
        Assert.Single(created.Location.Zones);
        Assert.True(created.Location.Zones[0].IsPrimary);

        // Renaming or re-zoning an existing branch through create stays locked
        var lockedEdit = await _repo.CreateLocationSafelyAsync(new UpsertLocationRequest(branchId, "Lahore Renamed", 4, 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, lockedEdit.StatusCode);
        Assert.Equal("BRANCH_EDIT_LOCKED", lockedEdit.Code);
        Assert.Contains("Change zone", lockedEdit.Message);

        // A branch can never be unlinked from its zone
        var remove = await _repo.RemoveLocationZoneSafelyAsync(branchId, 1, _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, remove.StatusCode);
        Assert.Equal("BRANCH_ZONE_REQUIRED", remove.Code);

        // A second zone is refused without an expected current zone (no implicit second link)
        var addSecond = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(2, null), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, addSecond.StatusCode);
        Assert.Equal("EXPECTED_ZONE_REQUIRED", addSecond.Code);

        // An unknown zone is refused
        var unknown = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(999, 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(400, unknown.StatusCode);
        Assert.Equal("INVALID_ZONE", unknown.Code);

        // Same zone is a harmless no-op, but a stale expected zone is still rejected
        var sameZone = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(1, null), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, sameZone.StatusCode);
        Assert.True(sameZone.NoOp);
        var staleSame = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(1, 99), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, staleSame.StatusCode);

        // Change zone with the correct expected zone
        var change = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(2, 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, change.StatusCode);
        var afterChange = (await _repo.GetLocationsAsync()).Single(l => l.Id == branchId);
        Assert.Equal(2, afterChange.PrimaryZoneId);
        Assert.Single(afterChange.Zones);
        Assert.Equal(2, afterChange.Zones[0].ZoneId);

        // Changing again with the previous zone is stale
        var staleChange = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(3, 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, staleChange.StatusCode);
        Assert.Equal("STALE_BRANCH_LINK", staleChange.Code);
    }

    [Fact]
    public async Task BranchLinks_ChangeZoneMovesActiveAndRevokedTvs()
    {
        var created = await _repo.CreateLocationSafelyAsync(new UpsertLocationRequest(null, "Karachi Clifton", 1, 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, created.StatusCode);
        var branchId = created.Location!.Id;

        var pairing = await _repo.StartDevicePairingAsync("Counter TV", null, DateTime.UtcNow.AddMinutes(10));
        var approved = await _repo.ApprovePairingAsync(pairing.PairingId, new ApprovePairingRequest(branchId, 1, "Counter TV", null), _superAdminId, "SPCE_SUPER", "tok", new byte[32], "127.0.0.1");
        Assert.True(approved.Ok);
        var deviceId = approved.Device!.DeviceId;

        // Pairing to a zone that is not the branch's zone is refused
        var pairing2 = await _repo.StartDevicePairingAsync("Wrong zone TV", null, DateTime.UtcNow.AddMinutes(10));
        var wrongZone = await _repo.ApprovePairingAsync(pairing2.PairingId, new ApprovePairingRequest(branchId, 2, "Wrong zone TV", null), _superAdminId, "SPCE_SUPER", "tok2", new byte[32], "127.0.0.1");
        Assert.False(wrongZone.Ok);

        async Task<int> DeviceZoneAsync()
        {
            await using var db = new SqlConnection(_adminConnStr);
            await db.OpenAsync();
            await using var cmd = new SqlCommand("SELECT ZoneId FROM auth.Devices WHERE DeviceId = @Id;", db);
            cmd.Parameters.AddWithValue("@Id", deviceId);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }

        // Any zone change is allowed and the TV follows its branch
        var toKarachi = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(2, 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, toKarachi.StatusCode);
        Assert.Equal(2, await DeviceZoneAsync());

        // A revoked TV follows too
        var (revoked, _) = await _repo.RevokeDeviceAsync(deviceId, _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.True(revoked);
        var toLahore = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(4, 2), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, toLahore.StatusCode);
        Assert.Equal(4, await DeviceZoneAsync());
    }

    [Fact]
    public async Task PasswordOptions_MustChange_Expiry_NeverExpires_AndChangeClears()
    {
        await using var db = new SqlConnection(_adminConnStr);
        await db.OpenAsync();
        Assert.Equal(90, Convert.ToInt32(await ScalarAsync(db, "SELECT PasswordMaxAgeDays FROM dbo.Companies WHERE CompanyId = 1;")));

        async Task<bool> RequiredAsync() => (await _repo.GetUserByIdAsync(_operatorId))!.PasswordChangeRequired;
        Assert.False(await RequiredAsync());

        await ExecAsync(db, $"UPDATE dbo.LoginUsers SET MustChangePassword = 1 WHERE LoginGUID = '{_operatorId}';");
        Assert.True(await RequiredAsync());

        // Changing the password clears the flag and restarts the expiry clock.
        await _repo.UpdatePasswordHashAsync(_operatorId, "hash", rotateSecurityStamp: false);
        Assert.False(await RequiredAsync());

        // Older than the 90-day policy -> expired.
        await ExecAsync(db, $"UPDATE dbo.LoginUsers SET PasswordChangedAtUtc = DATEADD(day, -91, SYSUTCDATETIME()) WHERE LoginGUID = '{_operatorId}';");
        Assert.True(await RequiredAsync());

        await ExecAsync(db, $"UPDATE dbo.LoginUsers SET PasswordNeverExpires = 1 WHERE LoginGUID = '{_operatorId}';");
        Assert.False(await RequiredAsync());

        // 0 days = passwords never expire.
        await ExecAsync(db, $"UPDATE dbo.LoginUsers SET PasswordNeverExpires = 0 WHERE LoginGUID = '{_operatorId}'; UPDATE dbo.Companies SET PasswordMaxAgeDays = 0 WHERE CompanyId = 1;");
        Assert.False(await RequiredAsync());

        await ExecAsync(db, $"UPDATE dbo.LoginUsers SET CannotChangePassword = 1 WHERE LoginGUID = '{_operatorId}';");
        Assert.True((await _repo.GetUserByIdAsync(_operatorId))!.CannotChangePassword);
        await ExecAsync(db, "UPDATE dbo.Companies SET PasswordMaxAgeDays = 90 WHERE CompanyId = 1;");
    }

    [Fact]
    public async Task SessionLimit_DefaultsToOne_AndZeroIsStoredAsUnlimited()
    {
        Assert.Equal(new UserSessionLimit(1, "evict_oldest"), await _repo.GetUserSessionLimitAsync(_operatorId));

        await _repo.SetUserSessionLimitAsync(_operatorId, 0, "evict_oldest", _superAdminId);
        Assert.Equal(0, (await _repo.GetUserSessionLimitAsync(_operatorId)).MaxSessions);

        await _repo.SetUserSessionLimitAsync(_operatorId, 3, "block_new", _superAdminId);
        Assert.Equal(new UserSessionLimit(3, "block_new"), await _repo.GetUserSessionLimitAsync(_operatorId));
    }

    [Fact]
    public async Task Migration015_MovesCompanyToTable_AndSuperAdminCanRename()
    {
        await using var db = new SqlConnection(_adminConnStr);
        await db.OpenAsync();
        async Task<int> CountAsync(string sql)
        {
            await using var cmd = new SqlCommand(sql, db);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }

        Assert.Null(await ScalarAsync(db, "SELECT COL_LENGTH(N'dbo.Locations', N'Company');"));
        Assert.Equal(4, await CountAsync("SELECT COUNT(1) FROM dbo.Zones WHERE CompanyId = 1;"));
        Assert.Equal(1, await CountAsync("SELECT COUNT(1) FROM audit.ChangeLog WHERE Action = N'COMPANY_CREATED' AND CorrelationId = N'015_companies';"));

        var companies = await _repo.GetCompaniesAsync();
        var pce = Assert.Single(companies);
        Assert.Equal("Pakistan Currency Exchange", pce.Name);
        Assert.Equal(4, pce.ZoneCount);
        Assert.True(pce.AllowDevicePairing);
        Assert.True(await _repo.IsDevicePairingEnabledAsync());
        Assert.Equal("Pakistan Currency Exchange", (await _repo.GetLocationsAsync()).First(l => l.Id == 1).Company);

        var renamed = await _repo.UpdateCompanyAsync(1, new UpdateCompanyRequest("  Pakistan Currency Exchange Pvt Ltd.  "), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, renamed.StatusCode);
        Assert.Equal("Pakistan Currency Exchange Pvt Ltd.", renamed.Company!.Name);
        Assert.True(renamed.Company.AllowDevicePairing);
        Assert.Equal("Pakistan Currency Exchange Pvt Ltd.", (await _repo.GetLocationsAsync()).First(l => l.Id == 1).Company);
        Assert.Equal(1, await CountAsync(@"
SELECT COUNT(1) FROM audit.ChangeLog WHERE Action = N'COMPANY_UPDATED' AND EntityId = N'1'
  AND JSON_VALUE(BeforeJson, '$.name') = N'Pakistan Currency Exchange'
  AND JSON_VALUE(AfterJson, '$.name') = N'Pakistan Currency Exchange Pvt Ltd.';"));

        // Toggle AllowDevicePairing off without passing Name, then back on.
        var disabledPairing = await _repo.UpdateCompanyAsync(1, new UpdateCompanyRequest(AllowDevicePairing: false), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, disabledPairing.StatusCode);
        Assert.Equal("Pakistan Currency Exchange Pvt Ltd.", disabledPairing.Company!.Name);
        Assert.False(disabledPairing.Company.AllowDevicePairing);
        Assert.False(await _repo.IsDevicePairingEnabledAsync());
        Assert.Equal(1, await CountAsync(@"
SELECT COUNT(1) FROM audit.ChangeLog WHERE Action = N'COMPANY_UPDATED' AND EntityId = N'1'
  AND JSON_VALUE(BeforeJson, '$.allowDevicePairing') = N'true'
  AND JSON_VALUE(AfterJson, '$.allowDevicePairing') = N'false';"));

        var reEnabledPairing = await _repo.UpdateCompanyAsync(1, new UpdateCompanyRequest(AllowDevicePairing: true), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, reEnabledPairing.StatusCode);
        Assert.True(reEnabledPairing.Company!.AllowDevicePairing);
        Assert.True(await _repo.IsDevicePairingEnabledAsync());

        Assert.Equal(400, (await _repo.UpdateCompanyAsync(1, new UpdateCompanyRequest(" "), _superAdminId, "SPCE_SUPER", null)).StatusCode);
        Assert.Equal(400, (await _repo.UpdateCompanyAsync(1, new UpdateCompanyRequest(), _superAdminId, "SPCE_SUPER", null)).StatusCode);
        Assert.Equal(404, (await _repo.UpdateCompanyAsync(99, new UpdateCompanyRequest("X"), _superAdminId, "SPCE_SUPER", null)).StatusCode);

        // Re-running 015 and 019 changes nothing.
        await ExecBatchesAsync(db, await File.ReadAllTextAsync(Path.Combine(FindMigrationsDir(), "015_companies.sql")));
        await ExecBatchesAsync(db, await File.ReadAllTextAsync(Path.Combine(FindMigrationsDir(), "019_company_device_pairing.sql")));
        Assert.Equal(1, await CountAsync("SELECT COUNT(1) FROM dbo.Companies;"));
        Assert.Equal(1, await CountAsync("SELECT COUNT(1) FROM audit.ChangeLog WHERE Action = N'COMPANY_CREATED';"));
    }

    private static async Task<object?> ScalarAsync(SqlConnection conn, string sql)
    {
        await using var cmd = new SqlCommand(sql, conn);
        var v = await cmd.ExecuteScalarAsync();
        return v is DBNull ? null : v;
    }

    [Fact]
    public async Task Migration014_DropsDisplayType_KeepsThreeRoles_AndAudits()
    {
        await using var db = new SqlConnection(_adminConnStr);
        await db.OpenAsync();

        async Task<int> CountAsync(string sql)
        {
            await using var cmd = new SqlCommand(sql, db);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }

        // After the suite's migrations: no DisplayType anywhere, the branch link points at the zone, three roles.
        Assert.Equal(0, await CountAsync("SELECT COUNT(1) FROM sys.columns WHERE name = N'DisplayType';"));
        Assert.Equal(0, await CountAsync("SELECT COUNT(1) FROM sys.sql_modules WHERE definition LIKE N'%DisplayType%';"));
        Assert.Equal(1, await CountAsync("SELECT COUNT(1) FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'dbo.LocationZones') AND referenced_object_id = OBJECT_ID(N'dbo.Zones');"));
        Assert.Equal(3, await CountAsync("SELECT COUNT(1) FROM auth.Roles WHERE RoleName IN (N'SuperAdmin', N'Admin', N'Branch');"));
        Assert.Equal(3, await CountAsync("SELECT COUNT(1) FROM auth.Roles;"));

        // Recreate pre-014 state: display-type columns, the composite FK and a removed role with an assignment.
        // Each statement runs alone: a batch cannot use a column it adds.
        foreach (var sql in new[]
        {
            "ALTER TABLE dbo.Zones ADD DisplayType NVARCHAR(100) NOT NULL CONSTRAINT DF_Zones_DisplayType_Test DEFAULT N'CUSTOMER-DISPLAY';",
            "ALTER TABLE dbo.Zones ADD CONSTRAINT UQ_Zones_ZoneID_DisplayType UNIQUE (ZoneID, DisplayType);",
            "ALTER TABLE dbo.LocationZones ADD DisplayType NVARCHAR(100) NOT NULL CONSTRAINT DF_LocationZones_DisplayType_Test DEFAULT N'CUSTOMER-DISPLAY';",
            "ALTER TABLE dbo.LocationZones DROP CONSTRAINT FK_LocationZones_Zones;",
            "ALTER TABLE dbo.LocationZones ADD CONSTRAINT FK_LocationZones_Zones FOREIGN KEY (ZoneId, DisplayType) REFERENCES dbo.Zones(ZoneID, DisplayType);",
            "ALTER TABLE auth.Devices ADD DisplayType NVARCHAR(100) NULL;",
            "ALTER TABLE auth.DevicePairings ADD DisplayType NVARCHAR(100) NULL;",
            "INSERT INTO auth.Roles (RoleName, Description) VALUES (N'TreasuryAdmin', N'old');"
        })
        {
            await ExecAsync(db, sql);
        }
        await ExecAsync(db, $@"
INSERT INTO auth.UserRoles (LoginGUID, RoleId) SELECT '{_operatorId}', RoleId FROM auth.Roles WHERE RoleName = N'TreasuryAdmin';");
        // A live-style Branch login at location 1, with no other role.
        var branchUserId = await SeedUserAsync("SPCE01IBD2", "Branch login", [], [], 1);
        await ExecAsync(db, "IF NOT EXISTS (SELECT 1 FROM auth.Roles WHERE RoleName = N'Branch') INSERT INTO auth.Roles (RoleName, Description) VALUES (N'Branch', N'old');");
        await ExecAsync(db, $@"
INSERT INTO auth.UserRoles (LoginGUID, RoleId) SELECT '{branchUserId}', RoleId FROM auth.Roles WHERE RoleName = N'Branch';");

        var migration = await File.ReadAllTextAsync(Path.Combine(FindMigrationsDir(), "014_drop_display_type_and_unused_roles.sql"));
        await ExecBatchesAsync(db, migration);

        Assert.Equal(0, await CountAsync("SELECT COUNT(1) FROM sys.columns WHERE name = N'DisplayType';"));
        Assert.Equal(1, await CountAsync(@"
SELECT COUNT(1) FROM sys.foreign_keys AS FK
WHERE FK.parent_object_id = OBJECT_ID(N'dbo.LocationZones') AND FK.referenced_object_id = OBJECT_ID(N'dbo.Zones')
  AND (SELECT COUNT(1) FROM sys.foreign_key_columns AS C WHERE C.constraint_object_id = FK.object_id) = 1;"));
        Assert.Equal(0, await CountAsync("SELECT COUNT(1) FROM auth.Roles WHERE RoleName = N'TreasuryAdmin';"));
        Assert.Equal(3, await CountAsync("SELECT COUNT(1) FROM auth.Roles;"));

        // The operator keeps the Admin role and the removed assignment is audited.
        Assert.Equal(1, await CountAsync($@"
SELECT COUNT(1) FROM auth.UserRoles AS UR JOIN auth.Roles AS R ON R.RoleId = UR.RoleId
WHERE UR.LoginGUID = '{_operatorId}' AND R.RoleName = N'Admin';"));
        Assert.Equal(1, await CountAsync($@"
SELECT COUNT(1) FROM audit.ChangeLog
WHERE Action = N'USER_ROLE_REMOVED' AND EntityId = '{_operatorId}'
  AND CorrelationId = N'014_drop_display_type_and_unused_roles'
  AND JSON_VALUE(BeforeJson, '$.role') = N'TreasuryAdmin';"));

        // The Branch login became an Individual scoped to its own branch, audited.
        Assert.Equal(1, await CountAsync($@"
SELECT COUNT(1) FROM auth.UserRoles AS UR JOIN auth.Roles AS R ON R.RoleId = UR.RoleId
WHERE UR.LoginGUID = '{branchUserId}' AND R.RoleName = N'Individual';"));
        Assert.Equal(1, await CountAsync($@"
SELECT COUNT(1) FROM auth.UserScopes WHERE LoginGUID = '{branchUserId}' AND ScopeType = N'LOCATION' AND LocationId = 1;"));
        Assert.Equal(1, await CountAsync($@"
SELECT COUNT(1) FROM audit.ChangeLog
WHERE Action = N'USER_ROLES_UPDATED' AND EntityId = '{branchUserId}'
  AND CorrelationId = N'014_drop_display_type_and_unused_roles'
  AND JSON_VALUE(AfterJson, '$.role') = N'Individual' AND JSON_VALUE(AfterJson, '$.locationId') = N'1';"));

        // Live rates now always use the full currency list: the procedure has a single symbol list.
        Assert.Equal(1, await CountAsync("SELECT COUNT(1) FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'dbo.GetLiveRatesByZoneid') AND definition LIKE N'%''NZD''%' AND definition NOT LIKE N'%CUSTOMER-DISPLAY%';"));

        // Re-running changes nothing and writes no new user or role audit rows
        var before = await CountAsync("SELECT COUNT(1) FROM audit.ChangeLog WHERE CorrelationId = N'014_drop_display_type_and_unused_roles';");
        await ExecBatchesAsync(db, migration);
        Assert.Equal(before, await CountAsync("SELECT COUNT(1) FROM audit.ChangeLog WHERE CorrelationId = N'014_drop_display_type_and_unused_roles';"));
    }

    [Fact]
    public async Task RejectPairing_RemovesPendingRequest_AndCannotBeRepeatedOrApproved()
    {
        var pairing = await _repo.StartDevicePairingAsync("Unwanted TV", null, DateTime.UtcNow.AddMinutes(10));

        Assert.True(await _repo.RejectPairingAsync(pairing.PairingId, _superAdminId, "SPCE_SUPER", "127.0.0.1"));

        Assert.DoesNotContain(await _repo.GetPendingPairingsAsync(), p => p.PairingId == pairing.PairingId);
        Assert.Equal("REJECTED", (await _repo.PollDevicePairingAsync(pairing.PairingId)).Status);
        Assert.False(await _repo.RejectPairingAsync(pairing.PairingId, _superAdminId, "SPCE_SUPER", "127.0.0.1"));
        var approved = await _repo.ApprovePairingAsync(pairing.PairingId, new ApprovePairingRequest(1, 1, "TV", null), _superAdminId, "SPCE_SUPER", "tok", new byte[32], "127.0.0.1");
        Assert.False(approved.Ok);
    }

    [Fact]
    public async Task CustomRoles_StringAggCatalog_SucceedsWithoutTypeMismatch()
    {
        var created = await _repo.SaveCustomRoleAsync(
            roleId: 0,
            name: "Pricing Checker",
            description: "Inspect pricing & display",
            enabled: true,
            permissions: new[] { "pricing.read", "pricing.write", "display.read" },
            expectedRevision: null,
            actorGuid: _superAdminId,
            actorUsername: "SPCE_SUPER",
            ipAddress: "127.0.0.1");
        Assert.Equal(200, created.StatusCode);
        Assert.NotNull(created.Role);

        var catalogNoCounts = await _repo.GetCustomRolesCatalogAsync(includeDistinctCounts: false);
        Assert.Contains(catalogNoCounts, r => r.Name == "Pricing Checker" && r.Permissions.Contains("pricing.read"));

        var catalogWithCounts = await _repo.GetCustomRolesCatalogAsync(includeDistinctCounts: true);
        Assert.Contains(catalogWithCounts, r => r.Name == "Pricing Checker" && r.Permissions.Contains("display.read") && r.DistinctAssigneeCount == 0);
    }

    [Fact]
    public async Task ZonesCrud_LeastPrivilege_CreateUpdateDeleteAndGuardsWork()
    {
        // Create zone cloning defaults from zone #1
        var created = await _repo.CreateZoneAsync(
            new CreateZoneRequest("PCE-CUSTOMER-DISPLAY-ISLAMABAD-ZONE", 1, CopyFromZoneId: 1),
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        Assert.Equal(200, created.StatusCode);
        Assert.NotNull(created.Zone);
        var newId = created.Zone!.ZoneId;
        Assert.Equal("PCE-CUSTOMER-DISPLAY-ISLAMABAD-ZONE", created.Zone.ZoneName);
        Assert.Equal(1, created.Zone.Status);

        // Duplicate name rejected (409 DUPLICATE_ZONE)
        var dup = await _repo.CreateZoneAsync(
            new CreateZoneRequest("pce-customer-display-islamabad-zone", 1, null),
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        Assert.Equal(409, dup.StatusCode);
        Assert.Equal("DUPLICATE_ZONE", dup.Code);

        // Update unlinked zone: rename + disable -> 200
        var updated = await _repo.UpdateZoneAsync(
            newId,
            new UpdateZoneRequest("PCE-LOCATION-DISPLAY-ISLAMABAD-HUB", 0),
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        Assert.Equal(200, updated.StatusCode);
        Assert.Equal("PCE-LOCATION-DISPLAY-ISLAMABAD-HUB", updated.Zone!.ZoneName);
        Assert.Equal(0, updated.Zone.Status);

        var catalog = await _repo.GetZoneCatalogAsync();
        Assert.Contains(catalog, z => z.ZoneId == newId && z.ZoneName == "PCE-LOCATION-DISPLAY-ISLAMABAD-HUB" && z.Status == 0);

        // Referenced zone (#1) cannot be deleted (409 ZONE_IN_USE)

        var inUseDel = await _repo.DeleteZoneAsync(1, null, _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, inUseDel.StatusCode);
        Assert.Equal("ZONE_IN_USE", inUseDel.Code);

        // Cleanly delete unlinked new zone (with wrong confirm -> 400, then exact confirm -> 200)
        var wrongConfirm = await _repo.DeleteZoneAsync(newId, "WRONG-NAME", _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(400, wrongConfirm.StatusCode);

        var deleted = await _repo.DeleteZoneAsync(newId, "PCE-LOCATION-DISPLAY-ISLAMABAD-HUB", _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, deleted.StatusCode);

        var missing = await _repo.DeleteZoneAsync(newId, null, _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(404, missing.StatusCode);
    }

    private async Task<Guid> SeedUserAsync(string username, string displayName, IReadOnlyList<string> roles, IReadOnlyList<UserScopeEntry> scopes, int? locationId)
    {
        var (ok, err, user) = await _repo.CreateUserAsync(
            new CreateUserRequest(username, displayName, "StrongPass!2026", locationId, roles, scopes),
            PasswordHasher.Hash("StrongPass!2026"),
            null,
            "seed",
            "127.0.0.1");
        Assert.True(ok, err);
        return user!.LoginGuid;
    }

    private static string FindMigrationsDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "sql", "migrations");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate sql/migrations directory.");
    }

    private static async Task ExecAsync(SqlConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task ExecBatchesAsync(SqlConnection conn, string script)
    {
        var batches = Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        foreach (var batch in batches)
        {
            if (string.IsNullOrWhiteSpace(batch)) continue;
            await ExecAsync(conn, batch);
        }
    }

    private sealed class ImpersonatedLocalDbFactory(string connectionString, string userName) : ISqlConnectionFactory
    {
        public Task<DbConnection> CreateOpenConnectionAsync(CancellationToken cancellationToken = default) => OpenAsUserAsync(cancellationToken);
        public Task<DbConnection> CreateOpenWriteConnectionAsync(CancellationToken cancellationToken = default) => OpenAsUserAsync(cancellationToken);

        private async Task<DbConnection> OpenAsUserAsync(CancellationToken ct)
        {
            var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);
            await using var imp = conn.CreateCommand();
            imp.CommandText = $"EXECUTE AS USER = N'{userName.Replace("'", "''")}';";
            await imp.ExecuteNonQueryAsync(ct);
            return conn;
        }
    }
}

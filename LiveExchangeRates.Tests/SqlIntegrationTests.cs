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
        _operatorId = await SeedUserAsync("OP_ALICE", "Alice Operator", [RoleNames.ZoneManager], [new("ZONE", 1, null)], 1);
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
        var tempUserId = await SeedUserAsync("TEMP_DEL", "Temp Delete", [RoleNames.Auditor], [new("ALL", null, null)], null);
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
            new UpdateUserAccessRequest([RoleNames.ZoneManager], [new("ZONE", 1, null), new("ZONE", 2, null)], 1, []),
            snap!.AccessEtag,
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        var t2 = _repo.UpdateUserAccessAsync(
            _operatorId,
            new UpdateUserAccessRequest([RoleNames.Auditor], [new("ALL", null, null)], null, []),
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
            new UpdateUserAccessRequest([RoleNames.TreasuryAdmin], [new("ALL", null, null)], null, []),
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
        var u2 = await SeedUserAsync("OP_BOB", "Bob", [RoleNames.BranchStaff], [new("LOCATION", null, 1)], 1);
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
        var created = await _repo.CreateLocationSafelyAsync(new UpsertLocationRequest(null, "Lahore Mall", "PCE", 1, 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, created.StatusCode);
        var branchId = created.Location!.Id;
        Assert.Single(created.Location.Zones);
        Assert.True(created.Location.Zones[0].IsPrimary);

        // Renaming or re-zoning an existing branch through create stays locked
        var lockedEdit = await _repo.CreateLocationSafelyAsync(new UpsertLocationRequest(branchId, "Lahore Renamed", "PCE", 4, 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, lockedEdit.StatusCode);
        Assert.Equal("BRANCH_EDIT_LOCKED", lockedEdit.Code);
        Assert.Contains("Change zone", lockedEdit.Message);

        // A branch can never be unlinked from its zone
        var remove = await _repo.RemoveLocationZoneSafelyAsync(branchId, 1, _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, remove.StatusCode);
        Assert.Equal("BRANCH_ZONE_REQUIRED", remove.Code);

        // A second zone is refused without an expected current zone (no implicit second link)
        var addSecond = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(2, "LOCATION-DISPLAY", null), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, addSecond.StatusCode);
        Assert.Equal("EXPECTED_ZONE_REQUIRED", addSecond.Code);

        // The zone's display type must match a supplied display type
        var wrongType = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(2, "CUSTOMER-DISPLAY", 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(400, wrongType.StatusCode);
        Assert.Equal("INVALID_ZONE_TYPE", wrongType.Code);

        // Same zone is a harmless no-op, but a stale expected zone is still rejected
        var sameZone = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(1, null, null), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, sameZone.StatusCode);
        Assert.True(sameZone.NoOp);
        var staleSame = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(1, null, 99), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, staleSame.StatusCode);

        // Change zone with the correct expected zone
        var change = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(2, null, 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, change.StatusCode);
        var afterChange = (await _repo.GetLocationsAsync()).Single(l => l.Id == branchId);
        Assert.Equal(2, afterChange.PrimaryZoneId);
        Assert.Single(afterChange.Zones);
        Assert.Equal(2, afterChange.Zones[0].ZoneId);
        Assert.Equal("LOCATION-DISPLAY", afterChange.Zones[0].DisplayType);

        // Changing again with the previous zone is stale
        var staleChange = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(3, null, 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, staleChange.StatusCode);
        Assert.Equal("STALE_BRANCH_LINK", staleChange.Code);
    }

    [Fact]
    public async Task BranchLinks_ChangeZoneMovesTvs_AndBlocksDisplayTypeChangeWhileTvsExist()
    {
        var created = await _repo.CreateLocationSafelyAsync(new UpsertLocationRequest(null, "Karachi Clifton", "PCE", 1, 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, created.StatusCode);
        var branchId = created.Location!.Id;

        var pairing = await _repo.StartDevicePairingAsync("Counter TV", null, DateTime.UtcNow.AddMinutes(10));
        var approved = await _repo.ApprovePairingAsync(pairing.PairingId, new ApprovePairingRequest(branchId, 1, "CUSTOMER-DISPLAY", "Counter TV", null), _superAdminId, "SPCE_SUPER", "tok", new byte[32], "127.0.0.1");
        Assert.True(approved.Ok);
        var deviceId = approved.Device!.DeviceId;

        // Active TV on a CUSTOMER-DISPLAY zone: switching to a LOCATION-DISPLAY zone is refused
        var typeBlocked = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(2, null, 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, typeBlocked.StatusCode);
        Assert.Equal("DISPLAY_TYPE_CHANGE_BLOCKED", typeBlocked.Code);

        // Switching to another CUSTOMER-DISPLAY zone is allowed, and the TV follows the branch
        var sameType = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(4, "CUSTOMER-DISPLAY", 1), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(200, sameType.StatusCode);

        await using (var db = new SqlConnection(_adminConnStr))
        {
            await db.OpenAsync();
            await using var cmd = new SqlCommand("SELECT ZoneId, DisplayType FROM auth.Devices WHERE DeviceId = @Id;", db);
            cmd.Parameters.AddWithValue("@Id", deviceId);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(4, reader.GetInt32(0));
            Assert.Equal("CUSTOMER-DISPLAY", reader.GetString(1).Trim());
        }

        // A revoked TV still pins the branch's display type
        var (revoked, _) = await _repo.RevokeDeviceAsync(deviceId, _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.True(revoked);
        var revokedBlocked = await _repo.AssignLocationZoneSafelyAsync(branchId, new AssignLocationZoneRequest(2, null, 4), _superAdminId, "SPCE_SUPER", "127.0.0.1");
        Assert.Equal(409, revokedBlocked.StatusCode);
        Assert.Equal("DISPLAY_TYPE_CHANGE_BLOCKED", revokedBlocked.Code);
    }

    [Fact]
    public async Task Migration013_CollapsesExtraLinks_MovesTvs_AndAudits()
    {
        var deviceId = Guid.NewGuid();
        await using var db = new SqlConnection(_adminConnStr);
        await db.OpenAsync();

        // Recreate pre-013 data: branch 1 has a second (LOCATION-DISPLAY) link with a TV on it.
        await ExecAsync(db, "ALTER TABLE dbo.LocationZones DROP CONSTRAINT UQ_LocationZones_Location;");
        await ExecAsync(db, "INSERT INTO dbo.LocationZones (LocationId, ZoneId, DisplayType) VALUES (1, 2, N'LOCATION-DISPLAY');");
        await ExecAsync(db, $@"
INSERT INTO auth.Devices (DeviceId, Name, LocationId, ZoneId, DisplayType, TokenHash, Status)
VALUES ('{deviceId}', N'Counter TV', 1, 2, N'LOCATION-DISPLAY', CRYPT_GEN_RANDOM(32), N'ACTIVE');");

        var migration = await File.ReadAllTextAsync(Path.Combine(FindMigrationsDir(), "013_one_zone_per_branch.sql"));
        await ExecBatchesAsync(db, migration);

        async Task<int> CountAsync(string sql)
        {
            await using var cmd = new SqlCommand(sql, db);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }

        // Only the primary link remains, and the one-link rule is back
        Assert.Equal(1, await CountAsync("SELECT COUNT(1) FROM dbo.LocationZones WHERE LocationId = 1;"));
        Assert.Equal(1, await CountAsync("SELECT COUNT(1) FROM dbo.LocationZones WHERE LocationId = 1 AND ZoneId = 1;"));
        Assert.Equal(1, await CountAsync("SELECT COUNT(1) FROM sys.key_constraints WHERE name = N'UQ_LocationZones_Location';"));

        // The TV moved to the primary zone and its display type
        Assert.Equal(1, await CountAsync($"SELECT COUNT(1) FROM auth.Devices WHERE DeviceId = '{deviceId}' AND ZoneId = 1 AND DisplayType = N'CUSTOMER-DISPLAY';"));

        // Both changes are audited with before/after state
        Assert.Equal(1, await CountAsync($@"
SELECT COUNT(1) FROM audit.ChangeLog
WHERE Action = N'DEVICE_ZONE_MOVED' AND EntityType = N'DEVICE' AND EntityId = '{deviceId}'
  AND CorrelationId = N'013_one_zone_per_branch'
  AND JSON_VALUE(BeforeJson, '$.zoneId') = '2' AND JSON_VALUE(AfterJson, '$.zoneId') = '1';"));
        Assert.Equal(1, await CountAsync(@"
SELECT COUNT(1) FROM audit.ChangeLog
WHERE Action = N'LOCATION_ZONE_REMOVED' AND EntityType = N'LOCATION' AND EntityId = N'1'
  AND CorrelationId = N'013_one_zone_per_branch'
  AND JSON_VALUE(BeforeJson, '$.zoneId') = '2';"));

        // Re-running changes nothing and writes no new audit rows
        var before = await CountAsync("SELECT COUNT(1) FROM audit.ChangeLog WHERE CorrelationId = N'013_one_zone_per_branch';");
        await ExecBatchesAsync(db, migration);
        Assert.Equal(before, await CountAsync("SELECT COUNT(1) FROM audit.ChangeLog WHERE CorrelationId = N'013_one_zone_per_branch';"));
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
            new CreateZoneRequest("PCE-CUSTOMER-DISPLAY-ISLAMABAD-ZONE", "CUSTOMER-DISPLAY", 1, CopyFromZoneId: 1),
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        Assert.Equal(200, created.StatusCode);
        Assert.NotNull(created.Zone);
        var newId = created.Zone!.ZoneId;
        Assert.Equal("PCE-CUSTOMER-DISPLAY-ISLAMABAD-ZONE", created.Zone.ZoneName);
        Assert.Equal("CUSTOMER-DISPLAY", created.Zone.DisplayType);
        Assert.Equal(1, created.Zone.Status);

        // Duplicate name rejected (409 DUPLICATE_ZONE)
        var dup = await _repo.CreateZoneAsync(
            new CreateZoneRequest("pce-customer-display-islamabad-zone", "LOCATION-DISPLAY", 1, null),
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        Assert.Equal(409, dup.StatusCode);
        Assert.Equal("DUPLICATE_ZONE", dup.Code);

        // Update unlinked zone: rename + switch DisplayType + disable -> 200
        var updated = await _repo.UpdateZoneAsync(
            newId,
            new UpdateZoneRequest("PCE-LOCATION-DISPLAY-ISLAMABAD-HUB", "LOCATION-DISPLAY", 0),
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        Assert.Equal(200, updated.StatusCode);
        Assert.Equal("PCE-LOCATION-DISPLAY-ISLAMABAD-HUB", updated.Zone!.ZoneName);
        Assert.Equal("LOCATION-DISPLAY", updated.Zone.DisplayType);
        Assert.Equal(0, updated.Zone.Status);

        var catalog = await _repo.GetZoneCatalogAsync();
        Assert.Contains(catalog, z => z.ZoneId == newId && z.ZoneName == "PCE-LOCATION-DISPLAY-ISLAMABAD-HUB" && z.Status == 0);

        // Referenced zone (#1) cannot change DisplayType (409) or be deleted (409 ZONE_IN_USE)
        var lockDt = await _repo.UpdateZoneAsync(
            1,
            new UpdateZoneRequest("PUNJAB", "LOCATION-DISPLAY", 1),
            _superAdminId,
            "SPCE_SUPER",
            "127.0.0.1");
        Assert.Equal(409, lockDt.StatusCode);
        Assert.Equal("ZONE_DISPLAY_TYPE_LOCKED", lockDt.Code);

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

using System.Text.Json;
using LiveExchangeRates.Controllers;
using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Models.Display;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using LiveExchangeRates.Services.Implementations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LiveExchangeRates.Tests;

public sealed class AuthAndRbacTests
{
    [Fact]
    public void GlobalReadCannotExpandScopedWrites()
    {
        var p = new PpsPrincipal { Grants = [new("pricing.read","ALL",0),
            new("pricing.write","ZONE",7),new("display.publish","LOCATION",4)] };
        Assert.True(p.CanViewZone(8));
        Assert.True(p.CanManageZonePricing(7));
        Assert.False(p.CanManageZonePricing(8));
        Assert.True(p.CanEditDisplaySettings("LOCATION",4));
        Assert.False(p.CanEditDisplaySettings("ZONE",4));
        Assert.False(p.CanEditDisplaySettings("GLOBAL",0));
    }

    [Fact]
    public void OnlySuperAdminManagesDevices_AdminPricesAllZones_BranchNeither()
    {
        var individual = new PpsPrincipal { Roles = new HashSet<string>{RoleNames.Branch},
            AllowedLocationIds = new HashSet<int>{2}, AllowedZoneIds = new HashSet<int>{3},
            Scopes = [new("LOCATION",null,2)] };
        Assert.False(individual.CanManageDeviceLocation(2,3));
        Assert.False(individual.CanManageZonePricing(3));
        Assert.True(individual.CanViewZone(3));
        Assert.False(individual.CanViewZone(4));

        var admin = new PpsPrincipal { Roles = new HashSet<string>{RoleNames.Admin} };
        Assert.True(admin.CanManageZonePricing(3));
        Assert.True(admin.CanManageZonePricing(99));
        Assert.False(admin.CanManageDeviceLocation(2,3));
        Assert.False(admin.CanEditDisplaySettings("ZONE",3));
        Assert.False(PermissionCatalogue.CanReadDisplayScope(admin, "GLOBAL", 0));
        Assert.False(PermissionCatalogue.CanReadDisplayScope(admin, "ZONE", 3));
        Assert.False(PermissionCatalogue.CanReadDisplayScope(admin, "LOCATION", 2));

        var adminRoleDef = Assert.Single(PermissionCatalogue.BuiltInRoles, r => r.Role == RoleNames.Admin);
        Assert.Equal("none", Assert.Single(adminRoleDef.Permissions, p => p.Key == "display.read").Mode);

        var super = new PpsPrincipal { Roles = new HashSet<string>{RoleNames.SuperAdmin} };
        Assert.True(super.CanManageDeviceLocation(2,3));
        Assert.True(PermissionCatalogue.CanReadDisplayScope(super, "GLOBAL", 0));
        Assert.True(PermissionCatalogue.CanReadDisplayScope(super, "ZONE", 3));
    }

    [Fact]
    public async Task DisplaySettings_AdminWithoutExplicitGrant_Receives403OnStudioEndpoints()
    {
        var repo = new StubConflictAuthRepo();
        var controller = new DisplaySettingsController(repo, new LiveDisplayStreamHub(Options.Create(new LiveDisplayOptions())))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        AuthCookieHelper.SetPrincipal(controller.HttpContext, new PpsPrincipal
        {
            Roles = new HashSet<string> { RoleNames.Admin }
        });

        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await controller.GetAll(default)).StatusCode);
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await controller.History("GLOBAL", 0, default)).StatusCode);
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await controller.History("ZONE", 2, default)).StatusCode);
    }

    private const string SampleRatesJson =
        """[{"SYMBOL":"PKR","BID":"276.170900","ASK":"277.010000","BID PKR":"276.170900","ASK PKR":"277.010000","TT RATE":"277.250000","HIGH":"276.180000","LOW":"275.960000","OPEN":"275.960000","COMMISSION":0}]""";

    [Fact]
    public void PasswordHasher_HashesAndVerifies_AndRejectsWrongPassword()
    {
        var hash = PasswordHasher.Hash("StrongPass!2026");
        Assert.StartsWith("v1$", hash);
        Assert.True(PasswordHasher.Verify("StrongPass!2026", hash));
        Assert.False(PasswordHasher.Verify("WrongPass!2026", hash));
        Assert.False(PasswordHasher.Verify("StrongPass!2026", null));
        Assert.False(PasswordHasher.Verify("StrongPass!2026", "not-a-valid-hash"));
    }

    [Fact]
    public void TotpService_ProtectsSecret_AndVerifiesCurrentWindow()
    {
        var opts = Options.Create(new LiveDisplayOptions { TotpEncryptionKey = "test-totp-master-key" });
        var totp = new TotpService(opts);
        var secret = totp.GenerateBase32Secret();
        var protectedSecret = totp.ProtectSecret(secret);
        Assert.StartsWith("gcm1$", protectedSecret);
        Assert.Equal(secret, totp.UnprotectSecret(protectedSecret));

        var fixedNow = new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero);
        var code = TotpService.ComputeCode(secret, fixedNow);
        Assert.True(TotpService.VerifyCode(secret, code, fixedNow));
        Assert.True(TotpService.VerifyCode(secret, code, fixedNow.AddSeconds(25)));
        Assert.False(TotpService.VerifyCode(secret, "000000", fixedNow));
    }

    [Fact]
    public void LiveDisplayOptions_IsAuthRequired_RespectsFlagAndDeadline()
    {
        var opts = new LiveDisplayOptions
        {
            RequireAuth = false,
            RequireAuthEnforceAfterUtc = new DateTime(2027, 1, 15, 0, 0, 0, DateTimeKind.Utc)
        };

        Assert.False(opts.IsAuthRequired(new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)));
        Assert.True(opts.IsAuthRequired(new DateTime(2027, 1, 15, 0, 0, 0, DateTimeKind.Utc)));

        opts.RequireAuth = true;
        Assert.True(opts.IsAuthRequired(new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public async Task LiveDisplayController_EnforcesRequireAuth_FiltersZones_AndReturns404OutOfScope()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        var opts = Options.Create(new LiveDisplayOptions { RequireAuth = true, EdgeCacheSeconds = 2 });
        var repo = new StubRatesRepo(SampleRatesJson);
        var services = new ServiceCollection();
        services.AddScoped<ILiveRatesRepository>(_ => repo);
        var sp = services.BuildServiceProvider();
        var store = new LiveDisplaySnapshotStore(sp.GetRequiredService<IServiceScopeFactory>(), opts, NullLogger<LiveDisplaySnapshotStore>.Instance, clock);
        await store.RefreshZonesAsync();
        await store.RefreshZoneAsync(1);
        await store.RefreshZoneAsync(2);

        var env = new StubHostEnv();

        // 1. Unauthenticated -> 401 + private, no-store
        var unauthCtrl = new LiveDisplayController(store, opts, env, clock)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        Assert.IsType<UnauthorizedObjectResult>(await unauthCtrl.GetZoneDisplayRates(1, CancellationToken.None));
        Assert.Equal("private, no-store", unauthCtrl.Response.Headers.CacheControl.ToString());

        // 2. Individual whose branch is in zone 1 -> zone 1 OK + private no-store, zone 2 -> 404 (not 403)
        var scopedCtx = new DefaultHttpContext();
        AuthCookieHelper.SetPrincipal(scopedCtx, new PpsPrincipal
        {
            IsDevice = false,
            LoginGuid = Guid.NewGuid(),
            Username = "punjab_mgr",
            Roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RoleNames.Branch },
            AllowedZoneIds = new HashSet<int> { 1 }
        });
        var scopedCtrl = new LiveDisplayController(store, opts, env, clock)
        {
            ControllerContext = new ControllerContext { HttpContext = scopedCtx }
        };

        var z1Res = Assert.IsType<FileContentResult>(await scopedCtrl.GetZoneDisplayRates(1, CancellationToken.None));
        Assert.Equal("private, no-store", scopedCtrl.Response.Headers.CacheControl.ToString());
        Assert.NotEmpty(z1Res.FileContents);

        Assert.IsType<NotFoundObjectResult>(await scopedCtrl.GetZoneDisplayRates(2, CancellationToken.None));

        var zonesRes = Assert.IsType<OkObjectResult>(await scopedCtrl.GetZones(CancellationToken.None));
        var zonesEnv = Assert.IsType<ZoneListEnvelope>(zonesRes.Value);
        var onlyZone = Assert.Single(zonesEnv.Zones);
        Assert.Equal(1, onlyZone.ZoneId);
    }

    [Fact]
    public async Task ZoneSettingsController_EnforcesScope404_AndConcurrency412()
    {
        const string flatSqlJson =
            """{"BIDAED":3.672500,"ASKAED":3.635000,"BIDPKR":76.100000,"ASKPKR":76.300000,"TTRATE":286.000000,"RateSettings":[{"Symbol":"USD","Commission":0.000000,"BIDMargin":-2.470000,"ASKMargin":-2.910000,"TTCommission":0.000000}]}""";

        var clock = new FakeClock(new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero));
        var displayOpts = Options.Create(new LiveDisplayOptions());
        var dbOpts = Options.Create(new LiveRatesDatabaseOptions { DefaultZoneId = 1 });
        var repo = new StubRatesRepo(SampleRatesJson);
        var services = new ServiceCollection();
        services.AddScoped<ILiveRatesRepository>(_ => repo);
        var sp = services.BuildServiceProvider();
        var store = new LiveDisplaySnapshotStore(sp.GetRequiredService<IServiceScopeFactory>(), displayOpts, NullLogger<LiveDisplaySnapshotStore>.Instance, clock);
        await store.RefreshZonesAsync();

        var stubAuthRepo = new StubConflictAuthRepo();
        var ctx = new DefaultHttpContext();
        AuthCookieHelper.SetPrincipal(ctx, new PpsPrincipal
        {
            IsDevice = false,
            LoginGuid = Guid.NewGuid(),
            Username = "punjab_mgr",
            Grants = [new("pricing.read", "ZONE", 1), new("pricing.write", "ZONE", 1)],
            AllowedZoneIds = new HashSet<int> { 1 }
        });

        var ctrl = new ZoneSettingsController(repo, store, displayOpts, dbOpts, stubAuthRepo)
        {
            ControllerContext = new ControllerContext { HttpContext = ctx }
        };

        var validDoc = JsonSerializer.Deserialize<ZoneSettingsDocument>(flatSqlJson, ZoneSettingsJson.SerializerOptions)!;

        // Zone 2 out of scope -> 403
        Assert.IsType<ForbidResult>(await ctrl.UpdateZoneSettings(2, validDoc, CancellationToken.None));

        // Zone 1 in scope with stale If-Match -> 412
        var rvBytes = new byte[] { 0, 0, 0, 0, 0, 0, 0, 99 };
        ctrl.HttpContext.Request.Headers.IfMatch = AuthCookieHelper.FormatRowVersionETag(rvBytes);
        var res412 = Assert.IsType<ObjectResult>(await ctrl.UpdateZoneSettings(1, validDoc, CancellationToken.None));
        Assert.Equal(StatusCodes.Status412PreconditionFailed, res412.StatusCode);
    }

    private sealed class StubRatesRepo(string json) : ILiveRatesRepository
    {
        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesAsync(IReadOnlyDictionary<string, string?>? parameters = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>([new Dictionary<string, object?> { ["JsonLiveRates"] = json }]);

        public Task<IReadOnlyList<ZoneInfo>> GetZonesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ZoneInfo>>([new ZoneInfo(1, "PUNJAB"), new ZoneInfo(2, "KARACHI")]);

        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesByZoneAsync(int zoneId, CancellationToken cancellationToken = default) =>
            GetLiveRatesAsync(null, cancellationToken);

        public Task<string?> GetZoneSettingsJsonAsync(int zoneId, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task UpdateZoneSettingsJsonAsync(int zoneId, string zoneSettingsJson, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task DisplaySettings_EnforcesDeviceScopeAndRevisionPreconditions()
    {
        var repo = new StubConflictAuthRepo();
        var controller = new DisplaySettingsController(repo, new LiveDisplayStreamHub(Options.Create(new LiveDisplayOptions())))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var ctx = controller.HttpContext;
        var request = new UpsertDisplaySettingsRequest("ZONE", 2, new { showTicker = true });
        Assert.IsType<UnauthorizedObjectResult>(await controller.GetEffective(null, null, default));
        AuthCookieHelper.SetPrincipal(ctx, new PpsPrincipal { IsDevice = true, DeviceZoneId = 2, DeviceLocationId = 9 });
        await controller.GetEffective(5, 12, default);
        Assert.Equal((2, 9), repo.ReadScope);
        Assert.IsType<UnauthorizedObjectResult>(await controller.Upsert(request, default));
        AuthCookieHelper.SetPrincipal(ctx, new PpsPrincipal {
            Grants = [new("display.read", "ZONE", 2), new("display.publish", "ZONE", 2)], AllowedZoneIds = new HashSet<int> { 2 }
        });
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await controller.Upsert(request with { ScopeId = 5 }, default)).StatusCode);
        Assert.Equal(428, Assert.IsType<ObjectResult>(await controller.Upsert(request, default)).StatusCode);
        ctx.Request.Headers.IfNoneMatch = "*";
        Assert.IsType<BadRequestObjectResult>(await controller.Upsert(request with { Config = new { decimalPlaces = 0 } }, default));
    }

    private sealed class StubConflictAuthRepo : IAuthRepository
    {
        public Task<PricingUpdateResult> UpdateZonePricingAuditedAsync(int zoneId, string zoneSettingsFlatJson, byte[]? expectedRowVersion, Guid? actorGuid, string? actorUsername, string? ipAddress, string? correlationId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PricingUpdateResult(412, "Concurrent modification detected.", [0, 0, 0, 0, 0, 0, 0, 100]));

        public Task<byte[]?> GetZoneRowVersionAsync(int zoneId, CancellationToken cancellationToken = default) =>
            Task.FromResult<byte[]?>([0, 0, 0, 0, 0, 0, 0, 100]);

        public Task<UserAuthRecord?> GetUserByUsernameAsync(string username, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<UserAuthRecord?> GetUserByIdAsync(Guid loginGuid, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RecordLoginFailureAsync(Guid loginGuid, int failedCount, DateTime? lockoutEndUtc, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task ResetLoginFailuresAndTouchAsync(Guid loginGuid, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Guid> CreateSessionAsync(Guid loginGuid, byte[] tokenHash, string csrfToken, Guid securityStamp, DateTime expiresAtUtc, DateTime absoluteExpiresAtUtc, string? ipAddress, string? userAgent, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<SessionValidationResult?> ValidateAndTouchSessionAsync(byte[] tokenHash, DateTime slidingExpiresAtUtc, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> IsPrincipalActiveAsync(PpsPrincipal principal, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RevokeSessionAsync(byte[] tokenHash, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<long> RevokeAllUserSessionsAsync(Guid loginGuid, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdatePasswordHashAsync(Guid loginGuid, string passwordHashV2, bool rotateSecurityStamp, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task SavePendingTotpSecretAsync(Guid loginGuid, string totpSecretEnc, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task EnableTotpAsync(Guid loginGuid, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<long> GetRevocationEpochAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<long> IncrementRevocationEpochAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(Guid PairingId, string Code, DateTime ExpiresAtUtc)> StartDevicePairingAsync(string? requestedName, Guid? existingDeviceId, DateTime expiresAtUtc, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(string Status, string? IssuedToken, DeviceAuthRecord? Device, DateTime? ExpiresAtUtc)> PollDevicePairingAsync(Guid pairingId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<DevicePairingSummary>> GetPendingPairingsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> RejectPairingAsync(Guid pairingId, Guid rejectedBy, string rejectedByUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(bool Ok, string? Error, DeviceSummary? Device)> ApprovePairingAsync(Guid pairingId, ApprovePairingRequest request, Guid approvedBy, string approvedByUsername, string plainToken, byte[] tokenHash, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<DeviceAuthRecord?> ValidateDeviceTokenAsync(byte[] tokenHash, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<DeviceSummary>> GetDevicesAsync(int staleAlertMinutes, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(bool Found, long NewEpoch)> RevokeDeviceAsync(Guid deviceId, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> RecordHeartbeatAsync(Guid deviceId, string revision, string version, CancellationToken cancellationToken) => throw new NotImplementedException();
        public (int?, int?) ReadScope { get; private set; }
        public Task<DisplaySettingsRecord?> GetEffectiveDisplaySettingsAsync(int? zoneId, int? locationId, CancellationToken cancellationToken = default)
        {
            ReadScope = (zoneId, locationId);
            return Task.FromResult<DisplaySettingsRecord?>(null);
        }
        public Task<IReadOnlyList<DisplaySettingsRecord>> GetAllDisplaySettingsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(int StatusCode, string Message, DisplaySettingsRecord? Record)> UpsertDisplaySettingsAsync(string scopeType, int scopeId, string revision, string configJson, byte[]? expectedRowVersion, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<LocationSummary>> GetLocationsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<LocationSummary> UpsertLocationAsync(UpsertLocationRequest request, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(bool Ok, string? Error)> AssignLocationZoneAsync(int locationId, AssignLocationZoneRequest request, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(bool Ok, string? Error)> RemoveLocationZoneAsync(int locationId, int zoneId, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AdminUserSummary>> GetUsersAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(bool Ok, string? Error, AdminUserSummary? User)> CreateUserAsync(CreateUserRequest request, string passwordHashV2, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(bool Ok, string? Error)> UpdateUserRolesAndScopesAsync(Guid loginGuid, UpdateUserRolesScopesRequest request, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task WriteAuditAsync(Guid? actorGuid, string? actorUsername, string action, string entityType, string entityId, string? beforeJson, string? afterJson, string? ipAddress, string? correlationId = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AuditLogEntry>> GetAuditLogAsync(int limit = 100, string? entityType = null, CancellationToken cancellationToken = default, string? entityId = null) => throw new NotImplementedException();
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => start;
    }

    private sealed class StubHostEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "LiveExchangeRates";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

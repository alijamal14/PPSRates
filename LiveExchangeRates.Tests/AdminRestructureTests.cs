using System.Data.Common;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using LiveExchangeRates.Controllers;
using LiveExchangeRates.Middleware;
using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Models.Display;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using LiveExchangeRates.Services.Implementations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LiveExchangeRates.Tests;

public sealed class AdminRestructureTests
{
    private static PpsPrincipal MakePrincipal(params string[] roles) => new()
    {
        IsDevice = false,
        LoginGuid = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        Username = "actor",
        DisplayName = "Actor",
        SessionId = Guid.NewGuid(),
        CsrfToken = "valid-csrf",
        Roles = new HashSet<string>(roles, StringComparer.OrdinalIgnoreCase)
    };

    private static RevocationEpochTracker MakeEpochTracker() =>
        new(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());

    private static AccessController CreateAccessController(
        FakeAdminAuthRepo repo,
        PpsPrincipal? principal,
        LiveDisplayOptions? opts = null)
    {
        var ctx = new DefaultHttpContext();
        if (principal is not null) AuthCookieHelper.SetPrincipal(ctx, principal);
        return new AccessController(
            new UnusedSqlFactory(),
            repo,
            MakeEpochTracker(),
            new TotpService(Options.Create(new LiveDisplayOptions { TotpEncryptionKey = "unit-test-key" })),
            new StubIpBanService(),
            Options.Create(opts ?? new LiveDisplayOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = ctx }
        };
    }

    [Fact]
    public async Task PermissionsCatalogue_AllowsSuperAdmin_DeniesOthers_AndExcludesSensitiveFields()
    {
        var repo = new FakeAdminAuthRepo();
        foreach (var role in new[] { RoleNames.SuperAdmin })
        {
            var ctrl = CreateAccessController(repo, MakePrincipal(role));
            var res = Assert.IsType<OkObjectResult>(await ctrl.PermissionsCatalogue(CancellationToken.None));
            var json = JsonSerializer.Serialize(res.Value);
            Assert.Contains("pricing.read", json);
            Assert.Contains("Branch", json);
            Assert.DoesNotContain("TreasuryAdmin", json);
            Assert.Contains("CustomDisabled", json);
            Assert.DoesNotContain("distinctAssigneeCount", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("sessionLimits", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ipAddress", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("assignments", json, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var role in new[] { RoleNames.Admin, RoleNames.Branch })
        {
            var ctrl = CreateAccessController(repo, MakePrincipal(role));
            var denied = Assert.IsType<ObjectResult>(await ctrl.PermissionsCatalogue(CancellationToken.None));
            Assert.Equal(403, denied.StatusCode);
        }

        var devPrincipal = new PpsPrincipal { IsDevice = true, DeviceId = Guid.NewGuid(), Roles = new HashSet<string> { RoleNames.DisplayDevice } };
        var devCtrl = CreateAccessController(repo, devPrincipal);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await devCtrl.PermissionsCatalogue(CancellationToken.None)).StatusCode);

        var anonCtrl = CreateAccessController(repo, null);
        Assert.IsType<UnauthorizedObjectResult>(await anonCtrl.PermissionsCatalogue(CancellationToken.None));
    }

    [Fact]
    public async Task GetRoles_DeniesAdmin()
    {
        var ctrl = CreateAccessController(new FakeAdminAuthRepo(), MakePrincipal(RoleNames.Admin));
        var res = Assert.IsType<ObjectResult>(await ctrl.List(CancellationToken.None));
        Assert.Equal(403, res.StatusCode);
    }

    [Fact]
    public async Task PermissionCatalogue_MatchesControllerEnforcementParity()
    {
        var displayOpts = Options.Create(new LiveDisplayOptions());
        var dbOpts = Options.Create(new LiveRatesDatabaseOptions { DefaultZoneId = 1 });
        var ratesRepo = new StubRatesRepo();
        var services = new ServiceCollection();
        services.AddScoped<ILiveRatesRepository>(_ => ratesRepo);
        var store = new LiveDisplaySnapshotStore(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            displayOpts,
            NullLogger<LiveDisplaySnapshotStore>.Instance);
        await store.RefreshZonesAsync();

        var repo = new FakeAdminAuthRepo();

        // Admin: pricing.write global = true, display.publish global = false
        var treasury = MakePrincipal(RoleNames.Admin);
        var zCtrl = new ZoneSettingsController(ratesRepo, store, displayOpts, dbOpts, repo)
        {
            ControllerContext = new ControllerContext { HttpContext = WithPrincipal(treasury) }
        };
        Assert.IsType<OkObjectResult>(await zCtrl.GetZoneSettings(1, CancellationToken.None));
        Assert.True(treasury.CanManageZonePricing(1));

        var dCtrl = new DisplaySettingsController(repo, new LiveDisplayStreamHub(displayOpts))
        {
            ControllerContext = new ControllerContext { HttpContext = WithPrincipal(treasury) }
        };
        Assert.False(PermissionCatalogue.CanPublishDisplayScope(treasury, "GLOBAL", 0));
        var pubDenied = Assert.IsType<StatusCodeResult>(await dCtrl.Upsert(new("GLOBAL", 0, new { showTicker = true }), CancellationToken.None));
        Assert.Equal(403, pubDenied.StatusCode);

        // Individual alone: cannot pair TVs
        var branchStaff = MakePrincipal(RoleNames.Branch);
        var pCtrl = new DevicePairingController(
            repo,
            MakeEpochTracker(),
            new StubIpBanService(),
            new StubTurnstileVerifier(),
            displayOpts,
            new StubEnv())
        {
            ControllerContext = new ControllerContext { HttpContext = WithPrincipal(branchStaff) }
        };
        Assert.IsType<ForbidResult>(await pCtrl.GetPendingPairings(CancellationToken.None));

        // Disabled custom grant contributes nothing; restore without publish is denied
        var restoreWithoutPublish = new PpsPrincipal
        {
            IsDevice = false,
            LoginGuid = Guid.NewGuid(),
            Username = "custom_op",
            Grants = [new("display.read", "ZONE", 1), new("display.restore", "ZONE", 1)]
        };
        Assert.False(PermissionCatalogue.CanRestoreDisplayScope(restoreWithoutPublish, "ZONE", 1));
        var dCtrl2 = new DisplaySettingsController(repo, new LiveDisplayStreamHub(displayOpts))
        {
            ControllerContext = new ControllerContext { HttpContext = WithPrincipal(restoreWithoutPublish) }
        };
        var res403 = Assert.IsType<StatusCodeResult>(await dCtrl2.Restore(new("ZONE", 1, 10), CancellationToken.None));
        Assert.Equal(403, res403.StatusCode);
    }

    [Fact]
    public async Task StrictIfMatch_RejectsMissingWeakWildcardAndMalformedHeaders()
    {
        var repo = new FakeAdminAuthRepo();
        var targetId = Guid.NewGuid();
        var admin = MakePrincipal(RoleNames.SuperAdmin);

        // Missing If-Match -> 428 on access PUT
        var ctrlMissing = CreateAccessController(repo, admin);
        var r428 = Assert.IsType<ObjectResult>(await ctrlMissing.UpdateUserAccess(
            targetId,
            new UpdateUserAccessRequest([RoleNames.Admin], [new("ALL", null, null)], null, []),
            CancellationToken.None));
        Assert.Equal(428, r428.StatusCode);

        // Weak ETag, wildcard, wrong prefix, multiple ETags -> 400
        foreach (var bad in new[] { "W/\"acc-abc\"", "*", "\"rv-abc\"", "\"acc-abc\", \"acc-def\"", "acc-unquoted" })
        {
            var ctrlBad = CreateAccessController(repo, admin);
            ctrlBad.HttpContext.Request.Headers.IfMatch = bad;
            var r400 = Assert.IsType<BadRequestObjectResult>(await ctrlBad.UpdateUserAccess(
                targetId,
                new UpdateUserAccessRequest([RoleNames.Admin], [new("ALL", null, null)], null, []),
                CancellationToken.None));
            Assert.Equal(400, r400.StatusCode);
        }

        // Legacy /admin/users/{id}/roles missing If-Match -> 428 CLIENT_RELOAD_REQUIRED
        var dirCtrl = new AdminDirectoryController(repo, MakeEpochTracker(), Options.Create(new LiveDisplayOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = WithPrincipal(admin) }
        };
        var legacy428 = Assert.IsType<ObjectResult>(await dirCtrl.UpdateUserRolesAndScopes(
            targetId,
            new UpdateUserRolesScopesRequest(null, 1, [RoleNames.Admin], [new("ALL", null, null)]),
            CancellationToken.None));
        Assert.Equal(428, legacy428.StatusCode);
        Assert.Contains("CLIENT_RELOAD_REQUIRED", JsonSerializer.Serialize(legacy428.Value));
    }

    [Fact]
    public async Task ReadOnlySwitch_AndDeleteFeatureGate_AreEnforcedServerSide()
    {
        var repo = new FakeAdminAuthRepo();
        var targetId = Guid.NewGuid();
        var admin = MakePrincipal(RoleNames.SuperAdmin);

        var roCtrl = CreateAccessController(repo, admin, new LiveDisplayOptions { AdminAccessReadOnly = true });
        roCtrl.HttpContext.Request.Headers.IfMatch = "\"acc-v1\"";
        var r503 = Assert.IsType<ObjectResult>(await roCtrl.UpdateUserStatus(targetId, new UpdateUserStatusRequest(0), CancellationToken.None));
        Assert.Equal(503, r503.StatusCode);

        // Reads still work under AdminAccessReadOnly
        Assert.IsType<OkObjectResult>(await roCtrl.PermissionsCatalogue(CancellationToken.None));

        // Permanent deletion gated by AllowPermanentUserDeletion
        var delCtrl = CreateAccessController(repo, admin, new LiveDisplayOptions { AllowPermanentUserDeletion = false });
        delCtrl.HttpContext.Request.Headers.IfMatch = "\"acct-v1\"";
        var r403 = Assert.IsType<ObjectResult>(await delCtrl.DeleteUser(targetId, "alice", CancellationToken.None));
        Assert.Equal(403, r403.StatusCode);
        Assert.Contains("USER_DELETE_DISABLED", JsonSerializer.Serialize(r403.Value));
    }

    [Fact]
    public async Task DisplaySettingsController_BlocksGlobal999AcrossAllEndpoints()
    {
        var repo = new FakeAdminAuthRepo();
        var displayOpts = Options.Create(new LiveDisplayOptions());
        var super = MakePrincipal(RoleNames.SuperAdmin);

        var ctrl = new DisplaySettingsController(repo, new LiveDisplayStreamHub(displayOpts))
        {
            ControllerContext = new ControllerContext { HttpContext = WithPrincipal(super) }
        };

        var allRes = Assert.IsType<OkObjectResult>(await ctrl.GetAll(CancellationToken.None));
        var allJson = JsonSerializer.Serialize(allRes.Value);
        Assert.Contains("GLOBAL", allJson);
        Assert.DoesNotContain("999", allJson);

        Assert.IsType<BadRequestObjectResult>(await ctrl.History("GLOBAL", 999, CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await ctrl.Restore(new("GLOBAL", 999, 1), CancellationToken.None));

        ctrl.HttpContext.Request.Headers.IfNoneMatch = "*";
        Assert.IsType<BadRequestResult>(await ctrl.Upsert(new("GLOBAL", 999, new { users = new { } }), CancellationToken.None));
    }

    [Fact]
    public async Task PpsAuthMiddleware_RejectsMissingOrInvalidCsrfToken()
    {
        var repo = new FakeAdminAuthRepo();
        var middleware = new PpsAuthMiddleware(
            ctx => { ctx.Response.StatusCode = 200; return Task.CompletedTask; },
            new StubEnv(),
            Options.Create(new LiveDisplayOptions()));

        var services = new ServiceCollection().AddScoped<IAuthRepository>(_ => repo).BuildServiceProvider();

        var ctxMissing = new DefaultHttpContext { RequestServices = services };
        ctxMissing.Request.Method = "PUT";
        ctxMissing.Request.Path = "/api/v1/admin/users/11111111-1111-1111-1111-111111111111/access";
        ctxMissing.Request.Headers.Cookie = $"{AuthCookieHelper.SessionCookieProd}=session-tok";
        ctxMissing.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(ctxMissing, services);
        Assert.Equal(403, ctxMissing.Response.StatusCode);

        var ctxValid = new DefaultHttpContext { RequestServices = services };
        ctxValid.Request.Method = "PUT";
        ctxValid.Request.Path = "/api/v1/admin/users/11111111-1111-1111-1111-111111111111/access";
        ctxValid.Request.Headers.Cookie = $"{AuthCookieHelper.SessionCookieProd}=session-tok";
        ctxValid.Request.Headers["X-CSRF-Token"] = "valid-csrf";
        await middleware.InvokeAsync(ctxValid, services);
        Assert.Equal(200, ctxValid.Response.StatusCode);
    }

    [Theory]
    [InlineData(RoleNames.Admin)]
    [InlineData(RoleNames.Branch)]
    public async Task UpdateCompany_IsSuperAdminOnly(string role)
    {
        var ctrl = new AdminDirectoryController(new FakeAdminAuthRepo(), MakeEpochTracker(), Options.Create(new LiveDisplayOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = WithPrincipal(MakePrincipal(role)) }
        };
        Assert.IsType<ForbidResult>(await ctrl.UpdateCompany(1, new UpdateCompanyRequest("New name"), CancellationToken.None));
        Assert.IsType<ForbidResult>(await ctrl.UpdateCompany(1, new UpdateCompanyRequest(AllowDevicePairing: false), CancellationToken.None));
    }

    [Fact]
    public async Task DevicePairingDisabled_BlocksStartPollApprove_ButAllowsMonitoringAndRevoke()
    {
        var repo = new FakeAdminAuthRepo { DevicePairingEnabled = false };
        var displayOpts = Options.Create(new LiveDisplayOptions());
        var superAdmin = MakePrincipal(RoleNames.SuperAdmin);
        var ctrl = new DevicePairingController(
            repo,
            MakeEpochTracker(),
            new StubIpBanService(),
            new StubTurnstileVerifier(),
            displayOpts,
            new StubEnv())
        {
            ControllerContext = new ControllerContext { HttpContext = WithPrincipal(superAdmin) }
        };

        var startRes = Assert.IsType<ObjectResult>(await ctrl.StartPairing(new StartPairingRequest("Lobby TV", null, "token"), CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, startRes.StatusCode);
        Assert.Contains("PAIRING_DISABLED", System.Text.Json.JsonSerializer.Serialize(startRes.Value));

        var pollRes = Assert.IsType<ObjectResult>(await ctrl.PollPairing(new DevicePairingController.PollPairingRequest(Guid.NewGuid()), CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, pollRes.StatusCode);
        Assert.Contains("PAIRING_DISABLED", System.Text.Json.JsonSerializer.Serialize(pollRes.Value));

        var approveRes = Assert.IsType<ObjectResult>(await ctrl.ApprovePairing(Guid.NewGuid(), new ApprovePairingRequest(1, 1, "Lobby TV", null), CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, approveRes.StatusCode);
        Assert.Contains("PAIRING_DISABLED", System.Text.Json.JsonSerializer.Serialize(approveRes.Value));

        // Existing devices remain monitorable & revocable
        Assert.IsType<OkObjectResult>(await ctrl.GetDevices(CancellationToken.None));
        Assert.IsType<OkObjectResult>(await ctrl.RevokeDevice(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task GetMe_ReportsDevicePairingEnabled_OnAuthenticatedAndAnonymousResponses()
    {
        var repo = new FakeAdminAuthRepo { DevicePairingEnabled = false };
        var displayOpts = Options.Create(new LiveDisplayOptions());
        var authCtrl = new AuthController(
            repo,
            new TotpService(displayOpts),
            MakeEpochTracker(),
            new StubIpBanService(),
            new StubTurnstileVerifier(),
            displayOpts,
            new StubEnv());

        authCtrl.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var anon = Assert.IsType<UnauthorizedObjectResult>(await authCtrl.GetMe(CancellationToken.None));
        Assert.Contains("\"devicePairingEnabled\":false", System.Text.Json.JsonSerializer.Serialize(anon.Value));

        authCtrl.ControllerContext = new ControllerContext { HttpContext = WithPrincipal(MakePrincipal(RoleNames.SuperAdmin)) };
        var authed = Assert.IsType<OkObjectResult>(await authCtrl.GetMe(CancellationToken.None));
        Assert.Contains("\"devicePairingEnabled\":false", System.Text.Json.JsonSerializer.Serialize(authed.Value));
    }

    [Theory]
    [InlineData(false, " Islamabad Blue Area ", "Islamabad Blue Area")]
    [InlineData(true, "Karachi Clifton", "Karachi Clifton")]
    [InlineData(false, null, null)]
    [InlineData(true, "  ", null)]
    public async Task GetMe_ReportsAssignedLocationName(bool isDevice, string? location, string? expected)
    {
        var displayOpts = Options.Create(new LiveDisplayOptions());
        var authCtrl = new AuthController(
            new FakeAdminAuthRepo(),
            new TotpService(displayOpts),
            MakeEpochTracker(),
            new StubIpBanService(),
            new StubTurnstileVerifier(),
            displayOpts,
            new StubEnv());
        authCtrl.ControllerContext = new ControllerContext
        {
            HttpContext = WithPrincipal(new PpsPrincipal
            {
                IsDevice = isDevice,
                AssignedLocationName = location,
                HasGlobalScope = !isDevice
            })
        };

        var result = Assert.IsType<OkObjectResult>(await authCtrl.GetMe(CancellationToken.None));
        var principal = JsonSerializer.SerializeToElement(result.Value).GetProperty("principal");
        Assert.Equal(expected, principal.GetProperty("assignedLocationName").GetString());
        Assert.Equal(!isDevice, principal.GetProperty("hasGlobalScope").GetBoolean());
    }

    private static DefaultHttpContext WithPrincipal(PpsPrincipal p)
    {
        var ctx = new DefaultHttpContext();
        AuthCookieHelper.SetPrincipal(ctx, p);
        return ctx;
    }

    private sealed class UnusedSqlFactory : ISqlConnectionFactory
    {
        public Task<DbConnection> CreateOpenConnectionAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DbConnection> CreateOpenWriteConnectionAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubRatesRepo : ILiveRatesRepository
    {
        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesAsync(IReadOnlyDictionary<string, string?>? parameters = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, object?>>>([]);
        public Task<IReadOnlyList<ZoneInfo>> GetZonesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ZoneInfo>>([new ZoneInfo(1, "PUNJAB")]);
        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> GetLiveRatesByZoneAsync(int zoneId, CancellationToken cancellationToken = default) =>
            GetLiveRatesAsync(null, cancellationToken);
        public Task<string?> GetZoneSettingsJsonAsync(int zoneId, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("""{"BIDAED":3.67,"ASKAED":3.63,"BIDPKR":76.1,"ASKPKR":76.3,"TTRATE":286,"RateSettings":[]}""");
        public Task UpdateZoneSettingsJsonAsync(int zoneId, string zoneSettingsJson, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task AdminRequestDtos_AllowOmittedScopesAndOptionalFields_UnderMvcValidation()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers();
        using var sp = services.BuildServiceProvider();
        var validator = sp.GetRequiredService<IObjectModelValidator>();
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        void AssertValid<T>(string json, out T model)
        {
            model = JsonSerializer.Deserialize<T>(json, jsonOpts)!;
            Assert.NotNull(model);
            var actionContext = new ActionContext(new DefaultHttpContext(), new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
            validator.Validate(actionContext, null, string.Empty, model);
            Assert.True(actionContext.ModelState.IsValid, string.Join("; ", actionContext.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage)));
        }

        AssertValid<CreateUserRequest>(
            """{"username":"Admin","displayName":"Admin","password":"StrongPassword123","locationsId":null,"roles":["Admin"]}""",
            out var createReq);
        Assert.Null(createReq.Scopes);

        AssertValid<UpdateUserAccessRequest>(
            """{"roles":["Admin"],"locationsId":null,"customGrants":[]}""",
            out var accessReq);
        Assert.Null(accessReq.Scopes);

        AssertValid<UpdateUserRolesScopesRequest>(
            """{"locationsId":null,"status":1,"roles":["Admin"]}""",
            out var legacyReq);
        Assert.Null(legacyReq.Scopes);

        AssertValid<AccessController.Reset>(
            """{"newPassword":"StrongPassword123","currentPassword":"AdminPassword123","code":"","mustChangePassword":true}""",
            out _);

        AssertValid<AccessController.RoleEdit>(
            """{"id":0,"name":"Viewer","description":"","enabled":true,"permissions":["pricing.read"]}""",
            out _);

        // Also verify AdminDirectoryController.CreateUser derives Scopes and succeeds when Scopes is null
        var repo = new FakeAdminAuthRepo();
        var ctx = new DefaultHttpContext();
        AuthCookieHelper.SetPrincipal(ctx, MakePrincipal(RoleNames.SuperAdmin));
        var dirCtrl = new AdminDirectoryController(repo, MakeEpochTracker(), Options.Create(new LiveDisplayOptions()))
        {
            ControllerContext = new ControllerContext { HttpContext = ctx }
        };
        var okRes = Assert.IsType<OkObjectResult>(await dirCtrl.CreateUser(createReq, CancellationToken.None));
        Assert.Equal(200, okRes.StatusCode ?? 200);
        Assert.NotNull(repo.LastCreatedUserRequest);
        Assert.Equal(["ALL"], repo.LastCreatedUserRequest!.Scopes!.Select(s => s.ScopeType).ToArray());
    }

    private sealed class StubEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "LiveExchangeRates";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class StubIpBanService : IIpBanService
    {
        public Task<IpBanStatus> GetStatusAsync(string clientIp, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IpBanStatus(false, null));

        public Task RecordFailedAttemptAsync(string clientIp, string? reason = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ClearFailuresAsync(string clientIp, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<IpBanListEntry>> ListAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<IpBanListEntry>>([]);
    }

    private sealed class StubTurnstileVerifier : ICloudflareTurnstileVerifier
    {
        public bool Result { get; set; } = true;

        public Task<bool> VerifyAsync(
            string? token,
            string? clientIp,
            string? expectedAction = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result);
    }

    private sealed class FakeAdminAuthRepo : IAuthRepository
    {
        public bool DevicePairingEnabled { get; set; } = true;
        public Task<bool> IsDevicePairingEnabledAsync(CancellationToken cancellationToken = default) => Task.FromResult(DevicePairingEnabled);

        public Task<IReadOnlyList<CustomRoleCatalogItem>> GetCustomRolesCatalogAsync(bool includeDistinctCounts, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CustomRoleCatalogItem>>([
                new(10, "CustomDisabled", "Disabled custom role", false, ["pricing.read", "pricing.write"], "\"role-AAAAAAAAAAA=\"", includeDistinctCounts ? 2 : 0)
            ]);

        public Task<SessionValidationResult?> ValidateAndTouchSessionAsync(byte[] tokenHash, DateTime slidingExpiresAtUtc, CancellationToken cancellationToken = default) =>
            Task.FromResult<SessionValidationResult?>(new SessionValidationResult(
                Guid.NewGuid(),
                MakePrincipal(RoleNames.SuperAdmin),
                slidingExpiresAtUtc,
                slidingExpiresAtUtc.AddHours(4)));

        public Task<IReadOnlyList<DisplaySettingsRecord>> GetAllDisplaySettingsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DisplaySettingsRecord>>([
                new(1, "GLOBAL", 0, "r1", "{}", DateTime.UtcNow, [0, 0, 0, 0, 0, 0, 0, 1]),
                new(2, "GLOBAL", 999, "session-policies", "{\"users\":{}}", DateTime.UtcNow, [0, 0, 0, 0, 0, 0, 0, 2])
            ]);

        public Task<IReadOnlyList<AuditLogEntry>> GetAuditLogAsync(int limit = 100, string? entityType = null, CancellationToken cancellationToken = default, string? entityId = null) =>
            Task.FromResult<IReadOnlyList<AuditLogEntry>>([
                new(10, DateTime.UtcNow, Guid.NewGuid(), "admin", "DISPLAY_SETTINGS_UPDATED", "DISPLAY_SETTINGS", entityId ?? "ZONE:1", """{"showTicker":false}""", """{"showTicker":true}""", "127.0.0.1", null)
            ]);

        public Task<IReadOnlyList<DevicePairingSummary>> GetPendingPairingsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DevicePairingSummary>>([]);
        public Task<byte[]?> GetZoneRowVersionAsync(int zoneId, CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>([0, 0, 0, 0, 0, 0, 0, 1]);
        public Task<UserAuthRecord?> GetUserByUsernameAsync(string username, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<UserAuthRecord?> GetUserByIdAsync(Guid loginGuid, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RecordLoginFailureAsync(Guid loginGuid, int failedCount, DateTime? lockoutEndUtc, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task ResetLoginFailuresAndTouchAsync(Guid loginGuid, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Guid> CreateSessionAsync(Guid loginGuid, byte[] tokenHash, string csrfToken, Guid securityStamp, DateTime expiresAtUtc, DateTime absoluteExpiresAtUtc, string? ipAddress, string? userAgent, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> IsPrincipalActiveAsync(PpsPrincipal principal, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RevokeSessionAsync(byte[] tokenHash, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<long> RevokeAllUserSessionsAsync(Guid loginGuid, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdatePasswordHashAsync(Guid loginGuid, string passwordHashV2, bool rotateSecurityStamp, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task SavePendingTotpSecretAsync(Guid loginGuid, string totpSecretEnc, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<long> GetRevocationEpochAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<long> IncrementRevocationEpochAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(Guid PairingId, string Code, DateTime ExpiresAtUtc)> StartDevicePairingAsync(string? requestedName, Guid? existingDeviceId, DateTime expiresAtUtc, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(string Status, string? IssuedToken, DeviceAuthRecord? Device, DateTime? ExpiresAtUtc)> PollDevicePairingAsync(Guid pairingId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> RejectPairingAsync(Guid pairingId, Guid rejectedBy, string rejectedByUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(bool Ok, string? Error, DeviceSummary? Device)> ApprovePairingAsync(Guid pairingId, ApprovePairingRequest request, Guid approvedBy, string approvedByUsername, string plainToken, byte[] tokenHash, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<DeviceAuthRecord?> ValidateDeviceTokenAsync(byte[] tokenHash, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<DeviceSummary>> GetDevicesAsync(int staleAlertMinutes, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DeviceSummary>>([]);
        public Task<(bool Found, long NewEpoch)> RevokeDeviceAsync(Guid deviceId, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default) => Task.FromResult((true, 2L));
        public Task<bool> RecordHeartbeatAsync(Guid deviceId, string revision, string version, CancellationToken cancellationToken) => throw new NotImplementedException();
        public Task<DisplaySettingsRecord?> GetEffectiveDisplaySettingsAsync(int? zoneId, int? locationId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(int StatusCode, string Message, DisplaySettingsRecord? Record)> UpsertDisplaySettingsAsync(string scopeType, int scopeId, string revision, string configJson, byte[]? expectedRowVersion, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PricingUpdateResult> UpdateZonePricingAuditedAsync(int zoneId, string zoneSettingsFlatJson, byte[]? expectedRowVersion, Guid? actorGuid, string? actorUsername, string? ipAddress, string? correlationId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<LocationSummary>> GetLocationsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<LocationSummary> UpsertLocationAsync(UpsertLocationRequest request, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(bool Ok, string? Error)> AssignLocationZoneAsync(int locationId, AssignLocationZoneRequest request, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<(bool Ok, string? Error)> RemoveLocationZoneAsync(int locationId, int zoneId, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AdminUserSummary>> GetUsersAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public CreateUserRequest? LastCreatedUserRequest { get; private set; }
        public Task<(bool Ok, string? Error, AdminUserSummary? User)> CreateUserAsync(CreateUserRequest request, string passwordHashV2, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default)
        {
            LastCreatedUserRequest = request;
            var summary = new AdminUserSummary(
                Guid.NewGuid(),
                request.Username.Trim(),
                string.IsNullOrWhiteSpace(request.DisplayName) ? request.Username.Trim() : request.DisplayName.Trim(),
                request.LocationsId,
                1,
                true,
                false,
                request.Roles,
                request.Scopes ?? []);
            return Task.FromResult<(bool, string?, AdminUserSummary?)>((true, null, summary));
        }
        public Task<(bool Ok, string? Error)> UpdateUserRolesAndScopesAsync(Guid loginGuid, UpdateUserRolesScopesRequest request, Guid? actorGuid, string? actorUsername, string? ipAddress, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task WriteAuditAsync(Guid? actorGuid, string? actorUsername, string action, string entityType, string entityId, string? beforeJson, string? afterJson, string? ipAddress, string? correlationId = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}

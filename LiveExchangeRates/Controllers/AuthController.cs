using System.Globalization;
using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Controllers;

[ApiController]
[Route("api/v1/auth")]
[Produces("application/json")]
public sealed class AuthController : ControllerBase
{
    private const int MaxFailedAttempts = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);
    private const string TurnstileActionLogin = "rates-login";

    private readonly IAuthRepository _authRepo;
    private readonly TotpService _totpService;
    private readonly IRevocationEpochTracker _epochTracker;
    private readonly IIpBanService _ipBanService;
    private readonly ICloudflareTurnstileVerifier _turnstileVerifier;
    private readonly LiveDisplayOptions _options;
    private readonly IHostEnvironment _environment;
    private readonly TimeProvider _timeProvider;

    public AuthController(
        IAuthRepository authRepo,
        TotpService totpService,
        IRevocationEpochTracker epochTracker,
        IIpBanService ipBanService,
        ICloudflareTurnstileVerifier turnstileVerifier,
        IOptions<LiveDisplayOptions> options,
        IHostEnvironment environment,
        TimeProvider? timeProvider = null)
    {
        _authRepo = authRepo ?? throw new ArgumentNullException(nameof(authRepo));
        _totpService = totpService ?? throw new ArgumentNullException(nameof(totpService));
        _epochTracker = epochTracker ?? throw new ArgumentNullException(nameof(epochTracker));
        _ipBanService = ipBanService ?? throw new ArgumentNullException(nameof(ipBanService));
        _turnstileVerifier = turnstileVerifier ?? throw new ArgumentNullException(nameof(turnstileVerifier));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    [HttpPost("login")]
    [EnableRateLimiting("LiveDisplayPolicy")]
    public async Task<IActionResult> Login([FromBody] LoginRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";

        if (request is null || string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrEmpty(request.Password))
        {
            return BadRequest(new { ok = false, error = "Username and password are required." });
        }

        var username = request.Username.Trim();
        var ip = AuthCookieHelper.GetClientIp(HttpContext);

        var ban = await _ipBanService.GetStatusAsync(ip, cancellationToken);
        if (ban.IsBanned)
        {
            var retrySeconds = Math.Max(1, (int)(ban.RetryAfter?.TotalSeconds ?? 60));
            Response.Headers.RetryAfter = retrySeconds.ToString(CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                ok = false,
                code = "ip_banned",
                retryAfterSeconds = retrySeconds,
                error = $"Too many failed attempts from this network. Try again in {Math.Max(1, (int)Math.Ceiling(retrySeconds / 60.0))} minute(s)."
            });
        }

        if (!await _turnstileVerifier.VerifyAsync(request.TurnstileToken, ip, TurnstileActionLogin, cancellationToken))
        {
            await _ipBanService.RecordFailedAttemptAsync(ip, "turnstile_failed", cancellationToken);
            await _authRepo.WriteAuditAsync(null, username, "LOGIN_FAILED", "USER", username, null, "{\"reason\":\"turnstile_failed\"}", ip, null, cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                ok = false,
                code = "turnstile_failed",
                error = "Security verification failed. Please try again."
            });
        }

        var user = await _authRepo.GetUserByUsernameAsync(username, cancellationToken);
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;

        if (user is null || user.Status != 1)
        {
            await _ipBanService.RecordFailedAttemptAsync(ip, "unknown_or_disabled", cancellationToken);
            await _authRepo.WriteAuditAsync(null, username, "LOGIN_FAILED", "USER", username, null, "{\"reason\":\"unknown_or_disabled\"}", ip, null, cancellationToken);
            return Unauthorized(new { ok = false, error = "Invalid username or password." });
        }

        if (user.LockoutEndUtc.HasValue && user.LockoutEndUtc.Value > nowUtc)
        {
            var retryMinutes = Math.Max(1, (int)Math.Ceiling((user.LockoutEndUtc.Value - nowUtc).TotalMinutes));
            return StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                ok = false,
                error = $"Account temporarily locked due to repeated failed attempts. Try again in {retryMinutes} minute(s)."
            });
        }

        if (!PasswordHasher.Verify(request.Password, user.PasswordHashV2))
        {
            var nextFailed = user.FailedLoginCount + 1;
            DateTime? lockoutUntil = nextFailed >= MaxFailedAttempts ? nowUtc.Add(LockoutDuration) : null;
            await _authRepo.RecordLoginFailureAsync(user.LoginGuid, nextFailed, lockoutUntil, cancellationToken);
            await _ipBanService.RecordFailedAttemptAsync(ip, "bad_password", cancellationToken);
            await _authRepo.WriteAuditAsync(user.LoginGuid, user.Username, "LOGIN_FAILED", "USER", user.LoginGuid.ToString(), null, "{\"reason\":\"bad_password\"}", ip, null, cancellationToken);
            return Unauthorized(new { ok = false, error = "Invalid username or password." });
        }

        if (user.TotpEnabled)
        {
            var secret = _totpService.UnprotectSecret(user.TotpSecretEnc);
            if (secret is null || !TotpService.VerifyCode(secret, request.TotpCode, _timeProvider.GetUtcNow()))
            {
                if (string.IsNullOrWhiteSpace(request.TotpCode))
                {
                    return Unauthorized(new { ok = false, totpRequired = true, error = "Enter your 6-digit authenticator code." });
                }

                await _ipBanService.RecordFailedAttemptAsync(ip, "bad_totp", cancellationToken);
                await _authRepo.WriteAuditAsync(user.LoginGuid, user.Username, "LOGIN_FAILED", "USER", user.LoginGuid.ToString(), null, "{\"reason\":\"bad_totp\"}", ip, null, cancellationToken);
                return Unauthorized(new { ok = false, totpRequired = true, error = "Invalid authenticator code." });
            }
        }

        await _authRepo.ResetLoginFailuresAndTouchAsync(user.LoginGuid, cancellationToken);
        await _ipBanService.ClearFailuresAsync(ip, cancellationToken);

        var sessionToken = PasswordHasher.GenerateOpaqueToken(32);
        var tokenHash = PasswordHasher.HashOpaqueToken(sessionToken);
        var csrfToken = PasswordHasher.GenerateOpaqueToken(24);

        var idleHours = Math.Clamp(_options.SessionIdleHours, 1, 24);
        var absHours = Math.Clamp(_options.SessionAbsoluteHours, idleHours, 72);
        var expiresAtUtc = nowUtc.AddHours(idleHours);
        var absExpiresAtUtc = nowUtc.AddHours(absHours);

        var userAgent = FormatSessionAgent(Request);
        var sessionLimit = await _authRepo.GetUserSessionLimitAsync(user.LoginGuid, cancellationToken);
        if (sessionLimit.MaxSessions > 0)
        {
            var activeSessions = await _authRepo.GetActiveUserSessionsAsync(user.LoginGuid, cancellationToken);
            if (activeSessions.Count >= sessionLimit.MaxSessions)
            {
                if (string.Equals(sessionLimit.Policy, "block_new", StringComparison.OrdinalIgnoreCase))
                {
                    await _authRepo.WriteAuditAsync(user.LoginGuid, user.Username, "SESSION_LIMIT_EXCEEDED", "USER", user.LoginGuid.ToString(), null, $"{{\"action\":\"BLOCK_NEW\",\"limit\":{sessionLimit.MaxSessions},\"active\":{activeSessions.Count}}}", ip, null, cancellationToken);
                    return StatusCode(StatusCodes.Status429TooManyRequests, new
                    {
                        ok = false,
                        error = $"Maximum concurrent sessions ({sessionLimit.MaxSessions}) reached. Sign out from another device or contact an administrator."
                    });
                }

                var (evicted, epoch) = await _authRepo.EvictOldestUserSessionsAsync(user.LoginGuid, sessionLimit.MaxSessions - 1, cancellationToken);
                if (evicted.Count > 0)
                {
                    _epochTracker.NotifyLocalBump(epoch);
                    var evictedJson = System.Text.Json.JsonSerializer.Serialize(new { action = "EVICT_OLDEST", limit = sessionLimit.MaxSessions, evicted });
                    await _authRepo.WriteAuditAsync(user.LoginGuid, user.Username, "SESSION_LIMIT_EXCEEDED", "USER", user.LoginGuid.ToString(), null, evictedJson, ip, null, cancellationToken);
                }
            }
        }

        var sessionId = await _authRepo.CreateSessionAsync(
            user.LoginGuid,
            tokenHash,
            csrfToken,
            user.SecurityStamp,
            expiresAtUtc,
            absExpiresAtUtc,
            ip,
            userAgent,
            cancellationToken);

        var cookieName = AuthCookieHelper.GetSessionCookieName(HttpContext, _environment);
        Response.Cookies.Append(
            cookieName,
            sessionToken,
            AuthCookieHelper.BuildAuthCookieOptions(HttpContext, _environment, new DateTimeOffset(expiresAtUtc, TimeSpan.Zero)));

        await _authRepo.WriteAuditAsync(user.LoginGuid, user.Username, "LOGIN_SUCCESS", "SESSION", sessionId.ToString(), null, null, ip, null, cancellationToken);

        var totpEnrollmentRequired = !user.TotpEnabled &&
            (user.Roles.Contains(RoleNames.SuperAdmin) || user.Roles.Contains(RoleNames.Admin));
        var primaryCompany = await TryGetPrimaryCompanyAsync(cancellationToken);
        var softwareBrand = await TryGetSoftwareBrandAsync(cancellationToken);
        var devicePairingEnabled = primaryCompany?.AllowDevicePairing ?? await _authRepo.IsDevicePairingEnabledAsync(cancellationToken);
        var companyInfo = primaryCompany is null ? null : new { name = primaryCompany.Name, logoUrl = primaryCompany.LogoUrl };

        return Ok(new
        {
            ok = true,
            devicePairingEnabled,
            company = companyInfo,
            software = new { name = softwareBrand.Name, subtitle = softwareBrand.Subtitle, maker = softwareBrand.Maker, creditText = softwareBrand.CreditText, logoUrl = softwareBrand.LogoUrl },
            csrfToken,
            passwordChangeRequired = user.PasswordChangeRequired,
            totpEnabled = user.TotpEnabled,
            totpEnrollmentRequired,
            capabilities = new
            {
                adminAccessReadOnly = _options.AdminAccessReadOnly && (user.Roles.Contains(RoleNames.SuperAdmin)),
                permanentUserDeletion = _options.AllowPermanentUserDeletion && user.Roles.Contains(RoleNames.SuperAdmin),
                devicePairingEnabled
            },
            principal = new
            {
                isDevice = false,
                loginGuid = user.LoginGuid,
                username = user.Username,
                displayName = user.DisplayName,
                roles = user.Roles.OrderBy(r => r).ToArray(),
                grants = user.Grants,
                scopes = user.Scopes,
                hasGlobalScope = user.HasGlobalScope,
                allowedZoneIds = user.AllowedZoneIds.OrderBy(z => z).ToArray(),
                allowedLocationIds = user.AllowedLocationIds.OrderBy(l => l).ToArray()
            }
        });
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var token = AuthCookieHelper.ReadSessionToken(HttpContext);
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);

        if (principal is { IsDevice: true, DeviceId: Guid deviceId })
        {
            // Only a deliberate same-origin TV action may end the device pairing.
            if (Request.Headers["X-CSRF-Token"].ToString() != "sign-out-tv")
                return StatusCode(403);
            var (_, newEpoch) = await _authRepo.RevokeDeviceAsync(deviceId, null, "TV sign-out",
                AuthCookieHelper.GetClientIp(HttpContext), cancellationToken);
            _epochTracker.NotifyLocalBump(newEpoch);
            var clear = AuthCookieHelper.BuildClearCookieOptions(HttpContext, _environment);
            Response.Cookies.Delete(AuthCookieHelper.DeviceCookieProd, clear);
            Response.Cookies.Delete(AuthCookieHelper.DeviceCookieDev, clear);
        }

        if (!string.IsNullOrWhiteSpace(token))
        {
            await _authRepo.RevokeSessionAsync(PasswordHasher.HashOpaqueToken(token), cancellationToken);
            var epoch = await _authRepo.GetRevocationEpochAsync(cancellationToken);
            _epochTracker.NotifyLocalBump(epoch);
        }

        if (principal is not null && !principal.IsDevice)
        {
            await _authRepo.WriteAuditAsync(principal.LoginGuid, principal.Username, "LOGOUT", "SESSION", (principal.SessionId ?? Guid.Empty).ToString(), null, null, AuthCookieHelper.GetClientIp(HttpContext), null, cancellationToken);
        }

        Response.Cookies.Delete(AuthCookieHelper.SessionCookieProd, AuthCookieHelper.BuildClearCookieOptions(HttpContext, _environment));
        Response.Cookies.Delete(AuthCookieHelper.SessionCookieDev, AuthCookieHelper.BuildClearCookieOptions(HttpContext, _environment));

        return Ok(new { ok = true });
    }

    private async Task<CompanySummary?> TryGetPrimaryCompanyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var companies = await _authRepo.GetCompaniesAsync(cancellationToken);
            return companies.FirstOrDefault();
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private async Task<(string Name, string Subtitle, string Maker, string CreditText, string? LogoUrl)> TryGetSoftwareBrandAsync(CancellationToken cancellationToken)
    {
        const string defaultName = "eZForex";
        const string defaultSubtitle = "Rates";
        const string defaultMaker = "PPS";
        const string defaultCredit = "Powered by Professional's Pak Soft";
        try
        {
            var settings = await _authRepo.GetEffectiveDisplaySettingsAsync(null, null, cancellationToken);
            if (settings is null || string.IsNullOrWhiteSpace(settings.ConfigJson))
            {
                return (defaultName, defaultSubtitle, defaultMaker, defaultCredit, null);
            }

            if (System.Text.Json.Nodes.JsonNode.Parse(settings.ConfigJson) is not System.Text.Json.Nodes.JsonObject obj)
            {
                return (defaultName, defaultSubtitle, defaultMaker, defaultCredit, null);
            }

            var rawName = obj["softwareName"]?.GetValue<string>()?.Trim();
            var subtitle = obj["softwareSubtitle"] is System.Text.Json.Nodes.JsonValue sv && sv.TryGetValue<string>(out var rawSub)
                ? rawSub.Trim()
                : defaultSubtitle;
            var rawMaker = obj["softwareMaker"]?.GetValue<string>()?.Trim();
            var rawCredit = obj["footerCreditText"]?.GetValue<string>()?.Trim();
            var rawLogo = obj["softwareLogoUrl"]?.GetValue<string>()?.Trim();
            var name = !string.IsNullOrWhiteSpace(rawName) ? rawName : defaultName;
            var maker = !string.IsNullOrWhiteSpace(rawMaker) ? rawMaker : defaultMaker;
            var credit = !string.IsNullOrWhiteSpace(rawCredit) ? rawCredit : defaultCredit;
            var logo = !string.IsNullOrWhiteSpace(rawLogo) ? rawLogo : null;
            return (name, subtitle, maker, credit, logo);
        }
        catch
        {
            return (defaultName, defaultSubtitle, defaultMaker, defaultCredit, null);
        }
    }

    [HttpGet("me")]
    public async Task<IActionResult> GetMe(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var primaryCompany = await TryGetPrimaryCompanyAsync(cancellationToken);
        var softwareBrand = await TryGetSoftwareBrandAsync(cancellationToken);
        var devicePairingEnabled = primaryCompany?.AllowDevicePairing ?? await _authRepo.IsDevicePairingEnabledAsync(cancellationToken);
        var companyInfo = primaryCompany is null ? null : new { name = primaryCompany.Name, logoUrl = primaryCompany.LogoUrl };
        var softwareInfo = new { name = softwareBrand.Name, subtitle = softwareBrand.Subtitle, maker = softwareBrand.Maker, creditText = softwareBrand.CreditText, logoUrl = softwareBrand.LogoUrl };
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null)
        {
            return Unauthorized(new
            {
                ok = false,
                error = "Not authenticated.",
                authRequired = _options.IsAuthRequired(_timeProvider.GetUtcNow().UtcDateTime),
                devicePairingEnabled,
                company = companyInfo,
                software = softwareInfo
            });
        }

        var totpEnrollmentRequired = !principal.IsDevice && !principal.TotpEnabled &&
            principal.IsInRole(RoleNames.SuperAdmin, RoleNames.Admin);

        return Ok(new
        {
            ok = true,
            authRequired = _options.IsAuthRequired(_timeProvider.GetUtcNow().UtcDateTime),
            devicePairingEnabled,
            company = companyInfo,
            software = softwareInfo,
            csrfToken = principal.CsrfToken,
            passwordChangeRequired = !principal.IsDevice && principal.PasswordChangeRequired,
            totpEnabled = principal.TotpEnabled,
            totpEnrollmentRequired,
            capabilities = new
            {
                adminAccessReadOnly = !principal.IsDevice && _options.AdminAccessReadOnly && principal.IsInRole(RoleNames.SuperAdmin),
                permanentUserDeletion = !principal.IsDevice && _options.AllowPermanentUserDeletion && principal.IsInRole(RoleNames.SuperAdmin),
                devicePairingEnabled
            },
            principal = new
            {
                isDevice = principal.IsDevice,
                loginGuid = principal.LoginGuid,
                username = principal.Username,
                displayName = principal.DisplayName,
                deviceId = principal.DeviceId,
                deviceName = principal.DeviceName,
                deviceLocationId = principal.DeviceLocationId,
                deviceZoneId = principal.DeviceZoneId,
                assignedLocationName = string.IsNullOrWhiteSpace(principal.AssignedLocationName)
                    ? null
                    : principal.AssignedLocationName.Trim(),
                roles = principal.Roles.OrderBy(r => r).ToArray(),
                grants = principal.Grants,
                scopes = principal.Scopes,
                hasGlobalScope = principal.HasGlobalScope,
                allowedZoneIds = principal.AllowedZoneIds.OrderBy(z => z).ToArray(),
                allowedLocationIds = principal.AllowedLocationIds.OrderBy(l => l).ToArray()
            }
        });
    }

    [HttpPost("totp/setup")]
    public async Task<IActionResult> SetupTotp(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice || !principal.LoginGuid.HasValue)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }

        var secret = _totpService.GenerateBase32Secret();
        var protectedSecret = _totpService.ProtectSecret(secret);
        await _authRepo.SavePendingTotpSecretAsync(principal.LoginGuid.Value, protectedSecret, cancellationToken);

        var softwareBrand = await TryGetSoftwareBrandAsync(cancellationToken);
        var issuer = $"{softwareBrand.Name} (PCE)";
        var otpAuthUri = TotpService.BuildOtpAuthUri(issuer, principal.Username ?? "user", secret);
        return Ok(new { ok = true, secret, otpAuthUri });
    }

    [HttpPost("totp/confirm")]
    public async Task<IActionResult> ConfirmTotp([FromBody] ConfirmTotpRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice || !principal.LoginGuid.HasValue)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }

        var user = await _authRepo.GetUserByIdAsync(principal.LoginGuid.Value, cancellationToken);
        if (user is null)
        {
            return Unauthorized(new { ok = false, error = "User not found." });
        }

        var pending = await _authRepo.GetPendingAsync(user.LoginGuid,cancellationToken);
        if(pending is null)return BadRequest(new {error="Start authenticator setup again."});
        var secret = _totpService.UnprotectSecret(pending);
        if (secret is null || !TotpService.VerifyCode(secret, request?.Code, _timeProvider.GetUtcNow()))
        {
            return BadRequest(new { ok = false, error = "Invalid 6-digit authenticator code." });
        }

        if (!await _authRepo.ConfirmPendingAsync(user.LoginGuid,pending,cancellationToken)) return Conflict();
        await _authRepo.WriteAuditAsync(user.LoginGuid, user.Username, "TOTP_ENABLED", "USER", user.LoginGuid.ToString(), null, null, AuthCookieHelper.GetClientIp(HttpContext), null, cancellationToken);

        return Ok(new { ok = true, totpEnabled = true });
    }

    [HttpGet("sessions")]
    public async Task<IActionResult> ListSessions(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice || !principal.LoginGuid.HasValue)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }

        var rows = await _authRepo.GetActiveUserSessionsAsync(principal.LoginGuid.Value, cancellationToken);
        var sessions = rows.Select(s =>
        {
            var (loc, ua) = SplitSessionAgent(s.UserAgent);
            return new
            {
                sessionId = s.SessionId,
                isCurrent = principal.SessionId == s.SessionId,
                ipAddress = s.IpAddress,
                location = loc,
                userAgent = ua,
                createdAtUtc = s.CreatedAtUtc,
                lastSeenAtUtc = s.LastSeenAtUtc,
                expiresAtUtc = s.ExpiresAtUtc
            };
        });
        return Ok(new { ok = true, sessions });
    }

    [HttpDelete("sessions/{sessionId:guid}")]
    public async Task<IActionResult> RevokeSingleSession(Guid sessionId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice || !principal.LoginGuid.HasValue)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }

        var (revoked, epoch) = await _authRepo.RevokeUserSessionByIdAsync(principal.LoginGuid.Value, sessionId, cancellationToken);
        if (!revoked)
        {
            return NotFound(new { ok = false, error = "Session not found or already signed out." });
        }

        _epochTracker.NotifyLocalBump(epoch);
        await _authRepo.WriteAuditAsync(principal.LoginGuid, principal.Username, "SESSION_REVOKED", "SESSION", sessionId.ToString(), null, null, AuthCookieHelper.GetClientIp(HttpContext), null, cancellationToken);
        return Ok(new { ok = true, signedOutCurrent = principal.SessionId == sessionId });
    }

    [HttpPost("sessions/revoke-others")]
    public async Task<IActionResult> RevokeOtherSessions(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice || !principal.LoginGuid.HasValue || !principal.SessionId.HasValue)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }

        var (revokedCount, epoch) = await _authRepo.RevokeOtherUserSessionsAsync(principal.LoginGuid.Value, principal.SessionId.Value, cancellationToken);
        if (revokedCount > 0)
        {
            _epochTracker.NotifyLocalBump(epoch);
        }
        await _authRepo.WriteAuditAsync(principal.LoginGuid, principal.Username, "SESSIONS_REVOKED_OTHERS", "USER", principal.LoginGuid.Value.ToString(), null, $"{{\"count\":{revokedCount}}}", AuthCookieHelper.GetClientIp(HttpContext), null, cancellationToken);
        return Ok(new { ok = true, revokedCount });
    }

    [HttpPost("totp/disable")]
    [EnableRateLimiting("LiveDisplayPolicy")]
    public async Task<IActionResult> DisableTotp([FromBody] DisableTotpRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice || !principal.LoginGuid.HasValue)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }

        if (request is null || string.IsNullOrEmpty(request.CurrentPassword))
        {
            return BadRequest(new { ok = false, error = "Current password is required." });
        }

        var user = await _authRepo.GetUserByIdAsync(principal.LoginGuid.Value, cancellationToken);
        if (user is null || !PasswordHasher.Verify(request.CurrentPassword, user.PasswordHashV2))
        {
            return Unauthorized(new { ok = false, error = "Current password is incorrect." });
        }

        if (!user.TotpEnabled)
        {
            return Ok(new { ok = true, totpEnabled = false, totpEnrollmentRequired = user.Roles.Contains(RoleNames.SuperAdmin) || user.Roles.Contains(RoleNames.Admin) });
        }

        var secret = _totpService.UnprotectSecret(user.TotpSecretEnc);
        if (secret is null || !TotpService.VerifyCode(secret, request.Code, _timeProvider.GetUtcNow()))
        {
            return BadRequest(new { ok = false, error = "Invalid 6-digit authenticator code." });
        }

        var epoch = await _authRepo.DisableTotpAsync(user.LoginGuid, cancellationToken);
        _epochTracker.NotifyLocalBump(epoch);

        var refreshed = await _authRepo.GetUserByIdAsync(user.LoginGuid, cancellationToken);
        if (refreshed is not null)
        {
            var newToken = PasswordHasher.GenerateOpaqueToken(32);
            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            var expiresAtUtc = nowUtc.AddHours(Math.Clamp(_options.SessionIdleHours, 1, 24));
            await _authRepo.CreateSessionAsync(
                refreshed.LoginGuid,
                PasswordHasher.HashOpaqueToken(newToken),
                principal.CsrfToken ?? PasswordHasher.GenerateOpaqueToken(24),
                refreshed.SecurityStamp,
                expiresAtUtc,
                nowUtc.AddHours(Math.Clamp(_options.SessionAbsoluteHours, 1, 72)),
                AuthCookieHelper.GetClientIp(HttpContext),
                FormatSessionAgent(Request),
                cancellationToken);

            Response.Cookies.Append(
                AuthCookieHelper.GetSessionCookieName(HttpContext, _environment),
                newToken,
                AuthCookieHelper.BuildAuthCookieOptions(HttpContext, _environment, new DateTimeOffset(expiresAtUtc, TimeSpan.Zero)));
        }

        await _authRepo.WriteAuditAsync(user.LoginGuid, user.Username, "TOTP_DISABLED", "USER", user.LoginGuid.ToString(), null, null, AuthCookieHelper.GetClientIp(HttpContext), null, cancellationToken);
        var totpEnrollmentRequired = user.Roles.Contains(RoleNames.SuperAdmin) || user.Roles.Contains(RoleNames.Admin);
        return Ok(new { ok = true, totpEnabled = false, totpEnrollmentRequired });
    }

    [HttpPost("password")]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice || !principal.LoginGuid.HasValue)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }

        if (request is null || string.IsNullOrEmpty(request.CurrentPassword) || string.IsNullOrEmpty(request.NewPassword))
        {
            return BadRequest(new { ok = false, error = "Current and new passwords are required." });
        }

        if (request.NewPassword.Length < 10)
        {
            return BadRequest(new { ok = false, error = "New password must be at least 10 characters long." });
        }

        var user = await _authRepo.GetUserByIdAsync(principal.LoginGuid.Value, cancellationToken);
        if (user is null || !PasswordHasher.Verify(request.CurrentPassword, user.PasswordHashV2))
        {
            return Unauthorized(new { ok = false, error = "Current password is incorrect." });
        }

        if (user.CannotChangePassword)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { ok = false, code = "PASSWORD_CHANGE_NOT_ALLOWED", error = "Your account is not allowed to change its password. Contact an administrator." });
        }

        if (string.Equals(request.CurrentPassword, request.NewPassword, StringComparison.Ordinal))
        {
            return BadRequest(new { ok = false, error = "New password must be different from the current password." });
        }

        var newHash = PasswordHasher.Hash(request.NewPassword);
        await _authRepo.UpdatePasswordHashAsync(user.LoginGuid, newHash, rotateSecurityStamp: true, cancellationToken);
        var updatedUser = await _authRepo.GetUserByIdAsync(user.LoginGuid, cancellationToken);
        if (updatedUser is not null)
        {
            var newToken = PasswordHasher.GenerateOpaqueToken(32);
            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            var expiresAtUtc = nowUtc.AddHours(Math.Clamp(_options.SessionIdleHours, 1, 24));
            await _authRepo.CreateSessionAsync(
                updatedUser.LoginGuid,
                PasswordHasher.HashOpaqueToken(newToken),
                principal.CsrfToken ?? PasswordHasher.GenerateOpaqueToken(24),
                updatedUser.SecurityStamp,
                expiresAtUtc,
                nowUtc.AddHours(Math.Clamp(_options.SessionAbsoluteHours, 1, 72)),
                AuthCookieHelper.GetClientIp(HttpContext),
                FormatSessionAgent(Request),
                cancellationToken);

            Response.Cookies.Append(
                AuthCookieHelper.GetSessionCookieName(HttpContext, _environment),
                newToken,
                AuthCookieHelper.BuildAuthCookieOptions(HttpContext, _environment, new DateTimeOffset(expiresAtUtc, TimeSpan.Zero)));
        }

        await _authRepo.WriteAuditAsync(user.LoginGuid, user.Username, "PASSWORD_CHANGED", "USER", user.LoginGuid.ToString(), null, null, AuthCookieHelper.GetClientIp(HttpContext), null, cancellationToken);
        var epoch = await _authRepo.GetRevocationEpochAsync(cancellationToken);
        _epochTracker.NotifyLocalBump(epoch);

        return Ok(new { ok = true, message = "Password updated and other sessions revoked." });
    }

    private static string? FormatSessionAgent(HttpRequest request)
    {
        var ua = request.Headers.UserAgent.FirstOrDefault()?.Trim() ?? string.Empty;
        var geo = request.Headers["X-Client-Geo"].FirstOrDefault()?.Trim() ?? string.Empty;
        var combined = string.IsNullOrEmpty(geo) ? ua : string.IsNullOrEmpty(ua) ? geo : $"{geo} || {ua}";
        if (string.IsNullOrEmpty(combined)) return null;
        return combined.Length > 256 ? combined[..256] : combined;
    }

    private static (string? Location, string? UserAgent) SplitSessionAgent(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (null, null);
        var idx = raw.IndexOf(" || ", StringComparison.Ordinal);
        if (idx >= 0)
        {
            var loc = raw[..idx].Trim();
            var ua = raw[(idx + 4)..].Trim();
            return (string.IsNullOrEmpty(loc) ? null : loc, string.IsNullOrEmpty(ua) ? null : ua);
        }
        return (null, raw.Trim());
    }
}

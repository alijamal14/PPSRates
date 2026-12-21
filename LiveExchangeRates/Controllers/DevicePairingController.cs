using LiveExchangeRates.Models.Auth;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Controllers;

[ApiController]
[Route("api/v1/devices")]
[Produces("application/json")]
public sealed class DevicePairingController : ControllerBase
{
    private const string TurnstileActionPair = "rates-pair";

    private readonly IAuthRepository _authRepo;
    private readonly IRevocationEpochTracker _epochTracker;
    private readonly IIpBanService _ipBanService;
    private readonly ICloudflareTurnstileVerifier _turnstileVerifier;
    private readonly LiveDisplayOptions _options;
    private readonly IHostEnvironment _environment;
    private readonly TimeProvider _timeProvider;

    public DevicePairingController(
        IAuthRepository authRepo,
        IRevocationEpochTracker epochTracker,
        IIpBanService ipBanService,
        ICloudflareTurnstileVerifier turnstileVerifier,
        IOptions<LiveDisplayOptions> options,
        IHostEnvironment environment,
        TimeProvider? timeProvider = null)
    {
        _authRepo = authRepo ?? throw new ArgumentNullException(nameof(authRepo));
        _epochTracker = epochTracker ?? throw new ArgumentNullException(nameof(epochTracker));
        _ipBanService = ipBanService ?? throw new ArgumentNullException(nameof(ipBanService));
        _turnstileVerifier = turnstileVerifier ?? throw new ArgumentNullException(nameof(turnstileVerifier));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private async Task<IActionResult?> PairingDisabledResultAsync(CancellationToken cancellationToken) =>
        await _authRepo.IsDevicePairingEnabledAsync(cancellationToken)
            ? null
            : StatusCode(StatusCodes.Status403Forbidden, new
            {
                ok = false,
                code = "PAIRING_DISABLED",
                error = "Display pairing is disabled in company settings. Sign in with a staff account instead."
            });

    [HttpPost("pair/start")]
    [EnableRateLimiting("LiveDisplayPolicy")]
    public async Task<IActionResult> StartPairing([FromBody] StartPairingRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (await PairingDisabledResultAsync(cancellationToken) is { } disabled)
        {
            return disabled;
        }
        var ip = AuthCookieHelper.GetClientIp(HttpContext);

        var ban = await _ipBanService.GetStatusAsync(ip, cancellationToken);
        if (ban.IsBanned)
        {
            var retrySeconds = Math.Max(1, (int)(ban.RetryAfter?.TotalSeconds ?? 60));
            Response.Headers.RetryAfter = retrySeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                ok = false,
                code = "ip_banned",
                retryAfterSeconds = retrySeconds,
                error = $"Too many failed attempts from this network. Try again in {Math.Max(1, (int)Math.Ceiling(retrySeconds / 60.0))} minute(s)."
            });
        }

        if (!await _turnstileVerifier.VerifyAsync(request?.TurnstileToken, ip, TurnstileActionPair, cancellationToken))
        {
            await _ipBanService.RecordFailedAttemptAsync(ip, "turnstile_failed", cancellationToken);
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                ok = false,
                code = "turnstile_failed",
                error = "Security verification failed. Please try again."
            });
        }

        var expiresAtUtc = _timeProvider.GetUtcNow().UtcDateTime.AddMinutes(10);
        var (pairingId, code, exp) = await _authRepo.StartDevicePairingAsync(
            request?.RequestedName,
            request?.DeviceId,
            expiresAtUtc,
            cancellationToken);

        await _ipBanService.ClearFailuresAsync(ip, cancellationToken);
        return Ok(new { ok = true, pairingId, code, expiresAtUtc = exp });
    }

    public sealed record PollPairingRequest(Guid PairingId);

    [HttpPost("pair/poll")]
    [EnableRateLimiting("LiveDisplayPolicy")]
    public async Task<IActionResult> PollPairing([FromBody] PollPairingRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (await PairingDisabledResultAsync(cancellationToken) is { } disabled)
        {
            return disabled;
        }
        if (request is null || request.PairingId == Guid.Empty)
        {
            return BadRequest(new { ok = false, error = "pairingId is required." });
        }

        var (status, issuedToken, device, expiresAtUtc) = await _authRepo.PollDevicePairingAsync(request.PairingId, cancellationToken);
        if (status == "NOT_FOUND")
        {
            return NotFound(new { ok = false, error = "Pairing request not found." });
        }

        if (status == "CLAIMED" && !string.IsNullOrWhiteSpace(issuedToken) && device is not null)
        {
            var cookieName = AuthCookieHelper.GetDeviceCookieName(HttpContext, _environment);
            Response.Cookies.Append(
                cookieName,
                issuedToken,
                AuthCookieHelper.BuildAuthCookieOptions(HttpContext, _environment, _timeProvider.GetUtcNow().AddYears(1)));
        }

        return Ok(new
        {
            ok = true,
            status,
            expiresAtUtc,
            device = device is null ? null : new
            {
                device.DeviceId,
                device.Name,
                device.LocationId,
                device.ZoneId,
                device.Status
            }
        });
    }

    [HttpGet("pair/pending")]
    public async Task<IActionResult> GetPendingPairings(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }
        if (!principal.Has("devices.pair") && !principal.IsInRole(RoleNames.SuperAdmin))
        {
            return Forbid();
        }

        var pending = await _authRepo.GetPendingPairingsAsync(cancellationToken);
        return Ok(new { ok = true, pairings = pending });
    }

    [HttpPost("pair/{pairingId:guid}/approve")]
    public async Task<IActionResult> ApprovePairing(
        Guid pairingId,
        [FromBody] ApprovePairingRequest? request,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice || !principal.LoginGuid.HasValue)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }

        if (request is null || request.LocationId <= 0 || request.ZoneId <= 0)
        {
            return BadRequest(new { ok = false, error = "LocationId and ZoneId are required." });
        }

        if (!principal.Allows("devices.pair",request.ZoneId,request.LocationId) && !principal.CanManageDeviceLocation(request.LocationId, request.ZoneId))
        {
            return NotFound(new { ok = false, error = "Location or zone not found in your scope." });
        }

        if (await PairingDisabledResultAsync(cancellationToken) is { } disabled)
        {
            return disabled;
        }

        var plainToken = PasswordHasher.GenerateOpaqueToken(32);
        var tokenHash = PasswordHasher.HashOpaqueToken(plainToken);

        var (ok, error, device) = await _authRepo.ApprovePairingAsync(
            pairingId,
            request,
            principal.LoginGuid.Value,
            principal.Username ?? "unknown",
            plainToken,
            tokenHash,
            AuthCookieHelper.GetClientIp(HttpContext),
            cancellationToken);

        if (!ok)
        {
            return BadRequest(new { ok = false, error });
        }

        return Ok(new { ok = true, device });
    }

    [HttpPost("pair/{pairingId:guid}/reject")]
    public async Task<IActionResult> RejectPairing(Guid pairingId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice || !principal.LoginGuid.HasValue)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }
        // A pending request has no branch yet, so this matches who can see the pending list.
        if (!principal.Has("devices.pair") && !principal.IsInRole(RoleNames.SuperAdmin))
        {
            return Forbid();
        }

        var rejected = await _authRepo.RejectPairingAsync(
            pairingId,
            principal.LoginGuid.Value,
            principal.Username ?? "unknown",
            AuthCookieHelper.GetClientIp(HttpContext),
            cancellationToken);

        return rejected
            ? Ok(new { ok = true, pairingId, status = "REJECTED" })
            : NotFound(new { ok = false, error = "Pairing request not found or no longer pending." });
    }

    public record Heartbeat(string Revision, string Version);

    [HttpPost("heartbeat")]
    public async Task<IActionResult> ReportHeartbeat(Heartbeat heartbeat, CancellationToken cancellationToken)
    {
        var p = AuthCookieHelper.GetPrincipal(HttpContext);
        if (p?.IsDevice != true || p.DeviceId is not Guid deviceId) return Unauthorized();
        if (string.IsNullOrWhiteSpace(heartbeat.Revision) || heartbeat.Revision.Length > 48 ||
            string.IsNullOrWhiteSpace(heartbeat.Version) || heartbeat.Version.Length > 80) return BadRequest();
        return await _authRepo.RecordHeartbeatAsync(deviceId, heartbeat.Revision, heartbeat.Version, cancellationToken)
            ? NoContent() : Unauthorized();
    }

    [HttpGet]
    public async Task<IActionResult> GetDevices(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }
        if (!principal.Has("devices.read") && !principal.IsInRole(RoleNames.SuperAdmin))
        {
            return Forbid();
        }

        var all = await _authRepo.GetDevicesAsync(_options.DeviceStaleAlertMinutes, cancellationToken);
        var filtered = principal.IsInRole(RoleNames.SuperAdmin) || principal.HasGlobalScope
            ? all
            : all.Where(d => principal.Allows("devices.read",d.ZoneId,d.LocationId) || principal.CanManageDeviceLocation(d.LocationId, d.ZoneId)).ToArray();

        return Ok(new { ok = true, staleAlertMinutes = _options.DeviceStaleAlertMinutes, devices = filtered });
    }

    [HttpPost("{deviceId:guid}/revoke")]
    public async Task<IActionResult> RevokeDevice(Guid deviceId, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var principal = AuthCookieHelper.GetPrincipal(HttpContext);
        if (principal is null || principal.IsDevice)
        {
            return Unauthorized(new { ok = false, error = "Authentication required." });
        }
        if (!principal.Has("devices.revoke") && !principal.IsInRole(RoleNames.SuperAdmin))
        {
            return Forbid();
        }

        if (!principal.IsInRole(RoleNames.SuperAdmin))
        {
            var devices = await _authRepo.GetDevicesAsync(_options.DeviceStaleAlertMinutes, cancellationToken);
            var target = devices.FirstOrDefault(d => d.DeviceId == deviceId);
            if (target is null || !principal.Allows("devices.revoke",target.ZoneId,target.LocationId) && !principal.CanManageDeviceLocation(target.LocationId, target.ZoneId))
            {
                return NotFound(new { ok = false, error = "Device not found." });
            }
        }

        var (found, newEpoch) = await _authRepo.RevokeDeviceAsync(
            deviceId,
            principal.LoginGuid,
            principal.Username,
            AuthCookieHelper.GetClientIp(HttpContext),
            cancellationToken);

        if (!found)
        {
            return NotFound(new { ok = false, error = "Device not found." });
        }

        _epochTracker.NotifyLocalBump(newEpoch);
        return Ok(new { ok = true, deviceId, status = "REVOKED", revocationEpoch = newEpoch });
    }
}

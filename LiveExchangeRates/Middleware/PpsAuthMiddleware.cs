using System.Security.Cryptography;
using System.Text;
using LiveExchangeRates.Models.Configuration;
using LiveExchangeRates.Repositories.Interfaces;
using LiveExchangeRates.Services.Auth;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Middleware;

/// <summary>
/// Resolves authenticated human sessions (__Host-pps.sid) and paired TV device tokens (__Host-pps.dev)
/// from SQL Server and enforces X-CSRF-Token on state-changing human session requests.
/// </summary>
public sealed class PpsAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IHostEnvironment _environment;
    private readonly LiveDisplayOptions _options;

    public PpsAuthMiddleware(
        RequestDelegate next,
        IHostEnvironment environment,
        IOptions<LiveDisplayOptions> options)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task InvokeAsync(HttpContext context, IServiceProvider services)
    {
        var sessionToken = AuthCookieHelper.ReadSessionToken(context);
        var deviceToken = AuthCookieHelper.ReadDeviceToken(context);
        IAuthRepository? authRepo = null;

        if (!string.IsNullOrWhiteSpace(sessionToken))
        {
            authRepo = services.GetService<IAuthRepository>();
            if (authRepo is not null)
            {
                var tokenHash = PasswordHasher.HashOpaqueToken(sessionToken);
                var nextSliding = DateTime.UtcNow.AddHours(Math.Clamp(_options.SessionIdleHours, 1, 24));
                var validation = await authRepo.ValidateAndTouchSessionAsync(tokenHash, nextSliding, context.RequestAborted);
                if (validation is not null)
                {
                    // Enforce CSRF token on mutating human browser requests
                    if (!IsSafeMethod(context.Request.Method) && !IsCsrfExemptPath(context.Request.Path))
                    {
                        var suppliedCsrf = context.Request.Headers["X-CSRF-Token"].FirstOrDefault()?.Trim() ?? string.Empty;
                        if (string.IsNullOrEmpty(suppliedCsrf) || !FixedTimeEquals(validation.Principal.CsrfToken ?? string.Empty, suppliedCsrf))
                        {
                            context.Response.Headers.CacheControl = "private, no-store";
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            await context.Response.WriteAsJsonAsync(new { ok = false, error = "Invalid or missing X-CSRF-Token." });
                            return;
                        }
                    }

                    // Until the password is changed, only "who am I", "change password" and "log out" work.
                    if (validation.Principal.PasswordChangeRequired && !IsPasswordChangeAllowedPath(context.Request.Path))
                    {
                        context.Response.Headers.CacheControl = "private, no-store";
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await context.Response.WriteAsJsonAsync(new { ok = false, code = "PASSWORD_CHANGE_REQUIRED", passwordChangeRequired = true, error = "You must change your password before continuing." });
                        return;
                    }

                    AuthCookieHelper.SetPrincipal(context, validation.Principal);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(deviceToken))
        {
            authRepo ??= services.GetService<IAuthRepository>();
            if (authRepo is not null)
            {
                var devHash = PasswordHasher.HashOpaqueToken(deviceToken);
                var device = await authRepo.ValidateDeviceTokenAsync(devHash, AuthCookieHelper.GetClientIp(context), context.RequestAborted);
                if (device is not null)
                {
                    var principal = new Models.Auth.PpsPrincipal
                    {
                        IsDevice = true,
                        DeviceId = device.DeviceId,
                        DeviceName = device.Name,
                        DeviceLocationId = device.LocationId,
                        DeviceZoneId = device.ZoneId,
                        AssignedLocationName = device.AssignedLocationName,
                        Roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Models.Auth.RoleNames.DisplayDevice },
                        HasGlobalScope = false,
                        AllowedZoneIds = new HashSet<int> { device.ZoneId },
                        AllowedLocationIds = new HashSet<int> { device.LocationId }
                    };
                    AuthCookieHelper.SetPrincipal(context, principal);
                }
            }
        }

        await _next(context);
    }

    private static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    private static bool IsPasswordChangeAllowedPath(PathString path) =>
        !path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/api/v1/auth/me", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/api/v1/auth/password", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/api/v1/auth/logout", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/api/v1/auth/login", StringComparison.OrdinalIgnoreCase);

    private static bool IsCsrfExemptPath(PathString path) =>
        path.StartsWithSegments("/api/v1/auth/login", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/api/v1/devices/pair/start", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/api/v1/devices/pair/poll", StringComparison.OrdinalIgnoreCase);

    private static bool FixedTimeEquals(string expected, string actual)
    {
        var a = Encoding.UTF8.GetBytes(expected);
        var b = Encoding.UTF8.GetBytes(actual);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}

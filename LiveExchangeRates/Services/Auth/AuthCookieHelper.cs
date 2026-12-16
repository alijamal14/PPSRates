using LiveExchangeRates.Models.Auth;

namespace LiveExchangeRates.Services.Auth;

public static class AuthCookieHelper
{
    public const string SessionCookieProd = "__Host-pps.sid";
    public const string SessionCookieDev = "pps.sid";
    public const string DeviceCookieProd = "__Host-pps.dev";
    public const string DeviceCookieDev = "pps.dev";

    private const string PrincipalItemKey = "__PpsPrincipal";

    public static string GetSessionCookieName(HttpContext context, IHostEnvironment env) =>
        UseHostPrefix(context, env) ? SessionCookieProd : SessionCookieDev;

    public static string GetDeviceCookieName(HttpContext context, IHostEnvironment env) =>
        UseHostPrefix(context, env) ? DeviceCookieProd : DeviceCookieDev;

    public static bool UseHostPrefix(HttpContext context, IHostEnvironment env) =>
        context.Request.IsHttps || !env.IsDevelopment();

    public static string? ReadSessionToken(HttpContext context) =>
        context.Request.Cookies[SessionCookieProd] ?? context.Request.Cookies[SessionCookieDev];

    public static string? ReadDeviceToken(HttpContext context) =>
        context.Request.Cookies[DeviceCookieProd] ?? context.Request.Cookies[DeviceCookieDev];

    public static CookieOptions BuildAuthCookieOptions(HttpContext context, IHostEnvironment env, DateTimeOffset expiresAt)
    {
        var secure = UseHostPrefix(context, env);
        return new CookieOptions
        {
            HttpOnly = true,
            Secure = secure,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            Expires = expiresAt,
            IsEssential = true
        };
    }

    public static CookieOptions BuildClearCookieOptions(HttpContext context, IHostEnvironment env) =>
        new()
        {
            HttpOnly = true,
            Secure = UseHostPrefix(context, env),
            SameSite = SameSiteMode.Strict,
            Path = "/",
            Expires = DateTimeOffset.UnixEpoch,
            IsEssential = true
        };

    public static void SetPrincipal(HttpContext context, PpsPrincipal principal) =>
        context.Items[PrincipalItemKey] = principal;

    public static PpsPrincipal? GetPrincipal(HttpContext context) =>
        context.Items.TryGetValue(PrincipalItemKey, out var value) ? value as PpsPrincipal : null;

    public static string GetClientIp(HttpContext context)
    {
        var cfIp = context.Request.Headers["CF-Connecting-IP"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(cfIp)) return cfIp.Trim();
        return context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    public static string FormatRowVersionETag(byte[] rowVersion) =>
        $"\"rv-{Convert.ToBase64String(rowVersion)}\"";

    public static bool TryParseIfMatchRowVersion(HttpContext context, out byte[]? rowVersion)
    {
        rowVersion = null;
        var raw = context.Request.Headers.IfMatch.FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return true; // optional header when not supplied
        if (raw == "*") return true;

        if (raw.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            raw = raw[2..].Trim();
        }
        raw = raw.Trim('"');
        if (raw.StartsWith("rv-", StringComparison.Ordinal))
        {
            raw = raw[3..];
        }

        try
        {
            rowVersion = Convert.FromBase64String(raw);
            return rowVersion.Length == 8;
        }
        catch (FormatException)
        {
            rowVersion = null;
            return false;
        }
    }
}

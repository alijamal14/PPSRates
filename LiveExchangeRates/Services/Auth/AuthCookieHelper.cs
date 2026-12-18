using System.Net;
using LiveExchangeRates.Models.Auth;
using Microsoft.Extensions.Primitives;

namespace LiveExchangeRates.Services.Auth;

public enum PreconditionStatus
{
    Missing,
    Valid,
    Malformed
}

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
        // Pages Worker → live-rates sets X-Forwarded-For to the browser IP.
        // UseForwardedHeaders (trusted loopback / cloudflared) applies that to RemoteIpAddress.
        // Do NOT prefer CF-Connecting-IP first: on the tunnel origin that header is the
        // Worker/edge address, which would collapse every client into one ban bucket.
        var remote = context.Connection.RemoteIpAddress;
        if (remote is not null && !IPAddress.IsLoopback(remote))
            return NormalizeIp(remote);

        var forwarded = context.Request.Headers["X-Forwarded-For"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(forwarded))
        {
            var first = forwarded.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first))
                return first;
        }

        var cfIp = context.Request.Headers["CF-Connecting-IP"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(cfIp))
            return cfIp.Trim();

        return remote is null ? "unknown" : NormalizeIp(remote);
    }

    private static string NormalizeIp(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();

    public static string FormatRowVersionETag(byte[] rowVersion) =>
        $"\"rv-{Convert.ToBase64String(rowVersion)}\"";

    public static string FormatStrongETag(string prefix, string token) =>
        $"\"{prefix}{token}\"";

    public static string FormatRoleRevisionETag(byte[] revision) =>
        $"\"role-{Convert.ToBase64String(revision)}\"";

    public static PreconditionStatus TryParseStrongIfMatch(HttpContext context, string requiredPrefix, out string? token)
    {
        token = null;
        if (!context.Request.Headers.TryGetValue("If-Match", out var values) || StringValues.IsNullOrEmpty(values))
        {
            return PreconditionStatus.Missing;
        }

        if (values.Count != 1)
        {
            return PreconditionStatus.Malformed;
        }

        var raw = values[0]?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(raw))
        {
            return PreconditionStatus.Missing;
        }

        if (raw == "*" || raw.Contains(',') || raw.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            return PreconditionStatus.Malformed;
        }

        if (raw.Length < 3 || raw[0] != '"' || raw[^1] != '"')
        {
            return PreconditionStatus.Malformed;
        }

        var inner = raw[1..^1];
        if (inner.Contains('"') || !inner.StartsWith(requiredPrefix, StringComparison.Ordinal))
        {
            return PreconditionStatus.Malformed;
        }

        var body = inner[requiredPrefix.Length..];
        if (string.IsNullOrEmpty(body) || !IsSafeETagBody(body))
        {
            return PreconditionStatus.Malformed;
        }

        token = body;
        return PreconditionStatus.Valid;
    }

    public static PreconditionStatus TryParseRoleRevisionIfMatch(HttpContext context, out byte[]? revision)
    {
        revision = null;
        var status = TryParseStrongIfMatch(context, "role-", out var body);
        if (status != PreconditionStatus.Valid || body is null)
        {
            return status;
        }

        try
        {
            var bytes = Convert.FromBase64String(body);
            if (bytes.Length != 8)
            {
                return PreconditionStatus.Malformed;
            }

            revision = bytes;
            return PreconditionStatus.Valid;
        }
        catch (FormatException)
        {
            return PreconditionStatus.Malformed;
        }
    }

    public static bool TryParseIfMatchRowVersion(HttpContext context, out byte[]? rowVersion)
    {
        rowVersion = null;
        if (!context.Request.Headers.TryGetValue("If-Match", out var values) || StringValues.IsNullOrEmpty(values))
        {
            return true; // absent header; controllers enforce 428 where required
        }

        var status = TryParseStrongIfMatch(context, "rv-", out var body);
        if (status == PreconditionStatus.Missing)
        {
            return true;
        }

        if (status != PreconditionStatus.Valid || body is null)
        {
            return false;
        }

        try
        {
            rowVersion = Convert.FromBase64String(body);
            return rowVersion.Length == 8;
        }
        catch (FormatException)
        {
            rowVersion = null;
            return false;
        }
    }

    private static bool IsSafeETagBody(string body)
    {
        foreach (var ch in body)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '+' or '/' or '=' or '_' or '-'))
            {
                return false;
            }
        }
        return true;
    }
}

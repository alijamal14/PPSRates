using System.Security.Cryptography;
using System.Text;
using LiveExchangeRates.Models.Configuration;
using Microsoft.Extensions.Options;

namespace LiveExchangeRates.Services.Auth;

/// <summary>
/// RFC 6238 TOTP generator/verifier plus AES-256-GCM at-rest secret protection.
/// </summary>
public sealed class TotpService
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private readonly byte[] _encryptionKey;

    public TotpService(IOptions<LiveDisplayOptions> options)
    {
        var opts = options?.Value ?? throw new ArgumentNullException(nameof(options));
        var rawSecret = !string.IsNullOrWhiteSpace(opts.TotpEncryptionKey)
            ? opts.TotpEncryptionKey.Trim()
            : (!string.IsNullOrWhiteSpace(opts.ZoneSettingsAdminKey)
                ? opts.ZoneSettingsAdminKey.Trim()
                : "dev-local-totp-key-only");

        _encryptionKey = SHA256.HashData(Encoding.UTF8.GetBytes($"pps-totp-v1:{rawSecret}"));
    }

    public string GenerateBase32Secret(int numBytes = 20)
    {
        var raw = RandomNumberGenerator.GetBytes(numBytes);
        return Base32Encode(raw);
    }

    public string ProtectSecret(string base32Secret)
    {
        var plain = Encoding.UTF8.GetBytes(base32Secret);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(_encryptionKey, 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        return $"gcm1${Convert.ToBase64String(nonce)}${Convert.ToBase64String(tag)}${Convert.ToBase64String(cipher)}";
    }

    public string? UnprotectSecret(string? protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue)) return null;
        var parts = protectedValue.Split('$', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4 || !string.Equals(parts[0], "gcm1", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var nonce = Convert.FromBase64String(parts[1]);
            var tag = Convert.FromBase64String(parts[2]);
            var cipher = Convert.FromBase64String(parts[3]);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(_encryptionKey, 16);
            aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }

    public static string BuildOtpAuthUri(string issuer, string username, string base32Secret)
    {
        var escapedIssuer = Uri.EscapeDataString(issuer);
        var escapedUser = Uri.EscapeDataString(username);
        return $"otpauth://totp/{escapedIssuer}:{escapedUser}?secret={base32Secret}&issuer={escapedIssuer}&algorithm=SHA1&digits=6&period=30";
    }

    public static bool VerifyCode(string base32Secret, string? code, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(base32Secret) || string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        var trimmed = code.Trim().Replace(" ", "", StringComparison.Ordinal);
        if (trimmed.Length != 6 || !int.TryParse(trimmed, out _))
        {
            return false;
        }

        var key = Base32Decode(base32Secret);
        if (key.Length == 0) return false;

        var utcNow = now ?? DateTimeOffset.UtcNow;
        var counter = utcNow.ToUnixTimeSeconds() / 30;
        for (var offset = -1; offset <= 1; offset++)
        {
            var expected = ComputeTotp(key, counter + offset);
            if (CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(expected),
                    Encoding.ASCII.GetBytes(trimmed)))
            {
                return true;
            }
        }

        return false;
    }

    public static string ComputeCode(string base32Secret, DateTimeOffset? now = null)
    {
        var key = Base32Decode(base32Secret);
        var counter = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() / 30;
        return ComputeTotp(key, counter);
    }

    private static string ComputeTotp(byte[] secretBytes, long counter)
    {
        Span<byte> counterBytes = stackalloc byte[8];
        for (var i = 7; i >= 0; i--)
        {
            counterBytes[i] = (byte)(counter & 0xff);
            counter >>= 8;
        }

        var hash = HMACSHA1.HashData(secretBytes, counterBytes);
        var offset = hash[^1] & 0x0f;
        var binary =
            ((hash[offset] & 0x7f) << 24) |
            ((hash[offset + 1] & 0xff) << 16) |
            ((hash[offset + 2] & 0xff) << 8) |
            (hash[offset + 3] & 0xff);
        var otp = binary % 1_000_000;
        return otp.ToString("D6");
    }

    public static string Base32Encode(byte[] data)
    {
        if (data.Length == 0) return string.Empty;
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = data[0];
        var next = 1;
        var bitsLeft = 8;

        while (bitsLeft > 0 || next < data.Length)
        {
            if (bitsLeft < 5)
            {
                if (next < data.Length)
                {
                    buffer <<= 8;
                    buffer |= data[next++] & 0xff;
                    bitsLeft += 8;
                }
                else
                {
                    var pad = 5 - bitsLeft;
                    buffer <<= pad;
                    bitsLeft += pad;
                }
            }

            var index = (buffer >> (bitsLeft - 5)) & 0x1f;
            bitsLeft -= 5;
            sb.Append(Base32Alphabet[index]);
        }

        return sb.ToString();
    }

    public static byte[] Base32Decode(string base32)
    {
        var clean = base32.Trim().TrimEnd('=').ToUpperInvariant();
        if (clean.Length == 0) return [];
        var output = new List<byte>(clean.Length * 5 / 8);
        var buffer = 0;
        var bitsLeft = 0;

        foreach (var ch in clean)
        {
            var val = Base32Alphabet.IndexOf(ch);
            if (val < 0) continue;
            buffer = (buffer << 5) | val;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                output.Add((byte)((buffer >> (bitsLeft - 8)) & 0xff));
                bitsLeft -= 8;
            }
        }

        return output.ToArray();
    }
}

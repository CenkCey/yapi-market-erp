using System.Security.Cryptography;
using System.Text;

namespace YapiMarket.Platform.Infrastructure;

/// <summary>
/// RFC 6238 TOTP (HMAC-SHA1, 6 digits, 30 s, T0 = 0) and the recovery code format of ADR-057 P3 MFA (design section 1 and 5). No package: built-in HMAC plus a small Base32.
/// Codes are compared in constant time and ALL accepted steps are always evaluated (no early exit).
/// </summary>
public static class PlatformTotp
{
    public const int SecretBytes = 20;
    public const int Digits = 6;
    public const int PeriodSeconds = 30;
    public const int SkewSteps = 1;
    public const int RecoveryCodeCount = 10;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(SecretBytes);

    public static long TimeStep(DateTimeOffset now) => now.ToUnixTimeSeconds() / PeriodSeconds;

    /// <summary>The 6-digit code of one time step (RFC 4226 dynamic truncation).</summary>
    public static string Compute(byte[] secret, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> mac = stackalloc byte[20];
        HMACSHA1.HashData(secret, counter, mac);
        var offset = mac[^1] & 0x0F;
        var binary = ((mac[offset] & 0x7F) << 24) | (mac[offset + 1] << 16) | (mac[offset + 2] << 8) | mac[offset + 3];
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The step whose code equals <paramref name="code"/> within +-1 step of <paramref name="now"/>, else null. Constant time over all three candidates.</summary>
    public static long? Match(byte[] secret, string code, DateTimeOffset now)
    {
        var given = Encoding.ASCII.GetBytes(code);
        var current = TimeStep(now);
        long? found = null;
        for (var s = current - SkewSteps; s <= current + SkewSteps; s++)
        {
            var expected = Encoding.ASCII.GetBytes(Compute(secret, s));
            if (CryptographicOperations.FixedTimeEquals(expected, given) && found is null)
            {
                found = s;
            }
        }

        return found;
    }

    public static bool IsWellFormedCode(string? code) => code is { Length: Digits } && code.All(char.IsAsciiDigit);

    public static string Base32Encode(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }

            buffer &= (1 << bits) - 1;
        }

        if (bits > 0)
        {
            sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return sb.ToString();
    }

    /// <summary>Null on any character outside the alphabet. Unpadded, upper case only.</summary>
    public static byte[]? Base32Decode(string text)
    {
        var result = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in text)
        {
            var v = Alphabet.IndexOf(c);
            if (v < 0)
            {
                return null;
            }

            buffer = (buffer << 5) | v;
            bits += 5;
            if (bits >= 8)
            {
                result.Add((byte)((buffer >> (bits - 8)) & 0xFF));
                bits -= 8;
                buffer &= (1 << bits) - 1;
            }
        }

        return [.. result];
    }

    /// <summary>16 Base32 characters (80 bits), unformatted.</summary>
    public static string NewRecoveryCode() => Base32Encode(RandomNumberGenerator.GetBytes(10));

    /// <summary>XXXX-XXXX-XXXX-XXXX.</summary>
    public static string FormatRecoveryCode(string code) => string.Join('-', Enumerable.Range(0, 4).Select(i => code.Substring(i * 4, 4)));

    /// <summary>Strips dashes and spaces, upper-cases; null when the result is not exactly 16 Base32 characters.</summary>
    public static string? NormalizeRecoveryCode(string? input)
    {
        if (input is null)
        {
            return null;
        }

        var s = new string(input.Where(c => c is not ('-' or ' ')).Select(char.ToUpperInvariant).ToArray());
        return s.Length == 16 && s.All(c => Alphabet.Contains(c)) ? s : null;
    }

    public static byte[] HashRecoveryCode(string normalized) => SHA256.HashData(Encoding.ASCII.GetBytes(normalized));
}

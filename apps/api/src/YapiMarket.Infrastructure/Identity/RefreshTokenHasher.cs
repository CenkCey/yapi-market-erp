using System.Security.Cryptography;
using System.Text;

namespace YapiMarket.Infrastructure.Identity;

/// <summary>
/// Infrastructure persistence primitive (ADR-038 D5, threat T6): maps an opaque refresh token string to the 32-byte
/// SHA-256 value that is stored in <c>RefreshTokens.TokenHash</c>. Refresh tokens are 256-bit random values, so an
/// unsalted fast hash is appropriate (no password-style stretching needed). No custom cryptography: BCL
/// <see cref="SHA256"/> and <see cref="RandomNumberGenerator"/> only.
/// </summary>
public static class RefreshTokenHasher
{
    /// <summary>SHA-256 of the UTF-8 bytes of <paramref name="token"/>.</summary>
    public static byte[] Hash(string token)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        return SHA256.HashData(Encoding.UTF8.GetBytes(token));
    }

    /// <summary>New opaque token: 32 random bytes as base64url (43 chars, no padding). Return to the client once; store only <see cref="Hash"/>.</summary>
    public static string NewToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}

using System.Security.Cryptography;
using System.Text;

namespace YapiMarket.Infrastructure.Identity;

/// <summary>
/// Log reference for a session id (P3R decision on F2/F10): security logs carry a short, one-way value instead of the raw
/// <c>sid</c>, so a leaked log line cannot be replayed as a session identifier while operators can still correlate events of one
/// session. Format: first 6 bytes of SHA-256 over the UTF-8 bytes of the lower-case "D" form of the id, as 12 lower-case hex digits.
/// </summary>
public static class SessionIdLogHash
{
    public static string Short(Guid sessionId)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(sessionId.ToString("D")));
        return Convert.ToHexString(digest.AsSpan(0, 6)).ToLowerInvariant();
    }
}

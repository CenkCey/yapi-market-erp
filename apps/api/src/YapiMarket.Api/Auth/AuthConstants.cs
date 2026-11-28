using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace YapiMarket.Api.Auth;

public static class AuthConstants
{
    /// <summary>Policy scheme that selects bearer when an Authorization header exists, otherwise the cookie.</summary>
    public const string SmartScheme = "Smart";
    public const string CookieScheme = "Cookie";
    public const string BearerScheme = "Bearer";

    /// <summary>Session cookie (contract 0.4.0 cookieAuth, ADR-038 D14). The <c>__Host-</c> prefix requires Secure, Path=/ and no Domain.</summary>
    public const string CookieName = "__Host-ym_session";

    /// <summary>HttpOnly antiforgery cookie token (ADR-038 D14).</summary>
    public const string AntiforgeryCookieName = "__Host-ym_af";

    /// <summary>Script-readable antiforgery request token cookie (Angular cookie-to-header pattern).</summary>
    public const string XsrfCookieName = "__Host-XSRF-TOKEN";

    public const string XsrfHeaderName = "X-XSRF-TOKEN";
    public const int XsrfHeaderMaxLength = 2048;

    /// <summary>The one claim type carrying role names, for cookie and JWT principals alike (built from the validated session only).</summary>
    public const string RoleClaim = "role";
    public const string SubjectClaim = "sub";
    public const string SessionClaim = "sid";
    public const string JwtIdClaim = "jti";

    /// <summary>JWT <c>typ</c> header (RFC 9068).</summary>
    public const string AccessTokenType = "at+jwt";

    public const string BearerChallenge = "Bearer";
    public const string BearerInvalidTokenChallenge = "Bearer error=\"invalid_token\"";

    /// <summary><see cref="HttpContext.Items"/> key under which the per-request validated session is cached.</summary>
    public const string ValidatedSessionItem = "ym.validated-session";

    public const string AuthRoutePrefix = "/api/v1/auth";
    public const string LoginPath = AuthRoutePrefix + "/login";
}

/// <summary>One signing key entry of <c>Auth:Jwt:Keys</c>. The key is base64 of at least 32 random bytes; supply via user-secrets or environment only.</summary>
public sealed class JwtKeySettings
{
    public string? Kid { get; set; }

    /// <summary>Base64 key material. Never logged, never committed.</summary>
    public string? Key { get; set; }

    public bool Active { get; set; }
}

/// <summary>JWT settings bound from configuration section "Auth:Jwt". No defaults, no committed key (ADR-038 D2).</summary>
public sealed class JwtSettings
{
    public const string SectionName = "Auth:Jwt";
    public const int MinKeyBytes = 32;

    public string? Issuer { get; set; }
    public string? Audience { get; set; }
    public List<JwtKeySettings> Keys { get; set; } = [];

    /// <summary>Returns null when valid, otherwise a message that names the configuration keys but never a key value.</summary>
    public string? Validate()
    {
        const string Hint = " Set Auth:Jwt:Issuer, Auth:Jwt:Audience and Auth:Jwt:Keys (kid, base64 key of at least 32 random bytes, exactly one active) "
            + "via dotnet user-secrets or environment variables (Auth__Jwt__Keys__0__Key). Never commit keys.";

        if (string.IsNullOrWhiteSpace(Issuer) || string.IsNullOrWhiteSpace(Audience))
        {
            return "Missing Auth:Jwt:Issuer or Auth:Jwt:Audience." + Hint;
        }

        if (Keys.Count == 0)
        {
            return "Auth:Jwt:Keys is empty." + Hint;
        }

        var kids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Keys.Count; i++)
        {
            var k = Keys[i];
            if (string.IsNullOrWhiteSpace(k.Kid) || !kids.Add(k.Kid))
            {
                return $"Auth:Jwt:Keys:{i}:Kid is missing or duplicated." + Hint;
            }

            if (!TryDecode(k.Key, out var bytes))
            {
                return $"Auth:Jwt:Keys:{i}:Key is missing or not valid base64." + Hint;
            }

            if (bytes.Length < MinKeyBytes)
            {
                return $"Auth:Jwt:Keys:{i}:Key is shorter than {MinKeyBytes} bytes." + Hint;
            }

            if (bytes.Distinct().Count() < 2)
            {
                return $"Auth:Jwt:Keys:{i}:Key is not random (constant bytes)." + Hint;
            }
        }

        if (Keys.Count(k => k.Active) != 1)
        {
            return "Auth:Jwt:Keys must contain exactly one active key." + Hint;
        }

        return null;
    }

    private static bool TryDecode(string? value, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            bytes = Convert.FromBase64String(value);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>Validated key ring: every listed key validates tokens by <c>kid</c>; <see cref="Active"/> signs (rotation: add, switch, drop after 15 min).</summary>
public sealed class JwtKeyRing
{
    private JwtKeyRing(IReadOnlyList<SymmetricSecurityKey> keys, SymmetricSecurityKey active)
    {
        Keys = keys;
        Active = active;
    }

    public IReadOnlyList<SymmetricSecurityKey> Keys { get; }

    public SymmetricSecurityKey Active { get; }

    public static JwtKeyRing Create(JwtSettings settings)
    {
        var error = settings.Validate();
        if (error is not null)
        {
            throw new InvalidOperationException(error);
        }

        var keys = settings.Keys
            .Select(k => new SymmetricSecurityKey(Convert.FromBase64String(k.Key!)) { KeyId = k.Kid })
            .ToList();
        var activeKid = settings.Keys.Single(k => k.Active).Kid;
        return new JwtKeyRing(keys, keys.Single(k => k.KeyId == activeKid));
    }

    /// <summary>Test/tooling helper: 48 random bytes, base64.</summary>
    public static string GenerateKeyMaterial() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
}

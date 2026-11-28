using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace YapiMarket.Infrastructure.Identity;

/// <summary>
/// Password hashing configuration (ADR-038 D16): Identity V3 format (PBKDF2-HMAC-SHA512, 128-bit salt, 256-bit subkey) with a
/// configurable iteration count. Contains no secrets.
/// </summary>
public static class PasswordHashing
{
    public const string IterationCountKey = "Auth:PasswordHashing:IterationCount";

    /// <summary>ADR-038 D16 default.</summary>
    public const int DefaultIterationCount = 210_000;

    /// <summary>Lowest configurable value through <see cref="IterationCountKey"/> (guards against a misconfigured, weak hash).</summary>
    public const int MinimumConfiguredIterationCount = 100_000;

    /// <summary>
    /// Reads <see cref="IterationCountKey"/> (default <see cref="DefaultIterationCount"/>). Throws <see cref="InvalidOperationException"/>
    /// for a non-integer value or one below <see cref="MinimumConfiguredIterationCount"/>.
    /// </summary>
    public static int ReadIterationCount(string? configuredValue)
    {
        if (string.IsNullOrWhiteSpace(configuredValue))
        {
            return DefaultIterationCount;
        }

        if (!int.TryParse(configuredValue, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count)
            || count < MinimumConfiguredIterationCount)
        {
            throw new InvalidOperationException(
                $"Invalid configuration '{IterationCountKey}': expected an integer >= {MinimumConfiguredIterationCount}.");
        }

        return count;
    }

    /// <summary>The Identity hasher (V3 format) with an explicit iteration count. Thread-safe; register as singleton.</summary>
    public static PasswordHasher<AppUser> CreateHasher(int iterationCount) =>
        new(Options.Create(new PasswordHasherOptions
        {
            CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3,
            IterationCount = iterationCount,
        }));
}

/// <summary>
/// Hash of a fixed throw-away password, computed ONCE with the configured hasher (so with the configured iteration count). The
/// authenticator verifies the presented password against it for unknown users and locked accounts so that those branches cost
/// about as much as a real verification (ADR-038 D6 amended, timing N1).
/// </summary>
public sealed class DummyPasswordHash
{
    private static readonly AppUser Placeholder = new();

    private readonly IPasswordHasher<AppUser> _hasher;
    private readonly string _hash;

    public DummyPasswordHash(IPasswordHasher<AppUser> hasher)
    {
        ArgumentNullException.ThrowIfNull(hasher);
        _hasher = hasher;
        _hash = hasher.HashPassword(Placeholder, Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)));
    }

    /// <summary>Burns one password verification against the dummy hash; the result is deliberately ignored.</summary>
    public void BurnVerification(string password) =>
        _ = _hasher.VerifyHashedPassword(Placeholder, _hash, password);
}

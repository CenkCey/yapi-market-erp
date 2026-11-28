using System.Text;

namespace YapiMarket.Domain.Auth;

/// <summary>Why a password was rejected (closed vocabulary: carries no part of the password).</summary>
public enum PasswordRejection
{
    /// <summary>Fewer than 10 Unicode code points.</summary>
    TooShort,

    /// <summary>More than 128 Unicode code points.</summary>
    TooLong,

    /// <summary>On the common-password blocklist (after folding, see <see cref="ManagerPasswordPolicy"/>).</summary>
    TooCommon,

    /// <summary>Equals, or (for user names of 3+ characters) contains, the user name, case-insensitively.</summary>
    ContainsUserName,
}

/// <summary>
/// Password policy of ADR-038 D12 (NIST 800-63B style): length 10..128 Unicode code points, the password is NOT trimmed, NO
/// composition rules, and a blocklist of common passwords. Pure and static; used by ManagerAccountProvisioner and
/// available to callers that want to validate before asking for a confirmation prompt.
/// <para>
/// Blocklist matching: the password is folded (invariant lower-case, Turkish letters mapped to ASCII: ı→i, ş→s, ğ→g, ü→u, ö→o,
/// ç→c) and compared with the entries both as a whole and after stripping trailing digits and common punctuation
/// (so <c>Password1234!</c> and <c>şifre123456</c> fail). A password made of one repeated character also counts as common.
/// </para>
/// <para>
/// User-name rule: the password must not equal the user name; it must not contain it either when the user name has at least 3
/// characters (a 1-2 character name is contained in almost every password, so substring matching would make the rule unusable;
/// equality is still enforced).
/// </para>
/// </summary>
public static class ManagerPasswordPolicy
{
    public const int MinLength = 10;
    public const int MaxLength = 128;
    private const int MinUserNameLengthForContainsRule = 3;

    /// <summary>
    /// Small, deliberately code-embedded blocklist (no external file): entries of the usual top-password lists, obvious keyboard and
    /// number walks, Turkish favourites and product words. Lower-case ASCII (the folded form). Whole-password entries shorter than
    /// 10 characters are included on purpose: they are matched after stripping trailing digits/punctuation as well.
    /// </summary>
    private static readonly HashSet<string> Blocklist = new(StringComparer.Ordinal)
    {
        // English / generic
        "password", "passw0rd", "p4ssw0rd", "pass", "passphrase", "admin", "administrator", "root", "welcome", "letmein",
        "iloveyou", "monkey", "dragon", "master", "login", "secret", "changeme", "default", "football", "baseball", "sunshine",
        "princess", "superman", "batman", "trustno", "shadow", "michael", "abc", "abcdef", "abcdefgh", "abcdefghij",
        "qwerty", "qwertyuiop", "qwertyui", "asdfgh", "asdfghjkl", "zxcvbn", "zxcvbnm", "qazwsx", "qazwsxedc", "1qaz2wsx",
        "1q2w3e4r", "1q2w3e4r5t", "q1w2e3r4", "q1w2e3r4t5", "azerty", "test", "testtest", "guest", "user", "manager",
        // number walks and repeats
        "0123456789", "1234567890", "123456789", "12345678", "1234567", "123456", "12345", "9876543210", "987654321",
        "1111111111", "0000000000", "1234512345", "0987654321",
        // Turkish
        "parola", "sifre", "sifrem", "parolam", "merhaba", "selam", "seviyorum", "askim", "canim", "anne", "babam",
        "turkiye", "istanbul", "ankara", "izmir", "bursa", "galatasaray", "fenerbahce", "besiktas", "trabzonspor",
        "gs1905", "fb1907", "bjk1903", "ts1967", "kedikopek", "yonetici", "mudur", "muhasebe", "depo",
        // product / domain
        "yapimarket", "yapi", "market", "yapimarketerp", "erp", "hirdavat", "hardware", "hardwarestore",
    };

    /// <summary>Returns every violated rule (empty = acceptable). <paramref name="userName"/> may be null/empty (no user-name rule then).</summary>
    public static IReadOnlyList<PasswordRejection> Evaluate(string? userName, string? password)
    {
        var reasons = new List<PasswordRejection>();
        if (string.IsNullOrEmpty(password))
        {
            reasons.Add(PasswordRejection.TooShort);
            return reasons;
        }

        var length = CodePointCount(password);
        if (length < MinLength)
        {
            reasons.Add(PasswordRejection.TooShort);
        }

        if (length > MaxLength)
        {
            reasons.Add(PasswordRejection.TooLong);
        }

        if (IsCommon(password))
        {
            reasons.Add(PasswordRejection.TooCommon);
        }

        if (ContainsUserName(userName, password))
        {
            reasons.Add(PasswordRejection.ContainsUserName);
        }

        return reasons;
    }

    /// <summary>Number of Unicode code points (not UTF-16 units): ten emoji count as 10.</summary>
    public static int CodePointCount(string value)
    {
        var count = 0;
        foreach (var _ in value.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    private static bool IsCommon(string password)
    {
        var folded = Fold(password);
        if (Blocklist.Contains(folded))
        {
            return true;
        }

        var stripped = folded.TrimEnd(TrailingFiller);
        if (stripped.Length > 0 && Blocklist.Contains(stripped))
        {
            return true;
        }

        // One repeated character ("aaaaaaaaaa", "❤❤❤❤❤❤❤❤❤❤").
        var runes = folded.EnumerateRunes().ToArray();
        return runes.Length > 1 && runes.All(r => r == runes[0]);
    }

    private static readonly char[] TrailingFiller = "0123456789!?.,;:-_@#$%&*+=".ToCharArray();

    private static bool ContainsUserName(string? userName, string password)
    {
        if (string.IsNullOrEmpty(userName))
        {
            return false;
        }

        if (string.Equals(userName, password, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return userName.Length >= MinUserNameLengthForContainsRule
               && password.Contains(userName, StringComparison.OrdinalIgnoreCase);
    }

    private static string Fold(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value.ToLowerInvariant().Replace("̇", string.Empty, StringComparison.Ordinal))
        {
            sb.Append(c switch
            {
                'ı' or 'İ' => 'i',
                'ş' => 's',
                'ğ' => 'g',
                'ü' => 'u',
                'ö' => 'o',
                'ç' => 'c',
                _ => c,
            });
        }

        return sb.ToString();
    }
}

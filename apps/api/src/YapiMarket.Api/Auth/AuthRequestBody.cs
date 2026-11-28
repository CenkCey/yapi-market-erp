using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Net.Http.Headers;

namespace YapiMarket.Api.Auth;

/// <summary>Why a request body could not be turned into a validated command.</summary>
public enum BodyFailure
{
    None,

    /// <summary>415: Content-Type is not application/json.</summary>
    UnsupportedMediaType,

    /// <summary>400: malformed, too large, wrong shape or invalid members (see <see cref="BodyReadResult{T}.Errors"/>).</summary>
    Invalid,
}

public sealed record BodyReadResult<T>(T? Value, BodyFailure Failure, IDictionary<string, string[]>? Errors)
    where T : class
{
    public bool Ok => Failure == BodyFailure.None;
}

public sealed record LoginBody(string UserName, string Password);

public sealed record TokenBody(string UserName, string Password, string? DeviceLabel);

public sealed record RefreshBody(string RefreshToken);

/// <summary>Password-carrying bodies (ADR-055): <c>ToString()</c> is redacted so a logged body never shows a password.</summary>
public sealed record ChangePasswordBody(string CurrentPassword, string NewPassword)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

public sealed record NewPasswordBody(string NewPassword)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

public sealed record CreateUserBody(string UserName, string DisplayName, IReadOnlyList<string> Roles, string InitialPassword)
{
    private bool PrintMembers(StringBuilder builder) => false;
}

public sealed record DisplayNameBody(string DisplayName);

public sealed record RolesBody(IReadOnlyList<string> Roles);

/// <summary>
/// Strict reader/validator for the closed JSON bodies of the anonymous auth endpoints (contract 0.4.0). Order: media type (415), then body
/// (400). Rules: object only; unknown, duplicate, null or wrongly typed members are errors; a 4096-byte limit applies (400, no 413);
/// userName <c>^[A-Za-z0-9._-]{1,64}$</c>; password 1..128 Unicode code points, never trimmed and checked BEFORE any hashing (T17);
/// deviceLabel 1..100 characters without control characters; refreshToken <c>^[A-Za-z0-9_-]{43}$</c>.
/// Error messages never repeat submitted values.
/// </summary>
public static partial class AuthRequestBody
{
    public const int MaxBodyBytes = 4096;
    public const int PasswordMaxCodePoints = 128;
    public const int DeviceLabelMaxLength = 100;

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UserNamePattern();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{43}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RefreshTokenPattern();

    public static bool IsJsonContentType(HttpRequest request)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mt) || mt.MediaType.Value is null)
        {
            return false;
        }

        return string.Equals(mt.MediaType.Value, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    public static Task<BodyReadResult<LoginBody>> ReadLoginAsync(HttpRequest request) =>
        ReadAsync(request, ["userName", "password"], (root, errors) =>
        {
            var userName = UserName(root, errors);
            var password = Password(root, errors);
            return errors.Count > 0 ? null : new LoginBody(userName!, password!);
        });

    public static Task<BodyReadResult<TokenBody>> ReadTokenAsync(HttpRequest request) =>
        ReadAsync(request, ["userName", "password", "deviceLabel"], (root, errors) =>
        {
            var userName = UserName(root, errors);
            var password = Password(root, errors);
            var label = DeviceLabel(root, errors);
            return errors.Count > 0 ? null : new TokenBody(userName!, password!, label);
        });

    public static Task<BodyReadResult<RefreshBody>> ReadRefreshAsync(HttpRequest request) =>
        ReadAsync(request, ["refreshToken"], (root, errors) =>
        {
            var token = Required(root, "refreshToken", errors);
            if (token is not null && !RefreshTokenPattern().IsMatch(token))
            {
                errors["refreshToken"] = ["refreshToken must be 43 base64url characters."];
            }

            return errors.Count > 0 ? null : new RefreshBody(token!);
        });

    // ---- ADR-055 bodies (415, then 400; same strict reader, 4096-byte cap, no value is ever echoed) ----

    public static Task<BodyReadResult<ChangePasswordBody>> ReadChangePasswordAsync(HttpRequest request) =>
        ReadAsync(request, ["currentPassword", "newPassword"], (root, errors) =>
        {
            var current = Password(root, errors, "currentPassword");
            var next = Required(root, "newPassword", errors); // length and rules belong to the password policy (400 PASSWORD_REJECTED)
            return errors.Count > 0 ? null : new ChangePasswordBody(current!, next!);
        });

    public static Task<BodyReadResult<NewPasswordBody>> ReadNewPasswordAsync(HttpRequest request) =>
        ReadAsync(request, ["newPassword"], (root, errors) =>
        {
            var next = Required(root, "newPassword", errors);
            return errors.Count > 0 ? null : new NewPasswordBody(next!);
        });

    public static Task<BodyReadResult<CreateUserBody>> ReadCreateUserAsync(HttpRequest request) =>
        ReadAsync(request, ["userName", "displayName", "roles", "initialPassword"], (root, errors) =>
        {
            var userName = UserName(root, errors);
            var display = DisplayName(root, errors);
            var roles = Roles(root, errors);
            var password = Required(root, "initialPassword", errors);
            return errors.Count > 0 ? null : new CreateUserBody(userName!, display!, roles!, password!);
        });

    public static Task<BodyReadResult<DisplayNameBody>> ReadDisplayNameAsync(HttpRequest request) =>
        ReadAsync(request, ["displayName"], (root, errors) =>
        {
            var display = DisplayName(root, errors);
            return errors.Count > 0 ? null : new DisplayNameBody(display!);
        });

    public static Task<BodyReadResult<RolesBody>> ReadRolesAsync(HttpRequest request) =>
        ReadAsync(request, ["roles"], (root, errors) =>
        {
            var roles = Roles(root, errors);
            return errors.Count > 0 ? null : new RolesBody(roles!);
        });

    private static string? DisplayName(JsonElement root, Dictionary<string, string[]> errors)
    {
        var value = Required(root, "displayName", errors)?.Trim();
        if (value is not null && !YapiMarket.Application.Auth.UserInputRules.IsValidDisplayName(value))
        {
            errors["displayName"] = ["displayName must be 1 to 100 characters without control or format characters."];
            return null;
        }

        return value;
    }

    private static List<string>? Roles(JsonElement root, Dictionary<string, string[]> errors)
    {
        if (!root.TryGetProperty("roles", out var element))
        {
            errors["roles"] = ["roles is required."];
            return null;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            errors["roles"] = ["roles must be an array."];
            return null;
        }

        var roles = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            string? value = null;
            try
            {
                value = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            }
            catch (InvalidOperationException)
            {
                // unpaired surrogate escape: treated as an unknown role
            }

            if (value is null || !YapiMarket.Application.Auth.AuthRoles.All.Contains(value, StringComparer.Ordinal))
            {
                errors["roles"] = ["roles must contain only Manager, Purchasing, Warehouse, Shelf or Sales."];
                return null;
            }

            roles.Add(value);
        }

        if (roles.Count is < 1 or > 5 || roles.Distinct(StringComparer.Ordinal).Count() != roles.Count)
        {
            errors["roles"] = ["roles must hold 1 to 5 distinct roles."];
            return null;
        }

        return roles;
    }

    private static async Task<BodyReadResult<T>> ReadAsync<T>(
        HttpRequest request, string[] allowed, Func<JsonElement, Dictionary<string, string[]>, T?> bind)
        where T : class
    {
        if (!IsJsonContentType(request))
        {
            return new BodyReadResult<T>(null, BodyFailure.UnsupportedMediaType, null);
        }

        var bytes = await ReadLimitedAsync(request);
        if (bytes is null)
        {
            return Invalid<T>(null);
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false, // duplicate members are a 400
                MaxDepth = 8,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Invalid<T>(null);
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                {
                    errors[SafeName(property.Name)] = ["Unknown member."];
                }
            }

            var value = bind(root, errors);
            return errors.Count > 0 || value is null
                ? Invalid<T>(errors)
                : new BodyReadResult<T>(value, BodyFailure.None, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return Invalid<T>(null); // malformed JSON, duplicate member, invalid string escapes, ...
        }
    }

    private static BodyReadResult<T> Invalid<T>(IDictionary<string, string[]>? errors)
        where T : class => new(null, BodyFailure.Invalid, errors);

    /// <summary>
    /// Unknown member names are echoed as keys, so they are sanitised: control characters, Unicode format characters (category Cf, e.g.
    /// U+202E, supplementary tag characters), line/paragraph separators and unpaired surrogates are removed, and the result is cut to
    /// 64 characters (never inside a surrogate pair).
    /// </summary>
    internal static string SafeName(string name)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < name.Length;)
        {
            if (!Rune.TryGetRuneAt(name, i, out var rune))
            {
                i++; // unpaired surrogate: dropped
                continue;
            }

            i += rune.Utf16SequenceLength;
            if (IsUnsafe(rune)) continue;
            if (sb.Length + rune.Utf16SequenceLength > 64) break;
            sb.Append(rune.ToString());
        }

        return sb.ToString();
    }

    /// <summary>Control, Unicode format (Cf, including supplementary tag characters), line and paragraph separator characters.</summary>
    internal static bool IsUnsafe(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    /// <summary>True when the text contains a code point that must not appear in a stored free-text label (see <see cref="IsUnsafe"/>) or an unpaired surrogate.</summary>
    internal static bool ContainsUnsafe(string text)
    {
        for (var i = 0; i < text.Length;)
        {
            if (!Rune.TryGetRuneAt(text, i, out var rune)) return true;
            if (IsUnsafe(rune)) return true;
            i += rune.Utf16SequenceLength;
        }

        return false;
    }

    private static async Task<byte[]?> ReadLimitedAsync(HttpRequest request)
    {
        if (request.ContentLength is > MaxBodyBytes)
        {
            return null; // refused without reading
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, request.HttpContext.RequestAborted)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static string? UserName(JsonElement root, Dictionary<string, string[]> errors)
    {
        var value = Required(root, "userName", errors);
        if (value is not null && !UserNamePattern().IsMatch(value))
        {
            errors["userName"] = ["userName must match ^[A-Za-z0-9._-]{1,64}$."];
            return null;
        }

        return value;
    }

    private static string? Password(JsonElement root, Dictionary<string, string[]> errors, string name = "password")
    {
        var value = Required(root, name, errors);
        if (value is null)
        {
            return null;
        }

        var codePoints = 0;
        foreach (var _ in value.EnumerateRunes())
        {
            if (++codePoints > PasswordMaxCodePoints)
            {
                break;
            }
        }

        if (codePoints is < 1 or > PasswordMaxCodePoints)
        {
            errors[name] = [$"{name} must be 1 to {PasswordMaxCodePoints} characters."];
            return null;
        }

        return value;
    }

    private static string? DeviceLabel(JsonElement root, Dictionary<string, string[]> errors)
    {
        if (!root.TryGetProperty("deviceLabel", out var element))
        {
            return null; // optional
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            errors["deviceLabel"] = ["deviceLabel must be a string."];
            return null;
        }

        string value;
        try
        {
            value = element.GetString()!;
        }
        catch (InvalidOperationException)
        {
            errors["deviceLabel"] = ["deviceLabel must be valid text."]; // unpaired surrogate escape
            return null;
        }

        if (value.Length is < 1 or > DeviceLabelMaxLength || ContainsUnsafe(value))
        {
            errors["deviceLabel"] = [$"deviceLabel must be 1 to {DeviceLabelMaxLength} characters without control or format characters."];
            return null;
        }

        return value;
    }

    /// <summary>Required string member; records an error and returns null when it is missing, null or not a string.</summary>
    private static string? Required(JsonElement root, string name, Dictionary<string, string[]> errors)
    {
        if (!root.TryGetProperty(name, out var element))
        {
            errors[name] = [$"{name} is required."];
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            errors[name] = [$"{name} must be a string."];
            return null;
        }

        return element.GetString();
    }
}

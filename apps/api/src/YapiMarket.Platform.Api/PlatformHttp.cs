using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Antiforgery;

namespace YapiMarket.Platform.Api;

/// <summary>Names of the vendor host (ADR-057 P3). Deliberately different from every company name so the two hosts can share a browser cookie jar on localhost.</summary>
public static class PlatformConstants
{
    public const string CookieScheme = "PlatformCookie";
    public const string CookieName = "__Host-ym_platform";
    public const string AntiforgeryCookieName = "__Host-ym_paf";
    public const string XsrfCookieName = "__Host-XSRF-PLATFORM";
    public const string XsrfHeaderName = "X-XSRF-PLATFORM";
    public const int XsrfHeaderMaxLength = 2048;
    public const string DataProtectionApplicationName = "YapiMarket.Platform";
    public const string KeysPathKey = "PlatformDataProtection:KeysPath";
    public const string CompanyKeysPathKey = "DataProtection:KeysPath";
    public const string ConnectionStringName = "YapiMarketPlatform";
    public const string Prefix = "/api/platform/v1";
    public const string LoginPath = Prefix + "/auth/login";
    public const string SubjectClaim = "sub";
    public const string SessionClaim = "sid";
    public const string RoleClaim = "role";
    public const string SessionItem = "ymp.session";
    public const string RateLimitPolicy = "platform-auth";
    public const string CsrfRateLimitPolicy = "platform-csrf";
    public const string MfaCookieName = "__Host-ym_pmfa";
    public const string MfaCookiePurpose = "YapiMarket.Platform.MfaChallenge.v1";
}

/// <summary>Stable error codes of the platform contract (copied from the company host, not shared; only the subset S2 needs).</summary>
public static class PlatformErrorCodes
{
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string Unauthenticated = "UNAUTHENTICATED";
    public const string Forbidden = "FORBIDDEN";
    public const string NotFound = "NOT_FOUND";
    public const string MethodNotAllowed = "METHOD_NOT_ALLOWED";
    public const string InternalError = "INTERNAL_ERROR";
    public const string InvalidCredentials = "INVALID_CREDENTIALS";
    public const string CsrfTokenInvalid = "CSRF_TOKEN_INVALID";
    public const string UnsupportedMediaType = "UNSUPPORTED_MEDIA_TYPE";
    public const string RateLimited = "RATE_LIMITED";
    public const string PasswordChangeRequired = "PASSWORD_CHANGE_REQUIRED";
    public const string PasswordRejected = "PASSWORD_REJECTED";
    public const string StaleVersion = "STALE_VERSION";
    public const string PreconditionRequired = "PRECONDITION_REQUIRED";
    public const string InvalidStateTransition = "INVALID_STATE_TRANSITION";
    public const string MfaEnrollmentRequired = "MFA_ENROLLMENT_REQUIRED";
    public const string MfaChallengeInvalid = "MFA_CHALLENGE_INVALID";
    public const string InvalidMfaCode = "INVALID_MFA_CODE";
    public const string MfaAlreadyEnabled = "MFA_ALREADY_ENABLED";
    public const string MfaEnrollmentNotStarted = "MFA_ENROLLMENT_NOT_STARTED";

    public static readonly IReadOnlyList<string> All =
    [
        ValidationFailed, Unauthenticated, Forbidden, NotFound, MethodNotAllowed, InternalError, InvalidCredentials, CsrfTokenInvalid,
        UnsupportedMediaType, RateLimited, PasswordChangeRequired, PasswordRejected, StaleVersion, PreconditionRequired, InvalidStateTransition,
        MfaEnrollmentRequired, MfaChallengeInvalid, InvalidMfaCode, MfaAlreadyEnabled, MfaEnrollmentNotStarted,
    ];
}

public sealed class PlatformProblemBody
{
    public required string Type { get; init; }
    public required string Title { get; init; }
    public required int Status { get; init; }
    public required string Detail { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Instance { get; init; }

    public required string TraceId { get; init; }
    public required string Code { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IDictionary<string, string[]>? Errors { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Reasons { get; init; }
}

/// <summary>RFC 9457 problem+json writer (shape of the platform contract <c>ProblemDetails</c>). Messages never repeat submitted values.</summary>
public static class PlatformProblems
{
    public const string ContentType = "application/problem+json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string TypeFor(string code) => "urn:yapimarket:platform-problem:" + code.ToLowerInvariant().Replace('_', '-');

    public static async Task WriteAsync(
        HttpContext context, int status, string code, string title, string detail, IDictionary<string, string[]>? errors = null, IReadOnlyList<string>? reasons = null)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        var body = new PlatformProblemBody
        {
            Type = TypeFor(code),
            Title = title,
            Status = status,
            Detail = detail,
            Instance = context.Request.Path.HasValue ? context.Request.Path.Value : null,
            TraceId = Activity.Current?.Id ?? context.TraceIdentifier,
            Code = code,
            Errors = errors,
            Reasons = reasons,
        };
        context.Response.StatusCode = status;
        context.Response.ContentType = ContentType;
        await JsonSerializer.SerializeAsync(context.Response.Body, body, Json, context.RequestAborted);
    }

    public static Task Unauthenticated(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status401Unauthorized, PlatformErrorCodes.Unauthenticated, "Authentication required", "A valid platform session is required.");

    /// <summary>Uniform answer for every credential refusal (wrong, unknown, locked, deactivated): no account state is revealed.</summary>
    public static Task InvalidCredentials(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status401Unauthorized, PlatformErrorCodes.InvalidCredentials, "Invalid credentials", "The user name or password is incorrect.");

    public static Task Forbidden(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status403Forbidden, PlatformErrorCodes.Forbidden, "Forbidden", "You do not have permission to perform this operation.");

    public static Task CsrfInvalid(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status403Forbidden, PlatformErrorCodes.CsrfTokenInvalid, "Antiforgery token invalid", "The antiforgery token is missing or invalid.");

    public static Task PasswordChangeRequired(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status403Forbidden, PlatformErrorCodes.PasswordChangeRequired, "Password change required",
            "The password must be changed before this operation is allowed. Use changeOwnPassword.");

    public static Task MfaEnrollmentRequired(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status403Forbidden, PlatformErrorCodes.MfaEnrollmentRequired, "MFA enrolment required",
            "Two-factor authentication must be set up before this operation is allowed. Use startMfaEnrollment and confirmMfaEnrollment.");

    public static Task MfaChallengeInvalid(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status401Unauthorized, PlatformErrorCodes.MfaChallengeInvalid, "MFA challenge invalid", "The sign-in step has expired or is no longer valid. Sign in again.");

    /// <summary>One answer for a wrong, replayed or locked-out code (401 at verifyMfa, 400 at confirmMfaEnrollment).</summary>
    public static Task InvalidMfaCode(HttpContext c, int status = StatusCodes.Status401Unauthorized) =>
        WriteAsync(c, status, PlatformErrorCodes.InvalidMfaCode, "Invalid code", "The code is incorrect or has already been used.");

    public static Task MfaAlreadyEnabled(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status409Conflict, PlatformErrorCodes.MfaAlreadyEnabled, "MFA already enabled", "Two-factor authentication is already set up for this account.");

    public static Task MfaEnrollmentNotStarted(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status409Conflict, PlatformErrorCodes.MfaEnrollmentNotStarted, "MFA enrolment not started", "There is no pending enrolment (or it expired). Start it again.");

    public static Task UnsupportedMediaType(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status415UnsupportedMediaType, PlatformErrorCodes.UnsupportedMediaType, "Unsupported media type", "The request body must be application/json.");

    public static Task BodyInvalid(HttpContext c, IDictionary<string, string[]>? errors) =>
        WriteAsync(c, StatusCodes.Status400BadRequest, PlatformErrorCodes.ValidationFailed, "One or more validation errors occurred", "The request body is invalid.", errors is { Count: > 0 } ? errors : null);

    public static Task PasswordRejected(HttpContext c, IReadOnlyList<string> reasons) =>
        WriteAsync(c, StatusCodes.Status400BadRequest, PlatformErrorCodes.PasswordRejected, "Password rejected", "The password does not meet the password policy.", reasons: reasons);

    public static Task Stale(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status409Conflict, PlatformErrorCodes.StaleVersion, "Stale version", "The credentials changed while the password was being changed. Nothing was changed.");

    public static Task NotFound(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status404NotFound, PlatformErrorCodes.NotFound, "Not found", "No such support request.");

    public static Task PreconditionRequired(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status428PreconditionRequired, PlatformErrorCodes.PreconditionRequired, "Precondition required", "This operation needs an If-Match header with the ETag last read. Read the request again to obtain it.");

    public static Task SupportStale(HttpContext c) =>
        WriteAsync(c, StatusCodes.Status409Conflict, PlatformErrorCodes.StaleVersion, "Stale version", "The request changed since it was read. Read it again and decide again. Nothing was changed.");

    public static Task InvalidState(HttpContext c, string detail) =>
        WriteAsync(c, StatusCodes.Status409Conflict, PlatformErrorCodes.InvalidStateTransition, "Invalid state transition", detail);

    public static Task RateLimited(HttpContext c, int retryAfterSeconds)
    {
        c.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return WriteAsync(c, StatusCodes.Status429TooManyRequests, PlatformErrorCodes.RateLimited, "Too many requests", "Too many requests. Retry after the number of seconds given in the Retry-After header.");
    }
}

/// <summary>
/// Antiforgery of the vendor host: double submit with its OWN names (HttpOnly cookie <c>__Host-ym_paf</c>, readable <c>__Host-XSRF-PLATFORM</c>, header
/// <c>X-XSRF-PLATFORM</c>). Request tokens are bound to the current identity. Login is CSRF-protected too. Built on <see cref="IAntiforgery"/>.
/// </summary>
public static class PlatformCsrf
{
    public static IServiceCollection AddPlatformCsrf(this IServiceCollection services) =>
        services.AddAntiforgery(o =>
        {
            o.HeaderName = PlatformConstants.XsrfHeaderName;
            o.Cookie.Name = PlatformConstants.AntiforgeryCookieName;
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.Path = "/";
            o.Cookie.Domain = null;
        });

    public static async Task<bool> IsValidAsync(HttpContext context)
    {
        var header = context.Request.Headers[PlatformConstants.XsrfHeaderName];
        if (header.Count != 1 || string.IsNullOrEmpty(header[0]) || header[0]!.Length > PlatformConstants.XsrfHeaderMaxLength)
        {
            return false; // never fall through to form parsing
        }

        try
        {
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false; // fail closed: always 403, never 400/500
        }
    }

    public static void IssueTokens(HttpContext context)
    {
        var tokens = context.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        context.Response.Cookies.Append(PlatformConstants.XsrfCookieName, tokens.RequestToken!, new CookieOptions
        {
            HttpOnly = false, // the admin client must read it
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
        });
    }

    /// <summary>Unsafe requests of cookie-authenticated callers and the anonymous login need a valid token (403 CSRF_TOKEN_INVALID). Unauthenticated callers never get here with a cookie principal, so 401 stays first.</summary>
    public static async Task MiddlewareAsync(HttpContext context, RequestDelegate next)
    {
        if (RequiresCheck(context) && !await IsValidAsync(context))
        {
            await PlatformProblems.CsrfInvalid(context);
            return;
        }

        await next(context);
    }

    private static bool RequiresCheck(HttpContext context)
    {
        var request = context.Request;
        if (!request.Path.StartsWithSegments("/api") || HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)
            || HttpMethods.IsOptions(request.Method) || HttpMethods.IsTrace(request.Method))
        {
            return false;
        }

        if (HttpMethods.IsPost(request.Method) && PlatformEndpoint.NameOf(context) is "login" or "verifyMfa") // by endpoint metadata: routing already normalised case and trailing slashes
        {
            return true;
        }

        return context.User.Identity is { IsAuthenticated: true, AuthenticationType: PlatformConstants.CookieScheme };
    }
}

/// <summary>The endpoint name routing matched for this request (null for unmatched routes).</summary>
internal static class PlatformEndpoint
{
    public static string? NameOf(HttpContext context) => context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IEndpointNameMetadata>()?.EndpointName;
}

/// <summary>While <c>MustChangePassword</c> is set every authenticated operation except <c>me</c>, <c>changeOwnPassword</c>, <c>logout</c>, <c>login</c> and <c>csrf</c> is 403 <c>PASSWORD_CHANGE_REQUIRED</c>.</summary>
public static class PlatformPasswordGate
{
    private static readonly HashSet<string> Allowed = ["getCurrentPlatformUser", "changeOwnPassword", "logout", "getCsrfToken", "login", "verifyMfa"]; // endpoint names

    public static Task MiddlewareAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path.StartsWithSegments("/api")
            && context.User.Identity?.IsAuthenticated == true
            && context.Items[PlatformConstants.SessionItem] is Platform.Infrastructure.PlatformSessionInfo { User.MustChangePassword: true }
            && !(PlatformEndpoint.NameOf(context) is { } name && Allowed.Contains(name))) // unmatched routes (no name) are gated too
        {
            return PlatformProblems.PasswordChangeRequired(context);
        }

        return next(context);
    }
}

/// <summary>
/// ADR-057 MFA gate, after the password gate: while <c>PlatformAuth:RequireMfa</c> is true and the signed-in user is not enrolled, only <c>me</c>, <c>logout</c>,
/// <c>getCsrfToken</c>, <c>login</c>, <c>changeOwnPassword</c> and the two enrolment operations pass (403 <c>MFA_ENROLLMENT_REQUIRED</c> for everything else, unmatched routes included).
/// </summary>
public static class PlatformMfaGate
{
    private static readonly HashSet<string> Allowed = ["getCurrentPlatformUser", "changeOwnPassword", "logout", "getCsrfToken", "login", "verifyMfa", "startMfaEnrollment", "confirmMfaEnrollment"];

    public static Task MiddlewareAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path.StartsWithSegments("/api")
            && context.User.Identity?.IsAuthenticated == true
            && context.Items[PlatformConstants.SessionItem] is Platform.Infrastructure.PlatformSessionInfo { User.MfaEnabled: false }
            && context.RequestServices.GetRequiredService<Platform.Infrastructure.PlatformAuthOptions>().RequireMfa
            && !(PlatformEndpoint.NameOf(context) is { } name && Allowed.Contains(name)))
        {
            return PlatformProblems.MfaEnrollmentRequired(context);
        }

        return next(context);
    }
}

/// <summary>Strict reader of the closed JSON bodies: object only, unknown/duplicate/null/wrong-type members are errors, 4096 bytes, values never echoed.</summary>
public static class PlatformBody
{
    public const int MaxBytes = 4096;

    public static bool IsJson(HttpRequest request) =>
        Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(request.ContentType, out var mt)
        && string.Equals(mt.MediaType.Value, "application/json", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns the string members in <paramref name="members"/> (all required), or null with <paramref name="errors"/> (possibly empty when no member can be named).</summary>
    public static async Task<Dictionary<string, string>?> ReadAsync(HttpRequest request, string[] members, Dictionary<string, string[]> errors, int maxBytes = MaxBytes, int maxLength = 128, bool optional = false)
    {
        if (request.ContentLength > maxBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, request.HttpContext.RequestAborted)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        try
        {
            using var doc = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 4, CommentHandling = JsonCommentHandling.Disallow });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (!members.Contains(p.Name, StringComparer.Ordinal))
                {
                    errors[Safe(p.Name)] = ["Unknown member."];
                }
            }

            foreach (var name in members)
            {
                if (!doc.RootElement.TryGetProperty(name, out var e))
                {
                    if (!optional) errors[name] = [$"{name} is required."];
                }
                else if (e.ValueKind != JsonValueKind.String)
                {
                    errors[name] = [$"{name} must be a string."];
                }
                else if (e.GetString() is { Length: > 0 } value && value.Length <= maxLength)
                {
                    result[name] = value;
                }
                else
                {
                    errors[name] = [$"{name} must be 1 to {maxLength} characters."];
                }
            }

            return errors.Count > 0 ? null : result;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>Echoed member names are reduced to safe ASCII (no control or format characters), at most 64.</summary>
    private static string Safe(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name)
        {
            if (sb.Length >= 64) break;
            if (c is >= ' ' and <= '~') sb.Append(c);
        }

        return sb.ToString();
    }
}

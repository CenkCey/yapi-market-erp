using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using YapiMarket.Api.Http;
using YapiMarket.Application.Auth;

namespace YapiMarket.Api.Auth;

/// <summary>
/// Antiforgery (ADR-038 D14, contract "Authentication evaluation"): double-submit with the Angular convention. The HttpOnly cookie
/// <c>__Host-ym_af</c> carries the cookie token, the script-readable <c>__Host-XSRF-TOKEN</c> carries the request token that the client
/// echoes in <c>X-XSRF-TOKEN</c>. Request tokens are bound to the current user, so a token issued for a previous identity no longer
/// validates after login or logout. Built on <see cref="IAntiforgery"/> (no custom cryptography).
/// </summary>
public static class Csrf
{
    public static IServiceCollection AddCsrf(this IServiceCollection services)
    {
        services.AddAntiforgery(o =>
        {
            o.HeaderName = AuthConstants.XsrfHeaderName;
            o.Cookie.Name = AuthConstants.AntiforgeryCookieName;
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.Path = "/";
            o.Cookie.Domain = null;
        });
        return services;
    }

    /// <summary>True when the request carries exactly one non-empty, not oversized header that validates against the antiforgery cookie and the current user.</summary>
    public static async Task<bool> IsValidAsync(HttpContext context)
    {
        var header = context.Request.Headers[AuthConstants.XsrfHeaderName];
        if (header.Count != 1 || string.IsNullOrEmpty(header[0]) || header[0]!.Length > AuthConstants.XsrfHeaderMaxLength)
        {
            return false; // never fall through to form parsing (the library reads the form body only when the header is empty)
        }

        try
        {
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false; // fail closed: any validation or deserialization problem is a 403, never a 400/500
        }
    }

    /// <summary>
    /// Issues (or re-issues) the token pair for the CURRENT <see cref="HttpContext.User"/>: the library stores the HttpOnly cookie token
    /// when none exists and this adds the readable request-token cookie.
    /// </summary>
    public static void IssueTokens(HttpContext context)
    {
        var tokens = context.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        context.Response.Cookies.Append(AuthConstants.XsrfCookieName, tokens.RequestToken!, new CookieOptions
        {
            HttpOnly = false, // the web client must read it
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
        });
    }

    /// <summary>
    /// Middleware between authentication and authorization: cookie-authenticated unsafe requests and the anonymous cookie login must
    /// present a valid token; bearer requests are exempt. Any failure is 403 CSRF_TOKEN_INVALID. Runs after 401 (unauthenticated callers
    /// never reach it with a cookie principal) and before the permission check and the operation.
    /// </summary>
    public static async Task MiddlewareAsync(HttpContext context, RequestDelegate next)
    {
        if (RequiresCheck(context) && !await IsValidAsync(context))
        {
            ApiSecurityEvents.Rejected(context, SecurityEventType.CsrfRejected, AuthChannel.Web);
            await Problems.CsrfInvalid(context);
            return;
        }

        await next(context);
    }

    private static bool RequiresCheck(HttpContext context)
    {
        var request = context.Request;
        if (!request.Path.StartsWithSegments("/api") || IsSafeMethod(request.Method))
        {
            return false;
        }

        if (HttpMethods.IsPost(request.Method)
            && string.Equals(request.Path.Value?.TrimEnd('/'), AuthConstants.LoginPath, StringComparison.OrdinalIgnoreCase))
        {
            return true; // login CSRF: the anonymous cookie login is protected too
        }

        if (IsTokenOperation(request.Path))
        {
            return false; // F3: issueToken, refreshToken and revokeToken never use the cookie identity, even when a session cookie accompanies the request
        }

        return SessionPrincipal.IsCookieAuthenticated(context.User);
    }

    private static readonly string[] TokenOperationPaths =
    [
        AuthConstants.AuthRoutePrefix + "/token",
        AuthConstants.AuthRoutePrefix + "/token/refresh",
        AuthConstants.AuthRoutePrefix + "/token/revoke",
    ];

    // Same normalisation as routing: case-insensitive, one optional trailing slash.
    private static bool IsTokenOperation(PathString path) =>
        TokenOperationPaths.Any(p => string.Equals(path.Value?.TrimEnd('/'), p, StringComparison.OrdinalIgnoreCase));

    private static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method);
}

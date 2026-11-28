using System.Security.Claims;
using YapiMarket.Application.Auth;

namespace YapiMarket.Api.Auth;

/// <summary>
/// Builds principals for both channels and caches the per-request <see cref="ValidatedSession"/>. A principal stored in a cookie or
/// carried by a JWT holds only <c>sub</c> and <c>sid</c>; role claims are added here from the freshly validated session on every
/// request (ADR-038 D1), so a role change is visible on the next call.
/// </summary>
public static class SessionPrincipal
{
    /// <summary>Principal persisted in the cookie ticket: sub + sid only, no roles.</summary>
    public static ClaimsPrincipal ForSignIn(Guid userId, Guid sessionId) =>
        new(new ClaimsIdentity(
            [
                new Claim(AuthConstants.SubjectClaim, userId.ToString("D")),
                new Claim(AuthConstants.SessionClaim, sessionId.ToString("D")),
            ],
            AuthConstants.CookieScheme,
            AuthConstants.SubjectClaim,
            AuthConstants.RoleClaim));

    /// <summary>Request principal: sub, sid and one <c>role</c> claim per role of the validated session.</summary>
    public static ClaimsPrincipal ForRequest(ValidatedSession session, string authenticationType)
    {
        var claims = new List<Claim>
        {
            new(AuthConstants.SubjectClaim, session.User.UserId.ToString("D")),
            new(AuthConstants.SessionClaim, session.SessionId.ToString("D")),
        };
        claims.AddRange(AuthRoles.Normalize(session.User.Roles).Select(r => new Claim(AuthConstants.RoleClaim, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType, AuthConstants.SubjectClaim, AuthConstants.RoleClaim));
    }

    /// <summary>Reads sub and sid from a principal; false when either is missing or not a GUID.</summary>
    public static bool TryRead(ClaimsPrincipal? principal, out Guid userId, out Guid sessionId)
    {
        userId = sessionId = Guid.Empty;
        return principal is not null
            && Guid.TryParse(principal.FindFirst(AuthConstants.SubjectClaim)?.Value, out userId)
            && Guid.TryParse(principal.FindFirst(AuthConstants.SessionClaim)?.Value, out sessionId)
            && userId != Guid.Empty
            && sessionId != Guid.Empty;
    }

    public static void Cache(HttpContext context, ValidatedSession session) =>
        context.Items[AuthConstants.ValidatedSessionItem] = session;

    public static ValidatedSession? Cached(HttpContext context) =>
        context.Items.TryGetValue(AuthConstants.ValidatedSessionItem, out var value) ? value as ValidatedSession : null;

    /// <summary>True when the request was authenticated by the session cookie (as opposed to a bearer token).</summary>
    public static bool IsCookieAuthenticated(ClaimsPrincipal? principal) =>
        principal?.Identity is { IsAuthenticated: true, AuthenticationType: AuthConstants.CookieScheme };
}

namespace YapiMarket.Application.Auth;

/// <summary>
/// Per-request session validation (ADR-038 D1) for both the cookie validator and the JWT <c>OnTokenValidated</c> handler: one
/// store call returns session, user and roles; the result is re-checked here (fail closed against a faulty store), then activity is
/// recorded with throttling (write at most once per <see cref="AuthSessionOptions.SessionTouchInterval"/>). Web sessions slide
/// their idle expiry (8 h, never beyond the absolute cap); mobile sessions only update <c>LastSeenAt</c> because their idle
/// lifetime is renewed by refresh-token rotation, not by API calls.
/// </summary>
public sealed class SessionValidator(IAuthSessionStore sessions, AuthSessionOptions options, TimeProvider time)
{
    /// <summary>Returns the validated session (user and roles as of now) or null when the request must be treated as unauthenticated (401).</summary>
    public async Task<ValidatedSession?> ValidateAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var session = await sessions.ValidateSessionAsync(sessionId, now, cancellationToken);

        if (session is null
            || session.SessionId != sessionId
            || !session.User.IsActive
            || !string.Equals(session.SessionUserSecurityStamp, session.User.SecurityStamp, StringComparison.Ordinal) // F11: a stamp rotation kills older sessions
            || !SessionLifetimeRules.IsWithinLifetime(now, session.IdleExpiresAt, session.AbsoluteExpiresAt))
        {
            return null;
        }

        if (now - session.LastSeenAt >= options.SessionTouchInterval)
        {
            DateTimeOffset? newIdle = null;
            if (session.Channel == AuthChannel.Web)
            {
                var slid = SessionLifetimeRules.IdleExpiry(now, options.WebIdleLifetime, session.AbsoluteExpiresAt);
                if (slid > session.IdleExpiresAt)
                {
                    newIdle = slid;
                }
            }

            await sessions.TouchSessionAsync(sessionId, now, newIdle, cancellationToken);
        }

        return session;
    }
}

namespace YapiMarket.Application.Auth;

/// <summary>
/// Pure lifetime rules (ADR-038 D4), shared by the use cases and by the Infrastructure session store so that the
/// "refresh expiry = min(now + idle, absolute cap)" rule exists exactly once.
/// </summary>
public static class SessionLifetimeRules
{
    /// <summary>Absolute cap of a new session: <paramref name="createdAt"/> + <paramref name="absoluteLifetime"/>.</summary>
    public static DateTimeOffset AbsoluteExpiry(DateTimeOffset createdAt, TimeSpan absoluteLifetime) =>
        createdAt + absoluteLifetime;

    /// <summary>
    /// New idle/refresh expiry: <c>min(now + idleLifetime, absoluteCap)</c>; no cap when <paramref name="absoluteCap"/> is null.
    /// Used for the initial idle expiry, for web sliding and for the expiry of every rotated refresh token.
    /// </summary>
    public static DateTimeOffset IdleExpiry(DateTimeOffset now, TimeSpan idleLifetime, DateTimeOffset? absoluteCap)
    {
        var candidate = now + idleLifetime;
        return absoluteCap is { } cap && cap < candidate ? cap : candidate;
    }

    /// <summary>True when the session is neither idle- nor absolute-expired at <paramref name="now"/> (expiry instants are exclusive).</summary>
    public static bool IsWithinLifetime(DateTimeOffset now, DateTimeOffset idleExpiresAt, DateTimeOffset? absoluteExpiresAt) =>
        idleExpiresAt > now && (absoluteExpiresAt is null || absoluteExpiresAt > now);
}

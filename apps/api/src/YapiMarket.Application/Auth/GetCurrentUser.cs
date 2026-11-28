namespace YapiMarket.Application.Auth;

/// <summary>
/// Current user for <c>GET /auth/me</c> and token/login responses (contract <c>CurrentUser</c>). Roles and permissions are
/// derived from the session validated for THIS request (live, ADR-038 D1), through the shared role-permission map.
/// </summary>
public sealed class GetCurrentUser(SessionValidator validator)
{
    /// <summary>Pure mapping from an already validated session (no I/O); the Api uses this when its validator stored the session for the request.</summary>
    public static CurrentUser From(ValidatedSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return CurrentUser.From(session.User);
    }

    /// <summary>Validates the session (throttled touch included) and maps it; null means unauthenticated (401).</summary>
    public async Task<CurrentUser?> ExecuteAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var session = await validator.ValidateAsync(sessionId, cancellationToken);
        return session is null ? null : From(session);
    }
}

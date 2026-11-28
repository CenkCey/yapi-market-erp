namespace YapiMarket.Application.Auth;

/// <summary>
/// Web logout (contract <c>logout</c>): revokes the session of the authenticated cookie with reason Logout. Idempotent: an already
/// revoked or unknown session is not an error (the Api answers 204; a 401 for an invalid cookie is produced earlier by authentication).
/// </summary>
public sealed class Logout(IAuthSessionStore sessions, ISecurityEventLog events, TimeProvider time)
{
    /// <param name="sessionId">The <c>sid</c> of the authenticated cookie session.</param>
    /// <param name="userId">The authenticated user (recorded as the revoker).</param>
    public async Task ExecuteAsync(Guid sessionId, Guid userId, string? clientIp = null, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        if (await sessions.RevokeSessionAsync(sessionId, SessionRevocationReason.Logout, userId, now, cancellationToken))
        {
            events.Write(new SecurityEvent(
                SecurityEventType.SessionRevoked, now, userId, sessionId, AuthChannel.Web,
                SessionRevocationReason.Logout, AuthInput.ClientIp(clientIp)));
        }
    }
}

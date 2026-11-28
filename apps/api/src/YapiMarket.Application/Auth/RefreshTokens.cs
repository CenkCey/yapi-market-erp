using System.Text;

namespace YapiMarket.Application.Auth;

/// <summary>Refresh input. The token is redacted from <c>ToString()</c>.</summary>
public sealed record RefreshTokensCommand(string RefreshToken, string? ClientIp = null)
{
    private bool PrintMembers(StringBuilder builder) => false; // redacted: contains the refresh token
}

/// <summary>Outcome of <see cref="RefreshTokens"/>.</summary>
public abstract record RefreshTokensResult
{
    private RefreshTokensResult()
    {
    }

    /// <summary>TokenIssue redacts its own ToString(), so this record prints no token either.</summary>
    public sealed record Succeeded(TokenIssue Tokens) : RefreshTokensResult;

    /// <summary>
    /// Unknown, expired, consumed (reuse), revoked session or deactivated user: all map to 401 <c>REFRESH_TOKEN_INVALID</c>
    /// with identical bodies (no oracle).
    /// </summary>
    public sealed record RefreshTokenInvalid : RefreshTokensResult;
}

/// <summary>
/// Refresh-token rotation (contract <c>refreshToken</c>, ADR-038 D4/D5). The store performs the atomic rotation; this use case
/// maps the result, re-reads the user, mints the access token and logs. No grace window: reuse of a consumed token revokes the session.
/// </summary>
public sealed class RefreshTokens(
    IAuthSessionStore sessions,
    IUserAuthenticator users,
    IAccessTokenIssuer accessTokens,
    ISecurityEventLog events,
    AuthSessionOptions options,
    TimeProvider time)
{
    public async Task<RefreshTokensResult> ExecuteAsync(RefreshTokensCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrEmpty(command.RefreshToken);
        var clientIp = AuthInput.ClientIp(command.ClientIp);
        var now = time.GetUtcNow();

        var rotation = await sessions.RotateRefreshTokenAsync(
            new RotateRefreshTokenRequest(command.RefreshToken, now, options.MobileRefreshIdleLifetime), cancellationToken);

        switch (rotation)
        {
            case RefreshRotationResult.Reused reused:
                events.Write(new SecurityEvent(
                    SecurityEventType.RefreshTokenReuseDetected, now, reused.UserId, reused.SessionId, AuthChannel.Mobile,
                    SessionRevocationReason.TokenReuse, clientIp));
                return new RefreshTokensResult.RefreshTokenInvalid();

            case RefreshRotationResult.Rotated rotated:
                var user = await users.GetUserAsync(rotated.UserId, cancellationToken);
                if (user is null || !user.IsActive)
                {
                    // Deactivated between the rotation commit and now: close the session, hand out nothing.
                    await sessions.RevokeSessionAsync(rotated.SessionId, SessionRevocationReason.UserDeactivated, null, now, cancellationToken);
                    events.Write(new SecurityEvent(
                        SecurityEventType.RefreshRejected, now, rotated.UserId, rotated.SessionId, AuthChannel.Mobile,
                        SessionRevocationReason.UserDeactivated, clientIp));
                    return new RefreshTokensResult.RefreshTokenInvalid();
                }

                var access = accessTokens.Issue(user.UserId, rotated.SessionId, now);
                events.Write(new SecurityEvent(
                    SecurityEventType.TokenRefreshed, now, user.UserId, rotated.SessionId, AuthChannel.Mobile, ClientIp: clientIp));
                return new RefreshTokensResult.Succeeded(new TokenIssue(
                    rotated.SessionId, access.Token, access.ExpiresAt, rotated.NewToken.Token, rotated.NewToken.ExpiresAt, CurrentUser.From(user)));

            default:
                // Invalid, and any unexpected port result: fail closed.
                events.Write(new SecurityEvent(SecurityEventType.RefreshRejected, now, Channel: AuthChannel.Mobile, ClientIp: clientIp));
                return new RefreshTokensResult.RefreshTokenInvalid();
        }
    }
}

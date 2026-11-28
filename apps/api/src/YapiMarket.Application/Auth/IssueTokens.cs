using System.Text;

namespace YapiMarket.Application.Auth;

/// <summary>Mobile sign-in input. The password is redacted from <c>ToString()</c>.</summary>
public sealed record IssueTokensCommand(string UserName, string Password, string? DeviceLabel = null, string? ClientIp = null)
{
    private bool PrintMembers(StringBuilder builder) => false; // redacted: contains the password
}

/// <summary>Outcome of <see cref="IssueTokens"/>. The Api maps the failures to 401 <c>INVALID_CREDENTIALS</c> / <c>ACCOUNT_DISABLED</c>.</summary>
public abstract record IssueTokensResult
{
    private IssueTokensResult()
    {
    }

    /// <summary>TokenIssue redacts its own ToString(), so this record prints no token either.</summary>
    public sealed record Succeeded(TokenIssue Tokens) : IssueTokensResult;

    public sealed record InvalidCredentials : IssueTokensResult;

    public sealed record AccountDisabled : IssueTokensResult;
}

/// <summary>
/// Mobile sign-in (contract <c>issueToken</c>): authenticate, create a Mobile session (7 d idle per rotation, 30 d absolute, D4),
/// issue the first refresh token (expiry min(now + 7 d, session cap)) and the access JWT. Never touches an existing session.
/// <para>
/// Atomicity: the session insert and the refresh-token insert are two store calls. If the second fails the session is left without
/// any token and simply expires (idle 7 d); it can never be used because no credential for it was ever returned.
/// </para>
/// </summary>
public sealed class IssueTokens(
    IUserAuthenticator authenticator,
    IAuthSessionStore sessions,
    IAccessTokenIssuer accessTokens,
    ISecurityEventLog events,
    AuthSessionOptions options,
    TimeProvider time)
{
    public async Task<IssueTokensResult> ExecuteAsync(IssueTokensCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrEmpty(command.UserName);
        ArgumentException.ThrowIfNullOrEmpty(command.Password);
        var deviceLabel = AuthInput.DeviceLabel(command.DeviceLabel);
        var clientIp = AuthInput.ClientIp(command.ClientIp);

        var verification = await authenticator.VerifyCredentialsAsync(
            AuthInput.NormalizeUserName(command.UserName), command.Password, cancellationToken);

        // Defence in depth: a Success for an inactive user is a port bug; it is treated as Disabled (fail closed).
        if (verification is CredentialVerification.Disabled or CredentialVerification.Success { User.IsActive: false })
        {
            events.Write(new SecurityEvent(SecurityEventType.LoginFailedAccountDisabled, time.GetUtcNow(), Channel: AuthChannel.Mobile, ClientIp: clientIp));
            return new IssueTokensResult.AccountDisabled();
        }

        if (verification is not CredentialVerification.Success { User: var user })
        {
            events.Write(new SecurityEvent(SecurityEventType.LoginFailedInvalidCredentials, time.GetUtcNow(), Channel: AuthChannel.Mobile, ClientIp: clientIp));
            return new IssueTokensResult.InvalidCredentials();
        }

        var now = time.GetUtcNow();
        var absolute = SessionLifetimeRules.AbsoluteExpiry(now, options.MobileAbsoluteLifetime);
        var refreshExpiry = SessionLifetimeRules.IdleExpiry(now, options.MobileRefreshIdleLifetime, absolute);

        var sessionId = await sessions.CreateSessionAsync(
            new NewAuthSession(user.UserId, AuthChannel.Mobile, deviceLabel, clientIp, now, refreshExpiry, absolute, user.SecurityStamp), cancellationToken);
        var refresh = await sessions.IssueRefreshTokenAsync(sessionId, now, refreshExpiry, cancellationToken);
        var access = accessTokens.Issue(user.UserId, sessionId, now);

        events.Write(new SecurityEvent(SecurityEventType.LoginSucceeded, now, user.UserId, sessionId, AuthChannel.Mobile, ClientIp: clientIp));
        return new IssueTokensResult.Succeeded(new TokenIssue(
            sessionId, access.Token, access.ExpiresAt, refresh.Token, refresh.ExpiresAt, CurrentUser.From(user)));
    }
}

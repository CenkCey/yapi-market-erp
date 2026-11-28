using System.Text;

namespace YapiMarket.Application.Auth;

/// <summary>
/// Web login input. <paramref name="PreviousSessionId"/> is the <c>sid</c> of a session cookie that accompanied the request
/// (already authenticated by the Api), or null. The password is redacted from <c>ToString()</c>.
/// </summary>
public sealed record WebLoginCommand(string UserName, string Password, Guid? PreviousSessionId = null, string? ClientIp = null)
{
    private bool PrintMembers(StringBuilder builder) => false; // redacted: contains the password
}

/// <summary>Outcome of <see cref="LoginWithCookie"/>. The Api maps the failures to 401 <c>INVALID_CREDENTIALS</c> / <c>ACCOUNT_DISABLED</c>.</summary>
public abstract record WebLoginResult
{
    private WebLoginResult()
    {
    }

    /// <summary>Authenticated; the Api sets the session cookie to <paramref name="SessionId"/> and returns <paramref name="User"/>.</summary>
    public sealed record Succeeded(CurrentUser User, Guid SessionId) : WebLoginResult;

    public sealed record InvalidCredentials : WebLoginResult;

    public sealed record AccountDisabled : WebLoginResult;
}

/// <summary>
/// Web cookie login (ADR-038, contract <c>login</c>). Order of work: authenticate; only on success revoke a presented still-valid
/// previous session with <see cref="SessionRevocationReason.Superseded"/> (revoke first, so a failure leaves the system closed rather
/// than with two live sessions), then create a new Web session (8 h idle sliding, 12 h absolute, D4) and return the user.
/// A failed login never touches any session. A new <c>sid</c> is always created (no fixation, T9).
/// </summary>
public sealed class LoginWithCookie(
    IUserAuthenticator authenticator,
    IAuthSessionStore sessions,
    ISecurityEventLog events,
    AuthSessionOptions options,
    TimeProvider time)
{
    public async Task<WebLoginResult> ExecuteAsync(WebLoginCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrEmpty(command.UserName);
        ArgumentException.ThrowIfNullOrEmpty(command.Password);
        var clientIp = AuthInput.ClientIp(command.ClientIp);

        var verification = await authenticator.VerifyCredentialsAsync(
            AuthInput.NormalizeUserName(command.UserName), command.Password, cancellationToken);

        // Defence in depth: a Success for an inactive user is a port bug; it is treated as Disabled (fail closed).
        if (verification is CredentialVerification.Disabled or CredentialVerification.Success { User.IsActive: false })
        {
            events.Write(new SecurityEvent(SecurityEventType.LoginFailedAccountDisabled, time.GetUtcNow(), Channel: AuthChannel.Web, ClientIp: clientIp));
            return new WebLoginResult.AccountDisabled();
        }

        if (verification is not CredentialVerification.Success { User: var user })
        {
            // InvalidCredentials, and any unexpected port result: fail closed with the uniform answer.
            events.Write(new SecurityEvent(SecurityEventType.LoginFailedInvalidCredentials, time.GetUtcNow(), Channel: AuthChannel.Web, ClientIp: clientIp));
            return new WebLoginResult.InvalidCredentials();
        }

        var now = time.GetUtcNow();

        if (command.PreviousSessionId is { } previousId)
        {
            var previous = await sessions.ValidateSessionAsync(previousId, now, cancellationToken);
            if (previous is not null
                && await sessions.RevokeSessionAsync(previousId, SessionRevocationReason.Superseded, null, now, cancellationToken))
            {
                events.Write(new SecurityEvent(
                    SecurityEventType.SessionRevoked, now, previous.User.UserId, previousId, previous.Channel,
                    SessionRevocationReason.Superseded, clientIp));
            }
        }

        var absolute = SessionLifetimeRules.AbsoluteExpiry(now, options.WebAbsoluteLifetime);
        var idle = SessionLifetimeRules.IdleExpiry(now, options.WebIdleLifetime, absolute);
        var sessionId = await sessions.CreateSessionAsync(
            new NewAuthSession(user.UserId, AuthChannel.Web, null, clientIp, now, idle, absolute, user.SecurityStamp), cancellationToken);

        events.Write(new SecurityEvent(SecurityEventType.LoginSucceeded, now, user.UserId, sessionId, AuthChannel.Web, ClientIp: clientIp));
        return new WebLoginResult.Succeeded(CurrentUser.From(user), sessionId);
    }
}

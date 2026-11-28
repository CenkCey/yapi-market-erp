using System.Text;

namespace YapiMarket.Application.Auth;

/// <summary>
/// What the Application needs to know about a user for authentication decisions and for building <see cref="CurrentUser"/>.
/// <paramref name="UserName"/> is the stored lower-case form. <paramref name="Roles"/> are the Identity role names held now
/// (any order, may contain unknown names: use cases normalise through <see cref="AuthRoles.Normalize"/>).
/// </summary>
public sealed record AuthUserSnapshot(
    Guid UserId,
    string UserName,
    string DisplayName,
    bool IsActive,
    IReadOnlyList<string> Roles,
    bool MustChangePassword = false,
    string SecurityStamp = "")
{
    private bool PrintMembers(StringBuilder builder) => false; // redacted: carries the security stamp
}

/// <summary>
/// Result of validating a session for a request (see <see cref="IAuthSessionStore.ValidateSessionAsync"/>): the session state
/// plus its user and roles, loaded by one call (ADR-038 D1).
/// </summary>
public sealed record ValidatedSession(
    Guid SessionId,
    AuthChannel Channel,
    DateTimeOffset LastSeenAt,
    DateTimeOffset IdleExpiresAt,
    DateTimeOffset? AbsoluteExpiresAt,
    AuthUserSnapshot User,
    string SessionUserSecurityStamp = "")
{
    private bool PrintMembers(StringBuilder builder) => false; // redacted: carries the security stamp
}

/// <summary>
/// The contract's <c>CurrentUser</c>. Roles in ADR-026 order without duplicates; permissions are the role-derived names declared
/// in the contract, unique, in ordinal order.
/// </summary>
public sealed record CurrentUser(
    Guid UserId,
    string UserName,
    string DisplayName,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Permissions,
    bool MustChangePassword = false)
{
    /// <summary>Builds the response user from a snapshot: roles normalised, permissions derived from the shared map.</summary>
    public static CurrentUser From(AuthUserSnapshot user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var roles = AuthRoles.Normalize(user.Roles);
        return new CurrentUser(user.UserId, user.UserName, user.DisplayName, roles, RolePermissionMap.PermissionsFor(roles), user.MustChangePassword);
    }
}

/// <summary>Data for creating a session (see <see cref="IAuthSessionStore.CreateSessionAsync"/>). All instants UTC (ADR-032).</summary>
public sealed record NewAuthSession(
    Guid UserId,
    AuthChannel Channel,
    string? DeviceLabel,
    string? CreatedIp,
    DateTimeOffset CreatedAt,
    DateTimeOffset IdleExpiresAt,
    DateTimeOffset AbsoluteExpiresAt,
    string UserSecurityStamp)
{
    private bool PrintMembers(StringBuilder builder) => false; // redacted: carries the security stamp
}

/// <summary>A freshly issued refresh token. <paramref name="Token"/> is the plaintext, shown once, never persisted or logged.</summary>
public sealed record IssuedRefreshToken(string Token, DateTimeOffset ExpiresAt)
{
    private bool PrintMembers(StringBuilder builder) => false; // redacted: the token is a secret
}

/// <summary>An issued access JWT (opaque to the Application). Never logged.</summary>
public sealed record IssuedAccessToken(string Token, DateTimeOffset ExpiresAt)
{
    private bool PrintMembers(StringBuilder builder) => false; // redacted
}

/// <summary>Everything the Api needs for a <c>TokenResponse</c> (access token comes from <see cref="IAccessTokenIssuer"/>).</summary>
public sealed record TokenIssue(
    Guid SessionId,
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt,
    CurrentUser User)
{
    private bool PrintMembers(StringBuilder builder) => false; // redacted: contains both tokens
}

/// <summary>A session that a revoke call actually changed (for logging only; never shown to clients).</summary>
public sealed record RevokedSessionInfo(Guid SessionId, Guid UserId);

namespace YapiMarket.Application.Auth;

/// <summary>
/// Session and token lifetimes (ADR-029, ADR-038 D4). Defaults are the accepted values; the Api binds this from
/// configuration (<see cref="SectionName"/>) and registers one instance. Contains no secrets.
/// </summary>
public sealed class AuthSessionOptions
{
    public const string SectionName = "Auth:Sessions";

    /// <summary>Access JWT lifetime (ADR-029: 15 min). Applied by the <see cref="IAccessTokenIssuer"/> implementation.</summary>
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Web cookie session idle (sliding) lifetime (ADR-038 D4: 8 h).</summary>
    public TimeSpan WebIdleLifetime { get; set; } = TimeSpan.FromHours(8);

    /// <summary>Web session absolute cap from login (ADR-038 D4: 12 h).</summary>
    public TimeSpan WebAbsoluteLifetime { get; set; } = TimeSpan.FromHours(12);

    /// <summary>Mobile refresh token lifetime per rotation = idle lifetime of the session (ADR-038 D4: 7 days).</summary>
    public TimeSpan MobileRefreshIdleLifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Mobile session absolute cap from issue (ADR-038 D4: 30 days).</summary>
    public TimeSpan MobileAbsoluteLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Minimum time between two <c>LastSeenAt</c>/sliding writes of the same session (write throttling, avoids one UPDATE
    /// per request). Not specified by an ADR: implementation default of 1 minute.
    /// </summary>
    public TimeSpan SessionTouchInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Throws <see cref="InvalidOperationException"/> when the values are inconsistent (call once at startup).</summary>
    public void Validate()
    {
        Require(AccessTokenLifetime > TimeSpan.Zero, nameof(AccessTokenLifetime));
        Require(WebIdleLifetime > TimeSpan.Zero, nameof(WebIdleLifetime));
        Require(MobileRefreshIdleLifetime > TimeSpan.Zero, nameof(MobileRefreshIdleLifetime));
        Require(WebAbsoluteLifetime >= WebIdleLifetime, nameof(WebAbsoluteLifetime) + " must be >= " + nameof(WebIdleLifetime));
        Require(MobileAbsoluteLifetime >= MobileRefreshIdleLifetime, nameof(MobileAbsoluteLifetime) + " must be >= " + nameof(MobileRefreshIdleLifetime));
        Require(SessionTouchInterval >= TimeSpan.Zero && SessionTouchInterval < WebIdleLifetime, nameof(SessionTouchInterval));
    }

    private static void Require(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Invalid auth session option: {what}.");
        }
    }
}

/// <summary>
/// Lockout parameters (ADR-029: 5 failed attempts, 15 minutes). Consumed by the <see cref="IUserAuthenticator"/> implementation
/// (Infrastructure maps them onto Identity's lockout options). Contains no secrets.
/// </summary>
public sealed class AuthLockoutOptions
{
    public const string SectionName = "Auth:Lockout";

    public int MaxFailedAttempts { get; set; } = 5;

    public TimeSpan LockoutDuration { get; set; } = TimeSpan.FromMinutes(15);

    public void Validate()
    {
        if (MaxFailedAttempts < 1)
        {
            throw new InvalidOperationException("Invalid auth lockout option: MaxFailedAttempts must be >= 1.");
        }

        if (LockoutDuration <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Invalid auth lockout option: LockoutDuration must be positive.");
        }
    }
}

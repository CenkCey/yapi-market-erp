namespace YapiMarket.Application.Auth;

/// <summary>Outcome of <see cref="IUserAuthenticator.VerifyCredentialsAsync"/> (ADR-038 D6 as amended).</summary>
public abstract record CredentialVerification
{
    private CredentialVerification()
    {
    }

    /// <summary>Correct password on an active, not locked account. <paramref name="User"/> is loaded with its current roles.</summary>
    public sealed record Success(AuthUserSnapshot User) : CredentialVerification;

    /// <summary>
    /// Unknown user, wrong password, OR locked account. The three cases are indistinguishable to callers (same type, same
    /// timing class) so they cannot be told apart by clients or by the Application.
    /// </summary>
    public sealed record InvalidCredentials : CredentialVerification;

    /// <summary>Correct password on a deactivated account (and the account is not locked).</summary>
    public sealed record Disabled : CredentialVerification;
}

/// <summary>
/// Port: password verification, lockout and user lookup. Implemented in Infrastructure on ASP.NET Core Identity
/// (UserManager/SignInManager: PBKDF2 V3, lockout, rehash on login); the Application never sees hashes.
/// </summary>
public interface IUserAuthenticator
{
    /// <summary>
    /// Verifies a login attempt. <paramref name="userName"/> arrives already lower-cased (ASCII, validated by the Api against
    /// <c>^[A-Za-z0-9._-]{1,64}$</c>); the implementation must still look it up case-insensitively/normalised and must treat any
    /// input it cannot match as unknown, never throw for it. <paramref name="password"/> is not trimmed (1..128 code points,
    /// validated by the Api) and must never be logged.
    /// <para>Deterministic evaluation order (ADR-038 D6 amended, contract 0.4.0):</para>
    /// <list type="number">
    /// <item>Locked account (lockout end in the future): return <see cref="CredentialVerification.InvalidCredentials"/> WITHOUT
    /// verifying the stored password, but compute a dummy hash so the timing matches the other two branches. The failure counter is not changed.</item>
    /// <item>Unknown user: compute a dummy hash, return InvalidCredentials.</item>
    /// <item>Wrong password: record the failed attempt (lockout after <see cref="AuthLockoutOptions.MaxFailedAttempts"/> failures
    /// for <see cref="AuthLockoutOptions.LockoutDuration"/>; emit <see cref="SecurityEventType.AccountLockedOut"/> when this
    /// attempt starts a lock) and return InvalidCredentials.</item>
    /// <item>Correct password but the user is not active: return <see cref="CredentialVerification.Disabled"/>. It is not counted
    /// as a failed attempt and must never lock the account.</item>
    /// <item>Otherwise reset the failure counter, rehash the password if the stored hash uses outdated parameters, and return
    /// <see cref="CredentialVerification.Success"/> with the user's current roles.</item>
    /// </list>
    /// Failed-attempt counting must be race-safe (concurrent wrong passwords must not lose increments or throw); a concurrency
    /// conflict while updating counters must never surface as an exception to the caller (retry or treat as InvalidCredentials).
    /// Each call is its own unit of work; the Application wraps nothing around it.
    /// </summary>
    Task<CredentialVerification> VerifyCredentialsAsync(string userName, string password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads the user's current snapshot (<see cref="AuthUserSnapshot.IsActive"/> and roles as of now), or null if the user does
    /// not exist. Read-only. Inactive users ARE returned (callers decide).
    /// </summary>
    Task<AuthUserSnapshot?> GetUserAsync(Guid userId, CancellationToken cancellationToken = default);
}

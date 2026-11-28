using System.Text;

namespace YapiMarket.Application.Auth;

/// <summary>
/// Outcome of <see cref="IAuthSessionStore.RotateRefreshTokenAsync"/>. Callers treat <see cref="Invalid"/> and <see cref="Reused"/>
/// identically towards the client (401 <c>REFRESH_TOKEN_INVALID</c>); the distinction exists for security logging only.
/// </summary>
public abstract record RefreshRotationResult
{
    private RefreshRotationResult()
    {
    }

    /// <summary>Old token consumed, replacement stored. <paramref name="NewToken"/> is the plaintext of the replacement (shown once).</summary>
    public sealed record Rotated(Guid SessionId, Guid UserId, IssuedRefreshToken NewToken) : RefreshRotationResult;

    /// <summary>Unknown, expired, already-revoked session, absolute cap reached, or user inactive. Nothing changed that matters to the caller.</summary>
    public sealed record Invalid : RefreshRotationResult;

    /// <summary>
    /// The token was already consumed while its session was still active: this call revoked the session with
    /// <see cref="SessionRevocationReason.TokenReuse"/> (theft heuristic, ADR-029/D5).
    /// </summary>
    public sealed record Reused(Guid SessionId, Guid UserId) : RefreshRotationResult;
}

/// <summary>
/// Parameters for <see cref="IAuthSessionStore.RotateRefreshTokenAsync"/>. <paramref name="RefreshToken"/> is a secret and is
/// redacted from <c>ToString()</c>.
/// </summary>
public sealed record RotateRefreshTokenRequest(string RefreshToken, DateTimeOffset Now, TimeSpan RefreshIdleLifetime)
{
    private bool PrintMembers(StringBuilder builder) => false; // redacted
}

/// <summary>
/// Port: server-side sessions and refresh tokens (ADR-038). Implemented in Infrastructure over the AuthSessions and RefreshTokens
/// tables. Every instant is UTC (ADR-032). The store never logs secrets; refresh tokens are persisted only as SHA-256 hashes.
/// Methods that write more than one row are each ONE transaction (use the DbContext execution strategy); a single ExecuteUpdate
/// is already atomic. Reads and writes must be correct under READ_COMMITTED_SNAPSHOT (ADR-011): never read-then-write for
/// consume/revoke, use conditional UPDATE.
/// </summary>
public interface IAuthSessionStore
{
    /// <summary>
    /// Inserts an <c>AuthSession</c> (new Guid id = the <c>sid</c>; <c>LastSeenAt = CreatedAt</c>; not revoked) and returns the id.
    /// Single INSERT. Caller guarantees the user exists and is active (just authenticated); an FK violation may throw.
    /// <paramref name="session"/> values are already validated/truncated by the use case (<see cref="NewAuthSession.DeviceLabel"/> at
    /// most 100 chars, <see cref="NewAuthSession.CreatedIp"/> at most 45).
    /// </summary>
    Task<Guid> CreateSessionAsync(NewAuthSession session, CancellationToken cancellationToken = default);

    /// <summary>
    /// ONE read (single query/join): returns the session with its user and roles only when ALL hold at <paramref name="now"/>:
    /// the session exists, <c>RevokedAt IS NULL</c>, <c>IdleExpiresAt &gt; now</c>, <c>AbsoluteExpiresAt IS NULL OR &gt; now</c>,
    /// and the user exists and <c>IsActive</c>. Otherwise null (callers cannot and need not tell why). No tracking, no writes, no
    /// locks (RCSI: a request racing a concurrent revoke may still pass; the next request fails, bounded by one request).
    /// Called on every authenticated request.
    /// </summary>
    Task<ValidatedSession?> ValidateSessionAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records activity. Single conditional <c>ExecuteUpdate</c> (no entity tracking, no rowversion check, so concurrent touches
    /// never throw and never lose a revoke): <c>SET LastSeenAt = @now</c> and, when <paramref name="newIdleExpiresAt"/> is
    /// non-null, <c>IdleExpiresAt = @newIdleExpiresAt</c> only if that is later than the stored value; <c>WHERE Id = @id AND RevokedAt IS NULL</c>.
    /// It must never modify <c>RevokedAt</c>/<c>RevokedReason</c> (a touch cannot resurrect a revoked session). Unknown or revoked
    /// session: no-op, no exception. The use case already throttles calls (<see cref="AuthSessionOptions.SessionTouchInterval"/>).
    /// </summary>
    Task TouchSessionAsync(Guid sessionId, DateTimeOffset now, DateTimeOffset? newIdleExpiresAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Issues a new refresh token for an existing, active session: generates 32 random bytes (base64url, 43 chars), stores ONLY
    /// the SHA-256 hash with <c>IssuedAt = issuedAt</c> and <c>ExpiresAt = expiresAt</c> (<c>Id</c> is the rotation chain
    /// anchor), and returns the plaintext once. Single INSERT.
    /// </summary>
    Task<IssuedRefreshToken> IssueRefreshTokenAsync(Guid sessionId, DateTimeOffset issuedAt, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rotates a refresh token in ONE transaction (all-or-nothing except the reuse revocation, which MUST be committed):
    /// <list type="number">
    /// <item>Hash the presented token (a malformed/oversized string is simply unknown: return <see cref="RefreshRotationResult.Invalid"/>, never throw).</item>
    /// <item>Consume with the conditional <c>UPDATE RefreshTokens SET ConsumedAt = @now ... WHERE TokenHash = @h AND ConsumedAt IS NULL AND ExpiresAt &gt; @now</c>
    /// (<c>RefreshTokenPersistence.TryConsumeAsync</c>). Of N concurrent callers with the same token exactly one gets a row.</item>
    /// <item>No row: look the hash up. If a CONSUMED row exists and its session is not yet revoked, revoke the session with
    /// <see cref="SessionRevocationReason.TokenReuse"/> (also marks its remaining tokens consumed), COMMIT that revocation and return
    /// <see cref="RefreshRotationResult.Reused"/>. Anything else (unknown, expired, session already revoked) returns
    /// <see cref="RefreshRotationResult.Invalid"/>.</item>
    /// <item>Row consumed: check, in the same transaction, that the session is not revoked, its <c>AbsoluteExpiresAt</c> is null or &gt; now,
    /// and the user is active. If any check fails, roll back (or leave consumed) and return Invalid; no new token is stored.</item>
    /// <item>Compute <c>newExpiry = SessionLifetimeRules.IdleExpiry(now, request.RefreshIdleLifetime, session.AbsoluteExpiresAt)</c>
    /// (min of 7 days and the absolute cap), insert the replacement token (new random token, hash only), set the consumed row's
    /// <c>ReplacedById</c>, and update the session (<c>LastSeenAt = now</c>, <c>IdleExpiresAt = newExpiry</c>).</item>
    /// <item>Commit and return <see cref="RefreshRotationResult.Rotated"/> with the replacement's plaintext and <c>newExpiry</c>.</item>
    /// </list>
    /// </summary>
    Task<RefreshRotationResult> RotateRefreshTokenAsync(RotateRefreshTokenRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes the session that owns the presented refresh token with the given reason. NEVER an oracle: an unknown or malformed
    /// token, or one whose session is already revoked, returns null without throwing. Any token that exists revokes its still-active
    /// session, whether the token is current, expired or already CONSUMED (ADR-038 / contract). Revocation = session
    /// <c>RevokedAt/RevokedReason</c> (first reason wins) plus marking the session's unconsumed tokens consumed
    /// (<c>RefreshTokenPersistence.RevokeSessionAsync</c>), in one transaction.
    /// Returns the (session, user) THIS call revoked, or null when nothing changed. The return value is for logging only and must
    /// never reach the client.
    /// </summary>
    Task<RevokedSessionInfo?> RevokeSessionByRefreshTokenAsync(string refreshToken, SessionRevocationReason reason, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes one session (and its refresh-token family) in one transaction; first reason wins, idempotent.
    /// Returns true when this call revoked it, false when it was unknown or already revoked.
    /// </summary>
    Task<bool> RevokeSessionAsync(Guid sessionId, SessionRevocationReason reason, Guid? revokedByUserId, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes every active session of the user (and their refresh-token families) in one transaction; returns how many sessions
    /// this call revoked. Used by deactivation / password change (future slices).
    /// </summary>
    Task<int> RevokeAllSessionsOfUserAsync(Guid userId, SessionRevocationReason reason, Guid? revokedByUserId, DateTimeOffset now, CancellationToken cancellationToken = default);
}

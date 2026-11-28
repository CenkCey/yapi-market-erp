using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Identity;

/// <summary>Snapshot returned by a successful conditional consume.</summary>
public sealed record ConsumedRefreshToken(
    long Id,
    Guid SessionId,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset ConsumedAt);

/// <summary>
/// Infrastructure persistence primitives for refresh tokens and session revocation (ADR-038, threats T4/T5/T6).
/// P3 wraps these behind an Application port; they are public only because the csproj grants no InternalsVisibleTo.
/// Both operations are single atomic statements and take part in the context's current transaction, so they can run
/// inside <c>CreateExecutionStrategy().ExecuteAsync(...)</c> together with the insert of the replacement token.
/// </summary>
public static class RefreshTokenPersistence
{
    /// <summary>
    /// Atomically consumes the token: a single
    /// <c>UPDATE RefreshTokens SET ConsumedAt=@now OUTPUT inserted.* WHERE TokenHash=@h AND ConsumedAt IS NULL AND ExpiresAt&gt;@now</c>.
    /// Returns the consumed row, or <c>null</c> when the token is unknown, already consumed or expired. Of any number of
    /// concurrent callers presenting the same token exactly one gets a row. The conditional UPDATE (not read-then-write)
    /// is what keeps this correct under READ_COMMITTED_SNAPSHOT (ADR-011): the statement takes an update lock on the
    /// row and re-evaluates the predicate against the current committed version, so a losing caller sees
    /// <c>ConsumedAt IS NOT NULL</c> and affects no row.
    /// The caller distinguishes reuse from unknown by looking the hash up afterwards (consumed row exists =&gt; reuse =&gt;
    /// <see cref="RevokeSessionAsync"/> with <see cref="SessionRevocationReason.TokenReuse"/>).
    /// </summary>
    public static async Task<ConsumedRefreshToken?> TryConsumeAsync(
        YapiMarketDbContext db, byte[] tokenHash, DateTimeOffset now, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(tokenHash);
        if (tokenHash.Length != RefreshToken.TokenHashLength)
        {
            throw new ArgumentException("Refresh token hash must be 32 bytes (SHA-256).", nameof(tokenHash));
        }

        var utcNow = now.ToUniversalTime();
        var connection = (SqlConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = (SqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();
            cmd.CommandText = """
                UPDATE [RefreshTokens]
                SET [ConsumedAt] = @now
                OUTPUT inserted.[Id], inserted.[SessionId], inserted.[IssuedAt], inserted.[ExpiresAt], inserted.[ConsumedAt]
                WHERE [TokenHash] = @hash AND [ConsumedAt] IS NULL AND [ExpiresAt] > @now
                """;
            cmd.Parameters.Add(new SqlParameter("@hash", SqlDbType.Binary, RefreshToken.TokenHashLength) { Value = tokenHash });
            cmd.Parameters.Add(new SqlParameter("@now", SqlDbType.DateTimeOffset) { Value = utcNow });

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }

            return new ConsumedRefreshToken(
                reader.GetInt64(0),
                reader.GetGuid(1),
                reader.GetDateTimeOffset(2),
                reader.GetDateTimeOffset(3),
                reader.GetDateTimeOffset(4));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// Revokes a session and its whole refresh-token family: sets <c>RevokedAt</c>/<c>RevokedReason</c> on the session
    /// (only if not already revoked: the first reason wins) and marks the session's still-unconsumed tokens consumed so
    /// they can never be exchanged even by a caller that forgets to check the session. Returns true when this call
    /// revoked the session, false when it was unknown or already revoked.
    /// </summary>
    public static async Task<bool> RevokeSessionAsync(
        YapiMarketDbContext db,
        Guid sessionId,
        SessionRevocationReason reason,
        DateTimeOffset now,
        Guid? revokedByUserId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var utcNow = now.ToUniversalTime();

        // Lock order is ALWAYS tokens -> session, the same order as a rotation (consume the token row, then update the session
        // row), so a revoke and a rotation of the same session cannot deadlock on (token, session). Pass 1 consumes the tokens
        // that exist now.
        await ConsumeFamilyAsync(db, sessionId, utcNow, ct);

        var revoked = await db.AuthSessions
            .Where(s => s.Id == sessionId && s.RevokedAt == null)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.RevokedAt, utcNow)
                .SetProperty(s => s.RevokedReason, reason)
                .SetProperty(s => s.RevokedByUserId, revokedByUserId), ct);

        // Pass 2 runs after the session row lock was obtained (i.e. after any concurrent rotation of this session committed), so
        // it also consumes a replacement token inserted after pass 1. It also runs when the session was already revoked
        // (idempotent; closes any gap after a partial earlier attempt).
        await ConsumeFamilyAsync(db, sessionId, utcNow, ct);

        return revoked > 0;
    }

    /// <summary>
    /// Revokes every active session of the user (except <paramref name="exceptSessionId"/>) inside the CALLER's transaction (no
    /// transaction of its own, so the caller can make stamp rotation, revocation and audit one unit). Returns how many sessions this call revoked.
    /// </summary>
    public static async Task<int> RevokeAllOfUserAsync(
        YapiMarketDbContext db, Guid userId, SessionRevocationReason reason, DateTimeOffset now, Guid? revokedByUserId,
        Guid? exceptSessionId = null, CancellationToken ct = default)
    {
        var ids = await db.AuthSessions.AsNoTracking()
            .Where(s => s.UserId == userId && s.RevokedAt == null && s.Id != exceptSessionId)
            .Select(s => s.Id)
            .ToListAsync(ct);

        var count = 0;
        foreach (var id in ids)
        {
            if (await RevokeSessionAsync(db, id, reason, now, revokedByUserId, ct))
            {
                count++;
            }
        }

        return count;
    }

    private static Task<int> ConsumeFamilyAsync(YapiMarketDbContext db, Guid sessionId, DateTimeOffset utcNow, CancellationToken ct) =>
        db.RefreshTokens
            .Where(t => t.SessionId == sessionId && t.ConsumedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.ConsumedAt, utcNow), ct);
}

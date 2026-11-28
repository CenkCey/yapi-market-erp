using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using App = YapiMarket.Application.Auth;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Identity;

/// <summary>
/// <see cref="IAuthSessionStore"/> over the AuthSessions and RefreshTokens tables (ADR-038, threats T4/T5/T6). Scoped (one
/// <see cref="YapiMarketDbContext"/>). Everything that mutates state uses conditional UPDATEs (never read-then-write), which is
/// what keeps it correct under READ_COMMITTED_SNAPSHOT (ADR-011). Multi-row units run in one transaction inside the context's
/// execution strategy (a retry re-runs the whole unit). Lock order is always refresh-token row, then session row.
/// Holds no secrets beyond the call stack; logs nothing.
/// </summary>
public sealed class AuthSessionStore : IAuthSessionStore
{
    /// <summary>Longest presented token that is hashed at all (tokens we issue have 43 chars); longer input is unknown by definition.</summary>
    private const int MaxPresentedTokenLength = 512;

    private static readonly EventId ConsumedTokenOfRevokedSessionEvent = new(4101, "ConsumedRefreshTokenOfRevokedSession");

    private readonly YapiMarketDbContext _db;
    private readonly ILogger<AuthSessionStore>? _logger;

    public AuthSessionStore(YapiMarketDbContext db, ILogger<AuthSessionStore>? logger = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _logger = logger;
    }

    public async Task<Guid> CreateSessionAsync(NewAuthSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var createdAt = session.CreatedAt.ToUniversalTime();
        var entity = new AuthSession
        {
            Id = Guid.NewGuid(),
            UserId = session.UserId,
            Channel = AuthEnumMapping.ToEntity(session.Channel),
            DeviceLabel = session.DeviceLabel,
            CreatedIp = session.CreatedIp,
            CreatedAt = createdAt,
            LastSeenAt = createdAt,
            IdleExpiresAt = session.IdleExpiresAt.ToUniversalTime(),
            AbsoluteExpiresAt = session.AbsoluteExpiresAt.ToUniversalTime(),
            UserSecurityStamp = session.UserSecurityStamp,
        };

        _db.AuthSessions.Add(entity);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _db.Entry(entity).State = EntityState.Detached;
        }

        return entity.Id;
    }

    public async Task<ValidatedSession?> ValidateSessionAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var utcNow = now.ToUniversalTime();

        // ONE query: session + user + roles (roles are a collection projection; EF composes it into the same command).
        var row = await _db.AuthSessions.AsNoTracking()
            .Where(s => s.Id == sessionId
                        && s.RevokedAt == null
                        && s.IdleExpiresAt > utcNow
                        && (s.AbsoluteExpiresAt == null || s.AbsoluteExpiresAt > utcNow))
            .Join(_db.Users.Where(u => u.IsActive), s => s.UserId, u => u.Id, (s, u) => new
            {
                s.Id,
                s.Channel,
                s.LastSeenAt,
                s.IdleExpiresAt,
                s.AbsoluteExpiresAt,
                UserId = u.Id,
                u.UserName,
                u.DisplayName,
                u.IsActive,
                u.MustChangePassword,
                UserStamp = u.SecurityStamp,
                SessionStamp = s.UserSecurityStamp,
                Roles = (from ur in _db.UserRoles
                         join r in _db.Roles on ur.RoleId equals r.Id
                         where ur.UserId == u.Id && r.Name != null
                         select r.Name!).ToList(),
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        var user = new AuthUserSnapshot(row.UserId, row.UserName ?? string.Empty, row.DisplayName, row.IsActive, row.Roles, row.MustChangePassword, row.UserStamp ?? string.Empty);
        return new ValidatedSession(
            row.Id, AuthEnumMapping.ToApplication(row.Channel), row.LastSeenAt, row.IdleExpiresAt, row.AbsoluteExpiresAt, user, row.SessionStamp);
    }

    /// <summary>
    /// One conditional UPDATE: <c>SET LastSeenAt = max(LastSeenAt, @now)[, IdleExpiresAt = max(IdleExpiresAt, @new)] WHERE Id = @id
    /// AND RevokedAt IS NULL</c>. No tracking and no rowversion predicate, so parallel touches never throw and a touch can neither
    /// move an instant backwards nor touch the revoke columns.
    /// </summary>
    public async Task TouchSessionAsync(Guid sessionId, DateTimeOffset now, DateTimeOffset? newIdleExpiresAt, CancellationToken cancellationToken = default)
    {
        var utcNow = now.ToUniversalTime();
        var query = _db.AuthSessions.Where(s => s.Id == sessionId && s.RevokedAt == null);

        if (newIdleExpiresAt is { } idle)
        {
            var utcIdle = idle.ToUniversalTime();
            await query.ExecuteUpdateAsync(u => u
                .SetProperty(s => s.LastSeenAt, s => s.LastSeenAt < utcNow ? utcNow : s.LastSeenAt)
                .SetProperty(s => s.IdleExpiresAt, s => s.IdleExpiresAt < utcIdle ? utcIdle : s.IdleExpiresAt), cancellationToken);
        }
        else
        {
            await query.ExecuteUpdateAsync(u => u
                .SetProperty(s => s.LastSeenAt, s => s.LastSeenAt < utcNow ? utcNow : s.LastSeenAt), cancellationToken);
        }
    }

    public async Task<IssuedRefreshToken> IssueRefreshTokenAsync(Guid sessionId, DateTimeOffset issuedAt, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        var plaintext = RefreshTokenHasher.NewToken();
        var utcExpiry = expiresAt.ToUniversalTime();
        var row = new RefreshToken
        {
            SessionId = sessionId,
            TokenHash = RefreshTokenHasher.Hash(plaintext),
            IssuedAt = issuedAt.ToUniversalTime(),
            ExpiresAt = utcExpiry,
        };

        _db.RefreshTokens.Add(row);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _db.Entry(row).State = EntityState.Detached;
        }

        return new IssuedRefreshToken(plaintext, utcExpiry);
    }

    /// <summary>
    /// One transaction (execution strategy): conditional consume; on a miss, reuse detection (the reuse revocation is committed);
    /// on a hit, post-consume checks, replacement insert, <c>ReplacedById</c> and session slide. When a post-consume check fails
    /// (session revoked, absolute cap reached, user missing or inactive) the consume stays COMMITTED (the single-use token stays
    /// dead), no replacement is stored and the result is Invalid. An exception rolls everything back, including the consume.
    /// <para><b>Accepted risk F4 (ambiguous commit, fails closed):</b> the unit runs inside the execution strategy, which retries
    /// on transient connection failures. If the connection breaks after the server committed the rotation but before the client
    /// saw the result, the retry presents the already consumed token; that is indistinguishable from a replay, so the session is
    /// revoked with <c>TokenReuse</c> and the caller gets <c>Reused</c>/<c>Invalid</c>, and the user has to log in again. It can
    /// only end a session early, never keep one alive or let a token be used twice, and it needs a transient infrastructure
    /// failure at exactly that moment.</para>
    /// <para>A consumed token of an ALREADY revoked session returns Invalid and writes one structured warning (event 4101,
    /// <c>SessionRef</c> = <see cref="SessionIdLogHash.Short"/>; never the token, its hash or the raw session id).</para>
    /// </summary>
    public async Task<RefreshRotationResult> RotateRefreshTokenAsync(RotateRefreshTokenRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!TryHash(request.RefreshToken, out var hash))
        {
            return new RefreshRotationResult.Invalid();
        }

        var now = request.Now.ToUniversalTime();
        var idleLifetime = request.RefreshIdleLifetime;

        return await _db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            _db.ChangeTracker.Clear();
            await using var tx = await _db.Database.BeginTransactionAsync(ct);

            var consumed = await RefreshTokenPersistence.TryConsumeAsync(_db, hash, now, ct);
            if (consumed is null)
            {
                var missResult = await HandleConsumeMissAsync(hash, now, ct);
                await tx.CommitAsync(ct);
                return missResult;
            }

            var state = await _db.AuthSessions.AsNoTracking()
                .Where(s => s.Id == consumed.SessionId)
                .Select(s => new
                {
                    s.UserId,
                    s.RevokedAt,
                    s.AbsoluteExpiresAt,
                    UserActive = _db.Users.Any(u => u.Id == s.UserId && u.IsActive && u.SecurityStamp == s.UserSecurityStamp),
                })
                .FirstOrDefaultAsync(ct);

            if (state is null
                || state.RevokedAt is not null
                || (state.AbsoluteExpiresAt is { } cap && cap <= now)
                || !state.UserActive)
            {
                await tx.CommitAsync(ct); // keep the consume: a spent token stays spent
                return new RefreshRotationResult.Invalid();
            }

            var newExpiry = SessionLifetimeRules.IdleExpiry(now, idleLifetime, state.AbsoluteExpiresAt);

            // The decisive guard is this conditional UPDATE (it re-checks revoked / cap / user under the row lock); the read above
            // only decides the cheap cases and supplies the cap for the expiry rule.
            var slid = await _db.AuthSessions
                .Where(s => s.Id == consumed.SessionId
                            && s.RevokedAt == null
                            && (s.AbsoluteExpiresAt == null || s.AbsoluteExpiresAt > now)
                            && _db.Users.Any(u => u.Id == s.UserId && u.IsActive && u.SecurityStamp == s.UserSecurityStamp))
                .ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.LastSeenAt, now)
                    .SetProperty(s => s.IdleExpiresAt, newExpiry), ct);
            if (slid == 0)
            {
                await tx.CommitAsync(ct); // revoked/deactivated between the read and the update
                return new RefreshRotationResult.Invalid();
            }

            var plaintext = RefreshTokenHasher.NewToken();
            var replacement = new RefreshToken
            {
                SessionId = consumed.SessionId,
                TokenHash = RefreshTokenHasher.Hash(plaintext),
                IssuedAt = now,
                ExpiresAt = newExpiry,
            };
            _db.RefreshTokens.Add(replacement);
            await _db.SaveChangesAsync(ct);
            _db.Entry(replacement).State = EntityState.Detached;

            var replacementId = replacement.Id;
            await _db.RefreshTokens
                .Where(t => t.Id == consumed.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.ReplacedById, (long?)replacementId), ct);

            await tx.CommitAsync(ct);
            return new RefreshRotationResult.Rotated(consumed.SessionId, state.UserId, new IssuedRefreshToken(plaintext, newExpiry));
        }, cancellationToken);
    }

    /// <summary>Consume found nothing: unknown/expired/unconsumed-expired token, a consumed token of a revoked session, or reuse.</summary>
    private async Task<RefreshRotationResult> HandleConsumeMissAsync(byte[] hash, DateTimeOffset now, CancellationToken ct)
    {
        var spent = await (from t in _db.RefreshTokens.AsNoTracking()
                           where t.TokenHash == hash && t.ConsumedAt != null
                           join s in _db.AuthSessions.AsNoTracking() on t.SessionId equals s.Id
                           select new { SessionId = s.Id, s.UserId, s.RevokedAt })
            .FirstOrDefaultAsync(ct);

        if (spent is null)
        {
            return new RefreshRotationResult.Invalid();
        }

        if (spent.RevokedAt is not null)
        {
            // F10: replay of a consumed token whose session is already revoked. Result stays Invalid (no oracle); the log line
            // carries only an event id and a one-way session reference, never the token, its hash or the raw sid.
            _logger?.LogWarning(
                ConsumedTokenOfRevokedSessionEvent,
                "Consumed refresh token presented for an already revoked session {SessionRef}.",
                SessionIdLogHash.Short(spent.SessionId));
            return new RefreshRotationResult.Invalid();
        }

        // Consumed token whose session is still active: theft heuristic (ADR-029/D5). Revoke the session and its family; the
        // caller commits. If a concurrent revoke won, nothing changed for us: Invalid.
        var revoked = await RefreshTokenPersistence.RevokeSessionAsync(
            _db, spent.SessionId, SessionRevocationReason.TokenReuse, now, revokedByUserId: null, ct);
        return revoked
            ? new RefreshRotationResult.Reused(spent.SessionId, spent.UserId)
            : new RefreshRotationResult.Invalid();
    }

    public async Task<RevokedSessionInfo?> RevokeSessionByRefreshTokenAsync(string refreshToken, App.SessionRevocationReason reason, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (!TryHash(refreshToken, out var hash))
        {
            return null;
        }

        var entityReason = AuthEnumMapping.ToEntity(reason);
        var utcNow = now.ToUniversalTime();

        return await _db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            _db.ChangeTracker.Clear();
            var owner = await (from t in _db.RefreshTokens.AsNoTracking()
                               where t.TokenHash == hash
                               join s in _db.AuthSessions.AsNoTracking() on t.SessionId equals s.Id
                               select new { SessionId = s.Id, s.UserId, s.RevokedAt })
                .FirstOrDefaultAsync(ct);
            if (owner is null || owner.RevokedAt is not null)
            {
                return null; // never an oracle: unknown, malformed and already revoked look the same
            }

            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            var revoked = await RefreshTokenPersistence.RevokeSessionAsync(_db, owner.SessionId, entityReason, utcNow, null, ct);
            await tx.CommitAsync(ct);
            return revoked ? new RevokedSessionInfo(owner.SessionId, owner.UserId) : null;
        }, cancellationToken);
    }

    public async Task<bool> RevokeSessionAsync(Guid sessionId, App.SessionRevocationReason reason, Guid? revokedByUserId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var entityReason = AuthEnumMapping.ToEntity(reason);
        var utcNow = now.ToUniversalTime();

        return await _db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            _db.ChangeTracker.Clear();
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            var revoked = await RefreshTokenPersistence.RevokeSessionAsync(_db, sessionId, entityReason, utcNow, revokedByUserId, ct);
            await tx.CommitAsync(ct);
            return revoked;
        }, cancellationToken);
    }

    public async Task<int> RevokeAllSessionsOfUserAsync(Guid userId, App.SessionRevocationReason reason, Guid? revokedByUserId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var entityReason = AuthEnumMapping.ToEntity(reason);
        var utcNow = now.ToUniversalTime();

        return await _db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            _db.ChangeTracker.Clear();
            await using var tx = await _db.Database.BeginTransactionAsync(ct);

            var active = await _db.AuthSessions.AsNoTracking()
                .Where(s => s.UserId == userId && s.RevokedAt == null)
                .Select(s => s.Id)
                .ToListAsync(ct);

            var count = 0;
            foreach (var id in active)
            {
                if (await RefreshTokenPersistence.RevokeSessionAsync(_db, id, entityReason, utcNow, revokedByUserId, ct))
                {
                    count++; // a session revoked concurrently by someone else is not counted for this call
                }
            }

            await tx.CommitAsync(ct);
            return count;
        }, cancellationToken);
    }

    private static bool TryHash(string? token, out byte[] hash)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxPresentedTokenLength)
        {
            hash = [];
            return false;
        }

        hash = RefreshTokenHasher.Hash(token);
        return true;
    }
}

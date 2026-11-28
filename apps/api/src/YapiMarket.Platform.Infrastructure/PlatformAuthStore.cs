using System.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using YapiMarket.Domain.Auth;

namespace YapiMarket.Platform.Infrastructure;

/// <summary>Session and lockout parameters of the vendor host (ADR-057 P3, brief "Auth"): 8 h idle, 12 h absolute, ADR-038 lockout (5 failures, 15 minutes). Copied from the company host, not shared.</summary>
public sealed class PlatformAuthOptions
{
    public const string SectionName = "PlatformAuth";

    public TimeSpan IdleLifetime { get; set; } = TimeSpan.FromHours(8);
    public TimeSpan AbsoluteLifetime { get; set; } = TimeSpan.FromHours(12);
    public TimeSpan TouchInterval { get; set; } = TimeSpan.FromMinutes(1);
    public int MaxFailedAttempts { get; set; } = 5;
    public TimeSpan LockoutDuration { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>ADR-057 MFA: while true an agent without TOTP can sign in but reaches only the enrolment operations (403 MFA_ENROLLMENT_REQUIRED). False is allowed in Development only (startup guard).</summary>
    public bool RequireMfa { get; set; } = true;

    public void Validate()
    {
        if (IdleLifetime <= TimeSpan.Zero || AbsoluteLifetime < IdleLifetime || TouchInterval < TimeSpan.Zero || MaxFailedAttempts < 1 || LockoutDuration <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Invalid PlatformAuth options (idle > 0, absolute >= idle, touch >= 0, max failed attempts >= 1, lockout > 0).");
        }
    }
}

/// <summary>The signed-in vendor admin as the host needs it. Never carries the hash. The stamp is only compared, never returned to a client.</summary>
public sealed record PlatformAdmin(Guid UserId, string UserName, string DisplayName, string Role, bool MustChangePassword, string SecurityStamp, bool MfaEnabled = false);

/// <summary>A validated session and its user (security stamp already matched).</summary>
public sealed record PlatformSessionInfo(Guid SessionId, PlatformAdmin User);

public enum PlatformPasswordChange
{
    Changed,

    /// <summary>The current password is wrong, the account is locked or the credentials changed meanwhile (counted toward lockout).</summary>
    CurrentWrong,

    Rejected,

    /// <summary>The credentials changed between the password check and the write.</summary>
    Stale,
}

public sealed record PlatformPasswordChangeResult(PlatformPasswordChange Outcome, IReadOnlyList<string>? Reasons = null);

/// <summary>Hash of a throw-away password, computed once: verifying against it makes unknown-user and locked-account answers cost like a real check (timing).</summary>
public sealed class PlatformDummyHash(PasswordHasher<PlatformUser> hasher)
{
    private readonly Lazy<string> _hash = new(() => hasher.HashPassword(new PlatformUser(), Guid.NewGuid().ToString("N")));

    public void Burn(string password) => hasher.VerifyHashedPassword(new PlatformUser(), _hash.Value, password);
}

/// <summary>
/// Credentials, lockout and server-side sessions of the vendor host over <c>platform.PlatformUsers</c> and <c>platform.PlatformSessions</c> (ADR-057 P3 S2).
/// Mirrors the company authenticator (ADR-038 D6, P3R-F1): ONE atomic conditional UPDATE reserves an attempt BEFORE the stored hash is verified, so at most
/// <see cref="PlatformAuthOptions.MaxFailedAttempts"/> real checks happen per lockout window however many requests arrive in parallel. Every refusal (unknown
/// user, wrong password, locked, deactivated) is the same <c>null</c>: no account state is revealed. Never logs or returns passwords or hashes.
/// </summary>
public sealed partial class PlatformAuthStore(PlatformDbContext db, PasswordHasher<PlatformUser> hasher, PlatformDummyHash dummy, PlatformAuthOptions options, TimeProvider time, IDataProtectionProvider protection)
{
    private readonly record struct Reservation(bool StartedLock, DateTimeOffset LockEnd);

    private sealed record LoginRow(Guid Id, string UserName, string DisplayName, string Role, bool IsActive, string PasswordHash, DateTimeOffset? LockoutEnd, bool MustChangePassword, string SecurityStamp, bool MfaEnabled);

    public static bool IsPlausibleUserName(string? userName) => PlatformAdminProvisioner.IsPlausibleUserName(userName);

    /// <summary>The user on a correct password of an active, unlocked account; otherwise null (uniform). Residual timing hint (accepted, documented in the tests): unknown and locked accounts burn one hash verification and skip the reservation and reset statements, so a real account costs a few database round trips more.</summary>
    public async Task<PlatformAdmin?> VerifyCredentialsAsync(string userName, string password, CancellationToken ct = default, bool sessionFlow = false)
    {
        password ??= string.Empty;
        var now = time.GetUtcNow();
        var row = IsPlausibleUserName(userName) ? await FindAsync(userName.ToUpperInvariant(), ct) : null;
        if (row is null)
        {
            dummy.Burn(password);
            return null;
        }

        if (row.LockoutEnd is { } until && until > now)
        {
            dummy.Burn(password);
            return null;
        }

        var reservation = await ReserveAsync(row.Id, now, ct);
        if (reservation is null)
        {
            dummy.Burn(password); // locked by a concurrent attempt between the read and the reservation
            return null;
        }

        var verification = row.PasswordHash.Length > 0
            ? hasher.VerifyHashedPassword(new PlatformUser(), row.PasswordHash, password)
            : PasswordVerificationResult.Failed;
        if (row.PasswordHash.Length == 0)
        {
            dummy.Burn(password);
        }

        if (verification == PasswordVerificationResult.Failed)
        {
            return null; // the reservation already counted this failure
        }

        if (!row.IsActive)
        {
            await ReleaseAsync(row.Id, reservation.Value, ct); // a correct password on a deactivated account is not a failure and must never lock
            return null;
        }

        var newHash = verification == PasswordVerificationResult.SuccessRehashNeeded ? hasher.HashPassword(new PlatformUser(), password) : null;
        // ADR-057 MFA: for an enrolled user the failure counter is reset by the MFA success, never by the password (correct password + wrong code must keep counting).
        await ResetAsync(row, reservation.Value, newHash, row.MfaEnabled && !sessionFlow, ct);
        return new PlatformAdmin(row.Id, row.UserName, row.DisplayName, row.Role, row.MustChangePassword, row.SecurityStamp, row.MfaEnabled);
    }

    public async Task<PlatformSessionInfo> CreateSessionAsync(PlatformAdmin user, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        var session = new PlatformSession
        {
            Id = Guid.NewGuid(),
            PlatformUserId = user.UserId,
            CreatedAt = now,
            LastSeenAt = now,
            IdleExpiresAt = now + options.IdleLifetime,
            AbsoluteExpiresAt = now + options.AbsoluteLifetime,
            UserSecurityStamp = user.SecurityStamp,
        };
        db.Sessions.Add(session);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return new PlatformSessionInfo(session.Id, user);
    }

    /// <summary>Per-request validation: session not revoked, user active, the stamp the session was created with still current, neither idle nor absolute expired. Slides the idle expiry (throttled).</summary>
    public async Task<PlatformSessionInfo?> ValidateSessionAsync(Guid sessionId, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        var row = await (from s in db.Sessions.AsNoTracking()
                         join u in db.PlatformUsers.AsNoTracking() on s.PlatformUserId equals u.Id
                         where s.Id == sessionId
                         select new
                         {
                             s.RevokedAt, s.IdleExpiresAt, s.AbsoluteExpiresAt, s.LastSeenAt, SessionStamp = s.UserSecurityStamp,
                             u.Id, u.UserName, u.DisplayName, u.Role, u.IsActive, u.MustChangePassword, u.SecurityStamp, MfaEnabled = u.MfaEnabledAt != null,
                         }).FirstOrDefaultAsync(ct);
        if (row is null || row.RevokedAt is not null || !row.IsActive
            || !string.Equals(row.SessionStamp, row.SecurityStamp, StringComparison.Ordinal)
            || row.IdleExpiresAt <= now || row.AbsoluteExpiresAt <= now)
        {
            return null;
        }

        if (now - row.LastSeenAt >= options.TouchInterval)
        {
            var slid = now + options.IdleLifetime;
            var idle = slid > row.AbsoluteExpiresAt ? row.AbsoluteExpiresAt : slid;
            await db.Sessions.Where(s => s.Id == sessionId && s.RevokedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.LastSeenAt, now).SetProperty(s => s.IdleExpiresAt, idle), ct);
        }

        return new PlatformSessionInfo(sessionId, new PlatformAdmin(row.Id, row.UserName, row.DisplayName, row.Role, row.MustChangePassword, row.SecurityStamp, row.MfaEnabled));
    }

    /// <summary>Idempotent: an already revoked session keeps its first reason.</summary>
    public Task<int> RevokeSessionAsync(Guid sessionId, string reason, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        return db.Sessions.Where(s => s.Id == sessionId && s.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.RevokedAt, now).SetProperty(s => s.RevokedReason, reason), ct);
    }

    /// <summary>The caller changes their own password: verifies the current one through the lockout-counting check, applies the policy, rotates the stamp, clears MustChangePassword, keeps the current session (moved to the new stamp) and revokes every other session of the user.</summary>
    public async Task<PlatformPasswordChangeResult> ChangeOwnPasswordAsync(PlatformSessionInfo session, string currentPassword, string newPassword, CancellationToken ct = default)
    {
        var user = await VerifyCredentialsAsync(session.User.UserName, currentPassword, ct, sessionFlow: true);
        if (user is null || user.UserId != session.User.UserId)
        {
            return new PlatformPasswordChangeResult(PlatformPasswordChange.CurrentWrong);
        }

        var reasons = ManagerPasswordPolicy.Evaluate(user.UserName, newPassword).Select(r => r.ToString()).ToList();
        if (string.Equals(newPassword, currentPassword, StringComparison.Ordinal))
        {
            reasons.Add("SameAsCurrent");
        }

        if (reasons.Count > 0)
        {
            return new PlatformPasswordChangeResult(PlatformPasswordChange.Rejected, reasons);
        }

        var hash = hasher.HashPassword(new PlatformUser(), newPassword); // slow PBKDF2 outside the transaction
        var verifiedStamp = user.SecurityStamp;
        if (!string.Equals(verifiedStamp, session.User.SecurityStamp, StringComparison.Ordinal))
        {
            return new PlatformPasswordChangeResult(PlatformPasswordChange.Stale); // the credentials changed since this session was validated in this request
        }

        var stamp = Guid.NewGuid().ToString("N");
        if (string.Equals(stamp, verifiedStamp, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The fresh security stamp equals the old one."); // cannot happen with a GUID; a rotation that keeps the stamp would keep other sessions valid
        }

        var now = time.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var updated = await db.PlatformUsers.Where(u => u.Id == user.UserId && u.SecurityStamp == verifiedStamp)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordHash, hash).SetProperty(x => x.SecurityStamp, stamp).SetProperty(x => x.MustChangePassword, false), ct);
        if (updated == 0)
        {
            return new PlatformPasswordChangeResult(PlatformPasswordChange.Stale);
        }

        await db.Sessions.Where(s => s.Id == session.SessionId && s.PlatformUserId == user.UserId && s.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.UserSecurityStamp, stamp), ct);
        await db.Sessions.Where(s => s.PlatformUserId == user.UserId && s.Id != session.SessionId && s.RevokedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.RevokedAt, now).SetProperty(s => s.RevokedReason, "PasswordChanged"), ct);
        await tx.CommitAsync(ct);
        return new PlatformPasswordChangeResult(PlatformPasswordChange.Changed);
    }

    // ---------- internals ----------

    private Task<LoginRow?> FindAsync(string normalized, CancellationToken ct) =>
        db.PlatformUsers.AsNoTracking().Where(u => u.NormalizedUserName == normalized)
            .Select(u => new LoginRow(u.Id, u.UserName, u.DisplayName, u.Role, u.IsActive, u.PasswordHash, u.LockoutEnd, u.MustChangePassword, u.SecurityStamp, u.MfaEnabledAt != null))
            .FirstOrDefaultAsync(ct);

    /// <summary>One atomic UPDATE: counts the attempt and starts the lock at the threshold; matches no row while locked.</summary>
    private async Task<Reservation?> ReserveAsync(Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        var lockEnd = (now + options.LockoutDuration).ToUniversalTime();
        var started = await ScalarAsync(
            """
            UPDATE [platform].[PlatformUsers] SET
              [AccessFailedCount] = CASE WHEN [AccessFailedCount] + 1 >= @max THEN 0 ELSE [AccessFailedCount] + 1 END,
              [LockoutEnd] = CASE WHEN [AccessFailedCount] + 1 >= @max THEN @lockEnd ELSE [LockoutEnd] END
            OUTPUT CASE WHEN deleted.[AccessFailedCount] + 1 >= @max THEN 1 ELSE 0 END
            WHERE [Id] = @id AND ([LockoutEnd] IS NULL OR [LockoutEnd] <= @now)
            """,
            [
                new SqlParameter("@max", SqlDbType.Int) { Value = options.MaxFailedAttempts },
                new SqlParameter("@lockEnd", SqlDbType.DateTimeOffset) { Value = lockEnd },
                new SqlParameter("@now", SqlDbType.DateTimeOffset) { Value = now.ToUniversalTime() },
                new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = userId },
            ],
            ct);
        return started is null ? null : new Reservation(started == 1, lockEnd);
    }

    private Task<int?> ReleaseAsync(Guid userId, Reservation r, CancellationToken ct) =>
        ScalarAsync(
            """
            UPDATE [platform].[PlatformUsers] SET
              [AccessFailedCount] = CASE WHEN @started = 1 AND [LockoutEnd] = @lockEnd THEN @max - 1
                                         WHEN [AccessFailedCount] > 0 THEN [AccessFailedCount] - 1 ELSE 0 END,
              [LockoutEnd] = CASE WHEN @started = 1 AND [LockoutEnd] = @lockEnd THEN NULL ELSE [LockoutEnd] END
            OUTPUT inserted.[AccessFailedCount]
            WHERE [Id] = @id
            """,
            [
                new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = userId },
                new SqlParameter("@max", SqlDbType.Int) { Value = options.MaxFailedAttempts },
                new SqlParameter("@started", SqlDbType.Bit) { Value = r.StartedLock },
                new SqlParameter("@lockEnd", SqlDbType.DateTimeOffset) { Value = r.LockEnd },
            ],
            ct);

    private Task<int?> ResetAsync(LoginRow row, Reservation r, string? newHash, bool keepCounter, CancellationToken ct) =>
        ScalarAsync(
            """
            UPDATE [platform].[PlatformUsers] SET
              [AccessFailedCount] = CASE WHEN @keep = 1 THEN (CASE WHEN @started = 1 AND [LockoutEnd] = @lockEnd THEN @max - 1 WHEN [AccessFailedCount] > 0 THEN [AccessFailedCount] - 1 ELSE 0 END) ELSE 0 END, -- keep: release this password attempt only; the MFA success does the full reset
              [LockoutEnd] = CASE WHEN @started = 1 AND [LockoutEnd] = @lockEnd THEN NULL ELSE [LockoutEnd] END,
              [PasswordHash] = CASE WHEN @newHash IS NOT NULL AND [PasswordHash] = @oldHash THEN @newHash ELSE [PasswordHash] END
            OUTPUT inserted.[AccessFailedCount]
            WHERE [Id] = @id
            """,
            [
                new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = row.Id },
                new SqlParameter("@started", SqlDbType.Bit) { Value = r.StartedLock },
                new SqlParameter("@keep", SqlDbType.Bit) { Value = keepCounter },
                new SqlParameter("@max", SqlDbType.Int) { Value = options.MaxFailedAttempts },
                new SqlParameter("@lockEnd", SqlDbType.DateTimeOffset) { Value = r.LockEnd },
                new SqlParameter("@newHash", SqlDbType.VarChar, 256) { Value = (object?)newHash ?? DBNull.Value },
                new SqlParameter("@oldHash", SqlDbType.VarChar, 256) { Value = row.PasswordHash },
            ],
            ct);

    private async Task<int?> ScalarAsync(string sql, SqlParameter[] parameters, CancellationToken ct)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = (SqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();
            cmd.CommandText = sql;
            cmd.Parameters.AddRange(parameters);
            var result = await cmd.ExecuteScalarAsync(ct);
            return result is null or DBNull ? null : Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}

/// <summary>Facts about the SQL principal the host runs as (ADR-057 P3 brief "DB principal"). Problems are phrased without any connection detail.</summary>
public static class PlatformPrincipalCheck
{
    public sealed class Facts
    {
        public int IsSysAdmin { get; set; }
        public int IsDbOwner { get; set; }
        public int IsRoleMember { get; set; }
        public int DboSelectableTables { get; set; }
    }

    /// <summary>Empty = the principal is as restricted as grants v14 intends. DENY does not bind sysadmin and db_owner, so those are problems by themselves.</summary>
    public static async Task<IReadOnlyList<string>> EvaluateAsync(PlatformDbContext db, CancellationToken ct = default)
    {
        var facts = await db.Database.SqlQueryRaw<Facts>(
            """
            SELECT ISNULL(CAST(IS_SRVROLEMEMBER('sysadmin') AS int), 0) AS IsSysAdmin,
                   ISNULL(CAST(IS_MEMBER('db_owner') AS int), 0) AS IsDbOwner,
                   ISNULL(CAST(IS_MEMBER('YapiMarketPlatform') AS int), 0) AS IsRoleMember,
                   (SELECT COUNT(*) FROM sys.tables t WHERE SCHEMA_NAME(t.schema_id) = 'dbo'
                      AND HAS_PERMS_BY_NAME(QUOTENAME('dbo') + '.' + QUOTENAME(t.name), 'OBJECT', 'SELECT') = 1) AS DboSelectableTables
            """).SingleAsync(ct);
        var problems = new List<string>();
        if (facts.IsSysAdmin == 1) problems.Add("The SQL principal is a sysadmin (DENY does not bind it).");
        if (facts.IsDbOwner == 1) problems.Add("The SQL principal is a db_owner (DENY does not bind it).");
        if (facts.IsRoleMember != 1) problems.Add("The SQL principal is not a member of role YapiMarketPlatform.");
        if (facts.DboSelectableTables > 0) problems.Add("The SQL principal can SELECT from dbo tables.");
        return problems;
    }
}

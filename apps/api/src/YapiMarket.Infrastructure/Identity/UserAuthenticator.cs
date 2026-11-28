using System.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Identity;

/// <summary>
/// <see cref="IUserAuthenticator"/> over the Identity tables (ADR-038 D6 amended, D16, P3R-F1). Deliberately does NOT use
/// <c>SignInManager</c>/<c>UserManager.AccessFailedAsync</c>: those read-modify-write the user guarded by <c>ConcurrencyStamp</c>,
/// which loses increments or throws under parallel attempts. Only the Identity password hasher (PBKDF2 V3) is used.
/// <para><b>Reserve, then check (P3R-F1).</b> Before the stored hash is verified, ONE atomic conditional UPDATE reserves an attempt:
/// it increments the failure counter and, at <see cref="AuthLockoutOptions.MaxFailedAttempts"/>, starts the lock; it matches no row
/// while the account is locked. No row means "locked": a dummy verification and <c>InvalidCredentials</c>, never a stored-hash
/// check. Hence at most <c>MaxFailedAttempts</c> REAL password checks happen per lockout window, however many requests arrive in
/// parallel, and a correct guess after the threshold can never succeed. A failed check needs no further write (the reservation
/// already counted it); a correct password resets the counter (and undoes a lock that this very attempt started); a correct
/// password on a deactivated account releases the reservation.</para>
/// <para><b>Lockout applies to every account (P3R-F5):</b> <c>Users.LockoutEnabled</c> is ignored (ADR-029, no per-user exemption).</para>
/// <para><b>Accepted risk F4 (ambiguous commit, fails closed):</b> the statements run inside the context's execution strategy
/// (connection-failure retry). If the connection breaks after the server committed a reservation but before the client saw the
/// result, the retry reserves again, so one failed attempt can be counted twice (the account may lock one attempt early). It can
/// only make the outcome stricter, never let an attempt through, and it needs a transient infrastructure failure.</para>
/// The UPDATEs also rewrite <c>ConcurrencyStamp</c> so Identity's own optimistic checks stay coherent with these writes.
/// Scoped (one <see cref="YapiMarketDbContext"/>). Never logs or emits passwords, hashes or user names.
/// </summary>
public sealed class UserAuthenticator : IUserAuthenticator
{
    private readonly YapiMarketDbContext _db;
    private readonly IPasswordHasher<AppUser> _hasher;
    private readonly DummyPasswordHash _dummy;
    private readonly AuthLockoutOptions _lockout;
    private readonly ISecurityEventLog _events;
    private readonly TimeProvider _time;

    public UserAuthenticator(
        YapiMarketDbContext db,
        IPasswordHasher<AppUser> hasher,
        DummyPasswordHash dummy,
        AuthLockoutOptions lockout,
        ISecurityEventLog events,
        TimeProvider time)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _dummy = dummy ?? throw new ArgumentNullException(nameof(dummy));
        _lockout = lockout ?? throw new ArgumentNullException(nameof(lockout));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    private sealed record LoginRow(
        Guid Id, string UserName, string DisplayName, bool IsActive, string? PasswordHash, DateTimeOffset? LockoutEnd,
        bool MustChangePassword, string SecurityStamp);

    /// <summary>What the reservation UPDATE did. <see cref="StartedLock"/>: this attempt crossed the threshold.</summary>
    private readonly record struct Reservation(bool StartedLock, DateTimeOffset LockEnd);

    public async Task<CredentialVerification> VerifyCredentialsAsync(string userName, string password, CancellationToken cancellationToken = default)
    {
        password ??= string.Empty;
        var now = _time.GetUtcNow();

        var row = await FindByUserNameAsync(userName, cancellationToken);
        if (row is null)
        {
            // Unknown (or unmatchable) user: same hashing cost as a real verification.
            _dummy.BurnVerification(password);
            return new CredentialVerification.InvalidCredentials();
        }

        if (row.LockoutEnd is { } lockedUntil && lockedUntil > now)
        {
            // Locked (cheap pre-check; the reservation below is the authoritative one). The stored password is NOT verified.
            _dummy.BurnVerification(password);
            return new CredentialVerification.InvalidCredentials();
        }

        // Reserve one of the MaxFailedAttempts real checks of this window BEFORE looking at the password.
        var reservation = await ReserveAttemptAsync(row.Id, now, cancellationToken);
        if (reservation is null)
        {
            // Locked by a concurrent attempt between the read and the reservation: no real check.
            _dummy.BurnVerification(password);
            return new CredentialVerification.InvalidCredentials();
        }

        var verification = PasswordVerificationResult.Failed;
        if (row.PasswordHash is { Length: > 0 } storedHash)
        {
            // The Identity hasher ignores the user argument; pass a placeholder instead of materialising the entity.
            verification = _hasher.VerifyHashedPassword(new AppUser(), storedHash, password);
        }
        else
        {
            _dummy.BurnVerification(password); // user without a password: same cost, always a failure
        }

        if (verification == PasswordVerificationResult.Failed)
        {
            // The reservation already counted this failure (and started the lock when it crossed the threshold).
            if (reservation.Value.StartedLock)
            {
                _events.Write(new SecurityEvent(SecurityEventType.AccountLockedOut, now, UserId: row.Id));
            }

            return new CredentialVerification.InvalidCredentials();
        }

        if (!row.IsActive)
        {
            // Correct password, deactivated account: not a failure and must never lock -> give the reservation back.
            await ReleaseReservationAsync(row.Id, reservation.Value, cancellationToken);
            return new CredentialVerification.Disabled();
        }

        string? newHash = verification == PasswordVerificationResult.SuccessRehashNeeded
            ? _hasher.HashPassword(new AppUser(), password)
            : null;
        await ResetFailuresAsync(row, reservation.Value, newHash, cancellationToken);

        var roles = await LoadRolesAsync(row.Id, cancellationToken);
        return new CredentialVerification.Success(new AuthUserSnapshot(row.Id, row.UserName, row.DisplayName, row.IsActive, roles, row.MustChangePassword, row.SecurityStamp));
    }

    public async Task<AuthUserSnapshot?> GetUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var row = await _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new
            {
                u.Id,
                u.UserName,
                u.DisplayName,
                u.IsActive,
                u.MustChangePassword,
                u.SecurityStamp,
                Roles = (from ur in _db.UserRoles
                         join r in _db.Roles on ur.RoleId equals r.Id
                         where ur.UserId == u.Id && r.Name != null
                         select r.Name!).ToList(),
            })
            .FirstOrDefaultAsync(cancellationToken);

        return row is null ? null : new AuthUserSnapshot(row.Id, row.UserName ?? string.Empty, row.DisplayName, row.IsActive, row.Roles, row.MustChangePassword, row.SecurityStamp ?? string.Empty);
    }

    // ---------- internals ----------

    /// <summary>
    /// Lookup by <c>NormalizedUserName</c> (upper-invariant, as Identity's default normaliser stores it). Input that cannot be a
    /// user name (ADR-038 D8: ASCII <c>[A-Za-z0-9._-]{1,64}</c>) is unknown by definition; this also avoids Unicode case-folding
    /// surprises (U+212A KELVIN SIGN lower-cases to ASCII 'k') matching a different account.
    /// </summary>
    private async Task<LoginRow?> FindByUserNameAsync(string? userName, CancellationToken ct)
    {
        if (!IsPlausibleUserName(userName))
        {
            return null;
        }

        var normalized = userName!.ToUpperInvariant();
        return await _db.Users.AsNoTracking()
            .Where(u => u.NormalizedUserName == normalized)
            .Select(u => new LoginRow(u.Id, u.UserName!, u.DisplayName, u.IsActive, u.PasswordHash, u.LockoutEnd, u.MustChangePassword, u.SecurityStamp ?? string.Empty))
            .FirstOrDefaultAsync(ct);
    }

    public static bool IsPlausibleUserName(string? userName)
    {
        if (string.IsNullOrEmpty(userName) || userName.Length > AppUser.UserNameMaxLength)
        {
            return false;
        }

        foreach (var c in userName)
        {
            var ok = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '-';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<IReadOnlyList<string>> LoadRolesAsync(Guid userId, CancellationToken ct) =>
        await (from ur in _db.UserRoles.AsNoTracking()
               join r in _db.Roles.AsNoTracking() on ur.RoleId equals r.Id
               where ur.UserId == userId && r.Name != null
               select r.Name!).ToListAsync(ct);

    /// <summary>
    /// Reserves one real password check: ONE atomic statement (no read-modify-write, no ConcurrencyStamp check):
    /// <code>
    /// UPDATE Users SET
    ///   AccessFailedCount = CASE WHEN AccessFailedCount + 1 >= @max THEN 0 ELSE AccessFailedCount + 1 END,
    ///   LockoutEnd        = CASE WHEN AccessFailedCount + 1 >= @max THEN @lockEnd ELSE LockoutEnd END,
    ///   ConcurrencyStamp  = CONVERT(nvarchar(36), NEWID())
    /// OUTPUT CASE WHEN deleted.AccessFailedCount + 1 >= @max THEN 1 ELSE 0 END
    /// WHERE Id = @id AND (LockoutEnd IS NULL OR LockoutEnd &lt;= @now)
    /// </code>
    /// The row lock serialises concurrent attempts, so exactly <c>MaxFailedAttempts</c> reservations succeed per window (the last
    /// one starts the lock and wraps the counter to 0); every later one matches no row. Returns null when no row matched (locked).
    /// Under READ_COMMITTED_SNAPSHOT the UPDATE still takes an update lock and re-evaluates the predicate against the latest
    /// committed version (ADR-011). A transient failure is retried by the execution strategy (see the class remarks, F4).
    /// </summary>
    private async Task<Reservation?> ReserveAttemptAsync(Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        var lockEnd = (now + _lockout.LockoutDuration).ToUniversalTime();
        var started = await _db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            await ExecuteScalarAsync(
                """
                UPDATE [Users] SET
                  [AccessFailedCount] = CASE WHEN [AccessFailedCount] + 1 >= @max THEN 0 ELSE [AccessFailedCount] + 1 END,
                  [LockoutEnd] = CASE WHEN [AccessFailedCount] + 1 >= @max THEN @lockEnd ELSE [LockoutEnd] END,
                  [ConcurrencyStamp] = CONVERT(nvarchar(36), NEWID())
                OUTPUT CASE WHEN deleted.[AccessFailedCount] + 1 >= @max THEN 1 ELSE 0 END
                WHERE [Id] = @id AND ([LockoutEnd] IS NULL OR [LockoutEnd] <= @now)
                """,
                [
                    new SqlParameter("@max", SqlDbType.Int) { Value = _lockout.MaxFailedAttempts },
                    new SqlParameter("@lockEnd", SqlDbType.DateTimeOffset) { Value = lockEnd },
                    new SqlParameter("@now", SqlDbType.DateTimeOffset) { Value = now.ToUniversalTime() },
                    new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = userId },
                ],
                token), ct);

        return started is null ? null : new Reservation(started == 1, lockEnd);
    }

    /// <summary>
    /// Gives a reservation back (correct password on a deactivated account): decrements the counter (floor 0); when this very
    /// reservation had started the lock it removes that lock (identified by its exact end instant, so another lock is never
    /// touched) and restores the counter to <c>MaxFailedAttempts - 1</c>, i.e. the value before the reservation.
    /// </summary>
    private async Task ReleaseReservationAsync(Guid userId, Reservation reservation, CancellationToken ct) =>
        await _db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            await ExecuteScalarAsync(
                """
                UPDATE [Users] SET
                  [AccessFailedCount] = CASE WHEN @started = 1 AND [LockoutEnd] = @lockEnd THEN @max - 1
                                             WHEN [AccessFailedCount] > 0 THEN [AccessFailedCount] - 1 ELSE 0 END,
                  [LockoutEnd] = CASE WHEN @started = 1 AND [LockoutEnd] = @lockEnd THEN NULL ELSE [LockoutEnd] END,
                  [ConcurrencyStamp] = CONVERT(nvarchar(36), NEWID())
                OUTPUT inserted.[AccessFailedCount]
                WHERE [Id] = @id
                """,
                [
                    new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = userId },
                    new SqlParameter("@max", SqlDbType.Int) { Value = _lockout.MaxFailedAttempts },
                    new SqlParameter("@started", SqlDbType.Bit) { Value = reservation.StartedLock },
                    new SqlParameter("@lockEnd", SqlDbType.DateTimeOffset) { Value = reservation.LockEnd },
                ],
                token), ct);

    /// <summary>
    /// Success: resets the counter (a lock that this attempt itself started is removed, another one is left alone) and persists
    /// the upgraded hash, in one conditional UPDATE. The rehash is applied only if the stored hash is still the one that was
    /// verified (a concurrent password change is never overwritten).
    /// </summary>
    private async Task ResetFailuresAsync(LoginRow row, Reservation reservation, string? newHash, CancellationToken ct) =>
        await _db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            await ExecuteScalarAsync(
                """
                UPDATE [Users] SET
                  [AccessFailedCount] = 0,
                  [LockoutEnd] = CASE WHEN @started = 1 AND [LockoutEnd] = @lockEnd THEN NULL ELSE [LockoutEnd] END,
                  [PasswordHash] = CASE WHEN @newHash IS NOT NULL AND [PasswordHash] = @oldHash THEN @newHash ELSE [PasswordHash] END,
                  [ConcurrencyStamp] = CONVERT(nvarchar(36), NEWID())
                OUTPUT inserted.[AccessFailedCount]
                WHERE [Id] = @id
                """,
                [
                    new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = row.Id },
                    new SqlParameter("@started", SqlDbType.Bit) { Value = reservation.StartedLock },
                    new SqlParameter("@lockEnd", SqlDbType.DateTimeOffset) { Value = reservation.LockEnd },
                    new SqlParameter("@newHash", SqlDbType.NVarChar, -1) { Value = (object?)newHash ?? DBNull.Value },
                    new SqlParameter("@oldHash", SqlDbType.NVarChar, -1) { Value = (object?)row.PasswordHash ?? DBNull.Value },
                ],
                token), ct);

    private async Task<int?> ExecuteScalarAsync(string sql, SqlParameter[] parameters, CancellationToken ct)
    {
        var connection = (SqlConnection)_db.Database.GetDbConnection();
        await _db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = (SqlTransaction?)_db.Database.CurrentTransaction?.GetDbTransaction();
            cmd.CommandText = sql;
            cmd.Parameters.AddRange(parameters);
            var result = await cmd.ExecuteScalarAsync(ct);
            return result is null or DBNull ? null : Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }
}

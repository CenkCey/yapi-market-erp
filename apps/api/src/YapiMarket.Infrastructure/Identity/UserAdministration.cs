using YapiMarket.Domain.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using YapiMarket.Application.Audit;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Identity;

/// <summary>
/// <see cref="IUserAdministration"/> over the Identity tables (ADR-055 S2). Scoped (one <see cref="YapiMarketDbContext"/>, shared with
/// <see cref="IAuditLog"/> so the audit row is part of the command transaction).
/// <para><b>Transaction shape.</b> Every write is ONE transaction inside the execution strategy: [applock] -> read the user -> 404 / 428 /
/// STALE_VERSION -> state and safety checks -> conditional UPDATEs (the user row is matched on its <c>AdminVersion</c>, never read-then-write)
/// -> session revocation -> audit row -> commit. A refusal or an exception rolls everything back, including the audit row.</para>
/// <para><b>Safety.</b> Deactivating a Manager or removing the Manager role takes the application lock shared with the
/// <c>--create-manager</c> command (<see cref="ManagerAccountProvisioner.LockResource"/>) BEFORE counting the active Managers, so two
/// parallel changes serialise and the second one sees the committed result (a fresh statement snapshot under RCSI). Self-lockout is
/// decided first, then last-Manager.</para>
/// <para><b>Secrets.</b> Passwords are hashed with the registered Identity hasher outside the transaction and are never stored, returned,
/// logged or audited (audit rows hold field names and role or flag values only).</para>
/// </summary>
public sealed class UserAdministration : IUserAdministration
{
    private const int LockTimeoutMilliseconds = 5_000;

    private readonly YapiMarketDbContext _db;
    private readonly IPasswordHasher<AppUser> _hasher;
    private readonly IAuditLog _audit;
    private readonly IUserAuthenticator _authenticator;
    private readonly TimeProvider _time;

    public UserAdministration(
        YapiMarketDbContext db, IPasswordHasher<AppUser> hasher, IAuditLog audit, IUserAuthenticator authenticator, TimeProvider time)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _authenticator = authenticator ?? throw new ArgumentNullException(nameof(authenticator));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    private const string EntityType = "User";

    private sealed record Row(
        Guid Id, string UserName, string DisplayName, bool IsActive, bool MustChangePassword, DateTimeOffset CreatedAt,
        DateTimeOffset? DeactivatedAt, int AdminVersion, List<string> Roles)
    {
        public bool IsManager => Roles.Contains(AuthRoles.Manager);

        public UserDetail ToDetail() => new(
            Id, UserName, DisplayName, AuthRoles.Normalize(Roles), IsActive, MustChangePassword, CreatedAt, DeactivatedAt,
            Tag(AdminVersion));

        public static EntityTag Tag(int adminVersion) => EntityTag.FromRowVersion(BitConverter.GetBytes(adminVersion));
    }

    // ---------- reads ----------

    private IQueryable<Row> Rows(IQueryable<AppUser> users) => users.AsNoTracking().Select(u => new Row(
        u.Id, u.UserName!, u.DisplayName, u.IsActive, u.MustChangePassword, u.CreatedAt, u.DeactivatedAt, u.AdminVersion,
        (from ur in _db.UserRoles join r in _db.Roles on ur.RoleId equals r.Id where ur.UserId == u.Id && r.Name != null select r.Name!).ToList()));

    private Task<Row?> ReadRowAsync(Guid id, CancellationToken ct) => Rows(_db.Users.Where(u => u.Id == id)).FirstOrDefaultAsync(ct);

    public async Task<UserDetail?> GetAsync(Guid userId, CancellationToken cancellationToken = default) =>
        (await ReadRowAsync(userId, cancellationToken))?.ToDetail();

    public async Task<UserPageResult> ListAsync(UserListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var users = _db.Users.AsNoTracking().AsQueryable();
        if (query.IsActive is { } active)
        {
            users = users.Where(u => u.IsActive == active);
        }

        if (query.Role is { } role)
        {
            users = users.Where(u => (from ur in _db.UserRoles join r in _db.Roles on ur.RoleId equals r.Id where ur.UserId == u.Id && r.Name == role select 1).Any());
        }

        if (query.Q is { Length: > 0 } q)
        {
            users = users.Where(u => u.UserName!.Contains(q) || u.DisplayName.Contains(q));
        }

        var total = await users.CountAsync(cancellationToken);
        var ordered = (query.Sort.Field, query.Sort.Descending) switch
        {
            (UserSortField.DisplayName, false) => users.OrderBy(u => u.DisplayName),
            (UserSortField.DisplayName, true) => users.OrderByDescending(u => u.DisplayName),
            (UserSortField.CreatedAt, false) => users.OrderBy(u => u.CreatedAt),
            (UserSortField.CreatedAt, true) => users.OrderByDescending(u => u.CreatedAt),
            (_, true) => users.OrderByDescending(u => u.UserName),
            _ => users.OrderBy(u => u.UserName),
        };

        var skip = (query.Page - 1) * query.PageSize;
        var page = await Rows(ordered.ThenBy(u => u.Id).Skip(skip).Take(query.PageSize)).ToListAsync(cancellationToken);
        return new UserPageResult(page.Select(r => r.ToDetail()).ToList(), total, query.Page, query.PageSize);
    }

    // ---------- writes ----------

    public async Task<UserWriteResult> CreateAsync(
        string userName, string displayName, IReadOnlyList<string> roles, string initialPassword, Guid actorUserId, CancellationToken cancellationToken = default)
    {
        var name = userName.ToLowerInvariant();
        var display = displayName.Trim();
        if (!UserAuthenticator.IsPlausibleUserName(name) || !UserInputRules.IsValidDisplayName(display))
        {
            return new UserWriteResult(null, UserFailure.Invalid);
        }

        var reasons = ManagerPasswordPolicy.Evaluate(name, initialPassword);
        if (reasons.Count > 0)
        {
            return Rejected(reasons);
        }

        var roleSet = AuthRoles.Normalize(roles);
        var user = new AppUser
        {
            Id = Guid.NewGuid(),
            UserName = name,
            NormalizedUserName = name.ToUpperInvariant(),
            DisplayName = display,
            IsActive = true,
            MustChangePassword = true,
            LockoutEnabled = true,
            CreatedAt = _time.GetUtcNow(),
            SecurityStamp = NewStamp(),
            ConcurrencyStamp = NewStamp(),
        };
        user.PasswordHash = _hasher.HashPassword(user, initialPassword); // slow PBKDF2 outside the transaction

        return await RunAsync(async ct =>
        {
            if (await _db.Users.AsNoTracking().AnyAsync(u => u.NormalizedUserName == user.NormalizedUserName, ct))
            {
                return UserWriteResult.Fail(UserFailure.Duplicate);
            }

            _db.Users.Add(user);
            foreach (var role in roleSet)
            {
                _db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = RoleId(role) });
            }

            _audit.Append(AuditEventType.UserCreated, EntityType, user.Id.ToString("D"),
                [new AuditChange("userName", null, name), new AuditChange("displayName", null, display), new AuditChange("roles", null, Join(roleSet))],
                actorUserId);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
            {
                return UserWriteResult.Fail(UserFailure.Duplicate); // backstop: IX_Users_NormalizedUserName
            }

            _db.ChangeTracker.Clear();
            return UserWriteResult.Ok((await ReadRowAsync(user.Id, ct))!.ToDetail());
        }, cancellationToken);
    }

    public Task<UserWriteResult> UpdateDisplayNameAsync(Guid userId, EntityTag? ifMatch, string displayName, Guid actorUserId, CancellationToken cancellationToken = default) =>
        RunAsync(async ct =>
        {
            var display = displayName.Trim();
            if (!UserInputRules.IsValidDisplayName(display))
            {
                return UserWriteResult.Fail(UserFailure.Invalid);
            }

            var (row, refusal) = await LoadForWriteAsync(userId, ifMatch, ct);
            if (refusal is not null)
            {
                return refusal;
            }

            if (string.Equals(row!.DisplayName, display, StringComparison.Ordinal))
            {
                return UserWriteResult.Ok(row.ToDetail()); // no-op: nothing written, no audit row
            }

            if (await UpdateUserAsync(row, u => u.SetProperty(x => x.DisplayName, display), ct) == 0)
            {
                return UserWriteResult.Fail(UserFailure.Stale);
            }

            _audit.Append(AuditEventType.UserDisplayNameChanged, EntityType, row.Id.ToString("D"),
                [new AuditChange("displayName", row.DisplayName, display)], actorUserId);
            return await FinishAsync(row.Id, ct);
        }, cancellationToken, lockManagers: false);

    public Task<UserWriteResult> ReplaceRolesAsync(Guid userId, EntityTag? ifMatch, IReadOnlyList<string> roles, Guid actorUserId, CancellationToken cancellationToken = default) =>
        RunAsync(async ct =>
        {
            var (row, refusal) = await LoadForWriteAsync(userId, ifMatch, ct);
            if (refusal is not null)
            {
                return refusal;
            }

            var oldSet = AuthRoles.Normalize(row!.Roles);
            var newSet = AuthRoles.Normalize(roles);
            if (oldSet.SequenceEqual(newSet))
            {
                return UserWriteResult.Ok(row.ToDetail()); // no-op: nothing written, no audit row
            }

            if (row.IsManager && !newSet.Contains(AuthRoles.Manager) && await RemovalIsRefusedAsync(row, actorUserId, ct) is { } refused)
            {
                return refused;
            }

            if (await UpdateUserAsync(row, _ => { }, ct) == 0) // bumps AdminVersion; the roles below change under that guard
            {
                return UserWriteResult.Fail(UserFailure.Stale);
            }

            var removed = oldSet.Except(newSet).Select(RoleId).ToList();
            if (removed.Count > 0)
            {
                await _db.UserRoles.Where(ur => ur.UserId == row.Id && removed.Contains(ur.RoleId)).ExecuteDeleteAsync(ct);
            }

            foreach (var role in newSet.Except(oldSet))
            {
                _db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = row.Id, RoleId = RoleId(role) });
            }

            _audit.Append(AuditEventType.UserRolesChanged, EntityType, row.Id.ToString("D"),
                [new AuditChange("roles", Join(oldSet), Join(newSet))], actorUserId);
            return await FinishAsync(row.Id, ct);
        }, cancellationToken, lockManagers: true);

    public Task<UserWriteResult> DeactivateAsync(Guid userId, EntityTag? ifMatch, Guid actorUserId, CancellationToken cancellationToken = default) =>
        RunAsync(async ct =>
        {
            var (row, refusal) = await LoadForWriteAsync(userId, ifMatch, ct);
            if (refusal is not null)
            {
                return refusal;
            }

            if (!row!.IsActive)
            {
                return UserWriteResult.Fail(UserFailure.InvalidState);
            }

            if (await RemovalIsRefusedAsync(row, actorUserId, ct) is { } refused)
            {
                return refused;
            }

            var now = _time.GetUtcNow();
            var stamp = NewStamp();
            if (await UpdateUserAsync(row, u => u
                    .SetProperty(x => x.IsActive, false)
                    .SetProperty(x => x.DeactivatedAt, now)
                    .SetProperty(x => x.SecurityStamp, stamp), ct) == 0)
            {
                return UserWriteResult.Fail(UserFailure.Stale);
            }

            await RefreshTokenPersistence.RevokeAllOfUserAsync(_db, row.Id, SessionRevocationReason.UserDeactivated, now, actorUserId, null, ct);
            _audit.Append(AuditEventType.UserDeactivated, EntityType, row.Id.ToString("D"),
                [new AuditChange("isActive", "true", "false")], actorUserId);
            return await FinishAsync(row.Id, ct);
        }, cancellationToken, lockManagers: true);

    public Task<UserWriteResult> ReactivateAsync(Guid userId, EntityTag? ifMatch, Guid actorUserId, CancellationToken cancellationToken = default) =>
        RunAsync(async ct =>
        {
            var (row, refusal) = await LoadForWriteAsync(userId, ifMatch, ct);
            if (refusal is not null)
            {
                return refusal;
            }

            if (row!.IsActive)
            {
                return UserWriteResult.Fail(UserFailure.InvalidState);
            }

            if (await UpdateUserAsync(row, u => u
                    .SetProperty(x => x.IsActive, true)
                    .SetProperty(x => x.DeactivatedAt, (DateTimeOffset?)null), ct) == 0)
            {
                return UserWriteResult.Fail(UserFailure.Stale);
            }

            _audit.Append(AuditEventType.UserReactivated, EntityType, row.Id.ToString("D"),
                [new AuditChange("isActive", "false", "true")], actorUserId);
            return await FinishAsync(row.Id, ct);
        }, cancellationToken, lockManagers: false);

    public async Task<UserWriteResult> ResetPasswordAsync(Guid userId, string newPassword, Guid actorUserId, CancellationToken cancellationToken = default)
    {
        var existing = await ReadRowAsync(userId, cancellationToken);
        if (existing is null)
        {
            return UserWriteResult.Fail(UserFailure.NotFound);
        }

        var reasons = ManagerPasswordPolicy.Evaluate(existing.UserName, newPassword);
        if (reasons.Count > 0)
        {
            return Rejected(reasons);
        }

        var hash = _hasher.HashPassword(new AppUser(), newPassword); // slow PBKDF2 outside the transaction
        return await RunAsync(async ct =>
        {
            var now = _time.GetUtcNow();
            var stamp = NewStamp();
            var updated = await _db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.PasswordHash, hash)
                .SetProperty(x => x.SecurityStamp, stamp)
                .SetProperty(x => x.ConcurrencyStamp, NewStamp())
                .SetProperty(x => x.MustChangePassword, true)
                .SetProperty(x => x.AdminVersion, x => x.AdminVersion + 1)
                .SetProperty(x => x.AccessFailedCount, 0)
                .SetProperty(x => x.LockoutEnd, (DateTimeOffset?)null), ct);
            if (updated == 0)
            {
                return UserWriteResult.Fail(UserFailure.NotFound);
            }

            await RefreshTokenPersistence.RevokeAllOfUserAsync(_db, userId, SessionRevocationReason.PasswordChanged, now, actorUserId, null, ct);
            _audit.Append(AuditEventType.UserPasswordReset, EntityType, userId.ToString("D"), [], actorUserId);
            return await FinishAsync(userId, ct);
        }, cancellationToken, lockManagers: false);
    }

    public async Task<UserWriteResult> RevokeSessionsAsync(Guid userId, Guid actorUserId, CancellationToken cancellationToken = default)
    {
        if (await ReadRowAsync(userId, cancellationToken) is null)
        {
            return UserWriteResult.Fail(UserFailure.NotFound);
        }

        return await RunAsync(async ct =>
        {
            // The stamp rotates too: a login that read the old stamp before this call and inserts its session after it is then invalid (F11).
            await _db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.SecurityStamp, NewStamp())
                .SetProperty(x => x.ConcurrencyStamp, NewStamp())
                .SetProperty(x => x.AdminVersion, x => x.AdminVersion + 1), ct);
            await RefreshTokenPersistence.RevokeAllOfUserAsync(_db, userId, SessionRevocationReason.AdminRevoked, _time.GetUtcNow(), actorUserId, null, ct);
            _audit.Append(AuditEventType.UserSessionsRevoked, EntityType, userId.ToString("D"), [], actorUserId);
            await _db.SaveChangesAsync(ct);
            return UserWriteResult.Ok(null);
        }, cancellationToken, lockManagers: false);
    }

    public async Task<ChangeOwnPasswordResult> ChangeOwnPasswordAsync(
        Guid userId, Guid currentSessionId, string userName, string currentPassword, string newPassword, CancellationToken cancellationToken = default)
    {
        // The existing reserve-then-check path: a wrong password counts toward lockout, a locked account never reaches the stored hash.
        var verification = await _authenticator.VerifyCredentialsAsync(userName.ToLowerInvariant(), currentPassword, cancellationToken);
        if (verification is not CredentialVerification.Success { User: var user } || user.UserId != userId)
        {
            return new ChangeOwnPasswordResult(ChangeOwnPasswordOutcome.CurrentPasswordWrong);
        }

        var reasons = ManagerPasswordPolicy.Evaluate(user.UserName, newPassword).Select(r => r.ToString()).ToList();
        if (string.Equals(newPassword, currentPassword, StringComparison.Ordinal))
        {
            reasons.Add("SameAsCurrent");
        }

        if (reasons.Count > 0)
        {
            return new ChangeOwnPasswordResult(ChangeOwnPasswordOutcome.PasswordRejected, reasons);
        }

        var hash = _hasher.HashPassword(new AppUser(), newPassword);
        var result = await RunAsync(async ct =>
        {
            var now = _time.GetUtcNow();
            var stamp = NewStamp();
            var verifiedStamp = user.SecurityStamp;

            // Matched on the stamp read at the password check: a reset or deactivation in between means the verified password is gone.
            var updated = await _db.Users.Where(u => u.Id == userId && u.SecurityStamp == verifiedStamp).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.PasswordHash, hash)
                .SetProperty(x => x.SecurityStamp, stamp)
                .SetProperty(x => x.ConcurrencyStamp, NewStamp())
                .SetProperty(x => x.AdminVersion, x => x.AdminVersion + 1)
                .SetProperty(x => x.MustChangePassword, false), ct);
            if (updated == 0)
            {
                return UserWriteResult.Fail(UserFailure.Stale);
            }

            // The kept session follows the rotation, the others are revoked, all in this transaction.
            await _db.AuthSessions.Where(s => s.Id == currentSessionId && s.UserId == userId && s.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.UserSecurityStamp, stamp), ct);
            await RefreshTokenPersistence.RevokeAllOfUserAsync(_db, userId, SessionRevocationReason.PasswordChanged, now, userId, currentSessionId, ct);
            _audit.Append(AuditEventType.OwnPasswordChanged, EntityType, userId.ToString("D"), [], userId);
            await _db.SaveChangesAsync(ct);
            return UserWriteResult.Ok(null);
        }, cancellationToken, lockManagers: false);

        return result.Failure switch
        {
            null => new ChangeOwnPasswordResult(ChangeOwnPasswordOutcome.Changed),
            UserFailure.Busy => new ChangeOwnPasswordResult(ChangeOwnPasswordOutcome.Busy),
            _ => new ChangeOwnPasswordResult(ChangeOwnPasswordOutcome.Stale), // the credentials changed between the check and the write
        };
    }

    // ---------- internals ----------

    private static bool HasSqlError(Exception? ex, int number)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is SqlException sql && sql.Errors.Cast<SqlError>().Any(e => e.Number == number))
            {
                return true;
            }
        }

        return false;
    }

    private static string NewStamp() => Guid.NewGuid().ToString("N");

    private static string Join(IEnumerable<string> roles) => string.Join(',', roles);

    private static Guid RoleId(string role) => AppRoles.All.First(r => r.Name == role).Id;

    private static UserWriteResult Rejected(IReadOnlyList<PasswordRejection> reasons) =>
        new(null, UserFailure.PasswordRejected, reasons.Select(r => r.ToString()).ToList());

    /// <summary>
    /// Runs <paramref name="body"/> in one transaction inside the execution strategy. <paramref name="lockManagers"/> takes the shared
    /// Manager applock first. A failed result or an exception leaves the transaction uncommitted (rollback, audit row included).
    /// </summary>
    private async Task<UserWriteResult> RunAsync(Func<CancellationToken, Task<UserWriteResult>> body, CancellationToken cancellationToken, bool lockManagers = false)
    {
        try
        {
            return await _db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
            {
                _db.ChangeTracker.Clear(); // a retried attempt starts clean
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                if (lockManagers && !await ManagerAccountProvisioner.TryAcquireLockAsync(_db, tx, LockTimeoutMilliseconds, ct))
                {
                    return UserWriteResult.Fail(UserFailure.Busy);
                }

                var result = await body(ct);
                if (result.Succeeded)
                {
                    await tx.CommitAsync(ct);
                }

                return result;
            }, cancellationToken);
        }
        catch (SqlException ex) when (ex.Number == 1222)
        {
            return UserWriteResult.Fail(UserFailure.Busy); // lock request time-out; nothing was written
        }
        catch (RetryLimitExceededException ex) when (HasSqlError(ex, 1205))
        {
            return UserWriteResult.Fail(UserFailure.Busy); // deadlock victim on every retry of the strategy; nothing was written
        }
    }

    /// <summary>404 -> 428 -> STALE_VERSION. Returns the current row when all pass.</summary>
    private async Task<(Row? Row, UserWriteResult? Refusal)> LoadForWriteAsync(Guid userId, EntityTag? ifMatch, CancellationToken ct)
    {
        var row = await ReadRowAsync(userId, ct);
        if (row is null)
        {
            return (null, UserWriteResult.Fail(UserFailure.NotFound));
        }

        if (ifMatch is not { } tag)
        {
            return (null, UserWriteResult.Fail(UserFailure.PreconditionRequired));
        }

        return tag.Matches(Row.Tag(row.AdminVersion)) ? (row, null) : (null, UserWriteResult.Fail(UserFailure.Stale));
    }

    /// <summary>Conditional UPDATE of the user row guarded by the <c>AdminVersion</c> that was read (and checked against If-Match); bumps it. Returns the affected rows.</summary>
    private Task<int> UpdateUserAsync(
        Row row, Action<UpdateSettersBuilder<AppUser>> set, CancellationToken ct)
    {
        var version = row.AdminVersion;
        return _db.Users.Where(u => u.Id == row.Id && u.AdminVersion == version).ExecuteUpdateAsync(
            u => { set(u); u.SetProperty(x => x.ConcurrencyStamp, NewStamp()).SetProperty(x => x.AdminVersion, version + 1); }, ct);
    }

    /// <summary>
    /// Self-lockout, then last Manager (the caller holds the applock, so the count sees every committed change). Returns the refusal, or null
    /// when the change is allowed.
    /// </summary>
    private async Task<UserWriteResult?> RemovalIsRefusedAsync(Row target, Guid actorUserId, CancellationToken ct)
    {
        if (target.Id == actorUserId)
        {
            return UserWriteResult.Fail(UserFailure.SelfLockout);
        }

        if (target.IsManager && target.IsActive)
        {
            var activeManagers = await (from ur in _db.UserRoles.AsNoTracking()
                                        join u in _db.Users.AsNoTracking() on ur.UserId equals u.Id
                                        where ur.RoleId == AppRoles.ManagerId && u.IsActive
                                        select ur.UserId).CountAsync(ct);
            if (activeManagers <= 1)
            {
                return UserWriteResult.Fail(UserFailure.LastManager);
            }
        }

        return null;
    }

    /// <summary>Saves the pending role/audit entities and re-reads the user (new AdminVersion) for the response.</summary>
    private async Task<UserWriteResult> FinishAsync(Guid userId, CancellationToken ct)
    {
        await _db.SaveChangesAsync(ct);
        _db.ChangeTracker.Clear();
        return UserWriteResult.Ok((await ReadRowAsync(userId, ct))!.ToDetail());
    }
}

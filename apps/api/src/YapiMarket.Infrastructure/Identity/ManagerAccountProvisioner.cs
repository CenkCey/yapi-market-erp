using YapiMarket.Domain.Auth;
using System.Buffers;
using System.Globalization;
using System.Text;
using System.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Identity;

/// <summary>Outcome of <see cref="ManagerAccountProvisioner.CreateFirstManagerAsync"/>. Carries no secret.</summary>
public abstract record ManagerProvisioningResult
{
    private ManagerProvisioningResult()
    {
    }

    /// <summary>The account and its Manager role assignment were created.</summary>
    public sealed record Created(Guid UserId) : ManagerProvisioningResult;

    /// <summary>An account with this (normalised) user name already exists; it was left untouched (no role is ever added to it).</summary>
    public sealed record UserNameTaken : ManagerProvisioningResult;

    /// <summary>At least one ACTIVE user already holds the Manager role; nothing was created.</summary>
    public sealed record ActiveManagerExists : ManagerProvisioningResult;

    /// <summary>User name is not ASCII <c>[A-Za-z0-9._-]{1,64}</c>.</summary>
    public sealed record InvalidUserName : ManagerProvisioningResult;

    /// <summary>Display name is empty after trimming, longer than 100 characters, or contains control, Unicode format (category Cf, e.g. U+202E, U+200E, U+200B), line/paragraph separator characters or invalid UTF-16 (P3R-F9).</summary>
    public sealed record InvalidDisplayName : ManagerProvisioningResult;

    /// <summary>The password violates the D12 policy (<see cref="ManagerPasswordPolicy"/>); the reasons name the rules only.</summary>
    public sealed record PasswordRejected(IReadOnlyList<PasswordRejection> Reasons) : ManagerProvisioningResult;
}

/// <summary>
/// Creates the very first Manager account (ADR-038 D11 as amended). Infrastructure service for the Development-only
/// <c>--create-manager</c> command; it performs NO environment or prompt handling itself. Scoped (one
/// <see cref="YapiMarketDbContext"/>).
/// <para><b>Rules.</b> The account is created only when (a) no ACTIVE user holds the Manager role and (b) the user name is free.
/// Inactive Managers do not block (recovery path: the only Manager was deactivated). An existing account is never modified and
/// never receives a role.</para>
/// <para><b>Concurrency.</b> The check-and-insert runs in ONE transaction (execution strategy) that first takes an exclusive
/// transaction-owned application lock (<c>sp_getapplock</c>, resource <see cref="LockResource"/>), so concurrent provisioners
/// are serialised and the second one sees the committed Manager (a fresh statement snapshot under RCSI). The unique index
/// <c>IX_Users_NormalizedUserName</c> is the backstop; a unique violation maps to <see cref="ManagerProvisioningResult.UserNameTaken"/>.</para>
/// <para><b>Secrets.</b> The password is only hashed with the registered Identity hasher (PBKDF2 V3) and never stored, returned or
/// logged; the logger receives the outcome name and the new user id only (not even the user name).</para>
/// </summary>
public sealed class ManagerAccountProvisioner
{
    /// <summary>Name of the SQL Server application lock that serialises provisioning.</summary>
    public const string LockResource = "YapiMarket.ManagerProvisioning";

    private const int LockTimeoutMilliseconds = 30_000;
    private const int DisplayNameMaxLength = AppUser.DisplayNameMaxLength;

    private readonly YapiMarketDbContext _db;
    private readonly IPasswordHasher<AppUser> _hasher;
    private readonly ILogger<ManagerAccountProvisioner>? _logger;

    public ManagerAccountProvisioner(
        YapiMarketDbContext db, IPasswordHasher<AppUser> hasher, ILogger<ManagerAccountProvisioner>? logger = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _logger = logger;
    }

    /// <summary>
    /// Validates the input (no database access for invalid input), then creates the account. <paramref name="userName"/> is stored
    /// lower-cased (callers may pass any case); <paramref name="displayName"/> is trimmed; <paramref name="password"/> is not
    /// trimmed. <paramref name="now"/> becomes <c>CreatedAt</c> (UTC).
    /// Validation order: user name, display name, password. Then in the transaction: ActiveManagerExists, UserNameTaken, insert.
    /// </summary>
    public async Task<ManagerProvisioningResult> CreateFirstManagerAsync(
        string userName, string displayName, string password, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (!UserAuthenticator.IsPlausibleUserName(userName))
        {
            return Log(new ManagerProvisioningResult.InvalidUserName());
        }

        var name = userName.ToLowerInvariant();
        var normalized = name.ToUpperInvariant();

        var display = displayName?.Trim();
        if (!IsValidDisplayName(display))
        {
            return Log(new ManagerProvisioningResult.InvalidDisplayName());
        }

        var reasons = ManagerPasswordPolicy.Evaluate(name, password);
        if (reasons.Count > 0)
        {
            return Log(new ManagerProvisioningResult.PasswordRejected(reasons));
        }

        // Slow PBKDF2 work stays outside the lock/transaction.
        var user = new AppUser
        {
            Id = Guid.NewGuid(),
            UserName = name,
            NormalizedUserName = normalized,
            DisplayName = display!,
            IsActive = true,
            LockoutEnabled = true,
            CreatedAt = now.ToUniversalTime(),
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N"),
        };
        user.PasswordHash = _hasher.HashPassword(user, password);

        var result = await _db.Database.CreateExecutionStrategy().ExecuteAsync(
            async ct => await ProvisionAsync(user, ct), cancellationToken);
        return Log(result);
    }

    private async Task<ManagerProvisioningResult> ProvisionAsync(AppUser user, CancellationToken ct)
    {
        _db.ChangeTracker.Clear(); // a retried attempt starts clean
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        await AcquireLockAsync(tx, ct);

        if (!await _db.Roles.AsNoTracking().AnyAsync(r => r.Id == AppRoles.ManagerId, ct))
        {
            throw new InvalidOperationException("The Manager role is not seeded; apply the migrations first.");
        }

        var activeManagerExists = await (from ur in _db.UserRoles.AsNoTracking()
                                         join u in _db.Users.AsNoTracking() on ur.UserId equals u.Id
                                         where ur.RoleId == AppRoles.ManagerId && u.IsActive
                                         select ur.UserId).AnyAsync(ct);
        if (activeManagerExists)
        {
            return new ManagerProvisioningResult.ActiveManagerExists();
        }

        var normalized = user.NormalizedUserName;
        if (await _db.Users.AsNoTracking().AnyAsync(u => u.NormalizedUserName == normalized, ct))
        {
            return new ManagerProvisioningResult.UserNameTaken();
        }

        _db.Users.Add(user);
        _db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = AppRoles.ManagerId });
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _db.ChangeTracker.Clear();
            return new ManagerProvisioningResult.UserNameTaken(); // backstop; the transaction rolls back on dispose
        }

        await tx.CommitAsync(ct);
        return new ManagerProvisioningResult.Created(user.Id);
    }

    /// <summary><c>sp_getapplock</c>, exclusive, owned by the current transaction (released on commit/rollback).</summary>
    private async Task AcquireLockAsync(IDbContextTransaction tx, CancellationToken ct)
    {
        if (!await TryAcquireLockAsync(_db, tx, LockTimeoutMilliseconds, ct))
        {
            throw new InvalidOperationException("Could not acquire the manager provisioning lock.");
        }
    }

    /// <summary>
    /// Shared with the user-management API (ADR-055): the same lock serialises every change of the set of active Managers.
    /// <c>sp_getapplock</c>, exclusive, owned by the current transaction (released on commit/rollback). False when it was not granted in time.
    /// </summary>
    internal static async Task<bool> TryAcquireLockAsync(YapiMarketDbContext db, IDbContextTransaction tx, int timeoutMilliseconds, CancellationToken ct)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = (SqlTransaction)tx.GetDbTransaction();
        cmd.CommandType = CommandType.StoredProcedure;
        cmd.CommandText = "sp_getapplock";
        cmd.Parameters.Add(new SqlParameter("@Resource", SqlDbType.NVarChar, 255) { Value = LockResource });
        cmd.Parameters.Add(new SqlParameter("@LockMode", SqlDbType.VarChar, 32) { Value = "Exclusive" });
        cmd.Parameters.Add(new SqlParameter("@LockOwner", SqlDbType.VarChar, 32) { Value = "Transaction" });
        cmd.Parameters.Add(new SqlParameter("@LockTimeout", SqlDbType.Int) { Value = timeoutMilliseconds });
        var status = new SqlParameter("@result", SqlDbType.Int) { Direction = ParameterDirection.ReturnValue };
        cmd.Parameters.Add(status);
        await cmd.ExecuteNonQueryAsync(ct);

        // 0 = granted immediately, 1 = granted after waiting; negative = timeout/cancelled/deadlock/error.
        return (int)status.Value >= 0;
    }

    private static bool IsValidDisplayName(string? trimmed) => YapiMarket.Application.Auth.UserInputRules.IsValidDisplayName(trimmed);

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is SqlException { Number: 2601 or 2627 };

    private ManagerProvisioningResult Log(ManagerProvisioningResult result)
    {
        if (_logger is not null)
        {
            if (result is ManagerProvisioningResult.Created created)
            {
                _logger.LogInformation("Manager account provisioning: Created (user id {UserId}).", created.UserId);
            }
            else
            {
                _logger.LogInformation("Manager account provisioning: {Outcome}.", result.GetType().Name);
            }
        }

        return result;
    }
}

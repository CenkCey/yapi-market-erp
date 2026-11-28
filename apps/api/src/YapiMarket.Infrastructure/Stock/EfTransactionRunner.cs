using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using YapiMarket.Application.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// Runs a unit of work in ONE database transaction inside the DbContext's execution strategy (ADR-011: transient-failure retry is on, so a
/// user transaction must be created inside <c>CreateExecutionStrategy().ExecuteAsync</c>). The delegate is re-executed from the start
/// on a retry (deadlock victim 1205, connection loss ...): it must not have side effects outside the database.
/// <list type="bullet">
/// <item>The change tracker is cleared at the start of every attempt AND whenever the attempt does not commit (rollback, failure), so a
/// rolled-back document can never be persisted by a later SaveChanges of the same scope.</item>
/// <item>Nesting (a transaction already open on the context, or a call from inside <c>work</c>) is refused with <see cref="InvalidOperationException"/>.</item>
/// <item>Commit uses <see cref="CancellationToken.None"/>: once the work is done, a client abort must not leave the outcome unknown.
/// If the commit outcome is still unknown (connection lost), the strategy re-runs the work and the idempotency record turns it into a Replay.</item>
/// <item>Every attempt starts with <c>SET LOCK_TIMEOUT</c> (<see cref="LockTimeoutMilliseconds"/>); error 1222 and exhausted 1205 retries become
/// <see cref="ServiceBusyException"/>. The setting lives on the pooled connection and is reset by the pool's sp_reset_connection.</item>
/// <item>Commit=true is refused (rolled back, <see cref="InvalidOperationException"/>) when the ledger returned anything but Posted in this attempt.</item>
/// </list>
/// Isolation level is the default READ COMMITTED (= row versioning under RCSI); do not request SNAPSHOT isolation (the idempotency and
/// document-lock reads rely on statement-level snapshots).
/// </summary>
public sealed class EfTransactionRunner : ITransactionRunner
{
    /// <summary>Per-statement lock wait. Below the 10 s idempotency wait and the 30 s command timeout.</summary>
    public const int LockTimeoutMilliseconds = 5000;

    private const string SetLockTimeoutSql = "SET LOCK_TIMEOUT 5000"; // keep equal to LockTimeoutMilliseconds (pinned by a test)

    private readonly YapiMarketDbContext _db;

    public EfTransactionRunner(YapiMarketDbContext db) => _db = db;

    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (_db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("ITransactionRunner does not support nesting: a transaction is already open on this context.");
        }

        var strategy = _db.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async ct =>
            {
                _db.ChangeTracker.Clear();
                _db.LedgerRequiresRollback = false;
                var committed = false;
                try
                {
                    await using var transaction = await _db.Database.BeginTransactionAsync(ct);
                    await _db.Database.ExecuteSqlRawAsync(SetLockTimeoutSql, ct);
                    TransactionOutcome<T> outcome;
                    try
                    {
                        outcome = await work(ct);
                    }
                    catch (Exception ex) when (IsLockTimeout(ex))
                    {
                        throw new ServiceBusyException("A lock was not granted in time (SQL error 1222).", ex);
                    }

                    if (outcome.Commit && _db.LedgerRequiresRollback)
                    {
                        await RollbackToleratingServerEndedAsync(transaction);
                        throw new InvalidOperationException(
                            "Commit refused: the stock ledger returned a result other than Posted in this transaction (it must roll back).");
                    }

                    if (outcome.Commit)
                    {
                        await transaction.CommitAsync(CancellationToken.None);
                        committed = true;
                    }
                    else
                    {
                        await RollbackToleratingServerEndedAsync(transaction);
                    }

                    return outcome.Result;
                }
                finally
                {
                    if (!committed)
                    {
                        _db.ChangeTracker.Clear();
                    }
                }
            }, cancellationToken);
        }
        catch (RetryLimitExceededException ex) when (IsDeadlock(ex.InnerException))
        {
            _db.ChangeTracker.Clear();
            throw new ServiceBusyException("The transaction was chosen as deadlock victim on every attempt (SQL error 1205).", ex);
        }
    }

    /// <summary>
    /// ADR-045 L2: after an applock deadlock (-3) or any server-side abort the transaction may already be over, and an explicit
    /// ROLLBACK then throws ("transaction has completed"). The goal of the rollback (nothing persisted) is met either way, so that
    /// is swallowed; the caller still returns its Busy outcome (503), never a 500.
    /// </summary>
    private static async Task RollbackToleratingServerEndedAsync(IDbContextTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is InvalidOperationException or SqlException)
        {
            // shortcut: any SqlException/InvalidOperationException is treated as "already ended"; a real failure still leaves the
            // transaction uncommitted, so the server discards it when the connection returns to the pool.
        }
    }

    private static bool IsLockTimeout(Exception? ex) => HasSqlError(ex, 1222);

    private static bool IsDeadlock(Exception? ex) => HasSqlError(ex, 1205);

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
}

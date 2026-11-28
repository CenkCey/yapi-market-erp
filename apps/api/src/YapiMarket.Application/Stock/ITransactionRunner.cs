namespace YapiMarket.Application.Stock;

/// <summary>
/// Result of a unit of work run by <see cref="ITransactionRunner"/>: the value for the caller plus whether to COMMIT or ROLL BACK.
/// Expected business failures (409 INSUFFICIENT_STOCK, OPENING_BALANCE_EXISTS, STALE_VERSION, a busy lock ...) return
/// <see cref="RollbackWith"/> with the failure as value, so nothing is committed and no exception is used for control flow.
/// </summary>
public readonly record struct TransactionOutcome<T>(T Result, bool Commit)
{
    public static TransactionOutcome<T> CommitWith(T result) => new(result, true);

    public static TransactionOutcome<T> RollbackWith(T result) => new(result, false);
}

/// <summary>
/// Runs a unit of work in ONE database transaction (ADR-011, ADR-042). The delegate may be re-executed from the start on a transient
/// failure (deadlock victim 1205, connection loss), so it must have no side effects outside the database. Nesting is not allowed.
/// Implemented in Infrastructure (<c>EfTransactionRunner</c>, hardened in S3-B); handlers depend on this interface only.
/// </summary>
public interface ITransactionRunner
{
    Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default);
}

using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

/// <summary>One variant x location that already has an OPENING movement.</summary>
public sealed record OpeningConflict(int VariantId, StockLocationCode Location);

/// <summary>Outcome of <see cref="IStockLedger.PostAsync"/>. Everything except <see cref="Posted"/> means: roll the caller's transaction back.</summary>
public abstract record LedgerPostResult
{
    private LedgerPostResult()
    {
    }

    /// <summary>All movements were stored and all balances changed; <paramref name="MovementIds"/> are in input order.</summary>
    public sealed record Posted(IReadOnlyList<long> MovementIds) : LedgerPostResult;

    /// <summary>
    /// A variant x location was already opened by another movement (the OPENING uniqueness, ADR-020/039). The caller maps it to 409
    /// OPENING_BALANCE_EXISTS naming the variant and location, never 500, also when the violation is raised by a concurrent transaction.
    /// </summary>
    /// <param name="AllConflicts">
    /// Every already-opened target of the call, in the order of the posted movements (contract 0.5.1 <c>conflicts</c>); the first equals VariantId/Location. Null when
    /// only one was detected (intra-call duplicate, or the unique-index backstop, which reports the first violation only).
    /// </param>
    public sealed record OpeningAlreadyExists(int VariantId, StockLocationCode Location, IReadOnlyList<OpeningConflict>? AllConflicts = null) : LedgerPostResult
    {
        public IReadOnlyList<OpeningConflict> Conflicts => AllConflicts ?? [new OpeningConflict(VariantId, Location)];
    }

    /// <summary>An outgoing leg exceeded Available (409 INSUFFICIENT_STOCK for later slices; no OPENING movement can produce it).</summary>
    public sealed record InsufficientStock(int VariantId, StockLocationCode Location, Quantity Requested) : LedgerPostResult;

    /// <summary>A structural rule was broken (for example a balance would overflow decimal(18,3)); a defect in the caller, not a client error.</summary>
    public sealed record Invalid(DomainError Error) : LedgerPostResult;
}

/// <summary>
/// The ONLY way a stock balance changes (ADR-010, ADR-039 I1). No other code (handlers, repositories, SQL outside the ledger) may
/// write OnHand or Reserved. There is no public "post movement" endpoint; other contexts call this port inside their own transaction.
/// Implemented in Infrastructure (EF Core / SQL Server). Contract for implementations:
/// <list type="bullet">
/// <item>Runs inside the CALLER's open transaction (the caller owns begin/commit/rollback and the execution strategy, ADR-011) and
/// throws <see cref="InvalidOperationException"/> when none is active. It never commits, never opens its own transaction.</item>
/// <item>Global lock order (ADR-042 C1, replaces the ADR-011 wording): document row, application lock, then <c>UPDLOCK, ROWLOCK</c> on the
/// WAREHOUSE balance row of every affected variant, one variant at a time in ascending VariantId order (never a set-based IN list);
/// then the other balance rows, then planning rows. The ledger itself starts at the WAREHOUSE rows; the caller already holds the document
/// row (and the idempotency applock).</item>
/// <item>Writes the movement rows and the balance changes together; every decrement is a conditional UPDATE
/// (<c>WHERE OnHand - Reserved &gt;= @q</c>), never read-then-write (RCSI).</item>
/// <item>Movements are append-only; the ledger never updates or deletes one.</item>
/// <item>All-or-nothing per call: on any result other than <see cref="LedgerPostResult.Posted"/> the caller must roll back, because
/// earlier movements of the same call may already be written inside the transaction.</item>
/// <item>Infrastructure faults (deadlock victim, connection loss) are exceptions; the execution strategy retries the whole transaction.</item>
/// </list>
/// </summary>
public interface IStockLedger
{
    /// <summary>Posts the movements in the given order. Empty input is an <see cref="ArgumentException"/>.</summary>
    Task<LedgerPostResult> PostAsync(IReadOnlyList<StockMovement> movements, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reserves warehouse stock (ADR-049 amendment 2): <c>Reserved += q WHERE OnHand - Reserved &gt;= q</c>, a conditional UPDATE after the WAREHOUSE row lock. Writes no movement
    /// (the audit is the request's event rows). False = not enough available: the caller must roll back. Same transaction rules as <see cref="PostAsync"/>.
    /// </summary>
    Task<bool> ReserveAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default);

    /// <summary>Releases a reservation (<c>Reserved -= q WHERE Reserved &gt;= q</c>). False = less is reserved than released, which breaks the invariant: the caller must roll back.</summary>
    Task<bool> ReleaseAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default);
}

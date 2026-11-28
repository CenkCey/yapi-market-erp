using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

/// <summary>
/// What the warehouse rule needs to know about one variant (ADR-050), read AFTER the variant row lock and under the caller's W(v). <see cref="Incoming"/> comes from
/// the single SQL definition (<c>ProcurementSql.IncomingByVariant</c>); <see cref="DefaultSupplierId"/> is the active default supplier (it only preselects, P5).
/// </summary>
public sealed record ProcurementFacts(
    int VariantId, bool IsActive, Quantity? WarehouseMinimum, Quantity? TargetStock,
    Quantity OnHand, Quantity Reserved, Quantity Committed, Quantity Incoming, bool HasPending, int? DefaultSupplierId);

/// <summary>A procurement request the evaluator wants to create (Infrastructure turns it into a row and its CREATED event).</summary>
public sealed record NewProcurementRequest(
    int VariantId, Quantity Quantity, int? SupplierId, ReplenishmentTriggerType Trigger, long? TriggerReferenceId,
    decimal ProjectedAtTrigger, Quantity MinimumAtTrigger, DateTimeOffset CreatedAt);

/// <summary>Write port of the warehouse rule. Implemented in Infrastructure; runs inside the caller's transaction.</summary>
public interface IProcurementEvaluatorStore
{
    /// <summary>
    /// Takes <c>UPDLOCK, ROWLOCK</c> on every variant row in ASCENDING id order (re-entrant when the shelf rule did it first), THEN reads the facts in sets (one
    /// statement for balances, commitments and Incoming). Unknown ids are absent from the result.
    /// </summary>
    Task<IReadOnlyList<ProcurementFacts>> LockAndReadAsync(IReadOnlyList<int> ascendingVariantIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts the requests (variants ascending) and their CREATED events (actor null). A violation of the one-pending-request-per-variant index throws
    /// <see cref="ReplenishmentDefectException"/>: the WAREHOUSE-lock protocol makes it unreachable, so it is a defect that must roll back.
    /// </summary>
    Task AddAsync(IReadOnlyList<NewProcurementRequest> requests, CancellationToken cancellationToken = default);
}

/// <summary>
/// The warehouse rule of ADR-050 S2: for an active variant with a warehouse minimum and a target stock and no pending request, when the warehouse trigger holds
/// (ADR-012: OnHand or projected at or below the minimum) it creates one PENDING_APPROVAL request for <c>target - projected</c> (ADR-008) if that is above zero.
/// Variant ids are sorted and deduplicated here. Never swallows a failure.
/// </summary>
public sealed class ProcurementEvaluator(IProcurementEvaluatorStore store, TimeProvider clock)
{
    public async Task EvaluateAsync(IReadOnlyCollection<int> variantIds, ThresholdTrigger trigger, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(variantIds);
        var ids = variantIds.Distinct().Order().ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        var facts = await store.LockAndReadAsync(ids, cancellationToken);
        var now = clock.GetUtcNow();
        var created = new List<NewProcurementRequest>();
        foreach (var fact in facts.OrderBy(f => f.VariantId))
        {
            if (Decide(fact, trigger, now) is { } request)
            {
                created.Add(request);
            }
        }

        if (created.Count > 0)
        {
            await store.AddAsync(created, cancellationToken);
        }
    }

    /// <summary>Pure decision (see <see cref="ProcurementRules.DecideQuantity"/>).</summary>
    public static NewProcurementRequest? Decide(ProcurementFacts fact, ThresholdTrigger trigger, DateTimeOffset now)
    {
        var quantity = ProcurementRules.DecideQuantity(
            fact.IsActive, fact.HasPending, fact.WarehouseMinimum, fact.TargetStock, fact.OnHand, fact.Reserved, fact.Committed, fact.Incoming);
        return quantity is { } q && fact.WarehouseMinimum is { } minimum
            ? new NewProcurementRequest(
                fact.VariantId, q, fact.DefaultSupplierId, trigger.Type, trigger.ReferenceId,
                ProcurementRules.Projected(fact.OnHand, fact.Reserved, fact.Committed, fact.Incoming), minimum, now)
            : null;
    }
}

/// <summary>
/// The registered <see cref="IStockThresholdEvaluator"/> (ADR-050): the shelf rule first (its inserts are flushed by its store), THEN the warehouse rule, so the
/// freshly created shelf commitment is part of the projected warehouse stock (F05: it is counted once, never twice).
/// </summary>
public sealed class StockThresholdEvaluator(ShelfReplenishmentEvaluator shelf, ProcurementEvaluator procurement) : IStockThresholdEvaluator
{
    public async Task EvaluateAsync(IReadOnlyCollection<int> variantIds, ThresholdTrigger trigger, CancellationToken cancellationToken = default)
    {
        await shelf.EvaluateAsync(variantIds, trigger, cancellationToken);
        await procurement.EvaluateAsync(variantIds, trigger, cancellationToken);
    }
}

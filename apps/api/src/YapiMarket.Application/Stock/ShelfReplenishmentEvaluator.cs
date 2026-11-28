using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

/// <summary>
/// What the evaluator needs to know about one variant, read AFTER the variant row lock. <see cref="ShelfOnHand"/> is SHELF_AREA OnHand and
/// <see cref="TransitOnHand"/> is TRANSIT OnHand (ADR-012 counts both); a missing balance row counts as zero.
/// </summary>
public sealed record ThresholdFacts(
    int VariantId, bool IsActive, Quantity? ShelfMinimum, Quantity? ShelfRequestQuantity, Quantity ShelfOnHand, Quantity TransitOnHand, bool HasOpenRequest);

/// <summary>Write port of the evaluator. Implemented in Infrastructure; runs inside the caller's transaction.</summary>
public interface IReplenishmentEvaluatorStore
{
    /// <summary>
    /// Takes <c>UPDLOCK, ROWLOCK</c> on every variant row in ASCENDING id order (one statement per row, never a set-based lock), THEN reads the facts in sets.
    /// Unknown ids are absent from the result.
    /// </summary>
    Task<IReadOnlyList<ThresholdFacts>> LockAndReadAsync(IReadOnlyList<int> ascendingVariantIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts the requests (variants ascending) and their CREATED events (actor null). A violation of the one-open-request-per-variant index throws
    /// <see cref="ReplenishmentDefectException"/>: the WAREHOUSE-lock protocol makes it unreachable, so it is a defect that must roll back.
    /// </summary>
    Task AddAsync(IReadOnlyList<ReplenishmentRequest> requests, CancellationToken cancellationToken = default);
}

/// <summary>An invariant of the replenishment protocol broke (never a client error). Not caught anywhere: the transaction rolls back and the API answers 500.</summary>
public sealed class ReplenishmentDefectException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The real <see cref="IStockThresholdEvaluator"/> (ADR-049 D1, amendment 1): creates a CREATED request for a variant that is active, has a shelf minimum
/// and a shelf request quantity (A5), has SHELF OnHand + TRANSIT OnHand at or below the minimum (ADR-012) and no open request. The quantity is the policy's
/// request quantity at creation time (ADR-025). Variant ids are sorted and deduplicated here, so callers may pass them in any order.
/// </summary>
public sealed class ShelfReplenishmentEvaluator(IReplenishmentEvaluatorStore store, TimeProvider clock) : IStockThresholdEvaluator
{
    public async Task EvaluateAsync(IReadOnlyCollection<int> variantIds, ThresholdTrigger trigger, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(variantIds);
        var ids = variantIds.Distinct().Order().ToArray();
        if (ids.Length == 0 || !ReplenishmentTriggerTypes.IsShelfTrigger(trigger.Type))
        {
            return; // procurement-only triggers (ADR-050) never create a shelf request
        }

        var facts = await store.LockAndReadAsync(ids, cancellationToken);
        var now = clock.GetUtcNow();
        var created = new List<ReplenishmentRequest>();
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

    /// <summary>Pure decision. A request quantity of 0 (not reachable through the policy endpoint, which requires more than 0) counts as unset.</summary>
    public static ReplenishmentRequest? Decide(ThresholdFacts fact, ThresholdTrigger trigger, DateTimeOffset now)
    {
        if (!fact.IsActive || fact.HasOpenRequest
            || fact.ShelfMinimum is not { } minimum || fact.ShelfRequestQuantity is not { } quantity || !quantity.IsPositive)
        {
            return null;
        }

        var shelf = fact.ShelfOnHand.Add(fact.TransitOnHand);
        return shelf <= minimum
            ? ReplenishmentRequest.Create(fact.VariantId, quantity, trigger.Type, trigger.ReferenceId, shelf, minimum, now)
            : null;
    }
}

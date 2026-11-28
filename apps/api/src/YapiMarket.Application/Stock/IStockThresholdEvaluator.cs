using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

/// <summary>
/// What caused an evaluation (ADR-049 amendment 1). <paramref name="ReferenceId"/> is the id of the sale, count or opening-balance document;
/// null for a policy change or a variant activation. Stored on the request that the evaluation may create.
/// </summary>
public readonly record struct ThresholdTrigger(ReplenishmentTriggerType Type, long? ReferenceId);

/// <summary>
/// Port for the threshold evaluation that follows a stock or policy change (ADR-020, ADR-041 D11, ADR-048 D8, ADR-049): opening post, sale, sale cancel, shipment receipt, discrepancy resolution, remainder cancel,
/// count approval, stock-policy save and variant activation. Called SYNCHRONOUSLY inside the caller's transaction with the caller's locks still held
/// (ADR-011); no outbox. The caller must already hold the WAREHOUSE balance row W(v) of every variant (rule G of ADR-049 amendment 1).
/// </summary>
public interface IStockThresholdEvaluator
{
    /// <summary>
    /// Called after the change was written. <paramref name="variantIds"/> may be unsorted and may contain duplicates (the evaluator sorts and dedups them).
    /// A failure to create a request is never swallowed: the exception rolls the caller's transaction back.
    /// </summary>
    Task EvaluateAsync(IReadOnlyCollection<int> variantIds, ThresholdTrigger trigger, CancellationToken cancellationToken = default);
}

/// <summary>Evaluator that does nothing (tests that do not exercise replenishment).</summary>
public sealed class NoOpStockThresholdEvaluator : IStockThresholdEvaluator
{
    public Task EvaluateAsync(IReadOnlyCollection<int> variantIds, ThresholdTrigger trigger, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

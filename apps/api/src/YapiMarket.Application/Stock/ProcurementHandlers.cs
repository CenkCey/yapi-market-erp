using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

public sealed record ChangeProcurementQuantityCommand(Guid UserId, long RequestId, EntityTag? IfMatch, string? Quantity);

/// <summary><paramref name="SupplierId"/> null clears the selection.</summary>
public sealed record ChangeProcurementSupplierCommand(Guid UserId, long RequestId, EntityTag? IfMatch, int? SupplierId);

public sealed record RejectProcurementCommand(Guid UserId, long RequestId, EntityTag? IfMatch, string? Reason);

/// <summary>Outcome of a procurement edit. The API maps every case to exactly one HTTP answer; failures are always produced by a rolled-back transaction.</summary>
public abstract record ProcurementResult
{
    private ProcurementResult()
    {
    }

    /// <summary>200: the request as the client will see it, read back inside the transaction (an unchanged value returns the current version).</summary>
    public sealed record Succeeded(ProcurementRequestDetail Detail) : ProcurementResult;

    /// <summary>400 VALIDATION_FAILED with the contract keys (<c>quantity</c>, <c>reason</c>).</summary>
    public sealed record Invalid(IReadOnlyList<ValidationIssue> Issues) : ProcurementResult;

    public sealed record NotFound : ProcurementResult;

    public sealed record PreconditionRequired : ProcurementResult;

    public sealed record Stale : ProcurementResult;

    /// <summary>409 INVALID_STATE_TRANSITION: the request is not PENDING_APPROVAL.</summary>
    public sealed record InvalidState(string Message) : ProcurementResult;

    /// <summary>409 VARIANT_INACTIVE (ADR-019: an inactive variant blocks new PO lines): the first inactive variant by ascending id.</summary>
    public sealed record VariantInactive(int VariantId) : ProcurementResult;

    public sealed record FractionNotAllowed : ProcurementResult;

    /// <summary>409 QUANTITY_EXCEEDS_ORDERED (ADR-050 S4): accepted + rejected of a receipt line is above the open quantity of the order line.</summary>
    public sealed record QuantityExceedsOrdered : ProcurementResult;

    /// <summary>409 SUPPLIER_NOT_MAPPED: the supplier is not mapped to the variant (P6).</summary>
    public sealed record SupplierNotMapped : ProcurementResult;

    /// <summary>409 SUPPLIER_INACTIVE: the supplier is mapped but deactivated.</summary>
    public sealed record SupplierInactive : ProcurementResult;

    /// <summary>Slice S3 (create or close a purchase order): the response to write VERBATIM (status, body, ETag); <paramref name="Replayed"/> is true for the stored response of an earlier identical request.</summary>
    public sealed record Stored(StoredResponse Response, bool Replayed) : ProcurementResult;

    public sealed record KeyReused : ProcurementResult;

    public sealed record Busy : ProcurementResult;

    /// <summary>A defect of the server: 500, logged critical by the caller. Rolled back.</summary>
    public sealed record Defect(string Message) : ProcurementResult;
}

/// <summary>
/// The three procurement request edits of slice S2 (ADR-050 P9): change the quantity, choose the supplier, reject. Each runs in ONE <see cref="ITransactionRunner"/> call
/// (the delegate may re-run, so it captures only immutable values). Flow: 404 / 428 from a lock-free check; the VariantId read WITHOUT a lock; W(v) (rule G); the request
/// row; If-Match compared under the row lock (STALE_VERSION); state; the step; read back. No Idempotency-Key: a repeat is a no-op (same value) or 409 (stale ETag, state).
/// The edits do not run the evaluator: the quantity is a human decision and the suggestion is derived on read (P1); a reject re-triggers only at the next stock event (P4).
/// </summary>
public sealed class ProcurementHandlers(ITransactionRunner runner, IProcurementRepository repository, IProcurementReadQueries reads, TimeProvider clock)
{
    private static TransactionOutcome<ProcurementResult> Rollback(ProcurementResult result) => TransactionOutcome<ProcurementResult>.RollbackWith(result);

    public Task<ProcurementResult> ChangeQuantityAsync(ChangeProcurementQuantityCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!Quantity.TryParse(command.Quantity, out var quantity))
        {
            return Task.FromResult<ProcurementResult>(new ProcurementResult.Invalid(
                [new ValidationIssue("quantity", command.Quantity is null ? ValidationIssueCodes.Required : ValidationIssueCodes.InvalidFormat,
                    "quantity must be a canonical Quantity string like \"10.000\".")]));
        }

        // Bounds are request-shape validation: 400 must not be hidden by a lock/state 409.
        if (!quantity.IsPositive || !quantity.IsWithinSingleLineBound)
        {
            return Task.FromResult<ProcurementResult>(new ProcurementResult.Invalid(
                [new ValidationIssue("quantity", quantity.IsPositive ? ValidationIssueCodes.ExceedsMaximum : ValidationIssueCodes.NotPositive,
                    $"quantity must be greater than 0 and at most {StockLimits.MaxOpeningLineQuantity.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}.")]));
        }

        return WriteAsync(command.RequestId, command.IfMatch, async (record, variantId, now, token) =>
        {
            if (ProcurementRules.RequirePending(record.Status) is { IsSuccess: false } state)
            {
                return Step.Fail(new ProcurementResult.InvalidState(state.Error.Message));
            }

            if (ProcurementRules.CheckQuantity(quantity, await repository.UnitAllowsFractionsAsync(variantId, token)) is { IsSuccess: false })
            {
                return Step.Fail(new ProcurementResult.FractionNotAllowed());
            }

            return quantity == record.Quantity
                ? Step.Ok(record.ETag) // unchanged: no write, no event, same ETag
                : Step.Ok(await repository.SaveQuantityAsync(record.RequestId, record.Quantity, quantity, command.UserId, now, token));
        }, cancellationToken);
    }

    public Task<ProcurementResult> ChangeSupplierAsync(ChangeProcurementSupplierCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.SupplierId is < 1)
        {
            return Task.FromResult<ProcurementResult>(new ProcurementResult.Invalid(
                [new ValidationIssue("supplierId", ValidationIssueCodes.OutOfRange, "supplierId must be a positive integer or null.")]));
        }

        return WriteAsync(command.RequestId, command.IfMatch, async (record, variantId, now, token) =>
        {
            if (ProcurementRules.RequirePending(record.Status) is { IsSuccess: false } state)
            {
                return Step.Fail(new ProcurementResult.InvalidState(state.Error.Message));
            }

            if (command.SupplierId == record.SupplierId)
            {
                return Step.Ok(record.ETag);
            }

            if (command.SupplierId is { } supplierId)
            {
                switch (await repository.CheckSupplierAsync(variantId, supplierId, token))
                {
                    case SupplierCheck.NotMapped:
                        return Step.Fail(new ProcurementResult.SupplierNotMapped());
                    case SupplierCheck.Inactive:
                        return Step.Fail(new ProcurementResult.SupplierInactive());
                }
            }

            return Step.Ok(await repository.SaveSupplierAsync(record.RequestId, record.SupplierId, command.SupplierId, command.UserId, now, token));
        }, cancellationToken);
    }

    public Task<ProcurementResult> RejectAsync(RejectProcurementCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (SaleLineRules.ValidateReason(command.Reason, out var reason) is { } reasonIssue)
        {
            return Task.FromResult<ProcurementResult>(new ProcurementResult.Invalid([reasonIssue]));
        }

        return WriteAsync(command.RequestId, command.IfMatch, async (record, _, now, token) =>
            ProcurementRules.RequirePending(record.Status) is { IsSuccess: false } state
                ? Step.Fail(new ProcurementResult.InvalidState(state.Error.Message))
                : Step.Ok(await repository.SaveRejectAsync(record.RequestId, reason, command.UserId, now, token)), cancellationToken);
    }

    /// <summary>What a step decided: a failure (rolls back) or the ETag of the (possibly unchanged) request row.</summary>
    private readonly record struct Step(ProcurementResult? Failure, EntityTag? ETag)
    {
        public static Step Fail(ProcurementResult failure) => new(failure, null);

        public static Step Ok(EntityTag etag) => new(null, etag);
    }

    private async Task<ProcurementResult> WriteAsync(
        long requestId, EntityTag? ifMatch, Func<ProcurementRecord, int, DateTimeOffset, CancellationToken, Task<Step>> step, CancellationToken cancellationToken)
    {
        try
        {
            return await runner.ExecuteAsync(async token =>
            {
                // 404, then 428, both without a lock (ADR-045 M1).
                if (ifMatch is not { } match)
                {
                    return Rollback(await repository.ExistsAsync(requestId, token) ? new ProcurementResult.PreconditionRequired() : new ProcurementResult.NotFound());
                }

                // Rule G: the VariantId is immutable, so reading it unlocked is safe; W(v) comes before every request row.
                if (await repository.GetVariantIdAsync(requestId, token) is not { } variantId)
                {
                    return Rollback(new ProcurementResult.NotFound());
                }

                await repository.LockWarehouseBalanceAsync(variantId, token);
                if (await repository.GetForUpdateAsync(requestId, token) is not { } record)
                {
                    return Rollback(new ProcurementResult.NotFound());
                }

                if (!match.Matches(record.ETag))
                {
                    return Rollback(new ProcurementResult.Stale()); // compared under the row lock, never against a snapshot
                }

                var decided = await step(record, variantId, clock.GetUtcNow(), token);
                if (decided.Failure is { } failure)
                {
                    return Rollback(failure);
                }

                var detail = await reads.GetAsync(requestId, token);
                return detail is not null && detail.ETag.Matches(decided.ETag!.Value)
                    ? TransactionOutcome<ProcurementResult>.CommitWith(new ProcurementResult.Succeeded(detail))
                    : Rollback(new ProcurementResult.Defect("The request read back inside the transaction does not match the saved version."));
            }, cancellationToken);
        }
        catch (ServiceBusyException)
        {
            return new ProcurementResult.Busy();
        }
    }
}

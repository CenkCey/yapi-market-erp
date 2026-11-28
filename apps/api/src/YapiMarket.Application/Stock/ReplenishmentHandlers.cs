using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

public sealed record ChangeReplenishmentQuantityCommand(Guid UserId, long RequestId, EntityTag? IfMatch, string? Quantity);

public sealed record CancelReplenishmentRequestCommand(Guid UserId, long RequestId, EntityTag? IfMatch, string? Reason);

public sealed record PrepareReplenishmentCommand(Guid UserId, long RequestId, EntityTag? IfMatch, string IdempotencyKey)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.PrepareReplenishmentRequest, IdempotencyKey);
}

public sealed record HoldReplenishmentCommand(Guid UserId, long RequestId, EntityTag? IfMatch, string IdempotencyKey, string? Reason)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.HoldReplenishmentRequest, IdempotencyKey);
}

public sealed record ShipReplenishmentCommand(Guid UserId, long RequestId, EntityTag? IfMatch, string IdempotencyKey, string? Quantity)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.CreateReplenishmentShipment, IdempotencyKey);
}

public sealed record ReceiveShipmentCommand(Guid UserId, long ShipmentId, EntityTag? IfMatch, string IdempotencyKey, string? ReceivedQuantity)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.ReceiveReplenishmentShipment, IdempotencyKey);
}

public sealed record ResolveShipmentCommand(Guid UserId, long ShipmentId, EntityTag? IfMatch, string IdempotencyKey, string? Resolution, string? Reason)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.ResolveReplenishmentShipment, IdempotencyKey);
}

public sealed record CancelRemainderCommand(Guid UserId, long RequestId, EntityTag? IfMatch, string IdempotencyKey, string? Reason)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.CancelReplenishmentRemainder, IdempotencyKey);
}

/// <summary>Outcome of an edit or cancel. The API maps every case to exactly one HTTP answer; failures are always produced by a rolled-back transaction.</summary>
public abstract record ReplenishmentResult
{
    private ReplenishmentResult()
    {
    }

    /// <summary>200: the request as the client will see it, read back inside the transaction (an unchanged quantity returns the current version).</summary>
    public sealed record Succeeded(ReplenishmentRequestDetail Detail) : ReplenishmentResult;

    /// <summary>400 VALIDATION_FAILED with the contract keys (<c>quantity</c>, <c>reason</c>).</summary>
    public sealed record Invalid(IReadOnlyList<ValidationIssue> Issues) : ReplenishmentResult;

    public sealed record NotFound : ReplenishmentResult;

    public sealed record PreconditionRequired : ReplenishmentResult;

    public sealed record Stale : ReplenishmentResult;

    /// <summary>S2 prepare, hold, ship: the response to write VERBATIM (status, body, ETag); <paramref name="Replayed"/> is true for the stored response of an earlier identical request.</summary>
    public sealed record Stored(StoredResponse Response, bool Replayed) : ReplenishmentResult;

    public sealed record KeyReused : ReplenishmentResult;

    /// <summary>409 INSUFFICIENT_STOCK: prepare with nothing available at the warehouse (ADR-049 amendment 2, O2). Nothing was written.</summary>
    public sealed record InsufficientStock : ReplenishmentResult;

    /// <summary>409 QUANTITY_EXCEEDS_RESERVED: ship above the reserved quantity (O4). Nothing was written.</summary>
    public sealed record QuantityExceedsReserved : ReplenishmentResult;

    /// <summary>409 QUANTITY_EXCEEDS_SHIPPED: receipt above the shipped quantity (ADR-049 amendment 3). Nothing was written.</summary>
    public sealed record QuantityExceedsShipped : ReplenishmentResult;

    /// <summary>409 REQUEST_LOCKED: the request is open but already past CREATED.</summary>
    public sealed record Locked : ReplenishmentResult;

    /// <summary>409 INVALID_STATE_TRANSITION: the request is closed (CANCELLED or COMPLETED).</summary>
    public sealed record InvalidState(string Message) : ReplenishmentResult;

    /// <summary>409 FRACTION_NOT_ALLOWED: the quantity has fractions but the committed unit does not allow them.</summary>
    public sealed record FractionNotAllowed : ReplenishmentResult;

    public sealed record Busy : ReplenishmentResult;

    /// <summary>A defect of the server: 500, logged critical by the caller. Rolled back.</summary>
    public sealed record Defect(string Message) : ReplenishmentResult;
}

/// <summary>
/// The two replenishment writes of slice S1 (ADR-049 D3, amendment 1): change the quantity and cancel. Each runs in ONE <see cref="ITransactionRunner"/> call
/// (the delegate may re-run, so it captures only immutable values). No Idempotency-Key (a repeat is 409). Flow: 404 or 428 from a lock-free check when
/// If-Match is missing; the VariantId read WITHOUT a lock; W(v) (rule G); the request row; If-Match compared under the row lock (STALE_VERSION); state
/// (REQUEST_LOCKED / INVALID_STATE_TRANSITION); for the edit the committed unit rule (FRACTION_NOT_ALLOWED); save the change and its event; read back. An edit to the
/// current quantity writes nothing (same ETag). Authentication, CSRF, permission, 415 and header/path format are the API's job and come before.
/// </summary>
public sealed partial class ReplenishmentHandlers(
    ITransactionRunner runner,
    IReplenishmentRepository repository,
    IReplenishmentReadQueries reads,
    IStockLedger ledger,
    IIdempotencyStore idempotency,
    IStoredResponseFactory responses,
    IStockThresholdEvaluator thresholds,
    TimeProvider clock)
{
    private static TransactionOutcome<ReplenishmentResult> Rollback(ReplenishmentResult result) => TransactionOutcome<ReplenishmentResult>.RollbackWith(result);

    public Task<ReplenishmentResult> ChangeQuantityAsync(ChangeReplenishmentQuantityCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!Quantity.TryParse(command.Quantity, out var quantity))
        {
            return Task.FromResult<ReplenishmentResult>(new ReplenishmentResult.Invalid(
                [new ValidationIssue("quantity", command.Quantity is null ? ValidationIssueCodes.Required : ValidationIssueCodes.InvalidFormat,
                    "quantity must be a canonical Quantity string like \"10.000\".")]));
        }

        // Bounds are request-shape validation: 400 must not be hidden by a lock/state 409 (the domain re-checks as defense in depth).
        if (!quantity.IsPositive || !quantity.IsWithinSingleLineBound)
        {
            return Task.FromResult<ReplenishmentResult>(new ReplenishmentResult.Invalid(
                [new ValidationIssue("quantity", quantity.IsPositive ? ValidationIssueCodes.ExceedsMaximum : ValidationIssueCodes.NotPositive,
                    $"quantity must be greater than 0 and at most {StockLimits.MaxOpeningLineQuantity.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}.")]));
        }

        return WriteAsync(command.RequestId, command.IfMatch, async (request, now, token) =>
        {
            var fractions = await repository.UnitAllowsFractionsAsync(request.VariantId, token);
            var changed = request.ChangeQuantity(quantity, fractions, command.UserId, now);
            return changed.IsSuccess ? DomainResult<ReplenishmentEvent?>.Success(changed.Value) : DomainResult<ReplenishmentEvent?>.Failure(changed.Error);
        }, cancellationToken, new ThresholdTrigger(ReplenishmentTriggerType.ReplenishmentEdit, command.RequestId));
    }

    public Task<ReplenishmentResult> CancelAsync(CancelReplenishmentRequestCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (SaleLineRules.ValidateReason(command.Reason, out _) is { } reasonIssue)
        {
            return Task.FromResult<ReplenishmentResult>(new ReplenishmentResult.Invalid([reasonIssue]));
        }

        return WriteAsync(command.RequestId, command.IfMatch, (request, now, token) =>
        {
            var cancelled = request.Cancel(command.UserId, command.Reason, now);
            return Task.FromResult(cancelled.IsSuccess ? DomainResult<ReplenishmentEvent?>.Success(cancelled.Value) : DomainResult<ReplenishmentEvent?>.Failure(cancelled.Error));
        }, cancellationToken);
    }

    /// <summary>The shared lock flow. <paramref name="change"/> applies the domain change; a null event means nothing changed and nothing is saved.</summary>
    private async Task<ReplenishmentResult> WriteAsync(
        long requestId, EntityTag? ifMatch,
        Func<ReplenishmentRequest, DateTimeOffset, CancellationToken, Task<DomainResult<ReplenishmentEvent?>>> change,
        CancellationToken cancellationToken,
        ThresholdTrigger? evaluateAfterChange = null)
    {
        try
        {
            return await runner.ExecuteAsync(async token =>
            {
                // 404, then 428, both without a lock (ADR-045 M1).
                if (ifMatch is not { } match)
                {
                    return Rollback(await repository.ExistsAsync(requestId, token) ? new ReplenishmentResult.PreconditionRequired() : new ReplenishmentResult.NotFound());
                }

                // Rule G: the VariantId is immutable, so reading it unlocked is safe; W(v) comes before every request row.
                if (await repository.GetVariantIdAsync(requestId, token) is not { } variantId)
                {
                    return Rollback(new ReplenishmentResult.NotFound());
                }

                await repository.LockWarehouseBalanceAsync(variantId, token);
                if (evaluateAfterChange is not null)
                {
                    await repository.LockVariantAsync(variantId, token); // ADR-050 lock order: W(v), V(v), request row (the evaluator takes V(v) again)
                }

                if (await repository.GetForUpdateAsync(requestId, token) is not { } versioned)
                {
                    return Rollback(new ReplenishmentResult.NotFound());
                }

                if (!match.Matches(versioned.ETag))
                {
                    return Rollback(new ReplenishmentResult.Stale()); // compared under the row lock, never against a snapshot
                }

                var now = clock.GetUtcNow();
                var changed = await change(versioned.Request, now, token);
                if (!changed.IsSuccess)
                {
                    return Rollback(changed.Error.Code switch
                    {
                        StockErrorCodes.RequestLocked => new ReplenishmentResult.Locked(),
                        StockErrorCodes.InvalidStateTransition => new ReplenishmentResult.InvalidState(changed.Error.Message),
                        StockErrorCodes.FractionNotAllowed => new ReplenishmentResult.FractionNotAllowed(),
                        StockErrorCodes.ValidationFailed => new ReplenishmentResult.Invalid(changed.Error.Issues ?? []),
                        _ => new ReplenishmentResult.Defect($"Unexpected domain failure {changed.Error.Code}."),
                    });
                }

                var etag = changed.Value is { } @event ? await repository.SaveAsync(versioned.Request, [@event], token) : versioned.ETag;
                if (evaluateAfterChange is { } trigger && changed.Value is not null)
                {
                    // A real change moves the shelf commitment, so the projected warehouse stock (ADR-050): after the request row is flushed. An unchanged quantity evaluates nothing.
                    await thresholds.EvaluateAsync([variantId], trigger, token);
                }

                var detail = await reads.GetAsync(requestId, token);
                return detail is not null && detail.ETag.Matches(etag)
                    ? TransactionOutcome<ReplenishmentResult>.CommitWith(new ReplenishmentResult.Succeeded(detail))
                    : Rollback(new ReplenishmentResult.Defect("The request read back inside the transaction does not match the saved version."));
            }, cancellationToken);
        }
        catch (ServiceBusyException)
        {
            return new ReplenishmentResult.Busy();
        }
    }

    // ---------- S2: prepare, hold, ship (ADR-049 amendment 2) ----------

    public Task<ReplenishmentResult> PrepareAsync(PrepareReplenishmentCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return FulfilAsync(command.Scope, RequestHash.ForReplenishmentPrepare(command.RequestId), command.RequestId, command.IfMatch, StatusCodes.Ok,
            async (request, variantId, now, token) =>
            {
                var available = await repository.GetWarehouseAvailableAsync(variantId, token);
                var prepared = request.Prepare(available, command.UserId, now);
                if (!prepared.IsSuccess)
                {
                    return FulfilStep.Fail(MapFailure(prepared.Error));
                }

                if (!prepared.Value.Reserve.IsZero && !await ledger.ReserveAsync(variantId, prepared.Value.Reserve, token))
                {
                    return FulfilStep.Fail(new ReplenishmentResult.Defect("The ledger refused a reservation that was within the available quantity read under the lock."));
                }

                return FulfilStep.Ok(prepared.Value.Events);
            }, cancellationToken);
    }

    public Task<ReplenishmentResult> HoldAsync(HoldReplenishmentCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (SaleLineRules.ValidateReason(command.Reason, out var reason) is { } reasonIssue)
        {
            return Task.FromResult<ReplenishmentResult>(new ReplenishmentResult.Invalid([reasonIssue]));
        }

        return FulfilAsync(command.Scope, RequestHash.ForReplenishmentHold(command.RequestId, reason), command.RequestId, command.IfMatch, StatusCodes.Ok,
            async (request, variantId, now, token) =>
            {
                var held = request.Hold(command.UserId, reason, now);
                if (!held.IsSuccess)
                {
                    return FulfilStep.Fail(MapFailure(held.Error));
                }

                if (!held.Value.Release.IsZero && !await ledger.ReleaseAsync(variantId, held.Value.Release, token))
                {
                    return FulfilStep.Fail(new ReplenishmentResult.Defect("The ledger refused to release a reservation: the warehouse reserved quantity is lower than the request holds."));
                }

                return FulfilStep.Ok(held.Value.Events);
            }, cancellationToken);
    }

    public Task<ReplenishmentResult> ShipAsync(ShipReplenishmentCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!Quantity.TryParse(command.Quantity, out var quantity))
        {
            return Task.FromResult<ReplenishmentResult>(new ReplenishmentResult.Invalid(
                [new ValidationIssue("quantity", command.Quantity is null ? ValidationIssueCodes.Required : ValidationIssueCodes.InvalidFormat,
                    "quantity must be a canonical Quantity string like \"10.000\".")]));
        }

        if (!quantity.IsPositive || !quantity.IsWithinSingleLineBound)
        {
            return Task.FromResult<ReplenishmentResult>(new ReplenishmentResult.Invalid(
                [new ValidationIssue("quantity", quantity.IsPositive ? ValidationIssueCodes.ExceedsMaximum : ValidationIssueCodes.NotPositive,
                    $"quantity must be greater than 0 and at most {StockLimits.MaxOpeningLineQuantity.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}.")]));
        }

        return FulfilAsync(command.Scope, RequestHash.ForReplenishmentShip(command.RequestId, quantity), command.RequestId, command.IfMatch, StatusCodes.Created,
            async (request, variantId, now, token) =>
            {
                var fractions = await repository.UnitAllowsFractionsAsync(variantId, token);
                var shipped = request.Ship(quantity, fractions, command.UserId, now);
                if (!shipped.IsSuccess)
                {
                    return FulfilStep.Fail(MapFailure(shipped.Error));
                }

                // The shipment row comes first: its id is the movement's reference (ADR-049 amendment 2).
                var shipmentId = await repository.AddShipmentAsync(request.Id, variantId, quantity, command.UserId, now, token);
                shipped.Value.ShipmentId = shipmentId;
                var movement = StockMovement.CreateTransferDispatch(variantId, quantity, shipmentId, command.UserId, now);
                if (!movement.IsSuccess)
                {
                    return FulfilStep.Fail(new ReplenishmentResult.Defect($"The dispatch movement could not be built ({movement.Error.Code})."));
                }

                var posted = await ledger.PostAsync([movement.Value], token);
                return posted is LedgerPostResult.Posted
                    ? FulfilStep.Ok([shipped.Value])
                    : FulfilStep.Fail(new ReplenishmentResult.Defect($"The stock ledger refused a dispatch ({posted.GetType().Name}); the reservation should cover it."));
            }, cancellationToken);
    }

    private static ReplenishmentResult MapFailure(DomainError error) => error.Code switch
    {
        StockErrorCodes.InvalidStateTransition => new ReplenishmentResult.InvalidState(error.Message),
        StockErrorCodes.InsufficientStock => new ReplenishmentResult.InsufficientStock(),
        StockErrorCodes.QuantityExceedsReserved => new ReplenishmentResult.QuantityExceedsReserved(),
        StockErrorCodes.QuantityExceedsShipped => new ReplenishmentResult.QuantityExceedsShipped(),
        StockErrorCodes.FractionNotAllowed => new ReplenishmentResult.FractionNotAllowed(),
        StockErrorCodes.ValidationFailed => new ReplenishmentResult.Invalid(error.Issues ?? []),
        _ => new ReplenishmentResult.Defect($"Unexpected domain failure {error.Code}."),
    };

    /// <summary>What an S2 step decided: a failure (rolls back) or the events to save (empty = nothing changed, same ETag).</summary>
    private readonly record struct FulfilStep(ReplenishmentResult? Failure, IReadOnlyList<ReplenishmentEvent> Events)
    {
        public static FulfilStep Fail(ReplenishmentResult failure) => new(failure, []);

        public static FulfilStep Ok(IReadOnlyList<ReplenishmentEvent> events) => new(null, events);
    }

    /// <summary>
    /// The shared S2 flow (ADR-049 amendment 2): lock-free 404 / 428; idempotency (replay, key reused, busy); VariantId unlocked; W(v); request row; If-Match under the lock
    /// (STALE_VERSION); the step (state checks, ledger, shipment); save request and events; read back; stored response; idempotency complete; COMMIT. Anything else rolls back.
    /// </summary>
    private async Task<ReplenishmentResult> FulfilAsync(
        IdempotencyScope scope, string requestHash, long requestId, EntityTag? ifMatch, int statusCode,
        Func<ReplenishmentRequest, int, DateTimeOffset, CancellationToken, Task<FulfilStep>> step,
        CancellationToken cancellationToken,
        ThresholdTrigger? evaluateAfterSave = null)
    {
        try
        {
            return await runner.ExecuteAsync(async token =>
            {
                if (ifMatch is not { } match)
                {
                    return Rollback(await repository.ExistsAsync(requestId, token) ? new ReplenishmentResult.PreconditionRequired() : new ReplenishmentResult.NotFound());
                }

                switch (await idempotency.BeginAsync(scope, requestHash, token))
                {
                    case IdempotencyBeginResult.Replay replay:
                        return Rollback(new ReplenishmentResult.Stored(replay.Response, Replayed: true)); // a replay writes nothing
                    case IdempotencyBeginResult.KeyReused:
                        return Rollback(new ReplenishmentResult.KeyReused());
                    case IdempotencyBeginResult.Busy:
                        return Rollback(new ReplenishmentResult.Busy());
                }

                if (await repository.GetVariantIdAsync(requestId, token) is not { } variantId)
                {
                    return Rollback(new ReplenishmentResult.NotFound());
                }

                await repository.LockWarehouseBalanceAsync(variantId, token); // rule G: W(v) before the request row
                if (evaluateAfterSave is not null)
                {
                    await repository.LockVariantAsync(variantId, token); // amendment 3 lock order: W(v), V(v), request row (the evaluator takes V(v) again)
                }

                if (await repository.GetForUpdateAsync(requestId, token) is not { } versioned)
                {
                    return Rollback(new ReplenishmentResult.NotFound());
                }

                if (!match.Matches(versioned.ETag))
                {
                    return Rollback(new ReplenishmentResult.Stale()); // compared under the row lock, never against a snapshot
                }

                var now = clock.GetUtcNow();
                var decided = await step(versioned.Request, variantId, now, token);
                if (decided.Failure is { } failure)
                {
                    return Rollback(failure);
                }

                var etag = decided.Events.Count > 0 ? await repository.SaveAsync(versioned.Request, decided.Events, token) : versioned.ETag;
                if (evaluateAfterSave is { } trigger)
                {
                    await thresholds.EvaluateAsync([variantId], trigger, token); // after the request row is flushed: the closed request no longer counts as open
                }

                var detail = await reads.GetAsync(requestId, token);
                if (detail is null || !detail.ETag.Matches(etag))
                {
                    return Rollback(new ReplenishmentResult.Defect("The request read back inside the transaction does not match the saved version."));
                }

                var response = responses.ForReplenishment(detail, statusCode);
                await idempotency.CompleteAsync(scope, requestHash, response, now, token);
                return TransactionOutcome<ReplenishmentResult>.CommitWith(new ReplenishmentResult.Stored(response, Replayed: false));
            }, cancellationToken);
        }
        catch (ServiceBusyException)
        {
            return new ReplenishmentResult.Busy();
        }
    }

    /// <summary>Plain status numbers (the Application layer has no HTTP dependency).</summary>
    private static class StatusCodes
    {
        public const int Ok = 200;
        public const int Created = 201;
    }
}

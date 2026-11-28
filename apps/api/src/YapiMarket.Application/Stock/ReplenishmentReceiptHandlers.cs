using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

// ADR-049 amendment 3 (slice S3): receive a shipment, resolve its discrepancy, cancel the remainder of a request. Same transaction, idempotency and result model as the
// S2 writes (see ReplenishmentHandlers.cs).
public sealed partial class ReplenishmentHandlers
{
    private const long NoExcludedShipment = 0; // shipment ids start at 1: excludes nothing

    public Task<ReplenishmentResult> ReceiveAsync(ReceiveShipmentCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!Quantity.TryParse(command.ReceivedQuantity, out var received))
        {
            return Task.FromResult<ReplenishmentResult>(new ReplenishmentResult.Invalid(
                [new ValidationIssue("receivedQuantity", command.ReceivedQuantity is null ? ValidationIssueCodes.Required : ValidationIssueCodes.InvalidFormat,
                    "receivedQuantity must be a canonical Quantity string like \"10.000\" (0.000 is allowed).")]));
        }

        // The bound is request-shape validation: 400 must not be hidden by a lock/state 409 (the domain rule re-checks it).
        if (!received.IsWithinSingleLineBound)
        {
            return Task.FromResult<ReplenishmentResult>(new ReplenishmentResult.Invalid(
                [new ValidationIssue("receivedQuantity", ValidationIssueCodes.ExceedsMaximum,
                    $"receivedQuantity must be at most {StockLimits.MaxOpeningLineQuantity.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}.")]));
        }

        return ShipmentFlowAsync(command.Scope, RequestHash.ForReplenishmentReceive(command.ShipmentId, received), command.ShipmentId, command.IfMatch, lockRequest: true,
            new ThresholdTrigger(ReplenishmentTriggerType.Receipt, command.ShipmentId),
            async (shipment, request, variantId, now, token) =>
            {
                var fractions = await repository.UnitAllowsFractionsAsync(variantId, token);
                var decided = ReplenishmentShipmentRules.Receive(shipment.Status, shipment.Quantity, received, fractions);
                if (!decided.IsSuccess)
                {
                    return ShipmentStep.Fail(MapFailure(decided.Error));
                }

                // Only what arrived leaves TRANSIT for the shelf; a receipt of 0 posts nothing (the whole quantity is the discrepancy).
                if (!decided.Value.Received.IsZero)
                {
                    var movement = StockMovement.CreateTransferReceipt(variantId, decided.Value.Received, shipment.ShipmentId, command.UserId, now);
                    if (!movement.IsSuccess)
                    {
                        return ShipmentStep.Fail(new ReplenishmentResult.Defect($"The receipt movement could not be built ({movement.Error.Code})."));
                    }

                    var posted = await ledger.PostAsync([movement.Value], token);
                    if (posted is not LedgerPostResult.Posted)
                    {
                        return ShipmentStep.Fail(new ReplenishmentResult.Defect($"The stock ledger refused a receipt ({posted.GetType().Name}); TRANSIT should hold the shipped quantity."));
                    }
                }

                var etag = await repository.SaveReceiptAsync(shipment.ShipmentId, decided.Value, command.UserId, now, token);
                var other = await repository.HasInTransitShipmentAsync(request!.Id, shipment.ShipmentId, token);
                if (request.CompleteAfterReceipt(shipment.ShipmentId, other, command.UserId, now) is { } completed)
                {
                    await repository.SaveAsync(request, [completed], token); // flushed before the evaluator runs
                }

                return ShipmentStep.Ok(etag);
            }, cancellationToken);
    }

    public Task<ReplenishmentResult> ResolveAsync(ResolveShipmentCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var issues = new List<ValidationIssue>();
        ShipmentResolution resolution = default;
        if (command.Resolution is null)
        {
            issues.Add(new ValidationIssue("resolution", ValidationIssueCodes.Required, "resolution is required."));
        }
        else if (!ShipmentResolutions.TryParse(command.Resolution, out resolution))
        {
            issues.Add(new ValidationIssue("resolution", ValidationIssueCodes.InvalidValue, "resolution must be RETURN_TO_WAREHOUSE or WRITE_OFF (exact, upper-case)."));
        }

        if (SaleLineRules.ValidateReason(command.Reason, out var reason) is { } reasonIssue)
        {
            issues.Add(reasonIssue);
        }

        if (issues.Count > 0)
        {
            return Task.FromResult<ReplenishmentResult>(new ReplenishmentResult.Invalid(issues));
        }

        return ShipmentFlowAsync(command.Scope, RequestHash.ForReplenishmentResolve(command.ShipmentId, resolution, reason), command.ShipmentId, command.IfMatch, lockRequest: false,
            new ThresholdTrigger(ReplenishmentTriggerType.DiscrepancyResolution, command.ShipmentId),
            async (shipment, _, variantId, now, token) =>
            {
                var decided = ReplenishmentShipmentRules.Resolve(shipment.Status, reason);
                if (!decided.IsSuccess)
                {
                    return ShipmentStep.Fail(MapFailure(decided.Error));
                }

                // The whole difference is settled at once: back to the warehouse (TRANSFER_RETURN) or written off (TRANSFER_LOSS). A DISCREPANCY always has a positive difference.
                var difference = shipment.DiscrepancyQuantity ?? Quantity.Zero;
                var movement = resolution == ShipmentResolution.ReturnToWarehouse
                    ? StockMovement.CreateTransferReturn(variantId, difference, shipment.ShipmentId, command.UserId, now)
                    : StockMovement.CreateTransferLoss(variantId, difference, shipment.ShipmentId, command.UserId, now);
                if (!movement.IsSuccess)
                {
                    return ShipmentStep.Fail(new ReplenishmentResult.Defect($"The resolution movement could not be built ({movement.Error.Code})."));
                }

                var posted = await ledger.PostAsync([movement.Value], token);
                return posted is LedgerPostResult.Posted
                    ? ShipmentStep.Ok(await repository.SaveResolutionAsync(shipment.ShipmentId, resolution, decided.Value.Reason, command.UserId, now, token))
                    : ShipmentStep.Fail(new ReplenishmentResult.Defect($"The stock ledger refused a resolution ({posted.GetType().Name}); TRANSIT should hold the difference."));
            }, cancellationToken);
    }

    public Task<ReplenishmentResult> CancelRemainderAsync(CancelRemainderCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (SaleLineRules.ValidateReason(command.Reason, out var reason) is { } reasonIssue)
        {
            return Task.FromResult<ReplenishmentResult>(new ReplenishmentResult.Invalid([reasonIssue]));
        }

        return FulfilAsync(command.Scope, RequestHash.ForReplenishmentCancelRemainder(command.RequestId, reason), command.RequestId, command.IfMatch, StatusCodes.Ok,
            async (request, variantId, now, token) =>
            {
                var hasInTransit = await repository.HasInTransitShipmentAsync(request.Id, NoExcludedShipment, token); // read under W(v): no torn read
                var cancelled = request.CancelRemainder(command.UserId, reason, hasInTransit, now);
                if (!cancelled.IsSuccess)
                {
                    return FulfilStep.Fail(MapFailure(cancelled.Error));
                }

                if (!cancelled.Value.Release.IsZero && !await ledger.ReleaseAsync(variantId, cancelled.Value.Release, token))
                {
                    return FulfilStep.Fail(new ReplenishmentResult.Defect("The ledger refused to release a reservation: the warehouse reserved quantity is lower than the request holds."));
                }

                return FulfilStep.Ok(cancelled.Value.Events);
            }, cancellationToken, new ThresholdTrigger(ReplenishmentTriggerType.RemainderCancel, command.RequestId));
    }

    /// <summary>What a shipment step decided: a failure (rolls back) or the new ETag of the shipment row it saved.</summary>
    private readonly record struct ShipmentStep(ReplenishmentResult? Failure, EntityTag? ETag)
    {
        public static ShipmentStep Fail(ReplenishmentResult failure) => new(failure, null);

        public static ShipmentStep Ok(EntityTag etag) => new(null, etag);
    }

    /// <summary>
    /// The shared S3 flow of receive and resolve (ADR-049 amendment 3): lock-free 404 / 428; idempotency (replay, key reused, busy); request and variant ids unlocked; W(v); V(v);
    /// the request row (receive only); the shipment row with <c>If-Match</c> compared under its lock (STALE_VERSION); the step (state checks, ledger, saves); the evaluator AFTER
    /// the rows are flushed; read back; stored response; idempotency complete; COMMIT. Anything else rolls back.
    /// </summary>
    private async Task<ReplenishmentResult> ShipmentFlowAsync(
        IdempotencyScope scope, string requestHash, long shipmentId, EntityTag? ifMatch, bool lockRequest, ThresholdTrigger trigger,
        Func<ShipmentRecord, ReplenishmentRequest?, int, DateTimeOffset, CancellationToken, Task<ShipmentStep>> step,
        CancellationToken cancellationToken)
    {
        try
        {
            return await runner.ExecuteAsync(async token =>
            {
                if (ifMatch is not { } match)
                {
                    return Rollback(await repository.ShipmentExistsAsync(shipmentId, token) ? new ReplenishmentResult.PreconditionRequired() : new ReplenishmentResult.NotFound());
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

                if (await repository.GetShipmentKeysAsync(shipmentId, token) is not { } keys)
                {
                    return Rollback(new ReplenishmentResult.NotFound());
                }

                await repository.LockWarehouseBalanceAsync(keys.VariantId, token); // rule G: W(v) first, then V(v), then the request row, then the shipment row
                await repository.LockVariantAsync(keys.VariantId, token);
                VersionedReplenishmentRequest? request = null;
                if (lockRequest && (request = await repository.GetForUpdateAsync(keys.RequestId, token)) is null)
                {
                    return Rollback(new ReplenishmentResult.Defect("The request of a shipment does not exist."));
                }

                if (await repository.GetShipmentForUpdateAsync(shipmentId, token) is not { } shipment)
                {
                    return Rollback(new ReplenishmentResult.NotFound());
                }

                if (!match.Matches(shipment.ETag))
                {
                    return Rollback(new ReplenishmentResult.Stale()); // compared under the row lock, never against a snapshot
                }

                var now = clock.GetUtcNow();
                var decided = await step(shipment, request?.Request, keys.VariantId, now, token);
                if (decided.Failure is { } failure)
                {
                    return Rollback(failure);
                }

                await thresholds.EvaluateAsync([keys.VariantId], trigger, token);
                var detail = await reads.GetShipmentAsync(shipmentId, token);
                if (detail is null || !detail.ETag.Matches(decided.ETag!.Value))
                {
                    return Rollback(new ReplenishmentResult.Defect("The shipment read back inside the transaction does not match the saved version."));
                }

                var response = responses.ForReplenishmentShipment(detail, StatusCodes.Ok);
                await idempotency.CompleteAsync(scope, requestHash, response, now, token);
                return TransactionOutcome<ReplenishmentResult>.CommitWith(new ReplenishmentResult.Stored(response, Replayed: false));
            }, cancellationToken);
        }
        catch (ServiceBusyException)
        {
            return new ReplenishmentResult.Busy();
        }
    }
}

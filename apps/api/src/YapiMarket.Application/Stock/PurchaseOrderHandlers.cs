using System.Globalization;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

/// <summary>One line as sent by the client; the raw wire strings (null when missing or null). <paramref name="ProcurementRequestId"/> 0 = missing or not a number.</summary>
public sealed record PurchaseOrderLineRequest(long ProcurementRequestId, string? Quantity, string? Version);

/// <summary><paramref name="SupplierId"/> null = missing, 0 = not a positive integer.</summary>
public sealed record CreatePurchaseOrderCommand(Guid UserId, string IdempotencyKey, int? SupplierId, IReadOnlyList<PurchaseOrderLineRequest>? Lines)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.CreatePurchaseOrder, IdempotencyKey);
}

/// <summary><paramref name="IfMatch"/> null = header missing (428 after the 404 check). <paramref name="Reason"/> is the raw wire value.</summary>
public sealed record ClosePurchaseOrderCommand(Guid UserId, long PurchaseOrderId, EntityTag? IfMatch, string IdempotencyKey, string? Reason)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.ClosePurchaseOrder, IdempotencyKey);
}

/// <summary>Raw wire values of <c>setPurchaseOrderShipment</c>; <paramref name="ExpectedDeliveryDate"/> null = clear (missing or JSON null).</summary>
public sealed record SetPurchaseOrderShipmentCommand(Guid UserId, long PurchaseOrderId, EntityTag? IfMatch, string? ShipmentStatus, string? ExpectedDeliveryDate);

/// <summary>A validated line of <c>createPurchaseOrder</c>.</summary>
public sealed record PurchaseOrderLineInput(long ProcurementRequestId, Quantity Quantity, EntityTag Version);

/// <summary>
/// The two purchase order writes of slice S3 (ADR-050, contract 0.5.14): approve = create an order from pending procurement requests, and close an order. Results reuse
/// <see cref="ProcurementResult"/>. Each runs in ONE <see cref="ITransactionRunner"/> call (the delegate may re-run, so it captures only immutable values).
/// <para>
/// <b>Create</b> (lock order of ADR-050, rule G): idempotency applock; request VariantIds read WITHOUT a lock (immutable); W(v) ascending; V(v) ascending; request rows by variant ascending
/// (<c>If-Match</c> semantics: the line <c>version</c> compared under the row lock, STALE_VERSION); state, quantity re-validation against the committed unit, supplier (row lock, then mapping
/// row lock: catalog rows last); the order header, the lines, the converted requests and their events; read back; stored response (201). The evaluator is NOT run (P11): a variant that
/// is still short gets its next request at the next stock event.
/// </para>
/// <para>
/// <b>Close</b> (P12): lock-free 404 / 428; the order header row (the document, first); idempotency applock; line VariantIds unlocked; W(v) ascending; V(v) ascending (BEFORE the lines);
/// <c>If-Match</c> under the header lock; state; the lines; <c>Closed = Ordered - Received</c> on every line; CANCELLED if nothing was received, else CLOSED_SHORT; the evaluator with trigger
/// PO_CLOSE AFTER the rows are flushed (Incoming fell); read back; stored response (200). A PO header is never locked after a W(v).
/// </para>
/// </summary>
public sealed class PurchaseOrderHandlers(
    ITransactionRunner runner,
    IPurchaseOrderRepository orders,
    IProcurementRepository requests,
    IPurchaseOrderReadQueries reads,
    IIdempotencyStore idempotency,
    IStoredResponseFactory responses,
    IStockThresholdEvaluator thresholds,
    TimeProvider clock)
{
    private static TransactionOutcome<ProcurementResult> Rollback(ProcurementResult result) => TransactionOutcome<ProcurementResult>.RollbackWith(result);

    private static class StatusCodes
    {
        public const int Ok = 200;
        public const int Created = 201;
    }

    /// <summary>Request-shape validation with the contract keys (<c>supplierId</c>, <c>lines</c>, <c>lines[i].procurementRequestId|quantity|version</c>, zero-based). Pure.</summary>
    public static (IReadOnlyList<ValidationIssue> Issues, IReadOnlyList<PurchaseOrderLineInput> Lines) Validate(CreatePurchaseOrderCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var issues = new List<ValidationIssue>();
        if (command.SupplierId is null)
        {
            issues.Add(new("supplierId", ValidationIssueCodes.Required, "supplierId is required."));
        }
        else if (command.SupplierId < 1)
        {
            issues.Add(new("supplierId", ValidationIssueCodes.OutOfRange, "supplierId must be a positive integer."));
        }

        if (command.Lines is null)
        {
            issues.Add(new(OpeningBalancePaths.Lines, ValidationIssueCodes.Required, "lines is required."));
            return (issues, []);
        }

        if (SaleLineRules.ValidateCount(command.Lines.Count) is { } countIssue)
        {
            issues.Add(countIssue);
            return (issues, []);
        }

        var typed = new List<PurchaseOrderLineInput>(command.Lines.Count);
        var seen = new HashSet<long>();
        for (var i = 0; i < command.Lines.Count; i++)
        {
            var line = command.Lines[i];
            if (line is null)
            {
                issues.Add(new(OpeningBalancePaths.Item(i), ValidationIssueCodes.Required, "A line must be an object."));
                continue;
            }

            var idPath = LinePath(i, "procurementRequestId");
            var idOk = line.ProcurementRequestId is >= 1 and <= StockLimits.MaxDocumentId;
            if (!idOk)
            {
                issues.Add(new(idPath, ValidationIssueCodes.OutOfRange, "procurementRequestId must be a positive integer (1 to 9007199254740991)."));
            }
            else if (!seen.Add(line.ProcurementRequestId))
            {
                issues.Add(new(idPath, ValidationIssueCodes.Duplicate, "The same procurement request appears more than once."));
                idOk = false;
            }

            var quantityOk = false;
            Quantity quantity = default;
            if (line.Quantity is null)
            {
                issues.Add(new(OpeningBalancePaths.Quantity(i), ValidationIssueCodes.Required, "quantity is required."));
            }
            else if (!Quantity.TryParse(line.Quantity, out quantity))
            {
                issues.Add(new(OpeningBalancePaths.Quantity(i), ValidationIssueCodes.InvalidFormat,
                    "quantity must be a canonical quantity string with exactly three decimals, for example \"2.000\"."));
            }
            else
            {
                quantityOk = SaleLineRules.ValidateQuantity(i, quantity, issues);
            }

            var versionOk = false;
            EntityTag version = default;
            if (line.Version is null)
            {
                issues.Add(new(LinePath(i, "version"), ValidationIssueCodes.Required, "version is required (the ETag of the procurement request)."));
            }
            else if (!EntityTag.TryParse(line.Version, out version))
            {
                issues.Add(new(LinePath(i, "version"), ValidationIssueCodes.InvalidFormat, "version must be the quoted ETag of the procurement request, unchanged."));
            }
            else
            {
                versionOk = true;
            }

            if (idOk && quantityOk && versionOk)
            {
                typed.Add(new PurchaseOrderLineInput(line.ProcurementRequestId, quantity, version));
            }
        }

        return (issues, issues.Count == 0 ? typed : []);
    }

    private static string LinePath(int index, string member) => string.Create(CultureInfo.InvariantCulture, $"lines[{index}].{member}");

    public async Task<ProcurementResult> CreateAsync(CreatePurchaseOrderCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var (issues, lines) = Validate(command);
        if (issues.Count > 0)
        {
            return new ProcurementResult.Invalid(issues);
        }

        var supplierId = command.SupplierId!.Value;
        var scope = command.Scope;
        var requestHash = RequestHash.ForPurchaseOrderCreate(supplierId, lines);
        try
        {
            return await runner.ExecuteAsync(async token =>
            {
                switch (await idempotency.BeginAsync(scope, requestHash, token))
                {
                    case IdempotencyBeginResult.Replay replay:
                        return Rollback(new ProcurementResult.Stored(replay.Response, Replayed: true)); // a replay writes nothing
                    case IdempotencyBeginResult.KeyReused:
                        return Rollback(new ProcurementResult.KeyReused());
                    case IdempotencyBeginResult.Busy:
                        return Rollback(new ProcurementResult.Busy());
                }

                // The VariantId of a request is immutable: read it WITHOUT a lock, then take the gates in ascending variant order (rule G).
                var variantOf = await orders.GetRequestVariantIdsAsync(lines.Select(l => l.ProcurementRequestId).ToArray(), token);
                var problems = new List<ValidationIssue>();
                var variants = new HashSet<int>();
                for (var i = 0; i < lines.Count; i++)
                {
                    if (!variantOf.TryGetValue(lines[i].ProcurementRequestId, out var variantId))
                    {
                        problems.Add(new(LinePath(i, "procurementRequestId"), ValidationIssueCodes.UnknownRequest, "The procurement request does not exist."));
                    }
                    else if (!variants.Add(variantId))
                    {
                        problems.Add(new(LinePath(i, "procurementRequestId"), ValidationIssueCodes.Duplicate, "Another line is already for the same variant (one line per variant)."));
                    }
                }

                if (problems.Count > 0)
                {
                    return Rollback(new ProcurementResult.Invalid(problems));
                }

                var ordered = lines.Select(l => (Line: l, VariantId: variantOf[l.ProcurementRequestId])).OrderBy(x => x.VariantId).ToArray();
                foreach (var x in ordered)
                {
                    await orders.LockWarehouseBalanceAsync(x.VariantId, token);
                }

                foreach (var x in ordered)
                {
                    await orders.LockVariantAsync(x.VariantId, token);
                }

                var records = new List<ProcurementRecord>(ordered.Length);
                foreach (var x in ordered)
                {
                    if (await requests.GetForUpdateAsync(x.Line.ProcurementRequestId, token) is not { } record || record.VariantId != x.VariantId)
                    {
                        return Rollback(new ProcurementResult.Defect($"Procurement request {x.Line.ProcurementRequestId} disappeared or changed variant."));
                    }

                    records.Add(record);
                }

                // First failing check wins, in the contract order: STALE_VERSION, INVALID_STATE_TRANSITION, VARIANT_INACTIVE, FRACTION_NOT_ALLOWED, SUPPLIER_NOT_MAPPED (every line), SUPPLIER_INACTIVE (every line).
                for (var i = 0; i < ordered.Length; i++)
                {
                    if (!ordered[i].Line.Version.Matches(records[i].ETag))
                    {
                        return Rollback(new ProcurementResult.Stale()); // compared under the row lock, never against a snapshot
                    }
                }

                foreach (var record in records)
                {
                    if (ProcurementRules.RequirePending(record.Status) is { IsSuccess: false } state)
                    {
                        return Rollback(new ProcurementResult.InvalidState(state.Error.Message));
                    }
                }

                // ADR-019: an inactive variant takes no NEW order line (first by ascending variant id; open requests of it stay for review).
                foreach (var x in ordered)
                {
                    if (!await orders.IsVariantActiveAsync(x.VariantId, token))
                    {
                        return Rollback(new ProcurementResult.VariantInactive(x.VariantId));
                    }
                }

                for (var i = 0; i < ordered.Length; i++)
                {
                    // The committed unit rule (a unit change needs W(v), so it cannot change under us).
                    if (ProcurementRules.CheckQuantity(ordered[i].Line.Quantity, await requests.UnitAllowsFractionsAsync(ordered[i].VariantId, token)) is { IsSuccess: false })
                    {
                        return Rollback(new ProcurementResult.FractionNotAllowed());
                    }
                }

                // NOT_MAPPED on ANY line beats INACTIVE on an earlier one (contract order); every line is checked under its variant lock.
                var inactive = false;
                foreach (var x in ordered)
                {
                    switch (await requests.CheckSupplierAsync(x.VariantId, supplierId, token))
                    {
                        case SupplierCheck.NotMapped:
                            return Rollback(new ProcurementResult.SupplierNotMapped());
                        case SupplierCheck.Inactive:
                            inactive = true;
                            break;
                    }
                }

                if (inactive)
                {
                    return Rollback(new ProcurementResult.SupplierInactive());
                }

                var now = clock.GetUtcNow();
                var (orderId, orderTag) = await orders.AddAsync(supplierId, command.UserId, now, token);
                foreach (var x in ordered)
                {
                    await requests.SaveConvertedAsync(x.Line.ProcurementRequestId, supplierId, x.Line.Quantity, orderId, command.UserId, now, token);
                }

                await orders.AddLinesAsync(orderId, ordered.Select(x => new NewPurchaseOrderLine(x.VariantId, x.Line.ProcurementRequestId, x.Line.Quantity)).ToArray(), token);

                var detail = await reads.GetAsync(orderId, token);
                if (detail is null || !detail.ETag.Matches(orderTag))
                {
                    return Rollback(new ProcurementResult.Defect("The purchase order read back inside the transaction does not match the saved version."));
                }

                var response = responses.ForPurchaseOrder(detail, StatusCodes.Created);
                await idempotency.CompleteAsync(scope, requestHash, response, now, token);
                return TransactionOutcome<ProcurementResult>.CommitWith(new ProcurementResult.Stored(response, Replayed: false));
            }, cancellationToken);
        }
        catch (ServiceBusyException)
        {
            return new ProcurementResult.Busy();
        }
    }

    /// <summary>
    /// Request-shape validation of the shipment edit (keys <c>shipmentStatus</c>, <c>expectedDeliveryDate</c>). The date is <c>yyyy-MM-dd</c> and must lie within one year of the
    /// store day (past allowed for a late order). Pure.
    /// </summary>
    public static (IReadOnlyList<ValidationIssue> Issues, DateOnly? Date) ValidateShipment(SetPurchaseOrderShipmentCommand command, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(command);
        var issues = new List<ValidationIssue>();
        if (command.ShipmentStatus is null)
        {
            issues.Add(new("shipmentStatus", ValidationIssueCodes.Required, "shipmentStatus is required."));
        }
        else if (!PurchaseOrderShipmentStatuses.All.Contains(command.ShipmentStatus))
        {
            issues.Add(new("shipmentStatus", ValidationIssueCodes.InvalidFormat, "shipmentStatus must be AWAITING_SHIPMENT or IN_TRANSIT."));
        }

        DateOnly? date = null;
        if (command.ExpectedDeliveryDate is { } raw)
        {
            if (!DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                issues.Add(new("expectedDeliveryDate", ValidationIssueCodes.InvalidFormat, "expectedDeliveryDate must be a calendar date like \"2026-12-01\", or null."));
            }
            else if (parsed < today.AddYears(-1) || parsed > today.AddYears(1))
            {
                issues.Add(new("expectedDeliveryDate", ValidationIssueCodes.OutOfRange, "expectedDeliveryDate must be within one year of today."));
            }
            else
            {
                date = parsed;
            }
        }

        return (issues, date);
    }

    /// <summary>Shipment edit (ADR-050 S5a): header lock first (as close), If-Match under it, state, save, read back. No stock effect, no idempotency key (a repeat is a plain overwrite).</summary>
    public async Task<ProcurementResult> SetShipmentAsync(SetPurchaseOrderShipmentCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var today = StoreDay.Of(clock.GetUtcNow()).Date;
        var (issues, date) = ValidateShipment(command, today);
        if (issues.Count > 0)
        {
            return new ProcurementResult.Invalid(issues);
        }

        try
        {
            return await runner.ExecuteAsync(async token =>
            {
                if (command.IfMatch is not { } match)
                {
                    return Rollback(await orders.ExistsAsync(command.PurchaseOrderId, token) ? new ProcurementResult.PreconditionRequired() : new ProcurementResult.NotFound());
                }

                if (await orders.GetForUpdateAsync(command.PurchaseOrderId, token) is not { } order)
                {
                    return Rollback(new ProcurementResult.NotFound());
                }

                if (!match.Matches(order.ETag))
                {
                    return Rollback(new ProcurementResult.Stale());
                }

                if (PurchaseOrderRules.RequireShipmentEditable(order.Status) is { IsSuccess: false } state)
                {
                    return Rollback(new ProcurementResult.InvalidState(state.Error.Message));
                }

                var etag = await orders.SaveShipmentAsync(command.PurchaseOrderId, command.ShipmentStatus!, date, token);
                var detail = await reads.GetAsync(command.PurchaseOrderId, token);
                if (detail is null || !detail.ETag.Matches(etag))
                {
                    return Rollback(new ProcurementResult.Defect("The purchase order read back inside the transaction does not match the saved version."));
                }

                return TransactionOutcome<ProcurementResult>.CommitWith(new ProcurementResult.Stored(responses.ForPurchaseOrder(detail, StatusCodes.Ok), Replayed: false));
            }, cancellationToken);
        }
        catch (ServiceBusyException)
        {
            return new ProcurementResult.Busy();
        }
    }

    public async Task<ProcurementResult> CloseAsync(ClosePurchaseOrderCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (SaleLineRules.ValidateReason(command.Reason, out var reason) is { } reasonIssue)
        {
            return new ProcurementResult.Invalid([reasonIssue]);
        }

        var scope = command.Scope;
        var requestHash = RequestHash.ForPurchaseOrderClose(command.PurchaseOrderId, reason);
        try
        {
            return await runner.ExecuteAsync(async token =>
            {
                // 404, then 428, both without a lock (ADR-045 M1).
                if (command.IfMatch is not { } match)
                {
                    return Rollback(await orders.ExistsAsync(command.PurchaseOrderId, token) ? new ProcurementResult.PreconditionRequired() : new ProcurementResult.NotFound());
                }

                // The document row first, before the applock and before any W(v): a PO header is never locked after a gate.
                if (await orders.GetForUpdateAsync(command.PurchaseOrderId, token) is not { } order)
                {
                    return Rollback(new ProcurementResult.NotFound());
                }

                switch (await idempotency.BeginAsync(scope, requestHash, token))
                {
                    case IdempotencyBeginResult.Replay replay:
                        return Rollback(new ProcurementResult.Stored(replay.Response, Replayed: true)); // a replay writes nothing, whatever the ETag is now
                    case IdempotencyBeginResult.KeyReused:
                        return Rollback(new ProcurementResult.KeyReused());
                    case IdempotencyBeginResult.Busy:
                        return Rollback(new ProcurementResult.Busy());
                }

                var variantIds = await orders.GetLineVariantIdsAsync(command.PurchaseOrderId, token); // immutable: read without a lock
                foreach (var variantId in variantIds)
                {
                    await orders.LockWarehouseBalanceAsync(variantId, token);
                }

                foreach (var variantId in variantIds)
                {
                    await orders.LockVariantAsync(variantId, token); // V(v) before the lines (carry-over of the S2 review)
                }

                if (!match.Matches(order.ETag))
                {
                    return Rollback(new ProcurementResult.Stale()); // compared under the header lock, never against a snapshot
                }

                if (PurchaseOrderRules.RequireOpen(order.Status) is { IsSuccess: false } state)
                {
                    return Rollback(new ProcurementResult.InvalidState(state.Error.Message));
                }

                var lines = await orders.GetLinesForUpdateAsync(command.PurchaseOrderId, token);
                var received = Quantity.Zero;
                foreach (var line in lines)
                {
                    received += line.Received;
                }

                var now = clock.GetUtcNow();
                var etag = await orders.SaveClosedAsync(command.PurchaseOrderId, PurchaseOrderRules.ClosedStatus(received), reason, command.UserId, now, token);

                // Incoming fell: the warehouse rule may now create a request (after the rows are flushed, W(v) of every variant held).
                await thresholds.EvaluateAsync(variantIds, new ThresholdTrigger(ReplenishmentTriggerType.PoClose, command.PurchaseOrderId), token);

                var detail = await reads.GetAsync(command.PurchaseOrderId, token);
                if (detail is null || !detail.ETag.Matches(etag))
                {
                    return Rollback(new ProcurementResult.Defect("The purchase order read back inside the transaction does not match the saved version."));
                }

                var response = responses.ForPurchaseOrder(detail, StatusCodes.Ok);
                await idempotency.CompleteAsync(scope, requestHash, response, now, token);
                return TransactionOutcome<ProcurementResult>.CommitWith(new ProcurementResult.Stored(response, Replayed: false));
            }, cancellationToken);
        }
        catch (ServiceBusyException)
        {
            return new ProcurementResult.Busy();
        }
    }
}

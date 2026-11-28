using System.Globalization;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

/// <summary>One receipt line as sent by the client; the raw wire strings. <paramref name="LineId"/> null = missing, 0 = not a number.</summary>
public sealed record GoodsReceiptLineRequest(long? LineId, string? AcceptedQuantity, string? RejectedQuantity, string? RejectReason);

/// <summary><paramref name="IfMatch"/> null = header missing (428 after the 404 check). <paramref name="Note"/> is the raw wire value.</summary>
public sealed record ConfirmGoodsReceiptCommand(
    Guid UserId, long PurchaseOrderId, EntityTag? IfMatch, string IdempotencyKey, string? Note, IReadOnlyList<GoodsReceiptLineRequest>? Lines)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.CreateGoodsReceipt, IdempotencyKey);
}

/// <summary>A validated line of <c>createGoodsReceipt</c>: accepted + rejected &gt; 0; <paramref name="RejectReason"/> (trimmed) exactly when rejected &gt; 0.</summary>
public sealed record GoodsReceiptLineInput(long LineId, Quantity Accepted, Quantity Rejected, string? RejectReason);

public sealed record NewGoodsReceiptLine(long PurchaseOrderLineId, Quantity Accepted, Quantity Rejected, string? RejectReason);

/// <summary>The stored receipt: its id and the id of every receipt line by purchase order line id (the PURCHASE_RECEIPT movement references them).</summary>
public sealed record StoredGoodsReceipt(long GoodsReceiptId, IReadOnlyDictionary<long, long> ReceiptLineIdByOrderLineId);

/// <summary>Write-side store of goods receipts (ADR-050 S4), implemented next to the purchase order store. All methods run inside the caller's transaction.</summary>
public interface IGoodsReceiptRepository
{
    /// <summary>The committed unit rule of the variant (read under W(v) and V(v)).</summary>
    Task<bool> UnitAllowsFractionsAsync(int variantId, CancellationToken cancellationToken = default);

    /// <summary>Inserts the receipt header and its lines (flushes); the receipt tables are append-only.</summary>
    Task<StoredGoodsReceipt> AddAsync(
        long purchaseOrderId, Guid actorUserId, string? note, DateTimeOffset at, IReadOnlyList<NewGoodsReceiptLine> lines, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds the accepted quantity to <c>ReceivedQuantity</c> of the lines (loaded with <c>GetLinesForUpdateAsync</c>) and stores the new status. The header is ALWAYS updated, even
    /// when the status does not change, so its ETag changes (D1). COMPLETED also stores ClosedAt and ClosedBy. Flushes; returns the new header ETag.
    /// </summary>
    Task<EntityTag> SaveReceivedAsync(
        long purchaseOrderId, IReadOnlyDictionary<long, Quantity> acceptedByLineId, PurchaseOrderStatus status, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default);
}

/// <summary>
/// The goods receipt of slice S4 (ADR-050 S4 amendment, contract 0.5.15): ONE confirm POST = one receipt of several lines. Results reuse <see cref="ProcurementResult"/>. Runs in ONE
/// <see cref="ITransactionRunner"/> call (the delegate may re-run, so it captures only immutable values).
/// <para>
/// Flow (lock order as for close): lock-free 404 / 428; the order header row (the document, FIRST); idempotency applock; line VariantIds unlocked; W(v) ascending; V(v) ascending;
/// <c>If-Match</c> under the header lock (STALE_VERSION, D1: two clerks cannot book one delivery twice); state; the lines; first failing check in the contract order: unknown line (400),
/// FRACTION_NOT_ALLOWED, QUANTITY_EXCEEDS_ORDERED (<c>accepted + rejected &lt;= open</c>, a rejected quantity stays open, D3); then the receipt rows, ONE ledger post of the
/// PURCHASE_RECEIPT movements (SUPPLIER to WAREHOUSE, accepted &gt; 0 only), the line and header update (always), the evaluator with trigger GOODS_RECEIPT AFTER the rows are
/// flushed, read back, stored response (201). Rejected goods never enter stock. An inactive variant can still be received (ADR-019).
/// </para>
/// </summary>
public sealed class GoodsReceiptHandlers(
    ITransactionRunner runner,
    IPurchaseOrderRepository orders,
    IGoodsReceiptRepository receipts,
    IPurchaseOrderReadQueries reads,
    IStockLedger ledger,
    IIdempotencyStore idempotency,
    IStoredResponseFactory responses,
    IStockThresholdEvaluator thresholds,
    TimeProvider clock)
{
    private const int Created = 201;

    private static TransactionOutcome<ProcurementResult> Rollback(ProcurementResult result) => TransactionOutcome<ProcurementResult>.RollbackWith(result);

    private static string LinePath(int index, string member) => string.Create(CultureInfo.InvariantCulture, $"lines[{index}].{member}");

    /// <summary>Request-shape validation with the contract keys (<c>note</c>, <c>lines</c>, <c>lines[i].lineId|acceptedQuantity|rejectedQuantity|rejectReason</c>, zero-based). Pure.</summary>
    public static (IReadOnlyList<ValidationIssue> Issues, string? Note, IReadOnlyList<GoodsReceiptLineInput> Lines) Validate(ConfirmGoodsReceiptCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var issues = new List<ValidationIssue>();
        string? note = null;
        if (command.Note is not null)
        {
            note = command.Note.Trim();
            if (note.Length == 0)
            {
                issues.Add(new("note", ValidationIssueCodes.InvalidValue, "note must not be empty or blank when it is sent."));
            }
            else if (note.Length > StockLimits.MaxCancelReasonLength)
            {
                issues.Add(new("note", ValidationIssueCodes.ExceedsMaximum, $"note must be at most {StockLimits.MaxCancelReasonLength} characters."));
            }
        }

        if (command.Lines is null)
        {
            issues.Add(new(OpeningBalancePaths.Lines, ValidationIssueCodes.Required, "lines is required."));
            return (issues, note, []);
        }

        if (SaleLineRules.ValidateCount(command.Lines.Count) is { } countIssue)
        {
            issues.Add(countIssue);
            return (issues, note, []);
        }

        var typed = new List<GoodsReceiptLineInput>(command.Lines.Count);
        var seen = new HashSet<long>();
        for (var i = 0; i < command.Lines.Count; i++)
        {
            var line = command.Lines[i];
            if (line is null)
            {
                issues.Add(new(OpeningBalancePaths.Item(i), ValidationIssueCodes.Required, "A line must be an object."));
                continue;
            }

            var before = issues.Count;
            if (line.LineId is null)
            {
                issues.Add(new(LinePath(i, "lineId"), ValidationIssueCodes.Required, "lineId is required."));
            }
            else if (line.LineId is < 1 or > StockLimits.MaxDocumentId)
            {
                issues.Add(new(LinePath(i, "lineId"), ValidationIssueCodes.OutOfRange, "lineId must be a positive integer (1 to 9007199254740991)."));
            }
            else if (!seen.Add(line.LineId.Value))
            {
                issues.Add(new(LinePath(i, "lineId"), ValidationIssueCodes.Duplicate, "The same order line appears more than once."));
            }

            var accepted = ParseQuantity(line.AcceptedQuantity, LinePath(i, "acceptedQuantity"), issues);
            var rejected = ParseQuantity(line.RejectedQuantity, LinePath(i, "rejectedQuantity"), issues);
            string? reason = null;
            if (accepted is { } a && rejected is { } r)
            {
                if (a.IsZero && r.IsZero)
                {
                    issues.Add(new(LinePath(i, "acceptedQuantity"), ValidationIssueCodes.NotPositive, "acceptedQuantity plus rejectedQuantity must be greater than 0.000."));
                }

                var trimmed = line.RejectReason?.Trim();
                if (r.IsPositive)
                {
                    if (string.IsNullOrEmpty(trimmed))
                    {
                        issues.Add(new(LinePath(i, "rejectReason"), ValidationIssueCodes.Required, "rejectReason is required when rejectedQuantity is greater than 0.000."));
                    }
                    else if (trimmed.Length > StockLimits.MaxCancelReasonLength)
                    {
                        issues.Add(new(LinePath(i, "rejectReason"), ValidationIssueCodes.ExceedsMaximum, $"rejectReason must be at most {StockLimits.MaxCancelReasonLength} characters."));
                    }
                    else
                    {
                        reason = trimmed;
                    }
                }
                else if (line.RejectReason is not null)
                {
                    issues.Add(new(LinePath(i, "rejectReason"), ValidationIssueCodes.InvalidValue, "rejectReason is only allowed when rejectedQuantity is greater than 0.000."));
                }
            }

            if (issues.Count == before)
            {
                typed.Add(new GoodsReceiptLineInput(line.LineId!.Value, accepted!.Value, rejected!.Value, reason));
            }
        }

        return (issues, note, issues.Count == 0 ? typed : []);
    }

    /// <summary>Canonical, at most the single-line bound; zero is allowed (the pair rule is checked by the caller).</summary>
    private static Quantity? ParseQuantity(string? raw, string path, List<ValidationIssue> issues)
    {
        if (raw is null)
        {
            issues.Add(new(path, ValidationIssueCodes.Required, $"{path[(path.LastIndexOf('.') + 1)..]} is required."));
            return null;
        }

        if (!Quantity.TryParse(raw, out var quantity))
        {
            issues.Add(new(path, ValidationIssueCodes.InvalidFormat, "The quantity must be a canonical quantity string with exactly three decimals, for example \"2.000\" (0.000 is allowed)."));
            return null;
        }

        if (!quantity.IsWithinSingleLineBound)
        {
            issues.Add(new(path, ValidationIssueCodes.ExceedsMaximum, "The quantity must be at most 999999999.999."));
            return null;
        }

        return quantity;
    }

    public async Task<ProcurementResult> ConfirmAsync(ConfirmGoodsReceiptCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var (issues, note, lines) = Validate(command);
        if (issues.Count > 0)
        {
            return new ProcurementResult.Invalid(issues);
        }

        var scope = command.Scope;
        var requestHash = RequestHash.ForGoodsReceipt(command.PurchaseOrderId, note, lines);
        var sorted = lines.OrderBy(l => l.LineId).ToArray();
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

                var variantIds = await orders.GetLineVariantIdsAsync(command.PurchaseOrderId, token); // immutable: read without a lock, ascending
                foreach (var variantId in variantIds)
                {
                    await orders.LockWarehouseBalanceAsync(variantId, token);
                }

                foreach (var variantId in variantIds)
                {
                    await orders.LockVariantAsync(variantId, token);
                }

                if (!match.Matches(order.ETag))
                {
                    return Rollback(new ProcurementResult.Stale()); // compared under the header lock, never against a snapshot
                }

                if (PurchaseOrderRules.RequireReceivable(order.Status) is { IsSuccess: false } state)
                {
                    return Rollback(new ProcurementResult.InvalidState(state.Error.Message));
                }

                var orderLines = (await orders.GetLinesForUpdateAsync(command.PurchaseOrderId, token)).ToDictionary(l => l.LineId);
                var unknown = lines.Select((l, i) => (l, i)).Where(x => !orderLines.ContainsKey(x.l.LineId))
                    .Select(x => new ValidationIssue(LinePath(x.i, "lineId"), ValidationIssueCodes.UnknownLine, "The line does not belong to this purchase order.")).ToList();
                if (unknown.Count > 0)
                {
                    return Rollback(new ProcurementResult.Invalid(unknown));
                }

                // The committed unit rule (a unit change needs W(v), so it cannot change under us): every line first, then the quantities.
                var fractions = new Dictionary<int, bool>();
                foreach (var line in sorted)
                {
                    var variantId = orderLines[line.LineId].VariantId;
                    if (!fractions.TryGetValue(variantId, out var allows))
                    {
                        fractions[variantId] = allows = await receipts.UnitAllowsFractionsAsync(variantId, token);
                    }

                    if (!allows && !(line.Accepted.IsIntegral && line.Rejected.IsIntegral))
                    {
                        return Rollback(new ProcurementResult.FractionNotAllowed());
                    }
                }

                foreach (var line in sorted)
                {
                    if (line.Accepted + line.Rejected > orderLines[line.LineId].Open)
                    {
                        return Rollback(new ProcurementResult.QuantityExceedsOrdered()); // nothing is written yet
                    }
                }

                var now = clock.GetUtcNow();
                var stored = await receipts.AddAsync(
                    command.PurchaseOrderId, command.UserId, note, now, sorted.Select(l => new NewGoodsReceiptLine(l.LineId, l.Accepted, l.Rejected, l.RejectReason)).ToArray(), token);

                var movements = new List<StockMovement>();
                foreach (var line in sorted.Where(l => l.Accepted.IsPositive))
                {
                    var movement = StockMovement.CreatePurchaseReceipt(
                        orderLines[line.LineId].VariantId, line.Accepted, stored.GoodsReceiptId, stored.ReceiptLineIdByOrderLineId[line.LineId], command.UserId, now);
                    if (!movement.IsSuccess)
                    {
                        return Rollback(new ProcurementResult.Defect($"The receipt movement could not be built ({movement.Error.Code})."));
                    }

                    movements.Add(movement.Value);
                }

                if (movements.Count > 0 && await ledger.PostAsync(movements, token) is not LedgerPostResult.Posted)
                {
                    return Rollback(new ProcurementResult.Defect("The stock ledger refused a purchase receipt."));
                }

                var accepted = sorted.Where(l => l.Accepted.IsPositive).ToDictionary(l => l.LineId, l => l.Accepted);
                var open = Quantity.Zero;
                var received = Quantity.Zero;
                foreach (var l in orderLines.Values)
                {
                    var got = accepted.TryGetValue(l.LineId, out var a) ? a : Quantity.Zero;
                    open += l.Open - got; // a rejected quantity stays open (D3)
                    received += l.Received + got;
                }

                var etag = await receipts.SaveReceivedAsync(command.PurchaseOrderId, accepted, PurchaseOrderRules.ReceivedStatus(order.Status, open, received), command.UserId, now, token);

                // Warehouse stock rose and Incoming fell: the warehouse rule may now act (after the rows are flushed, W(v) of every variant held).
                if (accepted.Count > 0)
                {
                    await thresholds.EvaluateAsync(accepted.Keys.Select(id => orderLines[id].VariantId).Distinct().Order().ToArray(),
                        new ThresholdTrigger(ReplenishmentTriggerType.GoodsReceipt, stored.GoodsReceiptId), token);
                }

                var detail = await reads.GetAsync(command.PurchaseOrderId, token);
                if (detail is null || !detail.ETag.Matches(etag))
                {
                    return Rollback(new ProcurementResult.Defect("The purchase order read back inside the transaction does not match the saved version."));
                }

                var response = responses.ForPurchaseOrder(detail, Created);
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

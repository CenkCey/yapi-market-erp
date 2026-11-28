using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

/// <summary>
/// Outcome of a sale write. The API maps every case to exactly one HTTP answer; no case is an exception. Failures never carry a document and are
/// always produced by a rolled-back transaction.
/// </summary>
public abstract record SaleResult
{
    private SaleResult()
    {
    }

    /// <summary>
    /// Create (201) or cancel (200): the response to write VERBATIM (status, content type, body, ETag). <paramref name="Replayed"/> is true when it is the stored
    /// response of an earlier identical request (nothing was executed).
    /// </summary>
    public sealed record Stored(StoredResponse Response, bool Replayed) : SaleResult;

    /// <summary>400 VALIDATION_FAILED with the contract error keys (<c>lines</c>, <c>lines[i].variantId|quantity</c>, <c>reason</c>).</summary>
    public sealed record Invalid(IReadOnlyList<ValidationIssue> Issues) : SaleResult;

    public sealed record NotFound : SaleResult;

    public sealed record PreconditionRequired : SaleResult;

    public sealed record Stale : SaleResult;

    /// <summary>409 INVALID_STATE_TRANSITION (the sale is not COMPLETED).</summary>
    public sealed record InvalidState(string Message) : SaleResult;

    public sealed record KeyReused : SaleResult;

    /// <summary>409 VARIANT_INACTIVE naming the first inactive variant (ascending id).</summary>
    public sealed record VariantInactive(int VariantId) : SaleResult;

    /// <summary>409 FRACTION_NOT_ALLOWED: a line is fractional but the COMMITTED unit of its variant does not allow fractions.</summary>
    public sealed record FractionNotAllowed(int VariantId) : SaleResult;

    /// <summary>409 INSUFFICIENT_STOCK naming the first shortage in ascending variant order. Nothing was written.</summary>
    public sealed record InsufficientStock(int VariantId) : SaleResult;

    public sealed record Busy : SaleResult;

    /// <summary>A defect of the server (an invariant a client cannot break): 500, logged critical by the caller. Rolled back, nothing stored.</summary>
    public sealed record Defect(string Message) : SaleResult;
}

/// <summary>
/// The two sale writes (ADR-023, ADR-048 D2/D4/D5/D8). Each runs inside ONE <see cref="ITransactionRunner"/> call; the delegate may run several times
/// (deadlock retry), so it captures only immutable values. Create, inside the transaction: idempotency (Replay / KeyReused / Busy), WAREHOUSE rows then
/// variant rows ascending (locks), VARIANT_INACTIVE, FRACTION_NOT_ALLOWED, insert sale, SALE movements through the ledger (INSUFFICIENT_STOCK), threshold port,
/// read back, stored response, idempotency complete, COMMIT. Cancel: 404 / 428 (lock-free without If-Match, ADR-045 M1), sale row lock, idempotency, ETag
/// (STALE_VERSION), state (INVALID_STATE_TRANSITION), SALE_REVERSAL movements through the ledger (it locks the WAREHOUSE rows), threshold port, save, read
/// back, stored response, idempotency complete, COMMIT. Anything but a fresh success rolls back, a replay included. Authentication, CSRF, permission, 415
/// and header/path format are the API's job and come before.
/// </summary>
public sealed class SaleHandlers(
    ITransactionRunner runner,
    ISaleRepository repository,
    IVariantQuantityRules existence,
    ISaleVariantReader variants,
    IStockLedger ledger,
    IIdempotencyStore idempotency,
    ISaleReadQueries reads,
    IStoredResponseFactory responses,
    IStockThresholdEvaluator thresholds,
    TimeProvider clock)
{
    private static TransactionOutcome<SaleResult> Rollback(SaleResult result) => TransactionOutcome<SaleResult>.RollbackWith(result);

    private static TransactionOutcome<SaleResult> Commit(SaleResult result) => TransactionOutcome<SaleResult>.CommitWith(result);

    private static readonly SaleResult ReadBackDefect = new SaleResult.Defect("The sale read back inside the transaction does not match the saved version.");

    public async Task<SaleResult> CreateAsync(CreateSaleCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var known = await existence.GetAllowsFractionalAsync(SaleLinesValidator.ExtractVariantIds(command.Lines), cancellationToken);
        var validation = SaleLinesValidator.Validate(command.Lines, known.Keys.ToHashSet());
        if (!validation.IsValid)
        {
            return new SaleResult.Invalid(validation.Issues);
        }

        var scope = command.Scope;
        var requestHash = RequestHash.ForSaleCreate(validation.Lines);
        var variantIds = validation.Lines.Select(l => l.VariantId).Distinct().Order().ToArray();

        return await RunAsync(async token =>
        {
            switch (await idempotency.BeginAsync(scope, requestHash, token))
            {
                case IdempotencyBeginResult.Replay replay:
                    return Rollback(new SaleResult.Stored(replay.Response, Replayed: true)); // a replay writes nothing
                case IdempotencyBeginResult.KeyReused:
                    return Rollback(new SaleResult.KeyReused());
                case IdempotencyBeginResult.Busy:
                    return Rollback(new SaleResult.Busy());
            }

            // ADR-048 D4: WAREHOUSE rows, then variant rows (both ascending); price, active flag and unit are read AFTER the locks.
            var facts = await variants.LockAndGetAsync(variantIds, token);
            var ordered = validation.Lines.OrderBy(l => l.VariantId).ToArray();
            var lines = new List<SaleLineInput>(ordered.Length);
            foreach (var line in ordered)
            {
                if (!facts.TryGetValue(line.VariantId, out var info))
                {
                    // Existence was validated and variants are never deleted (ADR-019): a defect, never a partial write.
                    return Rollback(new SaleResult.Defect($"Variant {line.VariantId} disappeared between validation and the lock."));
                }

                if (!info.IsActive)
                {
                    return Rollback(new SaleResult.VariantInactive(line.VariantId));
                }

                lines.Add(line with { UnitPrice = info.SalesPrice });
            }

            var fractional = ordered.FirstOrDefault(l => !facts[l.VariantId].AllowsFractionalQuantity && !l.Quantity.IsIntegral);
            if (fractional.VariantId != 0)
            {
                return Rollback(new SaleResult.FractionNotAllowed(fractional.VariantId));
            }

            var now = clock.GetUtcNow();
            var created = Sale.Create(lines, command.UserId, now);
            if (!created.IsSuccess)
            {
                return Rollback(new SaleResult.Invalid(created.Error.Issues ?? []));
            }

            var sale = created.Value;
            var etag = await repository.AddAsync(sale, token);
            var movements = sale.BuildSaleMovements(command.UserId, now);
            if (!movements.IsSuccess)
            {
                return Rollback(new SaleResult.Defect($"The sale movements could not be built ({movements.Error.Code})."));
            }

            switch (await ledger.PostAsync(movements.Value, token))
            {
                case LedgerPostResult.Posted:
                    break;
                case LedgerPostResult.InsufficientStock shortage:
                    return Rollback(new SaleResult.InsufficientStock(shortage.VariantId));
                case var other:
                    return Rollback(new SaleResult.Defect($"The stock ledger refused a sale post ({other.GetType().Name})."));
            }

            await thresholds.EvaluateAsync(variantIds, new ThresholdTrigger(ReplenishmentTriggerType.Sale, sale.Id), token);
            return await CompleteAsync(sale.Id, etag, StatusCodes.Created, scope, requestHash, now, token);
        }, cancellationToken);
    }

    public Task<SaleResult> CancelAsync(CancelSaleCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (SaleLineRules.ValidateReason(command.Reason, out var reason) is { } reasonIssue)
        {
            return Task.FromResult<SaleResult>(new SaleResult.Invalid([reasonIssue]));
        }

        var scope = command.Scope;
        var requestHash = RequestHash.ForSaleCancel(command.SaleId, reason);

        return RunAsync(async token =>
        {
            // 404, then 428. Without If-Match the answer comes from a lock-free existence check, before the sale row lock (ADR-045 M1).
            if (command.IfMatch is not { } ifMatch)
            {
                return Rollback(await repository.ExistsAsync(command.SaleId, token) ? new SaleResult.PreconditionRequired() : new SaleResult.NotFound());
            }

            var versioned = await repository.GetForUpdateAsync(command.SaleId, token);
            if (versioned is null)
            {
                return Rollback(new SaleResult.NotFound());
            }

            switch (await idempotency.BeginAsync(scope, requestHash, token))
            {
                case IdempotencyBeginResult.Replay replay:
                    return Rollback(new SaleResult.Stored(replay.Response, Replayed: true));
                case IdempotencyBeginResult.KeyReused:
                    return Rollback(new SaleResult.KeyReused());
                case IdempotencyBeginResult.Busy:
                    return Rollback(new SaleResult.Busy());
            }

            if (!ifMatch.Matches(versioned.ETag))
            {
                return Rollback(new SaleResult.Stale()); // compared under the row lock taken above, never against a snapshot
            }

            var now = clock.GetUtcNow();
            var sale = versioned.Document;
            var movementIds = await repository.GetSaleMovementIdsAsync(sale.Id, token);
            var cancelled = sale.Cancel(command.UserId, reason, now, movementIds);
            if (!cancelled.IsSuccess)
            {
                return Rollback(cancelled.Error.Code switch
                {
                    StockErrorCodes.InvalidStateTransition => new SaleResult.InvalidState(cancelled.Error.Message),
                    StockErrorCodes.ValidationFailed => new SaleResult.Invalid(cancelled.Error.Issues ?? []),
                    _ => new SaleResult.Defect($"Unexpected domain failure {cancelled.Error.Code}."),
                });
            }

            // The ledger locks the WAREHOUSE rows of the variants (ascending), the same order as create. Cancel is allowed for inactive variants (ADR-048 D2).
            var ledgerResult = await ledger.PostAsync(cancelled.Value, token);
            if (ledgerResult is not LedgerPostResult.Posted)
            {
                // A reversal is an incoming leg: INSUFFICIENT_STOCK cannot be caused by a client. A defect; nothing is completed or stored.
                return Rollback(new SaleResult.Defect($"The stock ledger refused a sale reversal ({ledgerResult.GetType().Name})."));
            }

            await thresholds.EvaluateAsync(sale.Lines.Select(l => l.VariantId).Distinct().Order().ToArray(), new ThresholdTrigger(ReplenishmentTriggerType.SaleCancel, sale.Id), token);
            var etag = await repository.SaveAsync(sale, token);
            return await CompleteAsync(sale.Id, etag, StatusCodes.Ok, scope, requestHash, now, token);
        }, cancellationToken);
    }

    /// <summary>Reads the saved sale back INSIDE the transaction (what the client will see), stores the response under the idempotency scope and commits.</summary>
    private async Task<TransactionOutcome<SaleResult>> CompleteAsync(
        long saleId, EntityTag saved, int statusCode, IdempotencyScope scope, string requestHash, DateTimeOffset now, CancellationToken token)
    {
        var detail = await reads.GetSaleAsync(saleId, token);
        if (detail is null || !detail.ETag.Matches(saved))
        {
            return Rollback(ReadBackDefect);
        }

        var response = responses.ForSale(detail, statusCode);
        await idempotency.CompleteAsync(scope, requestHash, response, now, token);
        return Commit(new SaleResult.Stored(response, Replayed: false));
    }

    private async Task<SaleResult> RunAsync(Func<CancellationToken, Task<TransactionOutcome<SaleResult>>> work, CancellationToken cancellationToken)
    {
        try
        {
            return await runner.ExecuteAsync(work, cancellationToken);
        }
        catch (ServiceBusyException)
        {
            return new SaleResult.Busy();
        }
    }

    /// <summary>Plain status numbers (the Application layer has no HTTP dependency).</summary>
    private static class StatusCodes
    {
        public const int Ok = 200;
        public const int Created = 201;
    }
}

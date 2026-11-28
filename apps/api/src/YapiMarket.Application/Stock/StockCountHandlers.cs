using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

/// <summary>
/// Outcome of a stock count write. The API maps every case to exactly one HTTP answer; no case is an exception. Failures never carry a document and are always
/// produced by a rolled-back transaction.
/// </summary>
public abstract record StockCountResult
{
    private StockCountResult()
    {
    }

    /// <summary>Create (201) or approve, reject, cancel (200): the response to write VERBATIM. <paramref name="Replayed"/> is true when it is the stored response of an earlier identical request.</summary>
    public sealed record Stored(StoredResponse Response, bool Replayed) : StockCountResult;

    /// <summary>400 VALIDATION_FAILED with the contract error keys.</summary>
    public sealed record Invalid(IReadOnlyList<ValidationIssue> Issues) : StockCountResult;

    /// <summary>403 FORBIDDEN: a line's location needs a count permission the caller lacks (create), or the caller is not the counter (cancel).</summary>
    public sealed record Forbidden : StockCountResult;

    /// <summary>403 FOUR_EYES_REQUIRED: the counter tried to approve or reject their own count (ADR-024).</summary>
    public sealed record FourEyesRequired : StockCountResult;

    public sealed record NotFound : StockCountResult;

    public sealed record PreconditionRequired : StockCountResult;

    public sealed record Stale : StockCountResult;

    /// <summary>409 INVALID_STATE_TRANSITION (the count is not SUBMITTED).</summary>
    public sealed record InvalidState(string Message) : StockCountResult;

    public sealed record KeyReused : StockCountResult;

    /// <summary>409 FRACTION_NOT_ALLOWED naming the first fractional counted quantity on a unit that does not allow fractions.</summary>
    public sealed record FractionNotAllowed(int VariantId) : StockCountResult;

    /// <summary>409 COUNT_PENDING: the variant x location already has an open count line (a SUBMITTED count).</summary>
    public sealed record CountPending(int VariantId, StockLocationCode Location) : StockCountResult;

    /// <summary>409 INSUFFICIENT_STOCK: approving would make Available of the variant x location negative. Nothing was posted.</summary>
    public sealed record InsufficientStock(int VariantId, StockLocationCode Location) : StockCountResult;

    /// <summary>400 VALIDATION_FAILED (key <c>stockCountId</c>): approving would push a balance beyond the maximum stock quantity. Nothing was posted.</summary>
    public sealed record QuantityOverflow(string Message) : StockCountResult;

    public sealed record Busy : StockCountResult;

    /// <summary>A defect of the server (an invariant a client cannot break): 500, logged critical by the caller. Rolled back, nothing stored.</summary>
    public sealed record Defect(string Message) : StockCountResult;
}

/// <summary>
/// The four stock count writes (ADR-024, ADR-048 D3/D4/D5/D8). Each runs inside ONE <see cref="ITransactionRunner"/> call; the delegate may run several times (deadlock
/// retry), so it captures only immutable values.
/// Create: idempotency (Replay / KeyReused / Busy), WAREHOUSE rows then variant rows ascending (locks), system quantities read AFTER the locks, FRACTION_NOT_ALLOWED,
/// COUNT_PENDING, insert, read back, stored response, idempotency complete, COMMIT. Nothing is posted and the threshold port is not called (a count moves no stock).
/// Approve: 404 / 428 (lock-free without If-Match, ADR-045 M1), count row lock, FOUR_EYES_REQUIRED, idempotency, ETag (STALE_VERSION), state (INVALID_STATE_TRANSITION),
/// ADJUSTMENT movements of the differences through the ledger (it locks the WAREHOUSE rows; INSUFFICIENT_STOCK fails the whole approval), threshold port for the changed
/// variants, save, read back, stored response, idempotency complete, COMMIT. Reject and cancel: the same without idempotency and without the ledger; cancel needs the
/// counter (FORBIDDEN instead of FOUR_EYES_REQUIRED). Anything but a fresh success rolls back, a replay included. Authentication, CSRF, the policy permission, 415 and
/// header/path format are the API's job and come before.
/// </summary>
public sealed class StockCountHandlers(
    ITransactionRunner runner,
    IStockCountRepository repository,
    IVariantQuantityRules existence,
    IStockCountVariantReader variants,
    IStockLedger ledger,
    IIdempotencyStore idempotency,
    IStockCountReadQueries reads,
    IStoredResponseFactory responses,
    IStockThresholdEvaluator thresholds,
    TimeProvider clock)
{
    private static TransactionOutcome<StockCountResult> Rollback(StockCountResult result) => TransactionOutcome<StockCountResult>.RollbackWith(result);

    private static TransactionOutcome<StockCountResult> Commit(StockCountResult result) => TransactionOutcome<StockCountResult>.CommitWith(result);

    private static readonly StockCountResult ReadBackDefect =
        new StockCountResult.Defect("The stock count read back inside the transaction does not match the saved version.");

    public async Task<StockCountResult> CreateAsync(CreateStockCountCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var known = await existence.GetAllowsFractionalAsync(StockCountLinesValidator.ExtractVariantIds(command.Lines), cancellationToken);
        var validation = StockCountLinesValidator.Validate(command.Lines, known.Keys.ToHashSet());
        if (!validation.IsValid)
        {
            return new StockCountResult.Invalid(validation.Issues);
        }

        // ADR-048 D6: the count permission is checked per line, by location.
        if (validation.Lines.Any(l => !(l.Location == StockLocationCode.ShelfArea ? command.CanCountShelf : command.CanCountWarehouse)))
        {
            return new StockCountResult.Forbidden();
        }

        var scope = command.Scope;
        var ordered = validation.Lines.OrderBy(l => l.VariantId).ThenBy(l => l.Location).ToArray();
        var requestHash = RequestHash.ForStockCountCreate(ordered);
        var variantIds = ordered.Select(l => l.VariantId).Distinct().ToArray();

        return await RunAsync(async token =>
        {
            switch (await idempotency.BeginAsync(scope, requestHash, token))
            {
                case IdempotencyBeginResult.Replay replay:
                    return Rollback(new StockCountResult.Stored(replay.Response, Replayed: true)); // a replay writes nothing
                case IdempotencyBeginResult.KeyReused:
                    return Rollback(new StockCountResult.KeyReused());
                case IdempotencyBeginResult.Busy:
                    return Rollback(new StockCountResult.Busy());
            }

            // ADR-048 D4: WAREHOUSE rows, then variant rows (both ascending); unit rule and system quantities are read AFTER the locks.
            var facts = await variants.LockAndGetAsync(variantIds, token);
            var lines = new List<StockCountLineInput>(ordered.Length);
            foreach (var line in ordered)
            {
                if (!facts.TryGetValue(line.VariantId, out var info))
                {
                    // Existence was validated and variants are never deleted (ADR-019): a defect, never a partial write.
                    return Rollback(new StockCountResult.Defect($"Variant {line.VariantId} disappeared between validation and the lock."));
                }

                if (!info.AllowsFractionalQuantity && !line.CountedQuantity.IsIntegral)
                {
                    return Rollback(new StockCountResult.FractionNotAllowed(line.VariantId));
                }

                lines.Add(line with { SystemQuantity = info.OnHand(line.Location) });
            }

            if (await repository.FindOpenLineAsync(lines.Select(l => (l.VariantId, l.Location)).ToArray(), token) is { } pending)
            {
                return Rollback(new StockCountResult.CountPending(pending.VariantId, pending.Location));
            }

            var now = clock.GetUtcNow();
            var created = StockCount.Create(lines, command.UserId, now);
            if (!created.IsSuccess)
            {
                return Rollback(new StockCountResult.Invalid(created.Error.Issues ?? []));
            }

            EntityTag etag;
            try
            {
                etag = await repository.AddAsync(created.Value, token);
            }
            catch (OpenCountLineConflictException)
            {
                // Backstop of the filtered unique index (see the exception): the first line stands for the conflict, nothing was committed.
                return Rollback(new StockCountResult.CountPending(lines[0].VariantId, lines[0].Location));
            }

            return await CompleteAsync(created.Value.Id, etag, StatusCodes.Created, scope, requestHash, now, token);
        }, cancellationToken);
    }

    public Task<StockCountResult> ApproveAsync(ApproveStockCountCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var scope = command.Scope;
        var requestHash = RequestHash.ForStockCountApprove(command.StockCountId);

        return RunAsync(async token =>
        {
            var loaded = await LoadAsync(command.StockCountId, command.IfMatch, token);
            if (loaded.Failure is { } failure)
            {
                return Rollback(failure);
            }

            var count = loaded.Count!.Document;
            if (count.CreatedByUserId == command.UserId)
            {
                return Rollback(new StockCountResult.FourEyesRequired()); // authorization before idempotency and state (ADR-024)
            }

            switch (await idempotency.BeginAsync(scope, requestHash, token))
            {
                case IdempotencyBeginResult.Replay replay:
                    return Rollback(new StockCountResult.Stored(replay.Response, Replayed: true));
                case IdempotencyBeginResult.KeyReused:
                    return Rollback(new StockCountResult.KeyReused());
                case IdempotencyBeginResult.Busy:
                    return Rollback(new StockCountResult.Busy());
            }

            if (!command.IfMatch!.Value.Matches(loaded.Count.ETag))
            {
                return Rollback(new StockCountResult.Stale()); // compared under the row lock taken by LoadAsync, never against a snapshot
            }

            var now = clock.GetUtcNow();
            var approved = count.Approve(command.UserId, now);
            if (!approved.IsSuccess)
            {
                return Rollback(FromDomain(approved.Error));
            }

            if (approved.Value.Count > 0)
            {
                // The ledger locks the WAREHOUSE rows of the variants (ascending), the same order as create; a shortage fails the approval as a whole (ADR-024).
                switch (await ledger.PostAsync(approved.Value, token))
                {
                    case LedgerPostResult.Posted:
                        break;
                    case LedgerPostResult.InsufficientStock shortage:
                        return Rollback(new StockCountResult.InsufficientStock(shortage.VariantId, shortage.Location));
                    case LedgerPostResult.Invalid { Error.Code: StockErrorCodes.QuantityOverflow } overflow:
                        // A surplus that would push OnHand beyond decimal(18,3): data-dependent, not a server defect.
                        return Rollback(new StockCountResult.QuantityOverflow(overflow.Error.Message));
                    case var other:
                        return Rollback(new StockCountResult.Defect($"The stock ledger refused a count adjustment ({other.GetType().Name})."));
                }

                // A shortage can push the shelf to or below its minimum (ADR-049); every variant with a posted difference is evaluated.
                await thresholds.EvaluateAsync(approved.Value.Select(m => m.VariantId).Distinct().Order().ToArray(), new ThresholdTrigger(ReplenishmentTriggerType.CountApproval, count.Id), token);
            }

            var etag = await repository.SaveAsync(count, token);
            return await CompleteAsync(count.Id, etag, StatusCodes.Ok, scope, requestHash, now, token);
        }, cancellationToken);
    }

    public Task<StockCountResult> RejectAsync(RejectStockCountCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return DecideAsync(command.StockCountId, command.IfMatch, cancellationToken, (count, now) =>
            count.CreatedByUserId == command.UserId ? new StockCountResult.FourEyesRequired() : null,
            (count, now) => count.Reject(command.UserId, now));
    }

    public Task<StockCountResult> CancelAsync(CancelStockCountCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return DecideAsync(command.StockCountId, command.IfMatch, cancellationToken, (count, now) =>
            count.CreatedByUserId != command.UserId ? new StockCountResult.Forbidden() : null,
            (count, now) => count.Cancel(command.UserId, now));
    }

    /// <summary>Reject and cancel: lock the row, actor check, ETag, state, save, read back, commit. No ledger, no idempotency (a repeat is 409).</summary>
    private Task<StockCountResult> DecideAsync(
        long stockCountId, EntityTag? ifMatch, CancellationToken cancellationToken,
        Func<StockCount, DateTimeOffset, StockCountResult?> actorCheck, Func<StockCount, DateTimeOffset, DomainResult> decide) =>
        RunAsync(async token =>
        {
            var loaded = await LoadAsync(stockCountId, ifMatch, token);
            if (loaded.Failure is { } failure)
            {
                return Rollback(failure);
            }

            var count = loaded.Count!.Document;
            var now = clock.GetUtcNow();
            if (actorCheck(count, now) is { } forbidden)
            {
                return Rollback(forbidden);
            }

            if (!ifMatch!.Value.Matches(loaded.Count.ETag))
            {
                return Rollback(new StockCountResult.Stale());
            }

            var decided = decide(count, now);
            if (!decided.IsSuccess)
            {
                return Rollback(FromDomain(decided.Error));
            }

            var etag = await repository.SaveAsync(count, token);
            return await CompleteAsync(count.Id, etag, StatusCodes.Ok, scope: null, requestHash: null, now, token);
        }, cancellationToken);

    /// <summary>404, then 428. Without If-Match the answer comes from a lock-free existence check, before the row lock (ADR-045 M1). Then the locking read.</summary>
    private async Task<(StockCountResult? Failure, VersionedStockCount? Count)> LoadAsync(long stockCountId, EntityTag? ifMatch, CancellationToken token)
    {
        if (ifMatch is null)
        {
            return (await repository.ExistsAsync(stockCountId, token) ? new StockCountResult.PreconditionRequired() : new StockCountResult.NotFound(), null);
        }

        var versioned = await repository.GetForUpdateAsync(stockCountId, token);
        return versioned is null ? (new StockCountResult.NotFound(), null) : (null, versioned);
    }

    private static StockCountResult FromDomain(DomainError error) => error.Code switch
    {
        StockErrorCodes.InvalidStateTransition => new StockCountResult.InvalidState(error.Message),
        StockErrorCodes.FourEyesRequired => new StockCountResult.FourEyesRequired(),
        StockErrorCodes.NotTheCounter => new StockCountResult.Forbidden(),
        StockErrorCodes.ValidationFailed => new StockCountResult.Invalid(error.Issues ?? []),
        _ => new StockCountResult.Defect($"Unexpected domain failure {error.Code}."),
    };

    /// <summary>Reads the saved count back INSIDE the transaction (what the client will see), stores the response under the idempotency scope (when there is one) and commits.</summary>
    private async Task<TransactionOutcome<StockCountResult>> CompleteAsync(
        long stockCountId, EntityTag saved, int statusCode, IdempotencyScope? scope, string? requestHash, DateTimeOffset now, CancellationToken token)
    {
        var detail = await reads.GetStockCountAsync(stockCountId, token);
        if (detail is null || !detail.ETag.Matches(saved))
        {
            return Rollback(ReadBackDefect);
        }

        var response = responses.ForStockCount(detail, statusCode);
        if (scope is { } key)
        {
            await idempotency.CompleteAsync(key, requestHash!, response, now, token);
        }

        return Commit(new StockCountResult.Stored(response, Replayed: false));
    }

    private async Task<StockCountResult> RunAsync(Func<CancellationToken, Task<TransactionOutcome<StockCountResult>>> work, CancellationToken cancellationToken)
    {
        try
        {
            return await runner.ExecuteAsync(work, cancellationToken);
        }
        catch (ServiceBusyException)
        {
            return new StockCountResult.Busy();
        }
    }

    /// <summary>Plain status numbers (the Application layer has no HTTP dependency).</summary>
    private static class StatusCodes
    {
        public const int Ok = 200;
        public const int Created = 201;
    }
}

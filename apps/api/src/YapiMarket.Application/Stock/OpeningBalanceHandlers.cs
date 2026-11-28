using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

/// <summary>
/// Outcome of an opening-balance write. The API maps every case to exactly one HTTP answer; no case is an exception. Failures never carry
/// a document and are always produced by a rolled-back transaction.
/// </summary>
public abstract record OpeningBalanceResult
{
    private OpeningBalanceResult()
    {
    }

    /// <summary>Create (201), replace lines and cancel (200): the document as stored, read back inside the transaction, with its new ETag.</summary>
    public sealed record Succeeded(OpeningBalanceDetail Detail) : OpeningBalanceResult;

    /// <summary>
    /// Post (200): the response to write VERBATIM (status, content type, body, ETag). <paramref name="Replayed"/> is true when it is the stored
    /// response of an earlier identical request (nothing was executed); false when this request posted the document.
    /// </summary>
    public sealed record Posted(StoredResponse Response, bool Replayed) : OpeningBalanceResult;

    /// <summary>400 VALIDATION_FAILED with the contract error keys (<c>lines</c>, <c>lines[i].variantId|location|quantity</c>).</summary>
    public sealed record Invalid(IReadOnlyList<ValidationIssue> Issues) : OpeningBalanceResult;

    /// <summary>404 NOT_FOUND.</summary>
    public sealed record NotFound : OpeningBalanceResult;

    /// <summary>428 PRECONDITION_REQUIRED (If-Match missing).</summary>
    public sealed record PreconditionRequired : OpeningBalanceResult;

    /// <summary>409 STALE_VERSION (If-Match is not the ETag of the locked row).</summary>
    public sealed record Stale : OpeningBalanceResult;

    /// <summary>409 INVALID_STATE_TRANSITION (the document is not DRAFT).</summary>
    public sealed record InvalidState(string Message) : OpeningBalanceResult;

    /// <summary>409 IDEMPOTENCY_KEY_REUSED.</summary>
    public sealed record KeyReused : OpeningBalanceResult;

    /// <summary>409 FRACTION_NOT_ALLOWED: a line is fractional but the COMMITTED unit of its variant (read under the variant lock) does not allow fractions. Nothing was written.</summary>
    public sealed record FractionNotAllowed(int VariantId) : OpeningBalanceResult;

    /// <summary>409 OPENING_BALANCE_EXISTS naming the first conflicting variant and location; <paramref name="Conflicts"/> lists all detected ones (at least one).</summary>
    public sealed record OpeningExists(int VariantId, StockLocationCode Location, IReadOnlyList<OpeningConflict> Conflicts) : OpeningBalanceResult;

    /// <summary>503 SERVICE_BUSY + Retry-After: a lock was not granted in time (idempotency wait, lock timeout or exhausted deadlock retries).</summary>
    public sealed record Busy : OpeningBalanceResult;

    /// <summary>A defect of the server (an invariant that cannot be broken by a client): 500, logged critical by the caller. Rolled back, nothing stored.</summary>
    public sealed record Defect(string Message) : OpeningBalanceResult;
}

/// <summary>
/// The four opening-balance writes (ADR-041, ADR-040 D6/D7, ADR-042 D-2). Each command runs inside ONE <see cref="ITransactionRunner"/> call.
/// The delegate may run several times (deadlock retry), so it captures only immutable values (the command, the validated lines) and loads
/// everything else itself. Check order inside the transaction, post: 404 / 428 (without If-Match from a lock-free existence check, ADR-045 M1;
/// with it the document lock is taken first), idempotency
/// (Replay / KeyReused / Busy), ETag under the lock (STALE_VERSION), state (INVALID_STATE_TRANSITION), ledger (OPENING_BALANCE_EXISTS),
/// threshold port, save, read back, stored response, idempotency complete, COMMIT. Anything but a fresh post rolls back, a replay included.
/// Authentication, CSRF, permission, 415 and header/path format (400) are the API's job and come before.
/// </summary>
public sealed class OpeningBalanceHandlers(
    ITransactionRunner runner,
    IOpeningBalanceRepository repository,
    IVariantQuantityRules variantRules,
    IStockLedger ledger,
    IIdempotencyStore idempotency,
    IStockReadQueries reads,
    IStoredResponseFactory responses,
    IStockThresholdEvaluator thresholds,
    TimeProvider clock)
{
    private static TransactionOutcome<OpeningBalanceResult> Rollback(OpeningBalanceResult result) => TransactionOutcome<OpeningBalanceResult>.RollbackWith(result);

    private static TransactionOutcome<OpeningBalanceResult> Commit(OpeningBalanceResult result) => TransactionOutcome<OpeningBalanceResult>.CommitWith(result);

    public async Task<OpeningBalanceResult> CreateAsync(CreateOpeningBalanceCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var (validation, rules) = await ValidateAsync(command.Lines, cancellationToken);
        if (!validation.IsValid)
        {
            return new OpeningBalanceResult.Invalid(validation.Issues);
        }

        return await RunAsync(async token =>
        {
            var created = OpeningBalance.CreateDraft(validation.Lines, rules, command.UserId, clock.GetUtcNow());
            if (!created.IsSuccess)
            {
                return Rollback(new OpeningBalanceResult.Invalid(created.Error.Issues ?? []));
            }

            var etag = await repository.AddAsync(created.Value, token);
            return await ReadBackAsync(created.Value.Id, etag, token) is { } detail
                ? Commit(new OpeningBalanceResult.Succeeded(detail))
                : Rollback(ReadBackDefect);
        }, cancellationToken);
    }

    public async Task<OpeningBalanceResult> ReplaceLinesAsync(ReplaceOpeningBalanceLinesCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var (validation, rules) = await ValidateAsync(command.Lines, cancellationToken);
        if (!validation.IsValid)
        {
            return new OpeningBalanceResult.Invalid(validation.Issues);
        }

        return await RunAsync(async token =>
        {
            var guard = await LockAndCheckAsync(command.OpeningBalanceId, command.IfMatch, token);
            if (guard.Failure is { } failure)
            {
                return Rollback(failure);
            }

            var document = guard.Document!.Document;
            var replaced = document.ReplaceLines(validation.Lines, rules);
            if (!replaced.IsSuccess)
            {
                return Rollback(MapDomainFailure(replaced.Error));
            }

            var etag = await repository.SaveAsync(document, token);
            return await ReadBackAsync(document.Id, etag, token) is { } detail
                ? Commit(new OpeningBalanceResult.Succeeded(detail))
                : Rollback(ReadBackDefect);
        }, cancellationToken);
    }

    public Task<OpeningBalanceResult> CancelAsync(CancelOpeningBalanceCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunAsync(async token =>
        {
            var guard = await LockAndCheckAsync(command.OpeningBalanceId, command.IfMatch, token);
            if (guard.Failure is { } failure)
            {
                return Rollback(failure);
            }

            var document = guard.Document!.Document;
            var cancelled = document.Cancel(command.UserId, clock.GetUtcNow());
            if (!cancelled.IsSuccess)
            {
                return Rollback(MapDomainFailure(cancelled.Error));
            }

            var etag = await repository.SaveAsync(document, token);
            return await ReadBackAsync(document.Id, etag, token) is { } detail
                ? Commit(new OpeningBalanceResult.Succeeded(detail))
                : Rollback(ReadBackDefect);
        }, cancellationToken);
    }

    public Task<OpeningBalanceResult> PostAsync(PostOpeningBalanceCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var scope = command.Scope;
        var requestHash = command.ComputeRequestHash();

        return RunAsync(async token =>
        {
            // 404, then 428. The idempotency record is looked at only after both: a replay still needs a known document and an If-Match.
            // Without If-Match the answer comes from a lock-free existence check, before the document lock (ADR-045 M1).
            if (command.IfMatch is not { } ifMatch)
            {
                return Rollback(await MissingIfMatchAsync(command.OpeningBalanceId, token));
            }

            var versioned = await repository.GetForUpdateAsync(command.OpeningBalanceId, token);
            if (versioned is null)
            {
                return Rollback(new OpeningBalanceResult.NotFound());
            }

            switch (await idempotency.BeginAsync(scope, requestHash, token))
            {
                case IdempotencyBeginResult.Replay replay:
                    return Rollback(new OpeningBalanceResult.Posted(replay.Response, Replayed: true)); // a replay writes nothing
                case IdempotencyBeginResult.KeyReused:
                    return Rollback(new OpeningBalanceResult.KeyReused());
                case IdempotencyBeginResult.Busy:
                    return Rollback(new OpeningBalanceResult.Busy());
            }

            if (!ifMatch.Matches(versioned.ETag))
            {
                return Rollback(new OpeningBalanceResult.Stale()); // compared under the row lock taken above, never against a snapshot
            }

            var now = clock.GetUtcNow();
            var document = versioned.Document;
            var post = document.Post(command.UserId, now);
            if (!post.IsSuccess)
            {
                return Rollback(MapDomainFailure(post.Error));
            }

            // ADR-047 amendment (closes L5): lock the line variants and re-check fractions against the COMMITTED unit; after the state check, before the ledger.
            var committedRules = await variantRules.LockAndGetAllowsFractionalAsync(post.Value.Select(m => m.VariantId).Distinct().ToArray(), token);
            // An unknown variant id is absent from committedRules and skipped on purpose: lines were validated against existing variants, variants are never deleted
            // (ADR-019), so it cannot occur; if it ever did, the ledger refuses (no WAREHOUSE row) and the post rolls back as a defect, never a partial write.
            var fractional = post.Value.FirstOrDefault(m => committedRules.TryGetValue(m.VariantId, out var allows) && !allows && !m.Quantity.IsIntegral);
            if (fractional is not null)
            {
                return Rollback(new OpeningBalanceResult.FractionNotAllowed(fractional.VariantId));
            }

            var ledgerResult = await ledger.PostAsync(post.Value, token);
            switch (ledgerResult)
            {
                case LedgerPostResult.Posted:
                    break;
                case LedgerPostResult.OpeningAlreadyExists exists:
                    return Rollback(new OpeningBalanceResult.OpeningExists(exists.VariantId, exists.Location, exists.Conflicts));
                default:
                    // InsufficientStock / Invalid cannot be caused by a client for OPENING movements: a defect. Nothing is completed or stored.
                    return Rollback(new OpeningBalanceResult.Defect($"The stock ledger refused an opening post ({ledgerResult.GetType().Name})."));
            }

            await thresholds.EvaluateAsync(post.Value.Select(m => m.VariantId).Distinct().ToArray(), new ThresholdTrigger(ReplenishmentTriggerType.Opening, document.Id), token);
            var etag = await repository.SaveAsync(document, token);

            if (await ReadBackAsync(document.Id, etag, token) is not { } detail)
            {
                return Rollback(ReadBackDefect);
            }

            var response = responses.ForPostedOpeningBalance(detail);
            await idempotency.CompleteAsync(scope, requestHash, response, now, token);
            return Commit(new OpeningBalanceResult.Posted(response, Replayed: false));
        }, cancellationToken);
    }

    /// <summary>The runner call. A busy runner (lock timeout, exhausted deadlock retries) is the same outcome as <see cref="IdempotencyBeginResult.Busy"/>.</summary>
    private async Task<OpeningBalanceResult> RunAsync(
        Func<CancellationToken, Task<TransactionOutcome<OpeningBalanceResult>>> work, CancellationToken cancellationToken)
    {
        try
        {
            return await runner.ExecuteAsync(work, cancellationToken);
        }
        catch (ServiceBusyException)
        {
            return new OpeningBalanceResult.Busy();
        }
    }

    private async Task<(OpeningLinesValidation Validation, IReadOnlyDictionary<int, bool> Rules)> ValidateAsync(
        IReadOnlyList<OpeningLineRequest>? lines, CancellationToken cancellationToken)
    {
        var rules = await variantRules.GetAllowsFractionalAsync(OpeningLinesValidator.ExtractVariantIds(lines), cancellationToken);
        return (OpeningLinesValidator.Validate(lines, rules), rules);
    }

    private sealed record Guard(VersionedOpeningBalance? Document, OpeningBalanceResult? Failure);

    /// <summary>No If-Match: 404 if the document is unknown, else 428, decided WITHOUT the document row lock (ADR-045 M1).</summary>
    private async Task<OpeningBalanceResult> MissingIfMatchAsync(long openingBalanceId, CancellationToken cancellationToken) =>
        await repository.ExistsAsync(openingBalanceId, cancellationToken)
            ? new OpeningBalanceResult.PreconditionRequired()
            : new OpeningBalanceResult.NotFound();

    /// <summary>Replace and cancel: 404 / 428 without If-Match (lock-free), else lock + load (404), ETag under the lock (STALE_VERSION).</summary>
    private async Task<Guard> LockAndCheckAsync(long openingBalanceId, EntityTag? ifMatch, CancellationToken cancellationToken)
    {
        if (ifMatch is not { } tag)
        {
            return new Guard(null, await MissingIfMatchAsync(openingBalanceId, cancellationToken));
        }

        var versioned = await repository.GetForUpdateAsync(openingBalanceId, cancellationToken);
        if (versioned is null)
        {
            return new Guard(null, new OpeningBalanceResult.NotFound());
        }

        return tag.Matches(versioned.ETag) ? new Guard(versioned, null) : new Guard(null, new OpeningBalanceResult.Stale());
    }

    private static OpeningBalanceResult MapDomainFailure(DomainError error) => error.Code switch
    {
        StockErrorCodes.InvalidStateTransition => new OpeningBalanceResult.InvalidState(error.Message),
        StockErrorCodes.ValidationFailed => new OpeningBalanceResult.Invalid(error.Issues ?? []),
        _ => new OpeningBalanceResult.Defect($"Unexpected domain failure {error.Code}."),
    };

    private static readonly OpeningBalanceResult ReadBackDefect =
        new OpeningBalanceResult.Defect("The document read back inside the transaction does not match the saved version.");

    /// <summary>
    /// Reads the saved document back INSIDE the transaction (what the client will see). Null when it is missing or its ETag is not the one
    /// the save returned: a defect, the caller rolls back.
    /// </summary>
    private async Task<OpeningBalanceDetail?> ReadBackAsync(long openingBalanceId, EntityTag saved, CancellationToken cancellationToken)
    {
        var detail = await reads.GetOpeningBalanceAsync(openingBalanceId, cancellationToken);
        return detail is not null && detail.ETag.Matches(saved) ? detail : null;
    }
}

namespace YapiMarket.Application.Stock;

/// <summary>Identity of an idempotent request: scoped per (user, operation, key) (ADR-040 D6).</summary>
public sealed record IdempotencyScope(Guid UserId, string Operation, string Key);

/// <summary>The stored outcome of the first successful execution, replayed byte-for-byte to retries (same body and ETag).</summary>
public sealed record StoredResponse(int StatusCode, string? ContentType, string Body, string? ETag);

/// <summary>Outcome of <see cref="IIdempotencyStore.BeginAsync"/>.</summary>
public abstract record IdempotencyBeginResult
{
    private IdempotencyBeginResult()
    {
    }

    /// <summary>No earlier successful execution: run the command, then call <see cref="IIdempotencyStore.CompleteAsync"/> in the same transaction.</summary>
    public sealed record Proceed : IdempotencyBeginResult;

    /// <summary>An earlier request with the same scope and the same hash committed: return this stored response (the stored status, 200 or 201, same body, same ETag) and write nothing.</summary>
    public sealed record Replay(StoredResponse Response) : IdempotencyBeginResult;

    /// <summary>The key was used with a different request hash (including a concurrent same-key request for another document): 409 IDEMPOTENCY_KEY_REUSED.</summary>
    public sealed record KeyReused : IdempotencyBeginResult;

    /// <summary>
    /// A concurrent request with the same scope kept its transaction open longer than the bounded wait (ADR-042 D-2). Nothing was claimed:
    /// the caller rolls back and answers 503 + Retry-After + SERVICE_BUSY; retrying with the same key is safe.
    /// </summary>
    public sealed record Busy : IdempotencyBeginResult;
}

/// <summary>
/// Idempotency records of stock-affecting POSTs (ADR-040 D6, contract <c>postOpeningBalance</c>). Implemented in Infrastructure.
/// Both methods run inside the command's transaction: the record is written in the SAME transaction as the movements, so it exists
/// if and only if the command committed. Records are kept at least 7 days; there is no cleanup job in the MVP.
/// Concurrency contract (no separate "in progress" state exists): a second request with the same scope waits (row/app lock inside the
/// transaction) until the first one commits or rolls back, then re-evaluates: first committed -> Replay (same hash) or KeyReused
/// (different hash); first rolled back -> Proceed; no answer within the bounded wait -> Busy (S3-B replaces the
/// current <c>IdempotencyWaitTimeoutException</c> by this result). Never an exception to the client.
/// </summary>
public interface IIdempotencyStore
{
    /// <summary>Claims or inspects the scope. <paramref name="requestHash"/> comes from <see cref="RequestHash"/>.</summary>
    Task<IdempotencyBeginResult> BeginAsync(IdempotencyScope scope, string requestHash, CancellationToken cancellationToken = default);

    /// <summary>Stores the response of the successful execution under the scope claimed by <see cref="BeginAsync"/>.</summary>
    Task CompleteAsync(IdempotencyScope scope, string requestHash, StoredResponse response, DateTimeOffset createdAt, CancellationToken cancellationToken = default);
}

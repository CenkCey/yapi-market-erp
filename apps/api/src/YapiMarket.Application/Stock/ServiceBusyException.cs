namespace YapiMarket.Application.Stock;

/// <summary>
/// Thrown by the transaction runner (Infrastructure) when the work could not run because a lock was not granted in time (lock timeout 1222)
/// or the deadlock-retry budget was exhausted (1205). Nothing is committed and the tracker is clear; retrying the same request is safe.
/// Handlers map it to the same outcome as <see cref="IdempotencyBeginResult.Busy"/>: 503 + Retry-After + SERVICE_BUSY (ADR-042 D-2).
/// </summary>
public sealed class ServiceBusyException : Exception
{
    public ServiceBusyException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Thrown by <see cref="IStockCountRepository.AddAsync"/> when the filtered unique index on open (variant, location) count lines refused the insert. The WAREHOUSE and variant
/// locks make this unreachable in normal operation (the pre-check sees every committed open line); it is the backstop that maps to 409 COUNT_PENDING instead of 500.
/// </summary>
public sealed class OpenCountLineConflictException(Exception? inner = null) : Exception("An open stock count line already exists for a variant and location.", inner);

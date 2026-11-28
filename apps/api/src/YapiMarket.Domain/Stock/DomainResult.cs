namespace YapiMarket.Domain.Stock;

/// <summary>
/// Error codes produced by the stock domain. <see cref="ValidationFailed"/>, <see cref="InvalidStateTransition"/> and
/// <see cref="InsufficientStock"/> are wire codes of the contract (openapi 0.5.0 <c>ErrorCode</c>); the others are internal
/// (a caller that meets one maps it to 500 or to its own rule, they are not part of the HTTP contract).
/// </summary>
public static class StockErrorCodes
{
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string InvalidStateTransition = "INVALID_STATE_TRANSITION";
    public const string InsufficientStock = "INSUFFICIENT_STOCK";

    /// <summary>A replenishment request is open but past CREATED (reserved, prepared or shipped), so it can no longer be edited or cancelled (ADR-049 amendment 1): 409 REQUEST_LOCKED, a wire code of the contract.</summary>
    public const string RequestLocked = "REQUEST_LOCKED";

    /// <summary>A shipment quantity is above the reserved quantity of the request (ADR-049 amendment 2): 409 QUANTITY_EXCEEDS_RESERVED, a wire code of the contract.</summary>
    public const string QuantityExceedsReserved = "QUANTITY_EXCEEDS_RESERVED";

    /// <summary>A received quantity is above the shipped quantity of the shipment (ADR-049 amendment 3): 409 QUANTITY_EXCEEDS_SHIPPED, a wire code of the contract.</summary>
    public const string QuantityExceedsShipped = "QUANTITY_EXCEEDS_SHIPPED";

    /// <summary>A receipt quantity (accepted + rejected) is above the open quantity of a purchase order line (ADR-050 S4): 409 QUANTITY_EXCEEDS_ORDERED, a wire code of the contract.</summary>
    public const string QuantityExceedsOrdered = "QUANTITY_EXCEEDS_ORDERED";

    /// <summary>A quantity has fractions but the unit of the variant does not allow them: 409 FRACTION_NOT_ALLOWED, a wire code of the contract.</summary>
    public const string FractionNotAllowed = "FRACTION_NOT_ALLOWED";

    /// <summary>The counter tried to approve or reject their own stock count (ADR-024, ADR-048 D3): 403 FOUR_EYES_REQUIRED, a wire code of the contract.</summary>
    public const string FourEyesRequired = "FOUR_EYES_REQUIRED";

    /// <summary>Someone other than the counter tried to cancel a stock count (ADR-048 D3). Internal; the API answers 403 FORBIDDEN.</summary>
    public const string NotTheCounter = "NOT_THE_COUNTER";

    /// <summary>A movement or movement leg breaks a structural rule (quantity, from/to, wrong location). Internal.</summary>
    public const string InvalidMovement = "INVALID_MOVEMENT";

    /// <summary>A balance would exceed decimal(18,3). Internal.</summary>
    public const string QuantityOverflow = "QUANTITY_OVERFLOW";

    /// <summary>A balance row breaks OnHand/Reserved invariants (for example on restore from storage). Internal.</summary>
    public const string BalanceInvariantViolation = "BALANCE_INVARIANT_VIOLATION";
}

/// <summary>Stable reason codes of <see cref="ValidationIssue"/>; clients never branch on them (they branch on the error key).</summary>
public static class ValidationIssueCodes
{
    public const string Required = "REQUIRED";
    public const string OutOfRange = "OUT_OF_RANGE";
    public const string InvalidFormat = "INVALID_FORMAT";
    public const string NotPositive = "NOT_POSITIVE";
    public const string ExceedsMaximum = "EXCEEDS_MAXIMUM";
    public const string FractionNotAllowed = "FRACTION_NOT_ALLOWED";
    public const string UnknownVariant = "UNKNOWN_VARIANT";
    public const string LocationNotAllowed = "LOCATION_NOT_ALLOWED";
    public const string Duplicate = "DUPLICATE";
    public const string InvalidValue = "INVALID_VALUE";
    public const string UnknownRequest = "UNKNOWN_REQUEST";
    public const string UnknownLine = "UNKNOWN_LINE";
}

/// <summary>One validation problem keyed by the contract's error path (for example <c>lines[2].quantity</c>).</summary>
public sealed record ValidationIssue(string Path, string Code, string Message);

/// <summary>An expected business or validation failure. Never thrown; returned in a <see cref="DomainResult"/>.</summary>
public sealed record DomainError(string Code, string Message, IReadOnlyList<ValidationIssue>? Issues = null)
{
    public static DomainError Validation(IReadOnlyList<ValidationIssue> issues) =>
        new(StockErrorCodes.ValidationFailed, "One or more values are invalid.", issues);

    public static DomainError InvalidMovement(string path, string code, string message) =>
        new(StockErrorCodes.InvalidMovement, message, [new ValidationIssue(path, code, message)]);
}

/// <summary>Result without a value.</summary>
public readonly struct DomainResult
{
    private readonly DomainError? _error;

    private DomainResult(DomainError? error) => _error = error;

    public bool IsSuccess => _error is null;

    public DomainError Error => _error ?? throw new InvalidOperationException("A successful result has no error.");

    public static DomainResult Success() => new(null);

    public static DomainResult Failure(DomainError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new DomainResult(error);
    }
}

/// <summary>Result with a value.</summary>
public readonly struct DomainResult<T>
{
    private readonly T? _value;
    private readonly DomainError? _error;

    private DomainResult(T? value, DomainError? error)
    {
        _value = value;
        _error = error;
    }

    public bool IsSuccess => _error is null;

    public T Value => _error is null ? _value! : throw new InvalidOperationException("A failed result has no value.");

    public DomainError Error => _error ?? throw new InvalidOperationException("A successful result has no error.");

    public static DomainResult<T> Success(T value) => new(value, null);

    public static DomainResult<T> Failure(DomainError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new DomainResult<T>(default, error);
    }
}

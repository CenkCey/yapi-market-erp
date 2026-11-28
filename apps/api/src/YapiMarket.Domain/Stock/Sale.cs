namespace YapiMarket.Domain.Stock;

/// <summary>Sale state (ADR-023, ADR-048 D2). The draft is the client basket and never exists on the server. 0 is unused.</summary>
public enum SaleStatus
{
    Completed = 1,
    Cancelled = 2,
}

public static class SaleStatuses
{
    public static string ToWire(SaleStatus status) => status switch
    {
        SaleStatus.Completed => "COMPLETED",
        SaleStatus.Cancelled => "CANCELLED",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown status."),
    };

    /// <summary>Exact, case-sensitive match.</summary>
    public static bool TryParse(string? wireValue, out SaleStatus status)
    {
        switch (wireValue)
        {
            case "COMPLETED":
                status = SaleStatus.Completed;
                return true;
            case "CANCELLED":
                status = SaleStatus.Cancelled;
                return true;
            default:
                status = default;
                return false;
        }
    }

    /// <summary>The state machine: COMPLETED to CANCELLED only, once. Every other pair (including staying put) is invalid.</summary>
    public static bool CanTransition(SaleStatus from, SaleStatus to) => from == SaleStatus.Completed && to == SaleStatus.Cancelled;
}

/// <summary>One typed line of a create request: the price is the variant's SalesPrice read under the variant lock (the client cannot set it).</summary>
public readonly record struct SaleLineInput(int VariantId, Quantity Quantity, decimal UnitPrice);

/// <summary>
/// Line rules of a sale (ADR-048 D2, contract 0.5.6): 1..100 lines, one per variant, quantity &gt; 0 and &lt;= 999999999.999. Fractions are NOT checked here:
/// they depend on the committed unit and are the 409 FRACTION_NOT_ALLOWED of the handler. Error keys reuse <see cref="OpeningBalancePaths"/>.
/// </summary>
public static class SaleLineRules
{
    public static ValidationIssue? ValidateCount(int count) =>
        count is >= StockLimits.MinSaleLines and <= StockLimits.MaxSaleLines
            ? null
            : new ValidationIssue(
                OpeningBalancePaths.Lines,
                count < StockLimits.MinSaleLines ? ValidationIssueCodes.Required : ValidationIssueCodes.OutOfRange,
                $"lines must contain {StockLimits.MinSaleLines}..{StockLimits.MaxSaleLines} items.");

    public static bool ValidateQuantity(int index, Quantity quantity, ICollection<ValidationIssue> issues)
    {
        var path = OpeningBalancePaths.Quantity(index);
        if (!quantity.IsPositive)
        {
            issues.Add(new(path, ValidationIssueCodes.NotPositive, "quantity must be greater than 0.000."));
            return false;
        }

        if (!quantity.IsWithinSingleLineBound)
        {
            issues.Add(new(path, ValidationIssueCodes.ExceedsMaximum, "quantity must be at most 999999999.999."));
            return false;
        }

        return true;
    }

    /// <summary>Adds an issue on <c>lines[i].variantId</c> for every occurrence of a variant after its first.</summary>
    public static void ValidateDuplicates(IEnumerable<(int Index, int VariantId)> keys, ICollection<ValidationIssue> issues)
    {
        var seen = new HashSet<int>();
        foreach (var (index, variantId) in keys)
        {
            if (!seen.Add(variantId))
            {
                issues.Add(new(OpeningBalancePaths.VariantId(index), ValidationIssueCodes.Duplicate, "The same variant appears more than once in this sale."));
            }
        }
    }

    /// <summary>Cancel reason: trimmed, 1..500 characters. Returns the issue (key <c>reason</c>) or null.</summary>
    public static ValidationIssue? ValidateReason(string? reason, out string trimmed)
    {
        trimmed = reason?.Trim() ?? string.Empty;
        if (reason is null || trimmed.Length == 0)
        {
            return new ValidationIssue("reason", ValidationIssueCodes.Required, "reason is required.");
        }

        return trimmed.Length > StockLimits.MaxCancelReasonLength
            ? new ValidationIssue("reason", ValidationIssueCodes.ExceedsMaximum, $"reason must be at most {StockLimits.MaxCancelReasonLength} characters.")
            : null;
    }

    /// <summary>Full validation of typed lines. With a bad line count only the <c>lines</c> issue is returned.</summary>
    public static IReadOnlyList<ValidationIssue> Validate(IReadOnlyList<SaleLineInput> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var issues = new List<ValidationIssue>();
        if (ValidateCount(lines.Count) is { } countIssue)
        {
            issues.Add(countIssue);
            return issues;
        }

        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].VariantId < 1)
            {
                issues.Add(new(OpeningBalancePaths.VariantId(i), ValidationIssueCodes.OutOfRange, "variantId must be a positive integer."));
            }

            ValidateQuantity(i, lines[i].Quantity, issues);
        }

        ValidateDuplicates(lines.Select((l, i) => (i, l.VariantId)), issues);
        return issues;
    }
}

/// <summary>One line of a sale. The id is database-assigned; <see cref="UnitPrice"/> is the SalesPrice copy of the moment of the sale and never changes.</summary>
public sealed class SaleLine
{
    private SaleLine() { } // EF Core

    internal SaleLine(int variantId, Quantity quantity, decimal unitPrice)
    {
        VariantId = variantId;
        Quantity = quantity;
        UnitPrice = unitPrice;
    }

    public long Id { get; internal set; }
    public int VariantId { get; private set; }
    public Quantity Quantity { get; private set; }
    public decimal UnitPrice { get; private set; }
}

/// <summary>
/// Simulated sale (ADR-023, ADR-048 D2): exists on the server only as COMPLETED, then at most once COMPLETED to CANCELLED, in full, with a reason.
/// The aggregate never touches balances: <see cref="BuildSaleMovements"/> and <see cref="Cancel"/> only produce the movements that the caller hands to
/// <c>IStockLedger.PostAsync</c> inside the same transaction. Expected failures are returned; programming errors (empty user id, non-UTC instant,
/// unpersisted ids) throw.
/// </summary>
public sealed class Sale
{
    private readonly List<SaleLine> _lines = [];

    private Sale() { } // EF Core

    public long Id { get; internal set; }
    public SaleStatus Status { get; private set; }
    public IReadOnlyList<SaleLine> Lines => _lines;

    public Guid CreatedByUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public Guid? CancelledByUserId { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }
    public string? CancelReason { get; private set; }

    /// <summary>Incremented on every change so the row's rowversion, hence the ETag (ADR-011), changes on cancel.</summary>
    public int Revision { get; private set; }

    /// <summary>Concurrency token (rowversion); empty until persisted. The ETag is derived from it.</summary>
    public byte[] RowVersion { get; private set; } = [];

    /// <summary>Creates a COMPLETED sale. <see cref="StockErrorCodes.ValidationFailed"/> with path-keyed issues when the lines break <see cref="SaleLineRules"/>.</summary>
    public static DomainResult<Sale> Create(IReadOnlyList<SaleLineInput> lines, Guid createdByUserId, DateTimeOffset createdAt)
    {
        StockGuard.NotEmpty(createdByUserId, nameof(createdByUserId));
        StockGuard.Utc(createdAt, nameof(createdAt));

        var issues = SaleLineRules.Validate(lines);
        if (issues.Count > 0)
        {
            return DomainResult<Sale>.Failure(DomainError.Validation(issues));
        }

        var sale = new Sale
        {
            Status = SaleStatus.Completed,
            CreatedByUserId = createdByUserId,
            CreatedAt = createdAt,
            Revision = 1,
        };
        foreach (var line in lines)
        {
            sale._lines.Add(new SaleLine(line.VariantId, line.Quantity, line.UnitPrice));
        }

        return DomainResult<Sale>.Success(sale);
    }

    /// <summary>
    /// One SALE movement per line (SHELF_AREA to CUSTOMER), ordered by variantId ascending so a ledger that locks per variant sees the contractual order.
    /// Requires a persisted sale and persisted line ids (they become the movements' reference); otherwise <see cref="InvalidOperationException"/>.
    /// </summary>
    public DomainResult<IReadOnlyList<StockMovement>> BuildSaleMovements(Guid byUserId, DateTimeOffset at)
    {
        StockGuard.NotEmpty(byUserId, nameof(byUserId));
        StockGuard.Utc(at, nameof(at));
        RequirePersisted();

        var movements = new List<StockMovement>(_lines.Count);
        foreach (var line in _lines.OrderBy(l => l.VariantId))
        {
            var created = StockMovement.CreateSale(
                line.VariantId, line.Quantity, new MovementReference(MovementReferenceType.Sale, Id, line.Id), byUserId, at);
            if (!created.IsSuccess)
            {
                return DomainResult<IReadOnlyList<StockMovement>>.Failure(created.Error);
            }

            movements.Add(created.Value);
        }

        return DomainResult<IReadOnlyList<StockMovement>>.Success(movements);
    }

    /// <summary>
    /// COMPLETED to CANCELLED. State is checked first (INVALID_STATE_TRANSITION), then the reason (VALIDATION_FAILED, key <c>reason</c>). Returns one
    /// SALE_REVERSAL movement per line (CUSTOMER to SHELF_AREA, reversing <paramref name="saleMovementIdByLineId"/>[line id]), ordered by variantId ascending.
    /// A line without its original movement id is <see cref="StockErrorCodes.InvalidMovement"/> (a defect of the caller). Nothing changes unless all succeeds.
    /// </summary>
    public DomainResult<IReadOnlyList<StockMovement>> Cancel(
        Guid cancelledByUserId, string? reason, DateTimeOffset cancelledAt, IReadOnlyDictionary<long, long> saleMovementIdByLineId)
    {
        StockGuard.NotEmpty(cancelledByUserId, nameof(cancelledByUserId));
        StockGuard.Utc(cancelledAt, nameof(cancelledAt));
        ArgumentNullException.ThrowIfNull(saleMovementIdByLineId);

        if (!SaleStatuses.CanTransition(Status, SaleStatus.Cancelled))
        {
            return DomainResult<IReadOnlyList<StockMovement>>.Failure(new DomainError(
                StockErrorCodes.InvalidStateTransition, $"Cannot cancel a sale in state {SaleStatuses.ToWire(Status)}."));
        }

        if (SaleLineRules.ValidateReason(reason, out var trimmed) is { } issue)
        {
            return DomainResult<IReadOnlyList<StockMovement>>.Failure(DomainError.Validation([issue]));
        }

        RequirePersisted();
        var movements = new List<StockMovement>(_lines.Count);
        foreach (var line in _lines.OrderBy(l => l.VariantId))
        {
            if (!saleMovementIdByLineId.TryGetValue(line.Id, out var originalId))
            {
                return DomainResult<IReadOnlyList<StockMovement>>.Failure(DomainError.InvalidMovement(
                    "reversalOfMovementId", ValidationIssueCodes.Required, $"The SALE movement of line {line.Id} was not found."));
            }

            var created = StockMovement.CreateSaleReversal(
                line.VariantId, line.Quantity, new MovementReference(MovementReferenceType.Sale, Id, line.Id), originalId, cancelledByUserId, cancelledAt);
            if (!created.IsSuccess)
            {
                return DomainResult<IReadOnlyList<StockMovement>>.Failure(created.Error);
            }

            movements.Add(created.Value);
        }

        Status = SaleStatus.Cancelled;
        CancelledByUserId = cancelledByUserId;
        CancelledAt = cancelledAt;
        CancelReason = trimmed;
        Revision++;
        return DomainResult<IReadOnlyList<StockMovement>>.Success(movements);
    }

    private void RequirePersisted()
    {
        if (Id < 1 || _lines.Count == 0 || _lines.Any(l => l.Id < 1))
        {
            throw new InvalidOperationException("The sale and its lines must be persisted before movements are built.");
        }
    }
}

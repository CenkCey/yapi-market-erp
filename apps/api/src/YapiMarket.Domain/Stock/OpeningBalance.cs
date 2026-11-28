namespace YapiMarket.Domain.Stock;

/// <summary>One line of an opening-balance document. The id is database-assigned and NOT stable across line replacements.</summary>
public sealed class OpeningBalanceLine
{
    private OpeningBalanceLine() { } // EF Core

    internal OpeningBalanceLine(int variantId, StockLocationCode location, Quantity quantity)
    {
        VariantId = variantId;
        Location = location;
        Quantity = quantity;
    }

    public long Id { get; internal set; }
    public int VariantId { get; private set; }
    public StockLocationCode Location { get; private set; }
    public Quantity Quantity { get; private set; }
}

/// <summary>
/// Opening-stock document (ADR-020, ADR-041): DRAFT, then POSTED (lines became OPENING movements) or CANCELLED (discarded). The
/// state machine allows only DRAFT to POSTED and DRAFT to CANCELLED; anything else is <see cref="StockErrorCodes.InvalidStateTransition"/>.
/// The aggregate never touches balances: <see cref="Post"/> only produces the OPENING movements that the caller hands to
/// <c>IStockLedger.PostAsync</c> inside the same transaction. Expected failures are returned, never thrown; invalid arguments that
/// indicate a programming error (empty user id, non-UTC instant, unpersisted ids) throw.
/// </summary>
public sealed class OpeningBalance
{
    private readonly List<OpeningBalanceLine> _lines = [];

    private OpeningBalance() { } // EF Core

    public long Id { get; internal set; }
    public OpeningBalanceStatus Status { get; private set; }
    public IReadOnlyList<OpeningBalanceLine> Lines => _lines;

    public Guid CreatedByUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public Guid? PostedByUserId { get; private set; }
    public DateTimeOffset? PostedAt { get; private set; }
    public Guid? CancelledByUserId { get; private set; }
    public DateTimeOffset? CancelledAt { get; private set; }

    /// <summary>
    /// Incremented on every change (create, line replacement, post, cancel) so the document row itself is modified each time and its
    /// rowversion, hence the ETag (ADR-011), changes even when only the child lines changed.
    /// </summary>
    public int Revision { get; private set; }

    /// <summary>Concurrency token (rowversion); empty until persisted. The ETag is derived from it.</summary>
    public byte[] RowVersion { get; private set; } = [];

    /// <summary>
    /// Creates a DRAFT. Returns <see cref="StockErrorCodes.ValidationFailed"/> with path-keyed issues when the lines break
    /// <see cref="OpeningBalanceLineRules"/>.
    /// </summary>
    public static DomainResult<OpeningBalance> CreateDraft(
        IReadOnlyList<OpeningLineInput> lines,
        IReadOnlyDictionary<int, bool> fractionRules,
        Guid createdByUserId,
        DateTimeOffset createdAt)
    {
        StockGuard.NotEmpty(createdByUserId, nameof(createdByUserId));
        StockGuard.Utc(createdAt, nameof(createdAt));

        var issues = OpeningBalanceLineRules.Validate(lines, fractionRules);
        if (issues.Count > 0)
        {
            return DomainResult<OpeningBalance>.Failure(DomainError.Validation(issues));
        }

        var document = new OpeningBalance
        {
            Status = OpeningBalanceStatus.Draft,
            CreatedByUserId = createdByUserId,
            CreatedAt = createdAt,
            Revision = 1,
        };
        document.SetLines(lines);
        return DomainResult<OpeningBalance>.Success(document);
    }

    /// <summary>
    /// Replaces ALL lines of a DRAFT. Not a DRAFT: INVALID_STATE_TRANSITION (checked first, as the contract evaluates the ETag, then the
    /// state, with the body already validated by the caller). Invalid lines: VALIDATION_FAILED, document unchanged.
    /// </summary>
    public DomainResult ReplaceLines(IReadOnlyList<OpeningLineInput> lines, IReadOnlyDictionary<int, bool> fractionRules)
    {
        if (Status != OpeningBalanceStatus.Draft)
        {
            return DomainResult.Failure(StateError("replace the lines of"));
        }

        var issues = OpeningBalanceLineRules.Validate(lines, fractionRules);
        if (issues.Count > 0)
        {
            return DomainResult.Failure(DomainError.Validation(issues));
        }

        SetLines(lines);
        Revision++;
        return DomainResult.Success();
    }

    /// <summary>
    /// DRAFT to POSTED. Returns one OPENING movement per line (EXTERNAL_OPENING to the line's location), ordered by variantId ascending
    /// then location (SHELF_AREA before WAREHOUSE) so a ledger that locks per variant sees the contractual ascending order. Nothing
    /// changes unless every movement could be built. Requires a persisted document and persisted line ids (they become the movements'
    /// reference); otherwise <see cref="InvalidOperationException"/>.
    /// </summary>
    public DomainResult<IReadOnlyList<StockMovement>> Post(Guid postedByUserId, DateTimeOffset postedAt)
    {
        StockGuard.NotEmpty(postedByUserId, nameof(postedByUserId));
        StockGuard.Utc(postedAt, nameof(postedAt));

        if (!OpeningBalanceStatuses.CanTransition(Status, OpeningBalanceStatus.Posted))
        {
            return DomainResult<IReadOnlyList<StockMovement>>.Failure(StateError("post"));
        }

        if (Id < 1 || _lines.Count == 0 || _lines.Any(l => l.Id < 1))
        {
            throw new InvalidOperationException("The document and its lines must be persisted before posting.");
        }

        var movements = new List<StockMovement>(_lines.Count);
        foreach (var line in _lines.OrderBy(l => l.VariantId).ThenBy(l => l.Location))
        {
            var created = StockMovement.CreateOpening(
                line.VariantId,
                line.Location,
                line.Quantity,
                new MovementReference(MovementReferenceType.OpeningBalance, Id, line.Id),
                postedByUserId,
                postedAt);
            if (!created.IsSuccess)
            {
                return DomainResult<IReadOnlyList<StockMovement>>.Failure(created.Error);
            }

            movements.Add(created.Value);
        }

        Status = OpeningBalanceStatus.Posted;
        PostedByUserId = postedByUserId;
        PostedAt = postedAt;
        Revision++;
        return DomainResult<IReadOnlyList<StockMovement>>.Success(movements);
    }

    /// <summary>DRAFT to CANCELLED (discard). The document and lines stay for the audit trail.</summary>
    public DomainResult Cancel(Guid cancelledByUserId, DateTimeOffset cancelledAt)
    {
        StockGuard.NotEmpty(cancelledByUserId, nameof(cancelledByUserId));
        StockGuard.Utc(cancelledAt, nameof(cancelledAt));

        if (!OpeningBalanceStatuses.CanTransition(Status, OpeningBalanceStatus.Cancelled))
        {
            return DomainResult.Failure(StateError("cancel"));
        }

        Status = OpeningBalanceStatus.Cancelled;
        CancelledByUserId = cancelledByUserId;
        CancelledAt = cancelledAt;
        Revision++;
        return DomainResult.Success();
    }

    private void SetLines(IReadOnlyList<OpeningLineInput> lines)
    {
        _lines.Clear();
        foreach (var line in lines)
        {
            _lines.Add(new OpeningBalanceLine(line.VariantId, line.Location, line.Quantity));
        }
    }

    private DomainError StateError(string action) =>
        new(StockErrorCodes.InvalidStateTransition,
            $"Cannot {action} an opening balance in state {OpeningBalanceStatuses.ToWire(Status)}.");
}

internal static class StockGuard
{
    public static void NotEmpty(Guid value, string paramName)
    {
        if (value == Guid.Empty)
        {
            throw new ArgumentException("A user id is required.", paramName);
        }
    }

    public static void Utc(DateTimeOffset value, string paramName)
    {
        if (value.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Instants must be UTC (ADR-032).", paramName);
        }
    }
}

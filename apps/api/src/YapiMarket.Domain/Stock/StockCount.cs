using System.Globalization;

namespace YapiMarket.Domain.Stock;

/// <summary>Stock count state (ADR-024, ADR-048 D3). A count exists on the server from submission on; 0 is unused.</summary>
public enum StockCountStatus
{
    Submitted = 1,
    Approved = 2,
    Rejected = 3,
    Cancelled = 4,
}

public static class StockCountStatuses
{
    public static string ToWire(StockCountStatus status) => status switch
    {
        StockCountStatus.Submitted => "SUBMITTED",
        StockCountStatus.Approved => "APPROVED",
        StockCountStatus.Rejected => "REJECTED",
        StockCountStatus.Cancelled => "CANCELLED",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown status."),
    };

    /// <summary>Exact, case-sensitive match.</summary>
    public static bool TryParse(string? wireValue, out StockCountStatus status)
    {
        switch (wireValue)
        {
            case "SUBMITTED":
                status = StockCountStatus.Submitted;
                return true;
            case "APPROVED":
                status = StockCountStatus.Approved;
                return true;
            case "REJECTED":
                status = StockCountStatus.Rejected;
                return true;
            case "CANCELLED":
                status = StockCountStatus.Cancelled;
                return true;
            default:
                status = default;
                return false;
        }
    }

    /// <summary>The state machine: SUBMITTED to APPROVED, REJECTED or CANCELLED. Every other pair (including staying put) is invalid.</summary>
    public static bool CanTransition(StockCountStatus from, StockCountStatus to) =>
        from == StockCountStatus.Submitted && to is StockCountStatus.Approved or StockCountStatus.Rejected or StockCountStatus.Cancelled;
}

/// <summary>Why a counted quantity differs (ADR-048 D3). <see cref="Other"/> requires a note.</summary>
public enum StockCountReason
{
    Count = 1,
    Damage = 2,
    Loss = 3,
    EntryError = 4,
    Other = 5,
}

public static class StockCountReasons
{
    public static string ToWire(StockCountReason reason) => reason switch
    {
        StockCountReason.Count => "COUNT",
        StockCountReason.Damage => "DAMAGE",
        StockCountReason.Loss => "LOSS",
        StockCountReason.EntryError => "ENTRY_ERROR",
        StockCountReason.Other => "OTHER",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "Unknown reason."),
    };

    /// <summary>Exact, case-sensitive match.</summary>
    public static bool TryParse(string? wireValue, out StockCountReason reason)
    {
        switch (wireValue)
        {
            case "COUNT":
                reason = StockCountReason.Count;
                return true;
            case "DAMAGE":
                reason = StockCountReason.Damage;
                return true;
            case "LOSS":
                reason = StockCountReason.Loss;
                return true;
            case "ENTRY_ERROR":
                reason = StockCountReason.EntryError;
                return true;
            case "OTHER":
                reason = StockCountReason.Other;
                return true;
            default:
                reason = default;
                return false;
        }
    }
}

/// <summary>
/// One typed line of a new count. <see cref="SystemQuantity"/> is the OnHand of the location read under the WAREHOUSE lock; <see cref="Note"/> is the trimmed
/// text or null.
/// </summary>
public readonly record struct StockCountLineInput(
    int VariantId, StockLocationCode Location, Quantity SystemQuantity, Quantity CountedQuantity, StockCountReason Reason, string? Note);

/// <summary>Error paths of count lines (contract keys, zero-based). The shared ones come from <see cref="OpeningBalancePaths"/>.</summary>
public static class StockCountPaths
{
    public static string CountedQuantity(int index) => Line(index, "countedQuantity");

    public static string Reason(int index) => Line(index, "reason");

    public static string Note(int index) => Line(index, "note");

    private static string Line(int index, string field) => string.Create(CultureInfo.InvariantCulture, $"lines[{index}].{field}");
}

/// <summary>
/// Line rules of a stock count (ADR-048 D3, contract 0.5.7): 1..100 lines; location SHELF_AREA or WAREHOUSE; countedQuantity &gt;= 0 and
/// &lt;= 999999999.999; a note of 1..500 characters after trimming that is REQUIRED for reason OTHER; one line per variant x location within a document.
/// Fractions depend on the committed unit and are the 409 FRACTION_NOT_ALLOWED of the handler.
/// </summary>
public static class StockCountLineRules
{
    public static ValidationIssue? ValidateCount(int count) =>
        count is >= StockLimits.MinCountLines and <= StockLimits.MaxCountLines
            ? null
            : new ValidationIssue(
                OpeningBalancePaths.Lines,
                count < StockLimits.MinCountLines ? ValidationIssueCodes.Required : ValidationIssueCodes.OutOfRange,
                $"lines must contain {StockLimits.MinCountLines}..{StockLimits.MaxCountLines} items.");

    public static bool ValidateCounted(int index, Quantity counted, ICollection<ValidationIssue> issues)
    {
        if (counted.IsWithinSingleLineBound)
        {
            return true;
        }

        issues.Add(new(StockCountPaths.CountedQuantity(index), ValidationIssueCodes.ExceedsMaximum, "countedQuantity must be at most 999999999.999."));
        return false;
    }

    /// <summary>Trims the note; empty becomes null. Adds an issue on <c>lines[i].note</c> when it is missing for OTHER or longer than 500 characters.</summary>
    public static bool ValidateNote(int index, StockCountReason reason, string? note, out string? trimmed, ICollection<ValidationIssue> issues)
    {
        trimmed = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (trimmed is null && reason == StockCountReason.Other)
        {
            issues.Add(new(StockCountPaths.Note(index), ValidationIssueCodes.Required, "note is required when the reason is OTHER."));
            return false;
        }

        if (trimmed is { Length: > StockLimits.MaxCountNoteLength })
        {
            issues.Add(new(StockCountPaths.Note(index), ValidationIssueCodes.ExceedsMaximum, $"note must be at most {StockLimits.MaxCountNoteLength} characters."));
            return false;
        }

        return true;
    }

    public static void ValidateDuplicates(IEnumerable<(int Index, int VariantId, StockLocationCode Location)> keys, ICollection<ValidationIssue> issues) =>
        OpeningBalanceLineRules.ValidateDuplicates(keys, issues);

    /// <summary>Full validation of typed lines. With a bad line count only the <c>lines</c> issue is returned.</summary>
    public static IReadOnlyList<ValidationIssue> Validate(IReadOnlyList<StockCountLineInput> lines)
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
            var line = lines[i];
            if (line.VariantId < 1)
            {
                issues.Add(new(OpeningBalancePaths.VariantId(i), ValidationIssueCodes.OutOfRange, "variantId must be a positive integer."));
            }

            OpeningBalanceLineRules.ValidateLocation(i, line.Location, issues);
            ValidateCounted(i, line.CountedQuantity, issues);
            if (!Enum.IsDefined(line.Reason))
            {
                issues.Add(new(StockCountPaths.Reason(i), ValidationIssueCodes.InvalidValue, "reason is not a known reason code."));
            }
            else
            {
                ValidateNote(i, line.Reason, line.Note, out _, issues);
            }
        }

        ValidateDuplicates(lines.Select((l, i) => (i, l.VariantId, l.Location)), issues);
        return issues;
    }
}

/// <summary>
/// One line of a count. <see cref="IsOpen"/> is true while the document is SUBMITTED; the filtered unique index on open (variant, location) pairs is what
/// keeps one open count line per variant x location (ADR-048 D3/D9). The id is database-assigned; system and counted quantity never change.
/// </summary>
public sealed class StockCountLine
{
    private StockCountLine() { } // EF Core

    internal StockCountLine(StockCountLineInput input)
    {
        VariantId = input.VariantId;
        Location = input.Location;
        SystemQuantity = input.SystemQuantity;
        CountedQuantity = input.CountedQuantity;
        Reason = input.Reason;
        Note = input.Note;
        IsOpen = true;
    }

    public long Id { get; internal set; }
    public int VariantId { get; private set; }
    public StockLocationCode Location { get; private set; }

    /// <summary>OnHand of the location at count time (read under the WAREHOUSE lock).</summary>
    public Quantity SystemQuantity { get; private set; }

    public Quantity CountedQuantity { get; private set; }
    public StockCountReason Reason { get; private set; }
    public string? Note { get; private set; }
    public bool IsOpen { get; private set; }

    /// <summary>counted - system: positive = surplus, negative = shortage, 0 = nothing to post.</summary>
    public int DifferenceSign => CountedQuantity.CompareTo(SystemQuantity);

    /// <summary>|counted - system|.</summary>
    public Quantity DifferenceMagnitude => DifferenceSign >= 0 ? CountedQuantity - SystemQuantity : SystemQuantity - CountedQuantity;

    internal void Close() => IsOpen = false;
}

/// <summary>
/// Stock count document (ADR-024, ADR-048 D3): SUBMITTED, then exactly one of APPROVED (by someone other than the counter), REJECTED (same) or CANCELLED (by the
/// counter only). The aggregate never touches balances: <see cref="Approve"/> only produces the ADJUSTMENT movements (the difference counted - system at
/// count time, zero differences produce none) that the caller hands to <c>IStockLedger.PostAsync</c> in the same transaction. Check order of every decision:
/// actor (403) first, then state (INVALID_STATE_TRANSITION). Expected failures are returned; programming errors throw.
/// </summary>
public sealed class StockCount
{
    private readonly List<StockCountLine> _lines = [];

    private StockCount() { } // EF Core

    public long Id { get; internal set; }
    public StockCountStatus Status { get; private set; }
    public IReadOnlyList<StockCountLine> Lines => _lines;

    /// <summary>The counter.</summary>
    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>The approver, rejecter or (when cancelled) the counter.</summary>
    public Guid? ClosedByUserId { get; private set; }

    public DateTimeOffset? ClosedAt { get; private set; }

    /// <summary>Incremented on every change so the row's rowversion, hence the ETag (ADR-011), changes.</summary>
    public int Revision { get; private set; }

    public byte[] RowVersion { get; private set; } = [];

    public static DomainResult<StockCount> Create(IReadOnlyList<StockCountLineInput> lines, Guid createdByUserId, DateTimeOffset createdAt)
    {
        StockGuard.NotEmpty(createdByUserId, nameof(createdByUserId));
        StockGuard.Utc(createdAt, nameof(createdAt));

        var issues = StockCountLineRules.Validate(lines);
        if (issues.Count > 0)
        {
            return DomainResult<StockCount>.Failure(DomainError.Validation(issues));
        }

        var count = new StockCount { Status = StockCountStatus.Submitted, CreatedByUserId = createdByUserId, CreatedAt = createdAt, Revision = 1 };
        foreach (var line in lines)
        {
            StockCountLineRules.ValidateNote(0, line.Reason, line.Note, out var note, []);
            count._lines.Add(new StockCountLine(line with { Note = note }));
        }

        return DomainResult<StockCount>.Success(count);
    }

    /// <summary>
    /// SUBMITTED to APPROVED. FOUR_EYES_REQUIRED when <paramref name="approverUserId"/> is the counter, then INVALID_STATE_TRANSITION. Returns one ADJUSTMENT movement
    /// per line with a difference (ADJUSTMENT to the location for a surplus, the location to ADJUSTMENT for a shortage), ordered by variantId then location; the list is
    /// empty when every difference is 0. Nothing changes unless it succeeds.
    /// </summary>
    public DomainResult<IReadOnlyList<StockMovement>> Approve(Guid approverUserId, DateTimeOffset at)
    {
        StockGuard.NotEmpty(approverUserId, nameof(approverUserId));
        StockGuard.Utc(at, nameof(at));

        if (approverUserId == CreatedByUserId)
        {
            return Failure(StockErrorCodes.FourEyesRequired, "The counter cannot approve their own stock count.");
        }

        if (!StockCountStatuses.CanTransition(Status, StockCountStatus.Approved))
        {
            return Failure(StockErrorCodes.InvalidStateTransition, $"Cannot approve a stock count in state {StockCountStatuses.ToWire(Status)}.");
        }

        RequirePersisted();
        var movements = new List<StockMovement>(_lines.Count);
        foreach (var line in _lines.OrderBy(l => l.VariantId).ThenBy(l => l.Location))
        {
            if (line.DifferenceSign == 0)
            {
                continue;
            }

            var created = StockMovement.CreateAdjustment(
                line.VariantId, line.Location, surplus: line.DifferenceSign > 0, line.DifferenceMagnitude,
                new MovementReference(MovementReferenceType.StockCount, Id, line.Id), approverUserId, at);
            if (!created.IsSuccess)
            {
                return DomainResult<IReadOnlyList<StockMovement>>.Failure(created.Error);
            }

            movements.Add(created.Value);
        }

        Close(StockCountStatus.Approved, approverUserId, at);
        return DomainResult<IReadOnlyList<StockMovement>>.Success(movements);
    }

    /// <summary>SUBMITTED to REJECTED by someone other than the counter (FOUR_EYES_REQUIRED), then INVALID_STATE_TRANSITION. Posts nothing.</summary>
    public DomainResult Reject(Guid rejecterUserId, DateTimeOffset at)
    {
        StockGuard.NotEmpty(rejecterUserId, nameof(rejecterUserId));
        StockGuard.Utc(at, nameof(at));

        if (rejecterUserId == CreatedByUserId)
        {
            return DomainResult.Failure(new DomainError(StockErrorCodes.FourEyesRequired, "The counter cannot reject their own stock count."));
        }

        return Decide(StockCountStatus.Rejected, rejecterUserId, at, "reject");
    }

    /// <summary>SUBMITTED to CANCELLED by the counter only (NOT_THE_COUNTER), then INVALID_STATE_TRANSITION. Posts nothing.</summary>
    public DomainResult Cancel(Guid cancellerUserId, DateTimeOffset at)
    {
        StockGuard.NotEmpty(cancellerUserId, nameof(cancellerUserId));
        StockGuard.Utc(at, nameof(at));

        if (cancellerUserId != CreatedByUserId)
        {
            return DomainResult.Failure(new DomainError(StockErrorCodes.NotTheCounter, "Only the counter can cancel a stock count."));
        }

        return Decide(StockCountStatus.Cancelled, cancellerUserId, at, "cancel");
    }

    private DomainResult Decide(StockCountStatus to, Guid userId, DateTimeOffset at, string verb)
    {
        if (!StockCountStatuses.CanTransition(Status, to))
        {
            return DomainResult.Failure(new DomainError(
                StockErrorCodes.InvalidStateTransition, $"Cannot {verb} a stock count in state {StockCountStatuses.ToWire(Status)}."));
        }

        Close(to, userId, at);
        return DomainResult.Success();
    }

    private void Close(StockCountStatus to, Guid userId, DateTimeOffset at)
    {
        Status = to;
        ClosedByUserId = userId;
        ClosedAt = at;
        Revision++;
        foreach (var line in _lines)
        {
            line.Close();
        }
    }

    private static DomainResult<IReadOnlyList<StockMovement>> Failure(string code, string message) =>
        DomainResult<IReadOnlyList<StockMovement>>.Failure(new DomainError(code, message));

    private void RequirePersisted()
    {
        if (Id < 1 || _lines.Count == 0 || _lines.Any(l => l.Id < 1))
        {
            throw new InvalidOperationException("The stock count and its lines must be persisted before movements are built.");
        }
    }
}

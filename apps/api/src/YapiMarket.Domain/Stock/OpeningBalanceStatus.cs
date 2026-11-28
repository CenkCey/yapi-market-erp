namespace YapiMarket.Domain.Stock;

/// <summary>Document state (ADR-020, ADR-041 D13). 0 is unused.</summary>
public enum OpeningBalanceStatus
{
    Draft = 1,
    Posted = 2,
    Cancelled = 3,
}

public static class OpeningBalanceStatuses
{
    public static string ToWire(OpeningBalanceStatus status) => status switch
    {
        OpeningBalanceStatus.Draft => "DRAFT",
        OpeningBalanceStatus.Posted => "POSTED",
        OpeningBalanceStatus.Cancelled => "CANCELLED",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown status."),
    };

    /// <summary>Exact, case-sensitive match.</summary>
    public static bool TryParse(string? wireValue, out OpeningBalanceStatus status)
    {
        switch (wireValue)
        {
            case "DRAFT":
                status = OpeningBalanceStatus.Draft;
                return true;
            case "POSTED":
                status = OpeningBalanceStatus.Posted;
                return true;
            case "CANCELLED":
                status = OpeningBalanceStatus.Cancelled;
                return true;
            default:
                status = default;
                return false;
        }
    }

    /// <summary>The state machine: DRAFT to POSTED and DRAFT to CANCELLED only; every other pair (including staying put) is invalid.</summary>
    public static bool CanTransition(OpeningBalanceStatus from, OpeningBalanceStatus to) =>
        from == OpeningBalanceStatus.Draft && to is OpeningBalanceStatus.Posted or OpeningBalanceStatus.Cancelled;
}

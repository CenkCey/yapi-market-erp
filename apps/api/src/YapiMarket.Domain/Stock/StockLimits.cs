namespace YapiMarket.Domain.Stock;

/// <summary>Business limits of the stock core (ADR-039 D1/D12, contract 0.5.0, user confirmation 2026-11-01).</summary>
public static class StockLimits
{
    /// <summary>Largest single opening-balance line quantity (business limit, far below the decimal(18,3) storage maximum).</summary>
    public const decimal MaxOpeningLineQuantity = 999_999_999.999m;

    public const int MinOpeningLines = 1;

    /// <summary>ADR-039 D12.</summary>
    public const int MaxOpeningLines = 1000;

    /// <summary>ADR-048 D2: a sale has 1..100 lines.</summary>
    public const int MinSaleLines = 1;

    public const int MaxSaleLines = 100;

    /// <summary>A stock count has 1..100 lines (limit chosen like the sale; not in the ADR text, listed in contract 0.5.7).</summary>
    public const int MinCountLines = 1;

    public const int MaxCountLines = 100;

    /// <summary>Count line note length, counted after trimming.</summary>
    public const int MaxCountNoteLength = 500;

    /// <summary>Cancel reason length (ADR-023, ADR-048 D2), counted after trimming.</summary>
    public const int MaxCancelReasonLength = 500;

    /// <summary>Document, line and movement ids are int64 limited to the JavaScript safe-integer range (contract).</summary>
    public const long MaxDocumentId = 9_007_199_254_740_991L;
}

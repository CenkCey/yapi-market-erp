using System.Globalization;

namespace YapiMarket.Application.Stock;

public enum ReportGranularity
{
    Day,
    Week,
    Month,
}

public enum TopVariantSort
{
    Quantity,
    Revenue,
}

public enum ReportDimension
{
    Category,
    Brand,
}

/// <summary>
/// Store-date range of the sales reports (ADR-056): <c>from</c> inclusive, <c>to</c> exclusive, both required <c>YYYY-MM-DD</c> store dates (ADR-032),
/// 1..<see cref="MaxDays"/> days. The UTC bounds come from <see cref="StoreDay.StartOf"/>.
/// </summary>
public readonly record struct ReportRange(DateOnly From, DateOnly To)
{
    public const int MaxDays = 366;

    public DateTimeOffset FromUtc => StoreDay.StartOf(From);

    public DateTimeOffset ToUtc => StoreDay.StartOf(To);

    /// <summary>Parses a store date: exactly <c>YYYY-MM-DD</c> (no time, no offset, no other format).</summary>
    public static bool TryParseDate(string? raw, out DateOnly date) =>
        DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    /// <summary>Validates both dates; the errors are keyed by the parameter name (<c>from</c>, <c>to</c>).</summary>
    public static bool TryCreate(string? from, string? to, out ReportRange range, out IReadOnlyDictionary<string, string[]> errors)
    {
        var found = new Dictionary<string, string[]>(StringComparer.Ordinal);
        range = default;
        DateOnly f = default, t = default;
        var fromOk = from is not null && TryParseDate(from, out f);
        var toOk = to is not null && TryParseDate(to, out t);
        if (!fromOk) found["from"] = [from is null ? "from is required (YYYY-MM-DD)." : "from must be a store date in the form YYYY-MM-DD."];
        if (!toOk) found["to"] = [to is null ? "to is required (YYYY-MM-DD)." : "to must be a store date in the form YYYY-MM-DD."];
        if (fromOk && toOk)
        {
            var days = t.DayNumber - f.DayNumber;
            if (days < 1) found["to"] = ["to must be later than from (to is exclusive)."];
            else if (days > MaxDays) found["to"] = [$"The range must not exceed {MaxDays} days."];
        }

        errors = found;
        if (found.Count > 0)
        {
            return false;
        }

        range = new ReportRange(f, t);
        return true;
    }
}

/// <summary>Bucket arithmetic shared by the report query and its tests: weeks start on Monday, months on the 1st (no DATEFIRST dependence).</summary>
public static class ReportBuckets
{
    public static DateOnly Start(DateOnly date, ReportGranularity granularity) => granularity switch
    {
        ReportGranularity.Day => date,
        ReportGranularity.Week => date.AddDays(-(((int)date.DayOfWeek + 6) % 7)),
        ReportGranularity.Month => new DateOnly(date.Year, date.Month, 1),
        _ => throw new ArgumentOutOfRangeException(nameof(granularity), granularity, "Unknown granularity."),
    };

    public static DateOnly Next(DateOnly bucketStart, ReportGranularity granularity) => granularity switch
    {
        ReportGranularity.Day => bucketStart.AddDays(1),
        ReportGranularity.Week => bucketStart.AddDays(7),
        _ => bucketStart.AddMonths(1),
    };

    /// <summary>Every bucket start from the bucket of <c>from</c> to the bucket of the last day (<c>to</c> - 1), in order. A first week or month may start before <c>from</c>.</summary>
    public static IReadOnlyList<DateOnly> Range(ReportRange range, ReportGranularity granularity)
    {
        var result = new List<DateOnly>();
        var last = Start(range.To.AddDays(-1), granularity);
        for (var b = Start(range.From, granularity); b <= last; b = Next(b, granularity))
        {
            result.Add(b);
        }

        return result;
    }
}

public sealed record SalesSummaryTotals(int CompletedCount, int CompletedLineCount, decimal CompletedTotal, int CancelledCount, decimal CancelledTotal, double CancelRate);

public sealed record SalesSummaryBucket(DateOnly BucketStart, int CompletedCount, int CompletedLineCount, decimal CompletedTotal, int CancelledCount, decimal CancelledTotal);

public sealed record SalesSummaryReport(ReportRange Range, ReportGranularity Granularity, SalesSummaryTotals Totals, IReadOnlyList<SalesSummaryBucket> Buckets);

public sealed record TopVariantItem(
    int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, bool IsActive, decimal Quantity, decimal Revenue, int SaleCount);

public sealed record TopVariantsReport(ReportRange Range, TopVariantSort Sort, IReadOnlyList<TopVariantItem> Items);

/// <summary>One category or brand row; <see cref="Id"/> and <see cref="Name"/> are null for the "no brand" row.</summary>
public sealed record SalesGroupItem(int? Id, string? Name, decimal Revenue, int SaleCount, int LineCount);

public sealed record SalesByGroupReport(ReportRange Range, ReportDimension Dimension, IReadOnlyList<SalesGroupItem> Items);

public sealed record TopVariantsQuery(ReportRange Range, TopVariantSort Sort, int? CategoryId, int? BrandId, int Limit)
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 100;
}

/// <summary>Read port of the sales reports (<c>Reports.View</c>, ADR-056): one read-only statement per report, no transaction, no locks.</summary>
public interface IReportReadQueries
{
    Task<SalesSummaryReport> GetSalesSummaryAsync(ReportRange range, ReportGranularity granularity, CancellationToken cancellationToken = default);

    Task<TopVariantsReport> GetTopVariantsAsync(TopVariantsQuery query, CancellationToken cancellationToken = default);

    Task<SalesByGroupReport> GetSalesByGroupAsync(ReportRange range, ReportDimension dimension, CancellationToken cancellationToken = default);

    Task<ShelfCoverReport> GetShelfCoverAsync(ShelfCoverQuery query, CancellationToken cancellationToken = default);
}

public enum ShelfCoverSortField
{
    DaysOfCover,
    SoldQuantity,
    Sku,
}

public readonly record struct ShelfCoverSort(ShelfCoverSortField Field, bool Descending)
{
    public static ShelfCoverSort Default => new(ShelfCoverSortField.DaysOfCover, false);
}

/// <summary>
/// R4 (ADR-056): shelf cover of the ACTIVE variants over a store-date range. <see cref="Today"/> is the current store date; the elapsed days of the range are cut off at
/// the end of today (<see cref="ElapsedDays"/>), so a range reaching into the future does not dilute the daily average.
/// </summary>
public sealed record ShelfCoverQuery(ReportRange Range, DateOnly Today, int? CategoryId, ShelfCoverSort Sort, int Page, int PageSize)
{
    public int ElapsedDays => ReportRules.ElapsedDays(Range, Today);

    public long Offset => Catalog.PagingRules.GetOffset(Page, PageSize);
}

public static class ReportRules
{
    /// <summary>Days of <c>[from, to)</c> that have started by the end of <paramref name="today"/> (0 when the range lies wholly in the future).</summary>
    public static int ElapsedDays(ReportRange range, DateOnly today) =>
        Math.Max(0, Math.Min(range.To.DayNumber, today.DayNumber + 1) - range.From.DayNumber);

    /// <summary>Average sold per elapsed day rounded to 3 places away from zero; null when no day has elapsed.</summary>
    public static decimal? AveragePerDay(decimal sold, int elapsedDays) =>
        elapsedDays <= 0 ? null : decimal.Round(sold / elapsedDays, 3, MidpointRounding.AwayFromZero);

    /// <summary>Days the shelf stock lasts at the average pace, rounded to 1 decimal away from zero; null when nothing sold or no day elapsed.</summary>
    public static decimal? DaysOfCover(decimal onHand, decimal sold, int elapsedDays) =>
        elapsedDays <= 0 || sold <= 0 ? null : decimal.Round(onHand * elapsedDays / sold, 1, MidpointRounding.AwayFromZero);
}

public sealed record ShelfCoverItem(
    int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, decimal ShelfOnHand, decimal SoldQuantity, decimal? AveragePerDay, decimal? DaysOfCover, decimal? ShelfMinimum);

public sealed record ShelfCoverReport(ReportRange Range, int ElapsedDays, IReadOnlyList<ShelfCoverItem> Items, int TotalCount, int Page, int PageSize);

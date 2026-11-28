using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Stock;

public sealed class SalesSummaryRow
{
    public DateOnly? Bucket { get; set; }
    public int CompletedCount { get; set; }
    public int CompletedLines { get; set; }
    public decimal CompletedTotal { get; set; }
    public int CancelledCount { get; set; }
    public decimal CancelledTotal { get; set; }
}

public sealed class TopVariantRow
{
    public int VariantId { get; set; }
    public string Sku { get; set; } = string.Empty;
    public string FamilyName { get; set; } = string.Empty;
    public int UnitId { get; set; }
    public string UnitCode { get; set; } = string.Empty;
    public string UnitName { get; set; } = string.Empty;
    public bool AllowsFractional { get; set; }
    public bool IsActive { get; set; }
    public decimal Quantity { get; set; }
    public decimal Revenue { get; set; }
    public int SaleCount { get; set; }
}

public sealed class SalesGroupRow
{
    public int? GroupId { get; set; }
    public string? GroupName { get; set; }
    public decimal Revenue { get; set; }
    public int SaleCount { get; set; }
    public int LineCount { get; set; }
}

public sealed class ShelfCoverRow
{
    public int TotalCount { get; set; }
    public int? VariantId { get; set; }
    public string? Sku { get; set; }
    public string? FamilyName { get; set; }
    public int? UnitId { get; set; }
    public string? UnitCode { get; set; }
    public string? UnitName { get; set; }
    public bool? AllowsFractional { get; set; }
    public decimal? OnHand { get; set; }
    public decimal? Sold { get; set; }
    public decimal? ShelfMinimum { get; set; }
}

/// <summary>
/// Sales reports R1 to R3 (ADR-056, <c>Reports.View</c>). Read-only: raw SQL through <c>SqlQueryRaw</c> (no tracking), no transaction, no locks (READ_COMMITTED_SNAPSHOT),
/// a bounded command timeout, ONE statement per report so every number comes from one snapshot. Filters are on the <c>CreatedAt</c> UTC range of the store dates
/// (<see cref="StoreDay.StartOf"/>); buckets are computed in SQL at the store offset. Cancelled sales are excluded from every completed figure and reported
/// separately by creation day; revenue is the sum of <c>SaleLines.Quantity * UnitPrice</c> (the price frozen at sale time), rounded once to 2 places away from zero
/// like the dashboard. Deliberately no reference to the ledger, the threshold evaluators or idempotency code (architecture test).
/// </summary>
public sealed class ReportReadQueries : IReportReadQueries
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    // +03:00 from StoreDay.Offset, rendered once so SQL and C# cannot drift apart.
    private static readonly string OffsetText = (StoreDay.Offset < TimeSpan.Zero ? "-" : "+") + StoreDay.Offset.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    private const string Window = "s.[Status] IN ('COMPLETED', 'CANCELLED') AND s.[CreatedAt] >= @from AND s.[CreatedAt] < @to";

    // Monday 1900-01-01 is the anchor: DATEDIFF(day, anchor, d) % 7 days since Monday, independent of DATEFIRST.
    private static readonly string SummarySql =
        "WITH sale AS (SELECT s.[SaleId], s.[Status], CAST(SWITCHOFFSET(s.[CreatedAt], '" + OffsetText + "') AS date) AS [D], COUNT(*) AS [Lines], " +
        "SUM(l.[Quantity] * l.[UnitPrice]) AS [Total] FROM [dbo].[Sales] AS s JOIN [dbo].[SaleLines] AS l ON l.[SaleId] = s.[SaleId] WHERE " + Window +
        " GROUP BY s.[SaleId], s.[Status], s.[CreatedAt]), " +
        "b AS (SELECT [Status], [Lines], [Total], CASE @granularity WHEN 'day' THEN [D] " +
        "WHEN 'week' THEN DATEADD(day, -(DATEDIFF(day, CAST('19000101' AS date), [D]) % 7), [D]) " +
        "ELSE DATEFROMPARTS(YEAR([D]), MONTH([D]), 1) END AS [Bucket] FROM sale) " +
        "SELECT [Bucket], " +
        "SUM(CASE WHEN [Status] = 'COMPLETED' THEN 1 ELSE 0 END) AS [CompletedCount], " +
        "SUM(CASE WHEN [Status] = 'COMPLETED' THEN [Lines] ELSE 0 END) AS [CompletedLines], " +
        "SUM(CASE WHEN [Status] = 'COMPLETED' THEN [Total] ELSE 0 END) AS [CompletedTotal], " +
        "SUM(CASE WHEN [Status] = 'CANCELLED' THEN 1 ELSE 0 END) AS [CancelledCount], " +
        "SUM(CASE WHEN [Status] = 'CANCELLED' THEN [Total] ELSE 0 END) AS [CancelledTotal] " +
        "FROM b GROUP BY [Bucket]";

    private const string TopSelect =
        "SELECT TOP (@limit) l.[VariantId], v.[Sku], f.[Name] AS [FamilyName], u.[Id] AS [UnitId], u.[Code] AS [UnitCode], u.[Name] AS [UnitName], " +
        "u.[AllowsFractionalQuantity] AS [AllowsFractional], v.[IsActive], SUM(l.[Quantity]) AS [Quantity], SUM(l.[Quantity] * l.[UnitPrice]) AS [Revenue], " +
        "COUNT(*) AS [SaleCount] FROM [dbo].[Sales] AS s JOIN [dbo].[SaleLines] AS l ON l.[SaleId] = s.[SaleId] " +
        "JOIN [dbo].[ProductVariants] AS v ON v.[VariantId] = l.[VariantId] JOIN [dbo].[ProductFamilies] AS f ON f.[Id] = v.[ProductFamilyId] " +
        "JOIN [dbo].[Units] AS u ON u.[Id] = v.[UnitId] " +
        "WHERE s.[Status] = 'COMPLETED' AND s.[CreatedAt] >= @from AND s.[CreatedAt] < @to " +
        "AND (@categoryId IS NULL OR f.[CategoryId] = @categoryId) AND (@brandId IS NULL OR f.[BrandId] = @brandId) " +
        "GROUP BY l.[VariantId], v.[Sku], f.[Name], u.[Id], u.[Code], u.[Name], u.[AllowsFractionalQuantity], v.[IsActive] ";

    private static readonly string TopByQuantitySql = TopSelect + "ORDER BY SUM(l.[Quantity]) DESC, SUM(l.[Quantity] * l.[UnitPrice]) DESC, l.[VariantId]";

    private static readonly string TopByRevenueSql = TopSelect + "ORDER BY SUM(l.[Quantity] * l.[UnitPrice]) DESC, SUM(l.[Quantity]) DESC, l.[VariantId]";

    private const string GroupFrom =
        "FROM [dbo].[Sales] AS s JOIN [dbo].[SaleLines] AS l ON l.[SaleId] = s.[SaleId] " +
        "JOIN [dbo].[ProductVariants] AS v ON v.[VariantId] = l.[VariantId] JOIN [dbo].[ProductFamilies] AS f ON f.[Id] = v.[ProductFamilyId] ";

    private const string GroupWhere = "WHERE s.[Status] = 'COMPLETED' AND s.[CreatedAt] >= @from AND s.[CreatedAt] < @to ";

    private const string GroupMetrics =
        "SUM(l.[Quantity] * l.[UnitPrice]) AS [Revenue], COUNT(DISTINCT s.[SaleId]) AS [SaleCount], COUNT(*) AS [LineCount] ";

    private const string ByCategorySql =
        "SELECT c.[Id] AS [GroupId], c.[Name] AS [GroupName], " + GroupMetrics + GroupFrom + "JOIN [dbo].[Categories] AS c ON c.[Id] = f.[CategoryId] " + GroupWhere +
        "GROUP BY c.[Id], c.[Name] ORDER BY SUM(l.[Quantity] * l.[UnitPrice]) DESC, c.[Name], c.[Id]";

    // The brand is optional: a family without one is its own row (GroupId and GroupName null), sorted by revenue like the others.
    private const string ByBrandSql =
        "SELECT br.[Id] AS [GroupId], br.[Name] AS [GroupName], " + GroupMetrics + GroupFrom + "LEFT JOIN [dbo].[Brands] AS br ON br.[Id] = f.[BrandId] " + GroupWhere +
        "GROUP BY br.[Id], br.[Name] ORDER BY SUM(l.[Quantity] * l.[UnitPrice]) DESC, br.[Name], br.[Id]";

    // R4: ONE statement. cov = every active variant with its shelf on hand (SHELF_AREA balance, no row = 0) and the quantity sold in the range; the page is a ROW_NUMBER
    // window of the whitelisted order, and the total count rides on the same statement (a LEFT JOIN keeps one row when the page is empty). Cover is only used for ordering:
    // ROUND(onHand * elapsedDays / sold, 1) when something sold and a day has elapsed, else NULL (sorted last).
    private static string ShelfCoverSql(string orderBy) =>
        "WITH sold AS (SELECT l.[VariantId], SUM(l.[Quantity]) AS [Sold] FROM [dbo].[Sales] AS s JOIN [dbo].[SaleLines] AS l ON l.[SaleId] = s.[SaleId] " +
        "WHERE s.[Status] = 'COMPLETED' AND s.[CreatedAt] >= @from AND s.[CreatedAt] < @to GROUP BY l.[VariantId]), " +
        "cov AS (SELECT v.[VariantId], v.[Sku], f.[Name] AS [FamilyName], u.[Id] AS [UnitId], u.[Code] AS [UnitCode], u.[Name] AS [UnitName], u.[AllowsFractionalQuantity] AS [AllowsFractional], " +
        "COALESCE(b.[OnHand], 0) AS [OnHand], COALESCE(sold.[Sold], 0) AS [Sold], v.[ShelfMinimum], " +
        "CASE WHEN @elapsed > 0 AND COALESCE(sold.[Sold], 0) > 0 THEN ROUND(COALESCE(b.[OnHand], 0) * @elapsed / sold.[Sold], 1) END AS [Cover] " +
        "FROM [dbo].[ProductVariants] AS v JOIN [dbo].[ProductFamilies] AS f ON f.[Id] = v.[ProductFamilyId] JOIN [dbo].[Units] AS u ON u.[Id] = v.[UnitId] " +
        "LEFT JOIN [dbo].[StockBalances] AS b ON b.[VariantId] = v.[VariantId] AND b.[LocationId] = " + StockLocationIds.ShelfArea + " " +
        "LEFT JOIN sold ON sold.[VariantId] = v.[VariantId] " +
        "WHERE v.[IsActive] = 1 AND (@categoryId IS NULL OR f.[CategoryId] = @categoryId)), " +
        "n AS (SELECT COUNT(*) AS [TotalCount] FROM cov), " +
        "p AS (SELECT *, ROW_NUMBER() OVER (ORDER BY " + orderBy + ") AS [Rn] FROM cov) " +
        "SELECT n.[TotalCount], p.[VariantId], p.[Sku], p.[FamilyName], p.[UnitId], p.[UnitCode], p.[UnitName], p.[AllowsFractional], p.[OnHand], p.[Sold], p.[ShelfMinimum] " +
        "FROM n LEFT JOIN p ON p.[Rn] > @offset AND p.[Rn] <= @offset + @size ORDER BY p.[Rn]";

    private static readonly Dictionary<(ShelfCoverSortField, bool), string> CoverSql = new()
    {
        [(ShelfCoverSortField.DaysOfCover, false)] = ShelfCoverSql("CASE WHEN [Cover] IS NULL THEN 1 ELSE 0 END, [Cover], [VariantId]"),
        [(ShelfCoverSortField.DaysOfCover, true)] = ShelfCoverSql("CASE WHEN [Cover] IS NULL THEN 1 ELSE 0 END, [Cover] DESC, [VariantId]"),
        [(ShelfCoverSortField.SoldQuantity, false)] = ShelfCoverSql("[Sold], [VariantId]"),
        [(ShelfCoverSortField.SoldQuantity, true)] = ShelfCoverSql("[Sold] DESC, [VariantId]"),
        [(ShelfCoverSortField.Sku, false)] = ShelfCoverSql("[Sku], [VariantId]"),
        [(ShelfCoverSortField.Sku, true)] = ShelfCoverSql("[Sku] DESC, [VariantId]"),
    };

    private readonly YapiMarketDbContext _db;

    public ReportReadQueries(YapiMarketDbContext db) => _db = db;

    private static decimal Money(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    private static SqlParameter[] Window2(ReportRange range, params SqlParameter[] more) =>
        [new SqlParameter("@from", range.FromUtc), new SqlParameter("@to", range.ToUtc), .. more];

    public async Task<SalesSummaryReport> GetSalesSummaryAsync(ReportRange range, ReportGranularity granularity, CancellationToken cancellationToken = default)
    {
        _db.Database.SetCommandTimeout(CommandTimeout);
        var wire = granularity switch { ReportGranularity.Day => "day", ReportGranularity.Week => "week", _ => "month" };
        var rows = await _db.Database.SqlQueryRaw<SalesSummaryRow>(SummarySql, Window2(range, new SqlParameter("@granularity", wire))).ToListAsync(cancellationToken);

        var byBucket = rows.Where(r => r.Bucket is not null).ToDictionary(r => r.Bucket!.Value);
        var buckets = ReportBuckets.Range(range, granularity).Select(b => byBucket.TryGetValue(b, out var r)
            ? new SalesSummaryBucket(b, r.CompletedCount, r.CompletedLines, Money(r.CompletedTotal), r.CancelledCount, Money(r.CancelledTotal))
            : new SalesSummaryBucket(b, 0, 0, 0m, 0, 0m)).ToList();

        // Totals are the sum of the already rounded bucket totals, so the buckets always add up to the totals (review S1).
        var completed = buckets.Sum(b => b.CompletedCount);
        var cancelled = buckets.Sum(b => b.CancelledCount);
        var rate = completed + cancelled == 0 ? 0d : Math.Round((double)cancelled / (completed + cancelled), 4, MidpointRounding.AwayFromZero);
        var totals = new SalesSummaryTotals(completed, buckets.Sum(b => b.CompletedLineCount), buckets.Sum(b => b.CompletedTotal), cancelled, buckets.Sum(b => b.CancelledTotal), rate);
        return new SalesSummaryReport(range, granularity, totals, buckets);
    }

    public async Task<TopVariantsReport> GetTopVariantsAsync(TopVariantsQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        _db.Database.SetCommandTimeout(CommandTimeout);
        var sql = query.Sort == TopVariantSort.Quantity ? TopByQuantitySql : TopByRevenueSql;
        var rows = await _db.Database.SqlQueryRaw<TopVariantRow>(sql, Window2(query.Range,
            new SqlParameter("@limit", query.Limit),
            new SqlParameter("@categoryId", (object?)query.CategoryId ?? DBNull.Value),
            new SqlParameter("@brandId", (object?)query.BrandId ?? DBNull.Value))).ToListAsync(cancellationToken);
        var items = rows.Select(r => new TopVariantItem(
            r.VariantId, r.Sku, r.FamilyName, new StockUnitSummary(r.UnitId, r.UnitCode, r.UnitName, r.AllowsFractional), r.IsActive, r.Quantity, Money(r.Revenue), r.SaleCount)).ToList();
        return new TopVariantsReport(query.Range, query.Sort, items);
    }

    public async Task<SalesByGroupReport> GetSalesByGroupAsync(ReportRange range, ReportDimension dimension, CancellationToken cancellationToken = default)
    {
        _db.Database.SetCommandTimeout(CommandTimeout);
        var sql = dimension == ReportDimension.Category ? ByCategorySql : ByBrandSql;
        var rows = await _db.Database.SqlQueryRaw<SalesGroupRow>(sql, Window2(range)).ToListAsync(cancellationToken);
        return new SalesByGroupReport(range, dimension, rows.Select(r => new SalesGroupItem(r.GroupId, r.GroupName, Money(r.Revenue), r.SaleCount, r.LineCount)).ToList());
    }

    public async Task<ShelfCoverReport> GetShelfCoverAsync(ShelfCoverQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        _db.Database.SetCommandTimeout(CommandTimeout);
        var elapsed = query.ElapsedDays;
        var rows = await _db.Database.SqlQueryRaw<ShelfCoverRow>(CoverSql[(query.Sort.Field, query.Sort.Descending)], Window2(query.Range,
            new SqlParameter("@elapsed", elapsed),
            new SqlParameter("@categoryId", (object?)query.CategoryId ?? DBNull.Value),
            new SqlParameter("@offset", query.Offset),
            new SqlParameter("@size", (long)query.PageSize))).ToListAsync(cancellationToken);
        var items = rows.Where(r => r.VariantId is not null).Select(r =>
        {
            var onHand = r.OnHand ?? 0m;
            var sold = r.Sold ?? 0m;
            return new ShelfCoverItem(r.VariantId!.Value, r.Sku!, r.FamilyName!, new StockUnitSummary(r.UnitId!.Value, r.UnitCode!, r.UnitName!, r.AllowsFractional!.Value),
                onHand, sold, ReportRules.AveragePerDay(sold, elapsed), ReportRules.DaysOfCover(onHand, sold, elapsed), r.ShelfMinimum);
        }).ToList();
        return new ShelfCoverReport(query.Range, elapsed, items, rows.Count == 0 ? 0 : rows[0].TotalCount, query.Page, query.PageSize);
    }
}

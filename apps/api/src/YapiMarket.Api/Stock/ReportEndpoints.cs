using System.Globalization;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Catalog;
using YapiMarket.Api.Http;
using YapiMarket.Application.Stock;

namespace YapiMarket.Api.Stock;

/// <summary>
/// Sales reports R1 to R3 (contract 0.5.22, ADR-056, R1 to R4): read-only, permission <c>Reports.View</c>. Check order: 401, 403, 400. <c>from</c> (inclusive) and <c>to</c>
/// (exclusive) are required store dates <c>YYYY-MM-DD</c>, 1..366 days. Query parameters sent twice or with an unknown enum value are 400.
/// </summary>
public static class ReportEndpoints
{
    public const string GetSalesSummaryReport = "getSalesSummaryReport";
    public const string GetTopVariantsReport = "getTopVariantsReport";
    public const string GetSalesByGroupReport = "getSalesByGroupReport";
    public const string GetShelfCoverReport = "getShelfCoverReport";

    public static IEndpointRouteBuilder MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/reports/sales/summary", SummaryAsync).WithName(GetSalesSummaryReport).RequireAuthorization(Permissions.ReportsView);
        app.MapGet("/api/v1/reports/sales/top-variants", TopAsync).WithName(GetTopVariantsReport).RequireAuthorization(Permissions.ReportsView);
        app.MapGet("/api/v1/reports/sales/by-group", ByGroupAsync).WithName(GetSalesByGroupReport).RequireAuthorization(Permissions.ReportsView);
        app.MapGet("/api/v1/reports/shelf-cover", ShelfCoverAsync).WithName(GetShelfCoverReport).RequireAuthorization(Permissions.ReportsView);
        return app;
    }

    private static ReportRange? Range(QueryReader r)
    {
        var from = r.OptionalText("from");
        var to = r.OptionalText("to");
        if (ReportRange.TryCreate(from, to, out var range, out var errors))
        {
            return range;
        }

        foreach (var (name, messages) in errors)
        {
            if (!r.Errors.ContainsKey(name)) r.Error(name, messages[0]); // a repeated parameter already carries its own error
        }

        return null;
    }

    private static IResult Invalid(QueryReader r) => new ProblemResult(c => Problems.ValidationFailed(c, r.Errors));

    private static async Task<IResult> SummaryAsync(HttpContext http, IReportReadQueries reads, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var range = Range(r);
        ReportGranularity granularity = ReportGranularity.Day;
        if (r.OptionalText("granularity") is { } raw)
        {
            switch (raw)
            {
                case "day": break;
                case "week": granularity = ReportGranularity.Week; break;
                case "month": granularity = ReportGranularity.Month; break;
                default: r.Error("granularity", "granularity must be day, week or month."); break;
            }
        }

        if (!r.IsValid || range is null)
        {
            return Invalid(r);
        }

        var s = await reads.GetSalesSummaryAsync(range.Value, granularity, ct);
        return TypedResults.Ok(new SalesSummaryDto(
            Date(s.Range.From), Date(s.Range.To), granularity.ToString().ToLowerInvariant(),
            new SalesSummaryTotalsDto(s.Totals.CompletedCount, s.Totals.CompletedLineCount, s.Totals.CompletedTotal, s.Totals.CancelledCount, s.Totals.CancelledTotal, s.Totals.CancelRate),
            s.Buckets.Select(b => new SalesSummaryBucketDto(Date(b.BucketStart), b.CompletedCount, b.CompletedLineCount, b.CompletedTotal, b.CancelledCount, b.CancelledTotal)).ToList()));
    }

    private static async Task<IResult> TopAsync(HttpContext http, IReportReadQueries reads, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var range = Range(r);
        var sort = TopVariantSort.Quantity;
        var sortWire = "-quantity";
        if (r.OptionalText("sort") is { } rawSort)
        {
            if (rawSort == "-revenue") { sort = TopVariantSort.Revenue; sortWire = rawSort; }
            else if (rawSort != "-quantity") r.Error("sort", "sort must be -quantity or -revenue.");
        }

        var categoryId = r.OptionalId("categoryId");
        var brandId = r.OptionalId("brandId");
        var limit = r.OptionalInt("limit", 1, TopVariantsQuery.MaxLimit) ?? TopVariantsQuery.DefaultLimit;
        if (!r.IsValid || range is null)
        {
            return Invalid(r);
        }

        var report = await reads.GetTopVariantsAsync(new TopVariantsQuery(range.Value, sort, categoryId, brandId, limit), ct);
        return TypedResults.Ok(new TopVariantsDto(Date(report.Range.From), Date(report.Range.To), sortWire,
            report.Items.Select(i => new TopVariantItemDto(i.VariantId, i.Sku, i.ProductFamilyName, i.Unit, i.IsActive, i.Quantity.ToString("F3", CultureInfo.InvariantCulture), i.Revenue, i.SaleCount)).ToList()));
    }

    private static async Task<IResult> ByGroupAsync(HttpContext http, IReportReadQueries reads, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var range = Range(r);
        var dimension = ReportDimension.Category;
        var raw = r.OptionalText("dimension");
        if (raw == "category") dimension = ReportDimension.Category;
        else if (raw == "brand") dimension = ReportDimension.Brand;
        else if (!r.Errors.ContainsKey("dimension")) r.Error("dimension", "dimension is required and must be category or brand.");

        if (!r.IsValid || range is null)
        {
            return Invalid(r);
        }

        var report = await reads.GetSalesByGroupAsync(range.Value, dimension, ct);
        return TypedResults.Ok(new SalesByGroupDto(Date(report.Range.From), Date(report.Range.To), raw!,
            report.Items.Select(i => new SalesGroupItemDto(i.Id, i.Name, i.Revenue, i.SaleCount, i.LineCount)).ToList()));
    }

    private static readonly Dictionary<string, ShelfCoverSort> CoverSorts = BuildCoverSorts();

    private static Dictionary<string, ShelfCoverSort> BuildCoverSorts()
    {
        var result = new Dictionary<string, ShelfCoverSort>(StringComparer.Ordinal);
        foreach (var (name, field) in new[] { ("daysOfCover", ShelfCoverSortField.DaysOfCover), ("soldQuantity", ShelfCoverSortField.SoldQuantity), ("sku", ShelfCoverSortField.Sku) })
        {
            result[name] = new ShelfCoverSort(field, false);
            result["-" + name] = new ShelfCoverSort(field, true);
        }

        return result;
    }

    private static async Task<IResult> ShelfCoverAsync(HttpContext http, IReportReadQueries reads, TimeProvider clock, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var range = Range(r);
        var categoryId = r.OptionalId("categoryId");
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(CoverSorts, ShelfCoverSort.Default);
        if (!r.IsValid || range is null)
        {
            return Invalid(r);
        }

        var today = StoreDay.Of(clock.GetUtcNow()).Date;
        var report = await reads.GetShelfCoverAsync(new ShelfCoverQuery(range.Value, today, categoryId, sort, page, pageSize), ct);
        string Q(decimal v) => v.ToString("F3", CultureInfo.InvariantCulture);
        return TypedResults.Ok(new ShelfCoverPageDto(Date(report.Range.From), Date(report.Range.To), report.ElapsedDays,
            report.Items.Select(i => new ShelfCoverItemDto(i.VariantId, i.Sku, i.ProductFamilyName, i.Unit, Q(i.ShelfOnHand), Q(i.SoldQuantity),
                i.AveragePerDay is { } avg ? Q(avg) : null, i.DaysOfCover is { } cover ? (double)cover : null, i.ShelfMinimum is { } min ? Q(min) : null)).ToList(),
            report.TotalCount, report.Page, report.PageSize));
    }

    private static string Date(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed class ProblemResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }
}

internal sealed record SalesSummaryTotalsDto(int CompletedCount, int CompletedLineCount, decimal CompletedTotal, int CancelledCount, decimal CancelledTotal, double CancelRate);

internal sealed record SalesSummaryBucketDto(string BucketStart, int CompletedCount, int CompletedLineCount, decimal CompletedTotal, int CancelledCount, decimal CancelledTotal);

internal sealed record SalesSummaryDto(string From, string To, string Granularity, SalesSummaryTotalsDto Totals, IReadOnlyList<SalesSummaryBucketDto> Buckets);

internal sealed record TopVariantItemDto(int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, bool IsActive, string Quantity, decimal Revenue, int SaleCount);

internal sealed record TopVariantsDto(string From, string To, string Sort, IReadOnlyList<TopVariantItemDto> Items);

internal sealed record SalesGroupItemDto(int? Id, string? Name, decimal Revenue, int SaleCount, int LineCount);

internal sealed record SalesByGroupDto(string From, string To, string Dimension, IReadOnlyList<SalesGroupItemDto> Items);

internal sealed record ShelfCoverItemDto(
    int VariantId, string Sku, string ProductFamilyName, StockUnitSummary Unit, string ShelfOnHand, string SoldQuantity, string? AveragePerDay, double? DaysOfCover, string? ShelfMinimum);

internal sealed record ShelfCoverPageDto(string From, string To, int ElapsedDays, IReadOnlyList<ShelfCoverItemDto> Items, int TotalCount, int Page, int PageSize);

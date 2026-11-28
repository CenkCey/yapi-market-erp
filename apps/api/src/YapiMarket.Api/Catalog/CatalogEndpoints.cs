using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Application.Catalog;

namespace YapiMarket.Api.Catalog;

/// <summary>Contract 0.5.5 <c>ShelfAssignment</c>: instants are UTC (<c>Z</c>).</summary>
internal sealed record ShelfAssignmentDto(ShelfSummary Shelf, DateTime AssignedAt, DateTime? EndedAt);

/// <summary>Contract 0.5.5 <c>ShelfAssignmentList</c>.</summary>
internal sealed record ShelfAssignmentListDto(IReadOnlyList<ShelfAssignmentDto> Items);

/// <summary>
/// Catalog read endpoints (contract openapi.yaml 0.3.0, ERP-005). Endpoints never touch the database; they use ICatalogQueries.
/// Check order 401 -> 403 -> 400 -> 404: authentication/authorization run in middleware (RequireAuthorization) before any handler,
/// so parameters are only validated for authorized callers.
/// </summary>
public static class CatalogEndpoints
{
    public const string GetVariantById = "getVariantById";
    public const string ListVariants = "listVariants";
    public const string ListCategories = "listCategories";
    public const string ListBrands = "listBrands";
    public const string ListUnits = "listUnits";
    public const string ListShelves = "listShelves";
    public const string ListVariantShelfAssignments = "listVariantShelfAssignments";

    private static readonly Dictionary<string, VariantSort> VariantSorts = BuildSorts(
        new Dictionary<string, VariantSortField>
        {
            ["variantId"] = VariantSortField.VariantId,
            ["sku"] = VariantSortField.Sku,
            ["productFamilyName"] = VariantSortField.ProductFamilyName,
            ["salesPrice"] = VariantSortField.SalesPrice,
        },
        (f, d) => new VariantSort(f, d));

    private static readonly Dictionary<string, CategorySort> CategorySorts = BuildSorts(
        new Dictionary<string, CategorySortField>
        {
            ["name"] = CategorySortField.Name,
            ["categoryId"] = CategorySortField.CategoryId,
        },
        (f, d) => new CategorySort(f, d));

    private static readonly Dictionary<string, BrandSort> BrandSorts = BuildSorts(
        new Dictionary<string, BrandSortField>
        {
            ["name"] = BrandSortField.Name,
            ["brandId"] = BrandSortField.BrandId,
        },
        (f, d) => new BrandSort(f, d));

    private static readonly Dictionary<string, UnitSort> UnitSorts = BuildSorts(
        new Dictionary<string, UnitSortField>
        {
            ["code"] = UnitSortField.Code,
            ["name"] = UnitSortField.Name,
            ["unitId"] = UnitSortField.UnitId,
        },
        (f, d) => new UnitSort(f, d));

    private static readonly Dictionary<string, ShelfSort> ShelfSorts = BuildSorts(
        new Dictionary<string, ShelfSortField>
        {
            ["code"] = ShelfSortField.Code,
            ["shelfId"] = ShelfSortField.ShelfId,
        },
        (f, d) => new ShelfSort(f, d));

    /// <summary>Whitelisted wire values for each list (field and -field); exposed for tests and documentation.</summary>
    public static IReadOnlyCollection<string> VariantSortValues => VariantSorts.Keys;

    private static Dictionary<string, TSort> BuildSorts<TField, TSort>(
        Dictionary<string, TField> fields, Func<TField, SortDirection, TSort> create)
    {
        var result = new Dictionary<string, TSort>(StringComparer.Ordinal);
        foreach (var (name, field) in fields)
        {
            result[name] = create(field, SortDirection.Ascending);
            result["-" + name] = create(field, SortDirection.Descending);
        }

        return result;
    }

    public static IEndpointRouteBuilder MapCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1").RequireAuthorization(Permissions.CatalogRead);

        // variantId is bound as a raw string on purpose (R4): a route constraint mismatch would produce 404 instead of 400.
        group.MapGet("/variants/{variantId}", GetVariantByIdAsync).WithName(GetVariantById).RequireAuthorization(Permissions.StockRead) // ADR-040 D8: Catalog.Read (group) AND Stock.Read
            .Describe<YapiMarket.Api.Stock.ProductVariantDetailDto>(notFound: true);
        group.MapGet("/variants", ListVariantsAsync).WithName(ListVariants)
            .Describe<PagedResult<ProductVariantListItem>>();
        group.MapGet("/categories", ListCategoriesAsync).WithName(ListCategories)
            .Describe<PagedResult<CategoryListItem>>();
        group.MapGet("/brands", ListBrandsAsync).WithName(ListBrands)
            .Describe<PagedResult<BrandListItemDto>>();
        group.MapGet("/units", ListUnitsAsync).WithName(ListUnits)
            .Describe<PagedResult<UnitListItem>>();
        group.MapGet("/shelves", ListShelvesAsync).WithName(ListShelves)
            .Describe<PagedResult<ShelfDto>>();
        group.MapGet("/variants/{variantId}/shelf-assignments", ListVariantShelfAssignmentsAsync).WithName(ListVariantShelfAssignments)
            .Describe<ShelfAssignmentListDto>(notFound: true);
        return app;
    }

    // Response metadata for the runtime OpenAPI document (handlers return IResult, so it cannot be inferred).
    private static RouteHandlerBuilder Describe<TOk>(this RouteHandlerBuilder builder, bool notFound = false)
    {
        builder.Produces<TOk>(StatusCodes.Status200OK, "application/json")
            .Produces<ProblemBody>(StatusCodes.Status400BadRequest, Problems.ContentType)
            .Produces<ProblemBody>(StatusCodes.Status401Unauthorized, Problems.ContentType)
            .Produces<ProblemBody>(StatusCodes.Status403Forbidden, Problems.ContentType);
        if (notFound)
        {
            builder.Produces<ProblemBody>(StatusCodes.Status404NotFound, Problems.ContentType);
        }

        return builder;
    }

    private static async Task<IResult> GetVariantByIdAsync(
        HttpContext http, string variantId, ICatalogQueries queries, YapiMarket.Application.Stock.IStockReadQueries stockReads, ICatalogWriteStore tags, CancellationToken ct)
    {
        if (!QueryReader.TryParseVariantId(variantId, out var id))
        {
            return Failure(http, new Dictionary<string, string[]>
            {
                ["variantId"] = [$"'{variantId}' is not a valid positive integer (digits only, 1 to 2147483647)."],
            });
        }

        // The ETag is read BEFORE the data: a write in between makes the tag older than the data, so a client that sends it gets 409, never a silent overwrite.
        var tag = await tags.GetVariantTagAsync(id, ct);
        var variant = tag is null ? null : await queries.GetVariantByIdAsync(id, ct);
        var stock = variant is null ? null : await stockReads.GetVariantStockAsync(id, ct); // null only when the variant vanished in between
        if (variant is null || stock is null)
        {
            return ProblemResult(http, StatusCodes.Status404NotFound, ErrorCodes.VariantNotFound,
                "Variant not found", $"No product variant exists with VariantId {id}.");
        }

        http.Response.Headers.ETag = tag!.Value.ToHeaderValue();
        return TypedResults.Ok(YapiMarket.Api.Stock.StockDtos.Map(variant, stock));
    }

    private static async Task<IResult> ListVariantsAsync(HttpContext http, ICatalogQueries queries, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(VariantSorts, VariantSort.Default);
        var categoryId = r.OptionalId("categoryId");
        var brandId = r.OptionalId("brandId");
        var productFamilyId = r.OptionalId("productFamilyId");
        var isActive = r.OptionalBool("isActive");
        if (!r.IsValid)
        {
            return Failure(http, r.Errors);
        }

        return TypedResults.Ok(await queries.ListVariantsAsync(
            new VariantListQuery(page, pageSize, sort, categoryId, brandId, productFamilyId, isActive), ct));
    }

    private static async Task<IResult> ListCategoriesAsync(HttpContext http, ICatalogQueries queries, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(CategorySorts, CategorySort.Default);
        if (!r.IsValid)
        {
            return Failure(http, r.Errors);
        }

        return TypedResults.Ok(await queries.ListCategoriesAsync(new CategoryListQuery(page, pageSize, sort), ct));
    }

    private static async Task<IResult> ListBrandsAsync(HttpContext http, ICatalogQueries queries, ICatalogWriteStore tags, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(BrandSorts, BrandSort.Default);
        if (!r.IsValid)
        {
            return Failure(http, r.Errors);
        }

        var result = await queries.ListBrandsAsync(new BrandListQuery(page, pageSize, sort), ct);
        var etags = await tags.GetBrandTagsAsync(result.Items.Select(b => b.BrandId).ToList(), ct); // brands are never deleted
        return TypedResults.Ok(new PagedResult<BrandListItemDto>(
            result.Items.Select(b => new BrandListItemDto(etags[b.BrandId].ToHeaderValue(), b.BrandId, b.Name)).ToList(), result.TotalCount, result.Page, result.PageSize));
    }

    private static async Task<IResult> ListShelvesAsync(HttpContext http, ICatalogShelfStore shelves, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(ShelfSorts, ShelfSort.Default);
        var isActive = r.OptionalBool("isActive");
        if (!r.IsValid)
        {
            return Failure(http, r.Errors);
        }

        var result = await shelves.ListAsync(new ShelfListQuery(page, pageSize, sort, isActive), ct);
        return TypedResults.Ok(new PagedResult<ShelfDto>(result.Items.Select(CatalogWriteEndpoints.ShelfOf).ToList(), result.TotalCount, result.Page, result.PageSize));
    }

    private static async Task<IResult> ListVariantShelfAssignmentsAsync(HttpContext http, string variantId, ICatalogShelfStore shelves, CancellationToken ct)
    {
        if (!QueryReader.TryParseVariantId(variantId, out var id))
        {
            return Failure(http, new Dictionary<string, string[]>
            {
                ["variantId"] = [$"'{variantId}' is not a valid positive integer (digits only, 1 to 2147483647)."],
            });
        }

        if (await shelves.ListAssignmentsAsync(id, ct) is not { } items)
        {
            return ProblemResult(http, StatusCodes.Status404NotFound, ErrorCodes.VariantNotFound,
                "Variant not found", $"No product variant exists with VariantId {id}.");
        }

        return TypedResults.Ok(new ShelfAssignmentListDto(items.Select(a => new ShelfAssignmentDto(a.Shelf, a.AssignedAt.UtcDateTime, a.EndedAt?.UtcDateTime)).ToList()));
    }

    private static async Task<IResult> ListUnitsAsync(HttpContext http, ICatalogQueries queries, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(UnitSorts, UnitSort.Default);
        if (!r.IsValid)
        {
            return Failure(http, r.Errors);
        }

        return TypedResults.Ok(await queries.ListUnitsAsync(new UnitListQuery(page, pageSize, sort), ct));
    }

    private static IResult Failure(HttpContext http, IDictionary<string, string[]> errors) =>
        new ProblemResultImpl(http2 => Problems.ValidationFailed(http2, errors));

    private static IResult ProblemResult(HttpContext http, int status, string code, string title, string detail) =>
        new ProblemResultImpl(http2 => Problems.WriteAsync(http2, status, code, title, detail));

    private sealed class ProblemResultImpl(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }
}

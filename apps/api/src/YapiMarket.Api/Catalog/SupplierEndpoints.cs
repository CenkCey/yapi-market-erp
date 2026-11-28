using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;

namespace YapiMarket.Api.Catalog;

/// <summary>Contract 0.5.12 wire shape of a supplier (list item, read and the answer of the supplier writes); <c>etag</c> repeats the ETag header.</summary>
internal sealed record SupplierDto(
    int SupplierId, string Code, string Name, string? ContactName, string? Phone, string? Email, string? Address, bool IsActive, string Etag);

/// <summary>
/// The supplier operations of contract 0.5.12 (ADR-050 S1). Same pipeline as the other catalog writes: 401, CSRF 403 (cookie), permission 403
/// (<c>Supplier.Manage</c>), then 415 / 400 here, then 404, 428, 409 STALE_VERSION, 400 (semantic), 409 DUPLICATE_VALUE in the handler.
/// Reads need <c>Catalog.Read</c>.
/// </summary>
public static partial class CatalogWriteEndpoints
{
    public const string ListSuppliers = "listSuppliers";
    public const string GetSupplierById = "getSupplierById";
    public const string CreateSupplier = "createSupplier";
    public const string UpdateSupplier = "updateSupplier";
    public const string DeactivateSupplier = "deactivateSupplier";
    public const string ListVariantSuppliers = "listVariantSuppliers";
    public const string ReplaceVariantSuppliers = "replaceVariantSuppliers";

    private const string SupplierName = "supplierId";

    private static readonly (string, BodyKind)[] SupplierMembers =
    [
        ("code", BodyKind.Text), ("name", BodyKind.Text), ("contactName", BodyKind.NullableText), ("phone", BodyKind.NullableText),
        ("email", BodyKind.NullableText), ("address", BodyKind.NullableText),
    ];

    private static readonly (string, BodyKind)[] VariantSuppliersMembers = [("suppliers", BodyKind.SupplierList)];

    private static readonly Dictionary<string, SupplierSort> SupplierSorts = BuildSupplierSorts();

    private static Dictionary<string, SupplierSort> BuildSupplierSorts()
    {
        var result = new Dictionary<string, SupplierSort>(StringComparer.Ordinal);
        foreach (var (name, field) in new[] { ("code", SupplierSortField.Code), ("name", SupplierSortField.Name), ("supplierId", SupplierSortField.SupplierId) })
        {
            result[name] = new SupplierSort(field, SortDirection.Ascending);
            result["-" + name] = new SupplierSort(field, SortDirection.Descending);
        }

        return result;
    }

    private static void MapSupplierEndpoints(IEndpointRouteBuilder app, RouteGroupBuilder read)
    {
        var write = app.MapGroup("/api/v1").RequireAuthorization(Permissions.SupplierManage);
        write.MapPost("/suppliers", CreateSupplierAsync).WithName(CreateSupplier);
        write.MapPut("/suppliers/{supplierId}", UpdateSupplierAsync).WithName(UpdateSupplier);
        write.MapPost("/suppliers/{supplierId}/deactivate", DeactivateSupplierAsync).WithName(DeactivateSupplier);
        write.MapPut("/variants/{variantId}/suppliers", ReplaceVariantSuppliersAsync).WithName(ReplaceVariantSuppliers);

        read.MapGet("/suppliers", ListSuppliersAsync).WithName(ListSuppliers);
        read.MapGet("/suppliers/{supplierId}", GetSupplierAsync).WithName(GetSupplierById);
        read.MapGet("/variants/{variantId}/suppliers", ListVariantSuppliersAsync).WithName(ListVariantSuppliers);
    }

    // ---------- reads ----------

    private static async Task<IResult> ListSuppliersAsync(HttpContext http, ISupplierStore suppliers, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(SupplierSorts, SupplierSort.Default);
        var isActive = r.OptionalBool("isActive");
        if (!r.IsValid) return Problem(c => Problems.ValidationFailed(c, r.Errors));

        var result = await suppliers.ListAsync(new SupplierListQuery(page, pageSize, sort, isActive), ct);
        return Results.Json(new PagedResult<SupplierDto>(result.Items.Select(SupplierOf).ToList(), result.TotalCount, result.Page, result.PageSize));
    }

    private static async Task<IResult> GetSupplierAsync(HttpContext http, string supplierId, ISupplierStore suppliers, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (PathId(supplierId, SupplierName, errors) is not { } id) return Problem(c => Problems.ValidationFailed(c, errors));

        return await suppliers.GetAsync(id, ct) is { } view
            ? new JsonResult(StatusCodes.Status200OK, SupplierOf(view), view.ETag, null)
            : NotFound(SupplierName, id);
    }

    private static async Task<IResult> ListVariantSuppliersAsync(HttpContext http, string variantId, ISupplierStore suppliers, ICatalogWriteStore catalog, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (PathId(variantId, VariantName, errors) is not { } id) return Problem(c => Problems.ValidationFailed(c, errors));

        // The variant ETag is read BEFORE the data (as getVariantById): a write in between makes the tag older, so a client sending it gets 409, never a silent overwrite.
        if (await catalog.GetVariantTagAsync(id, ct) is not { } tag) return NotFound(VariantName, id);
        return await suppliers.ListForVariantAsync(id, ct) is { } view
            ? new JsonResult(StatusCodes.Status200OK, view, tag, null)
            : NotFound(VariantName, id);
    }

    // ---------- writes ----------

    private static async Task<IResult> CreateSupplierAsync(HttpContext http, SupplierHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var body = await CatalogBodyReader.ReadAsync(http.Request, SupplierMembers);
        if (!body.Readable || body.Errors.Count > 0) return Problem(c => Problems.BodyInvalid(c, body.Errors));

        return Map(await handlers.CreateSupplierAsync(SupplierBodyOf(body), ct), SupplierName, 0,
            (s, tag) => new JsonResult(StatusCodes.Status201Created, SupplierOf(s), tag, Location("/api/v1/suppliers", s.SupplierId)));
    }

    private static async Task<IResult> UpdateSupplierAsync(HttpContext http, string supplierId, SupplierHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var read = await ReadUpdateAsync(http, supplierId, SupplierName, SupplierMembers);
        if (read.Failure is not null) return read.Failure;

        return Map(await handlers.UpdateSupplierAsync(read.Id, read.IfMatch, SupplierBodyOf(read.Body!), ct), SupplierName, read.Id,
            (s, tag) => new JsonResult(StatusCodes.Status200OK, SupplierOf(s), tag, null));
    }

    private static async Task<IResult> DeactivateSupplierAsync(HttpContext http, string supplierId, SupplierHandlers handlers, CancellationToken ct)
    {
        // No body: Content-Type is ignored (no 415).
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = PathId(supplierId, SupplierName, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        if (errors.Count > 0) return Problem(c => Problems.ValidationFailed(c, errors));

        return Map(await handlers.DeactivateSupplierAsync(id!.Value, ifMatch, ct), SupplierName, id.Value,
            (s, tag) => new JsonResult(StatusCodes.Status200OK, SupplierOf(s), tag, null));
    }

    private static async Task<IResult> ReplaceVariantSuppliersAsync(HttpContext http, string variantId, SupplierHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var read = await ReadUpdateAsync(http, variantId, VariantName, VariantSuppliersMembers);
        if (read.Failure is not null) return read.Failure;

        return Map(await handlers.ReplaceVariantSuppliersAsync(read.Id, read.IfMatch, read.Body!.Suppliers("suppliers"), ct), VariantName, read.Id,
            (v, tag) => new JsonResult(StatusCodes.Status200OK, v, tag, null));
    }

    private static SupplierBody SupplierBodyOf(CatalogBody b) =>
        new(b.Text("code"), b.Text("name"), b.NullableText("contactName"), b.NullableText("phone"), b.NullableText("email"), b.NullableText("address"));

    private static SupplierDto SupplierOf(SupplierView s) =>
        new(s.SupplierId, s.Code, s.Name, s.ContactName, s.Phone, s.Email, s.Address, s.IsActive, s.ETag.ToHeaderValue());
}

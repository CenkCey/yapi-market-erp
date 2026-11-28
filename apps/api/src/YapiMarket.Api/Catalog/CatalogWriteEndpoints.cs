using System.Globalization;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Api.Catalog;

/// <summary>Contract 0.5.2 wire shape of a brand (list item and the answer of createBrand/updateBrand); <c>etag</c> repeats the ETag header.</summary>
internal sealed record BrandListItemDto(string Etag, int BrandId, string Name);

/// <summary>Contract 0.5.5 wire shape of a shelf (list item and the answer of the shelf writes); <c>etag</c> repeats the ETag header.</summary>
internal sealed record ShelfDto(int ShelfId, string Code, string Name, bool IsActive, string Etag);

/// <summary>Contract 0.5.3 wire shape of an option.</summary>
internal sealed record AttributeOptionDto(int OptionId, string Value, bool IsActive);

/// <summary>Contract 0.5.3 wire shape of an attribute definition (<c>etag</c> repeats the ETag header).</summary>
internal sealed record AttributeDefinitionDto(
    int AttributeDefinitionId, int CategoryId, string Key, string Name, string Type, bool IsRequired, IReadOnlyList<AttributeOptionDto> Options, string Etag);

/// <summary>Contract 0.5.3 wire shape of a category with its definitions.</summary>
internal sealed record CategoryDetailDto(int CategoryId, string Name, IReadOnlyList<AttributeDefinitionDto> Attributes, string Etag);

/// <summary>Contract 0.5.2 wire shape of a family: summary plus <c>etag</c>.</summary>
internal sealed record ProductFamilyDetailDto(int ProductFamilyId, string Name, BrandSummary? Brand, CategorySummary Category, string Etag);

/// <summary>
/// The catalog writes of slice S1 (contract 0.5.2, ADR-047) plus <c>getProductFamilyById</c>. Endpoints contain transport concerns only (media type,
/// path/header/body shape, result mapping); every rule lives in <see cref="CatalogWriteHandlers"/>. Pipeline before a handler: 401, CSRF 403
/// (cookie), permission 403 (<c>Catalog.Manage</c> policy), then here 415 (operations with a body) and 400 (path id, If-Match format, body shape),
/// then in the handler 404, 428, 409 STALE_VERSION, 400 (semantic), 409 DUPLICATE_VALUE / IN_USE.
/// </summary>
public static partial class CatalogWriteEndpoints
{
    public const string CreateBrand = "createBrand";
    public const string UpdateBrand = "updateBrand";
    public const string CreateProductFamily = "createProductFamily";
    public const string GetProductFamilyById = "getProductFamilyById";
    public const string UpdateProductFamily = "updateProductFamily";
    public const string CreateVariant = "createVariant";
    public const string UpdateVariant = "updateVariant";
    public const string ActivateVariant = "activateVariant";
    public const string DeactivateVariant = "deactivateVariant";
    public const string ReplaceVariantAttributes = "replaceVariantAttributes";
    public const string CreateCategory = "createCategory";
    public const string GetCategoryById = "getCategoryById";
    public const string UpdateCategory = "updateCategory";
    public const string CreateAttributeDefinition = "createAttributeDefinition";
    public const string UpdateAttributeDefinition = "updateAttributeDefinition";
    public const string ReplaceAttributeOptions = "replaceAttributeOptions";
    public const string ReplaceVariantStockPolicy = "replaceVariantStockPolicy";
    public const string CreateShelf = "createShelf";
    public const string UpdateShelf = "updateShelf";
    public const string DeactivateShelf = "deactivateShelf";
    public const string ReplaceVariantShelfAssignment = "replaceVariantShelfAssignment";

    private const string BrandName = "brandId";
    private const string FamilyName = "productFamilyId";
    private const string VariantName = "variantId";
    private const string CategoryName = "categoryId";
    private const string DefinitionName = "attributeDefinitionId";
    private const string ShelfName = "shelfId";

    private static readonly (string, BodyKind)[] BrandMembers = [("name", BodyKind.Text)];
    private static readonly (string, BodyKind)[] FamilyMembers = [("name", BodyKind.Text), ("categoryId", BodyKind.Int), ("brandId", BodyKind.NullableInt)];
    private static readonly (string, BodyKind)[] CategoryMembers = [("name", BodyKind.Text)];
    private static readonly (string, BodyKind)[] CreateDefinitionMembers =
        [("key", BodyKind.Text), ("name", BodyKind.Text), ("type", BodyKind.Text), ("isRequired", BodyKind.Bool), ("options", BodyKind.OptionListOptional)];
    private static readonly (string, BodyKind)[] UpdateDefinitionMembers = [("name", BodyKind.Text), ("type", BodyKind.Text), ("isRequired", BodyKind.Bool)];
    private static readonly (string, BodyKind)[] OptionsMembers = [("options", BodyKind.OptionList)];
    private static readonly (string, BodyKind)[] VariantMembers =
        [("sku", BodyKind.Text), ("unitId", BodyKind.Int), ("salesPrice", BodyKind.Text), ("attributeValues", BodyKind.ValueListOptional)];
    private static readonly (string, BodyKind)[] CreateVariantMembers =
        [("sku", BodyKind.Text), ("unitId", BodyKind.Int), ("salesPrice", BodyKind.Text), ("attributeValues", BodyKind.ValueListOptional), ("shelfId", BodyKind.NullableIntOptional)];
    private static readonly (string, BodyKind)[] ValuesMembers = [("values", BodyKind.ValueList)];
    private static readonly (string, BodyKind)[] StockPolicyMembers =
        [("shelfMinimum", BodyKind.NullableText), ("shelfRequestQuantity", BodyKind.NullableText), ("warehouseMinimum", BodyKind.NullableText), ("targetStock", BodyKind.NullableText)];
    private static readonly (string, BodyKind)[] ShelfMembers = [("code", BodyKind.Text), ("name", BodyKind.Text)];
    private static readonly (string, BodyKind)[] ShelfAssignmentMembers = [("shelfId", BodyKind.NullableInt)];

    public static IEndpointRouteBuilder MapCatalogWriteEndpoints(this IEndpointRouteBuilder app)
    {
        var write = app.MapGroup("/api/v1").RequireAuthorization(Permissions.CatalogManage);
        write.MapPost("/brands", CreateBrandAsync).WithName(CreateBrand);
        write.MapPut("/brands/{brandId}", UpdateBrandAsync).WithName(UpdateBrand);
        write.MapPost("/product-families", CreateFamilyAsync).WithName(CreateProductFamily);
        write.MapPut("/product-families/{productFamilyId}", UpdateFamilyAsync).WithName(UpdateProductFamily);
        write.MapPost("/product-families/{productFamilyId}/variants", CreateVariantAsync).WithName(CreateVariant);
        write.MapPut("/variants/{variantId}", UpdateVariantAsync).WithName(UpdateVariant);
        write.MapPut("/variants/{variantId}/attributes", ReplaceVariantAttributesAsync).WithName(ReplaceVariantAttributes);
        write.MapPost("/variants/{variantId}/activate", (HttpContext http, string variantId, CatalogWriteHandlers h, CancellationToken ct) =>
            SetActiveAsync(http, variantId, true, h, ct)).WithName(ActivateVariant);
        write.MapPost("/variants/{variantId}/deactivate", (HttpContext http, string variantId, CatalogWriteHandlers h, CancellationToken ct) =>
            SetActiveAsync(http, variantId, false, h, ct)).WithName(DeactivateVariant);

        write.MapPut("/variants/{variantId}/shelf-assignment", ReplaceShelfAssignmentAsync).WithName(ReplaceVariantShelfAssignment);
        write.MapPut("/variants/{variantId}/stock-policy", ReplaceStockPolicyAsync).WithName(ReplaceVariantStockPolicy);
        write.MapPost("/shelves", CreateShelfAsync).WithName(CreateShelf);
        write.MapPut("/shelves/{shelfId}", UpdateShelfAsync).WithName(UpdateShelf);
        write.MapPost("/shelves/{shelfId}/deactivate", DeactivateShelfAsync).WithName(DeactivateShelf);

        write.MapPost("/categories", CreateCategoryAsync).WithName(CreateCategory);
        write.MapPut("/categories/{categoryId}", UpdateCategoryAsync).WithName(UpdateCategory);
        write.MapPost("/categories/{categoryId}/attributes", CreateDefinitionAsync).WithName(CreateAttributeDefinition);
        write.MapPut("/attribute-definitions/{attributeDefinitionId}", UpdateDefinitionAsync).WithName(UpdateAttributeDefinition);
        write.MapPut("/attribute-definitions/{attributeDefinitionId}/options", ReplaceOptionsAsync).WithName(ReplaceAttributeOptions);

        var read = app.MapGroup("/api/v1").RequireAuthorization(Permissions.CatalogRead);
        read.MapGet("/product-families/{productFamilyId}", GetFamilyAsync).WithName(GetProductFamilyById);
        read.MapGet("/categories/{categoryId}", GetCategoryAsync).WithName(GetCategoryById);
        MapSupplierEndpoints(app, read);
        return app;
    }

    // ---------- read ----------

    private static async Task<IResult> GetFamilyAsync(HttpContext http, string productFamilyId, ICatalogWriteStore store, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (PathId(productFamilyId, FamilyName, errors) is not { } id) return Problem(c => Problems.ValidationFailed(c, errors));

        return await store.GetFamilyAsync(id, ct) is { } view
            ? new JsonResult(StatusCodes.Status200OK, FamilyDto(view.Family, view.ETag), view.ETag, null)
            : NotFound(FamilyName, id);
    }

    private static async Task<IResult> GetCategoryAsync(HttpContext http, string categoryId, ICatalogAttributeStore store, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (PathId(categoryId, CategoryName, errors) is not { } id) return Problem(c => Problems.ValidationFailed(c, errors));

        return await store.GetCategoryAsync(id, ct) is { } view
            ? new JsonResult(StatusCodes.Status200OK, CategoryDto(view), view.ETag, null)
            : NotFound(CategoryName, id);
    }

    // ---------- brands ----------

    private static async Task<IResult> CreateBrandAsync(HttpContext http, CatalogWriteHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var body = await CatalogBodyReader.ReadAsync(http.Request, BrandMembers);
        if (!body.Readable || body.Errors.Count > 0) return Problem(c => Problems.BodyInvalid(c, body.Errors));

        return Map(await handlers.CreateBrandAsync(new BrandBody(body.Text("name")), ct), BrandName, 0,
            (b, tag) => new JsonResult(StatusCodes.Status201Created, BrandDto(b, tag), tag, null));
    }

    private static async Task<IResult> UpdateBrandAsync(HttpContext http, string brandId, CatalogWriteHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var read = await ReadUpdateAsync(http, brandId, BrandName, BrandMembers);
        if (read.Failure is not null) return read.Failure;

        return Map(await handlers.UpdateBrandAsync(read.Id, read.IfMatch, new BrandBody(read.Body!.Text("name")), ct), BrandName, read.Id,
            (b, tag) => new JsonResult(StatusCodes.Status200OK, BrandDto(b, tag), tag, null));
    }

    // ---------- categories and attribute definitions (contract 0.5.3) ----------

    private static async Task<IResult> CreateCategoryAsync(HttpContext http, CatalogAttributeHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var body = await CatalogBodyReader.ReadAsync(http.Request, CategoryMembers);
        if (!body.Readable || body.Errors.Count > 0) return Problem(c => Problems.BodyInvalid(c, body.Errors));

        return Map(await handlers.CreateCategoryAsync(new CategoryBody(body.Text("name")), ct), CategoryName, 0,
            (v, tag) => new JsonResult(StatusCodes.Status201Created, CategoryDto(v), tag, Location("/api/v1/categories", v.CategoryId)));
    }

    private static async Task<IResult> UpdateCategoryAsync(HttpContext http, string categoryId, CatalogAttributeHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var read = await ReadUpdateAsync(http, categoryId, CategoryName, CategoryMembers);
        if (read.Failure is not null) return read.Failure;

        return Map(await handlers.UpdateCategoryAsync(read.Id, read.IfMatch, new CategoryBody(read.Body!.Text("name")), ct), CategoryName, read.Id,
            (v, tag) => new JsonResult(StatusCodes.Status200OK, CategoryDto(v), tag, null));
    }

    private static async Task<IResult> CreateDefinitionAsync(HttpContext http, string categoryId, CatalogAttributeHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = PathId(categoryId, CategoryName, errors);
        var body = await CatalogBodyReader.ReadAsync(http.Request, CreateDefinitionMembers);
        foreach (var (key, messages) in body.Errors) errors[key] = messages;
        if (errors.Count > 0 || !body.Readable) return Problem(c => Problems.BodyInvalid(c, errors));

        var request = new CreateAttributeBody(body.Text("key"), body.Text("name"), body.Text("type"), body.Bool("isRequired"), body.Options("options"));
        return Map(await handlers.CreateDefinitionAsync(id!.Value, request, ct), CategoryName, id.Value,
            (v, tag) => new JsonResult(StatusCodes.Status201Created, DefinitionDto(v), tag, null));
    }

    private static async Task<IResult> UpdateDefinitionAsync(HttpContext http, string attributeDefinitionId, CatalogAttributeHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var read = await ReadUpdateAsync(http, attributeDefinitionId, DefinitionName, UpdateDefinitionMembers);
        if (read.Failure is not null) return read.Failure;

        var request = new UpdateAttributeBody(read.Body!.Text("name"), read.Body.Text("type"), read.Body.Bool("isRequired"));
        return Map(await handlers.UpdateDefinitionAsync(read.Id, read.IfMatch, request, ct), DefinitionName, read.Id,
            (v, tag) => new JsonResult(StatusCodes.Status200OK, DefinitionDto(v), tag, null));
    }

    private static async Task<IResult> ReplaceOptionsAsync(HttpContext http, string attributeDefinitionId, CatalogAttributeHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var read = await ReadUpdateAsync(http, attributeDefinitionId, DefinitionName, OptionsMembers);
        if (read.Failure is not null) return read.Failure;

        return Map(await handlers.ReplaceOptionsAsync(read.Id, read.IfMatch, read.Body!.Options("options")!, ct), DefinitionName, read.Id,
            (v, tag) => new JsonResult(StatusCodes.Status200OK, DefinitionDto(v), tag, null));
    }

    // ---------- shelves (contract 0.5.5) ----------

    private static async Task<IResult> CreateShelfAsync(HttpContext http, CatalogShelfHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var body = await CatalogBodyReader.ReadAsync(http.Request, ShelfMembers);
        if (!body.Readable || body.Errors.Count > 0) return Problem(c => Problems.BodyInvalid(c, body.Errors));

        return Map(await handlers.CreateShelfAsync(new ShelfBody(body.Text("code"), body.Text("name")), ct), ShelfName, 0,
            (s, tag) => new JsonResult(StatusCodes.Status201Created, ShelfOf(s), tag, null));
    }

    private static async Task<IResult> UpdateShelfAsync(HttpContext http, string shelfId, CatalogShelfHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var read = await ReadUpdateAsync(http, shelfId, ShelfName, ShelfMembers);
        if (read.Failure is not null) return read.Failure;

        return Map(await handlers.UpdateShelfAsync(read.Id, read.IfMatch, new ShelfBody(read.Body!.Text("code"), read.Body.Text("name")), ct), ShelfName, read.Id,
            (s, tag) => new JsonResult(StatusCodes.Status200OK, ShelfOf(s), tag, null));
    }

    private static async Task<IResult> DeactivateShelfAsync(HttpContext http, string shelfId, CatalogShelfHandlers handlers, CancellationToken ct)
    {
        // No body: Content-Type is ignored (no 415).
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = PathId(shelfId, ShelfName, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        if (errors.Count > 0) return Problem(c => Problems.ValidationFailed(c, errors));

        return Map(await handlers.DeactivateShelfAsync(id!.Value, ifMatch, ct), ShelfName, id.Value,
            (s, tag) => new JsonResult(StatusCodes.Status200OK, ShelfOf(s), tag, null));
    }

    private static async Task<IResult> ReplaceShelfAssignmentAsync(HttpContext http, string variantId, CatalogWriteHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var read = await ReadUpdateAsync(http, variantId, VariantName, ShelfAssignmentMembers);
        if (read.Failure is not null) return read.Failure;

        return Map(await handlers.ReplaceVariantShelfAssignmentAsync(read.Id, read.IfMatch, read.Body!.NullableInt("shelfId"), ct), VariantName, read.Id,
            (v, tag) => new JsonResult(StatusCodes.Status200OK, v, tag, null));
    }

    private static async Task<IResult> ReplaceStockPolicyAsync(HttpContext http, string variantId, CatalogWriteHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var read = await ReadUpdateAsync(http, variantId, VariantName, StockPolicyMembers);
        if (read.Failure is not null) return read.Failure;

        var b = read.Body!;
        var policy = new StockPolicyBody(b.NullableText("shelfMinimum"), b.NullableText("shelfRequestQuantity"), b.NullableText("warehouseMinimum"), b.NullableText("targetStock"));
        return Map(await handlers.ReplaceVariantStockPolicyAsync(read.Id, read.IfMatch, policy, ct), VariantName, read.Id,
            (v, tag) => new JsonResult(StatusCodes.Status200OK, v, tag, null));
    }

    internal static ShelfDto ShelfOf(ShelfView s) => new(s.ShelfId, s.Code, s.Name, s.IsActive, s.ETag.ToHeaderValue());

    // ---------- families ----------

    private static async Task<IResult> CreateFamilyAsync(HttpContext http, CatalogWriteHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var body = await CatalogBodyReader.ReadAsync(http.Request, FamilyMembers);
        if (!body.Readable || body.Errors.Count > 0) return Problem(c => Problems.BodyInvalid(c, body.Errors));

        return Map(await handlers.CreateFamilyAsync(FamilyOf(body), ct), FamilyName, 0,
            (f, tag) => new JsonResult(StatusCodes.Status201Created, FamilyDto(f, tag), tag, Location("/api/v1/product-families", f.ProductFamilyId)));
    }

    private static async Task<IResult> UpdateFamilyAsync(HttpContext http, string productFamilyId, CatalogWriteHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var read = await ReadUpdateAsync(http, productFamilyId, FamilyName, FamilyMembers);
        if (read.Failure is not null) return read.Failure;

        return Map(await handlers.UpdateFamilyAsync(read.Id, read.IfMatch, FamilyOf(read.Body!), ct), FamilyName, read.Id,
            (f, tag) => new JsonResult(StatusCodes.Status200OK, FamilyDto(f, tag), tag, null));
    }

    private static FamilyBody FamilyOf(CatalogBody body) => new(body.Text("name"), body.Int("categoryId"), body.NullableInt("brandId"));

    // ---------- variants ----------

    private static async Task<IResult> CreateVariantAsync(HttpContext http, string productFamilyId, CatalogWriteHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = PathId(productFamilyId, FamilyName, errors);
        var body = await CatalogBodyReader.ReadAsync(http.Request, CreateVariantMembers);
        foreach (var (key, messages) in body.Errors) errors[key] = messages;
        if (errors.Count > 0 || !body.Readable) return Problem(c => Problems.BodyInvalid(c, errors));

        return Map(await handlers.CreateVariantAsync(id!.Value, VariantOf(body) with { ShelfId = body.OptionalNullableInt("shelfId") }, ct), FamilyName, id.Value,
            (v, tag) => new JsonResult(StatusCodes.Status201Created, v, tag, Location("/api/v1/variants", v.VariantId)));
    }

    private static async Task<IResult> UpdateVariantAsync(HttpContext http, string variantId, CatalogWriteHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var read = await ReadUpdateAsync(http, variantId, VariantName, VariantMembers);
        if (read.Failure is not null) return read.Failure;

        return Map(await handlers.UpdateVariantAsync(read.Id, read.IfMatch, VariantOf(read.Body!), ct), VariantName, read.Id,
            (v, tag) => new JsonResult(StatusCodes.Status200OK, v, tag, null));
    }

    private static async Task<IResult> SetActiveAsync(HttpContext http, string variantId, bool active, CatalogWriteHandlers handlers, CancellationToken ct)
    {
        // No body: Content-Type is ignored (no 415).
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = PathId(variantId, VariantName, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        if (errors.Count > 0) return Problem(c => Problems.ValidationFailed(c, errors));

        return Map(await handlers.SetVariantActiveAsync(id!.Value, ifMatch, active, ct), VariantName, id.Value,
            (v, tag) => new JsonResult(StatusCodes.Status200OK, v, tag, null));
    }

    private static async Task<IResult> ReplaceVariantAttributesAsync(HttpContext http, string variantId, CatalogWriteHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var read = await ReadUpdateAsync(http, variantId, VariantName, ValuesMembers);
        if (read.Failure is not null) return read.Failure;

        return Map(await handlers.ReplaceVariantAttributesAsync(read.Id, read.IfMatch, read.Body!.AttributeValues("values")!, ct), VariantName, read.Id,
            (v, tag) => new JsonResult(StatusCodes.Status200OK, v, tag, null));
    }

    private static VariantBody VariantOf(CatalogBody body) =>
        new(body.Text("sku"), body.Int("unitId"), body.Text("salesPrice"), body.AttributeValues("attributeValues"));

    // ---------- parsing ----------

    private sealed record UpdateRead(int Id, EntityTag? IfMatch, CatalogBody? Body, IResult? Failure);

    /// <summary>Path id, If-Match format and body shape of an update, all in one 400 (key = parameter, header or member name).</summary>
    private static async Task<UpdateRead> ReadUpdateAsync(HttpContext http, string rawId, string idName, (string, BodyKind)[] members)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = PathId(rawId, idName, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await CatalogBodyReader.ReadAsync(http.Request, members);
        foreach (var (key, messages) in body.Errors) errors[key] = messages;
        return errors.Count > 0 || !body.Readable
            ? new UpdateRead(0, null, null, Problem(c => Problems.BodyInvalid(c, errors)))
            : new UpdateRead(id!.Value, ifMatch, body, null);
    }

    private static int? PathId(string? raw, string name, IDictionary<string, string[]> errors)
    {
        if (QueryReader.TryParseVariantId(raw, out var id)) return id;
        errors[name] = [$"{name} must be a positive integer (ASCII digits only, 1 to 2147483647)."];
        return null;
    }

    // ---------- mapping ----------

    private static BrandListItemDto BrandDto(BrandListItem b, EntityTag tag) => new(tag.ToHeaderValue(), b.BrandId, b.Name);

    private static ProductFamilyDetailDto FamilyDto(ProductFamilySummary f, EntityTag tag) => new(f.ProductFamilyId, f.Name, f.Brand, f.Category, tag.ToHeaderValue());

    private static AttributeDefinitionDto DefinitionDto(AttributeDefinitionView d) => new(
        d.AttributeDefinitionId, d.CategoryId, d.Key, d.Name, AttributeTypes.ToWire(d.Type), d.IsRequired,
        d.Options.Select(o => new AttributeOptionDto(o.OptionId, o.Value, o.IsActive)).ToList(), d.ETag.ToHeaderValue());

    private static CategoryDetailDto CategoryDto(CategoryView c) =>
        new(c.CategoryId, c.Name, c.Attributes.Select(DefinitionDto).ToList(), c.ETag.ToHeaderValue());

    private static string Location(string prefix, int id) => string.Create(CultureInfo.InvariantCulture, $"{prefix}/{id}");

    private static IResult Map<T>(CatalogWriteResult<T> result, string idName, int id, Func<T, EntityTag, IResult> success) =>
        result switch
        {
            CatalogWriteResult<T>.Succeeded ok => success(ok.Value, ok.ETag),
            CatalogWriteResult<T>.Failed failed => Failure(failed.Failure, idName, id),
            _ => throw new InvalidOperationException("Unmapped catalog result " + result.GetType().Name),
        };

    private static IResult Failure(CatalogFailure failure, string idName, int id) => failure switch
    {
        CatalogFailure.NotFound => NotFound(idName, id),
        CatalogFailure.PreconditionRequired => Problem(c => Problems.ForCode(c, ErrorCodes.PreconditionRequired)),
        CatalogFailure.Stale => Problem(c => Problems.ForCode(c, ErrorCodes.StaleVersion, "The resource changed since it was read. Re-read it and decide again.")),
        CatalogFailure.Invalid invalid => Problem(c => Problems.BodyInvalid(c, invalid.Errors.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal))),
        CatalogFailure.Duplicate duplicate => Problem(c => Problems.ForCode(c, ErrorCodes.DuplicateValue, duplicate.Detail)),
        CatalogFailure.InUse inUse => Problem(c => Problems.ForCode(c, ErrorCodes.InUse, inUse.Detail)),
        CatalogFailure.Busy => Problem(c => Problems.ForCode(c, ErrorCodes.ServiceBusy)),
        _ => throw new InvalidOperationException("Unmapped catalog failure " + failure.GetType().Name),
    };

    /// <summary>404: VARIANT_NOT_FOUND for variants, NOT_FOUND for every other entity (contract: no dedicated codes).</summary>
    private static IResult NotFound(string idName, int id) => idName == VariantName
        ? Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.VariantNotFound, "Variant not found",
            string.Create(CultureInfo.InvariantCulture, $"No product variant exists with VariantId {id}.")))
        : Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found",
            string.Create(CultureInfo.InvariantCulture, $"No {EntityLabel(idName)} exists with id {id}.")));

    private static string EntityLabel(string idName) => idName switch
    {
        BrandName => "brand",
        CategoryName => "category",
        DefinitionName => "attribute definition",
        ShelfName => "shelf",
        SupplierName => "supplier",
        _ => "product family",
    };

    private static IResult Problem(Func<HttpContext, Task> write) => new ProblemResult(write);

    private sealed class ProblemResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }

    /// <summary>JSON body (HTTP JSON options) plus the strong <c>ETag</c> and, for creates of addressable resources, <c>Location</c>.</summary>
    private sealed class JsonResult(int status, object body, EntityTag tag, string? location) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = tag.ToHeaderValue();
            if (location is not null) httpContext.Response.Headers.Location = location;
            return Results.Json(body, statusCode: status).ExecuteAsync(httpContext);
        }
    }
}

/// <summary>DI registration of the catalog write slice.</summary>
public static class CatalogWriteServiceCollectionExtensions
{
    public static IServiceCollection AddCatalogWriteApi(this IServiceCollection services)
    {
        services.AddScoped<CatalogWriteHandlers>();
        services.AddScoped<CatalogAttributeHandlers>();
        services.AddScoped<CatalogShelfHandlers>();
        services.AddScoped<SupplierHandlers>();
        services.AddHttpContextAccessor();
        services.AddScoped<YapiMarket.Application.Audit.IAuditActor, HttpAuditActor>();
        return services;
    }
}

/// <summary>The session user of the current request as the audit actor (ADR-055 S4); null outside a request or without a session principal.</summary>
internal sealed class HttpAuditActor(IHttpContextAccessor http) : YapiMarket.Application.Audit.IAuditActor
{
    public Guid? UserId
    {
        get
        {
            if (http.HttpContext is not { } c || c.User.Identity?.IsAuthenticated != true) return null; // no request or anonymous: the system
            // An authenticated caller whose id cannot be read must never be recorded as "system".
            return SessionPrincipal.TryRead(c.User, out var id, out _) ? id : throw new InvalidOperationException("Authenticated request without a readable session principal.");
        }
    }
}

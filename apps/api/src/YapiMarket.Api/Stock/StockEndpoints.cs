using System.Globalization;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Catalog;
using YapiMarket.Api.Http;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Api.Stock;

/// <summary>
/// The eight stock operations of contract 0.5.0. Endpoints contain transport concerns only (media type, header and path parsing, body reading,
/// result mapping); every rule lives in <see cref="OpeningBalanceHandlers"/> and the read ports. Pipeline before a handler runs: 401, CSRF 403
/// (cookie), permission 403 (policies), then in the handler: 415 (operations with a body), 400, and inside the transaction 404, 428, 409.
/// </summary>
public static class StockEndpoints
{
    public const string GetStockBalances = "getStockBalances";
    public const string GetStockMovements = "getStockMovements";
    public const string CreateOpeningBalance = "createOpeningBalance";
    public const string ListOpeningBalances = "listOpeningBalances";
    public const string GetOpeningBalance = "getOpeningBalance";
    public const string ReplaceOpeningBalanceLines = "replaceOpeningBalanceLines";
    public const string PostOpeningBalance = "postOpeningBalance";
    public const string CancelOpeningBalance = "cancelOpeningBalance";

    private const string DocumentsPath = "/api/v1/opening-balances";

    private static readonly Dictionary<string, StockBalanceSort> BalanceSorts = Sorts(
        new Dictionary<string, StockBalanceSortField>
        {
            ["variantId"] = StockBalanceSortField.VariantId,
            ["sku"] = StockBalanceSortField.Sku,
            ["productFamilyName"] = StockBalanceSortField.ProductFamilyName,
            ["shelfOnHand"] = StockBalanceSortField.ShelfOnHand,
            ["warehouseOnHand"] = StockBalanceSortField.WarehouseOnHand,
            ["totalOnHand"] = StockBalanceSortField.TotalOnHand,
        },
        (f, d) => new StockBalanceSort(f, d));

    private static readonly Dictionary<string, OpeningBalanceSort> DocumentSorts = Sorts(
        new Dictionary<string, OpeningBalanceSortField>
        {
            ["createdAt"] = OpeningBalanceSortField.CreatedAt,
            ["openingBalanceId"] = OpeningBalanceSortField.OpeningBalanceId,
            ["status"] = OpeningBalanceSortField.Status,
        },
        (f, d) => new OpeningBalanceSort(f, d));

    private static Dictionary<string, TSort> Sorts<TField, TSort>(Dictionary<string, TField> fields, Func<TField, SortDirection, TSort> create)
    {
        var result = new Dictionary<string, TSort>(StringComparer.Ordinal);
        foreach (var (name, field) in fields)
        {
            result[name] = create(field, SortDirection.Ascending);
            result["-" + name] = create(field, SortDirection.Descending);
        }

        return result;
    }

    public static IEndpointRouteBuilder MapStockEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1");

        group.MapGet("/stock/balances", GetBalancesAsync).WithName(GetStockBalances).RequireAuthorization(Permissions.StockRead);
        group.MapGet("/stock/movements", GetMovementsAsync).WithName(GetStockMovements).RequireAuthorization(Permissions.StockRead);
        group.MapGet("/opening-balances", ListDocumentsAsync).WithName(ListOpeningBalances).RequireAuthorization(Permissions.StockRead);
        group.MapGet("/opening-balances/{openingBalanceId}", GetDocumentAsync).WithName(GetOpeningBalance).RequireAuthorization(Permissions.StockRead);

        group.MapPost("/opening-balances", CreateAsync).WithName(CreateOpeningBalance).RequireAuthorization(Permissions.OpeningBalancePost);
        group.MapPut("/opening-balances/{openingBalanceId}/lines", ReplaceLinesAsync).WithName(ReplaceOpeningBalanceLines).RequireAuthorization(Permissions.OpeningBalancePost);
        group.MapPost("/opening-balances/{openingBalanceId}/post", PostAsync).WithName(PostOpeningBalance).RequireAuthorization(Permissions.OpeningBalancePost);
        group.MapPost("/opening-balances/{openingBalanceId}/cancel", CancelAsync).WithName(CancelOpeningBalance).RequireAuthorization(Permissions.OpeningBalancePost);
        return app;
    }

    // ---------- reads (Stock.Read) ----------

    private static async Task<IResult> GetBalancesAsync(HttpContext http, IStockReadQueries reads, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(BalanceSorts, StockBalanceSort.Default);
        var categoryId = r.OptionalId("categoryId");
        var isActive = r.OptionalBool("isActive");
        BelowMinimumKind? below = null;
        if (r.OptionalText("belowMinimum") is { } rawBelow)
        {
            if (rawBelow == "shelf") below = BelowMinimumKind.Shelf;
            else if (rawBelow == "warehouse") below = BelowMinimumKind.Warehouse;
            else r.Error("belowMinimum", "belowMinimum must be 'shelf' or 'warehouse' (exact, lower-case).");
        }

        if (!r.IsValid)
        {
            return Problem(c => Problems.ValidationFailed(c, r.Errors));
        }

        var result = await reads.GetBalancesAsync(new StockBalanceQuery(page, pageSize, sort, categoryId, isActive, below), ct);
        return TypedResults.Ok(new PagedResult<StockBalanceItemDto>(result.Items.Select(StockDtos.Map).ToList(), result.TotalCount, result.Page, result.PageSize));
    }

    private static async Task<IResult> GetMovementsAsync(HttpContext http, IStockReadQueries reads, StockMovementCursorCodec cursors, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var pageSize = r.PageSize();
        var variantId = r.OptionalId("variantId");

        StockLocationCode? location = null;
        if (r.OptionalText("location") is { } rawLocation)
        {
            if (StockLocations.TryParse(rawLocation, out var parsedLocation)) location = parsedLocation;
            else r.Error("location", "location must be a StockLocationCode value (exact, upper-case).");
        }

        MovementType? type = null;
        if (r.OptionalText("movementType") is { } rawType)
        {
            if (MovementTypes.TryParse(rawType, out var parsedType)) type = parsedType;
            else r.Error("movementType", "movementType must be a MovementType value (exact, upper-case).");
        }

        var filter = new StockMovementFilter(variantId, location, type);
        long? before = null;
        if (r.OptionalText("cursor") is { } rawCursor)
        {
            if (cursors.TryDecode(rawCursor, filter, out var lastId)) before = lastId;
            else r.Error(StockMovementCursorCodec.ErrorKey, "The cursor is not valid. Restart the list without a cursor.");
        }

        if (!r.IsValid)
        {
            return Problem(c => Problems.ValidationFailed(c, r.Errors));
        }

        var result = await reads.GetMovementsAsync(new StockMovementQuery(pageSize, before, filter), ct);
        var next = result.HasMore && result.Items.Count > 0 ? cursors.Encode(result.Items[^1].MovementId, filter) : null;
        return TypedResults.Ok(new StockMovementPageDto(result.Items.Select(StockDtos.Map).ToList(), next));
    }

    private static async Task<IResult> ListDocumentsAsync(HttpContext http, IStockReadQueries reads, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(DocumentSorts, OpeningBalanceSort.Default);
        OpeningBalanceStatus? status = null;
        if (r.OptionalText("status") is { } rawStatus)
        {
            if (OpeningBalanceStatuses.TryParse(rawStatus, out var parsed)) status = parsed;
            else r.Error("status", "status must be DRAFT, POSTED or CANCELLED.");
        }

        if (!r.IsValid)
        {
            return Problem(c => Problems.ValidationFailed(c, r.Errors));
        }

        var result = await reads.ListOpeningBalancesAsync(new OpeningBalanceListQuery(page, pageSize, sort, status), ct);
        return TypedResults.Ok(new PagedResult<OpeningBalanceListItemDto>(result.Items.Select(StockDtos.Map).ToList(), result.TotalCount, result.Page, result.PageSize));
    }

    private static async Task<IResult> GetDocumentAsync(
        HttpContext http, string openingBalanceId, IStockReadQueries reads, StoredResponseFactory responses, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (StockHeaders.PathId(openingBalanceId, errors) is not { } id)
        {
            return Problem(c => Problems.ValidationFailed(c, errors));
        }

        var detail = await reads.GetOpeningBalanceAsync(id, ct);
        return detail is null ? NotFound(id) : new StoredResult(responses.ForDocument(detail, StatusCodes.Status200OK));
    }

    // ---------- writes (OpeningBalance.Post) ----------

    private static async Task<IResult> CreateAsync(HttpContext http, OpeningBalanceHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var body = await OpeningBalanceBodyReader.ReadAsync(http.Request);
        if (!body.Readable || body.Errors.Count > 0)
        {
            return Problem(c => Problems.BodyInvalid(c, body.Errors));
        }

        var result = await handlers.CreateAsync(new CreateOpeningBalanceCommand(UserId(http), body.Lines), ct);
        return Map(http, result, responses, created: true);
    }

    private static async Task<IResult> ReplaceLinesAsync(
        HttpContext http, string openingBalanceId, OpeningBalanceHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(openingBalanceId, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await OpeningBalanceBodyReader.ReadAsync(http.Request);
        foreach (var (key, messages) in body.Errors)
        {
            errors[key] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        var result = await handlers.ReplaceLinesAsync(new ReplaceOpeningBalanceLinesCommand(UserId(http), id!.Value, ifMatch, body.Lines), ct);
        return Map(http, result, responses);
    }

    private static async Task<IResult> PostAsync(HttpContext http, string openingBalanceId, OpeningBalanceHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        // No body is read and Content-Type is ignored (no 415).
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(openingBalanceId, errors);
        var key = StockHeaders.IdempotencyKey(http.Request.Headers, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        if (errors.Count > 0)
        {
            return Problem(c => Problems.ValidationFailed(c, errors));
        }

        var result = await handlers.PostAsync(new PostOpeningBalanceCommand(UserId(http), id!.Value, ifMatch, key!), ct);
        return Map(http, result, responses);
    }

    private static async Task<IResult> CancelAsync(HttpContext http, string openingBalanceId, OpeningBalanceHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(openingBalanceId, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        if (errors.Count > 0)
        {
            return Problem(c => Problems.ValidationFailed(c, errors));
        }

        var result = await handlers.CancelAsync(new CancelOpeningBalanceCommand(UserId(http), id!.Value, ifMatch), ct);
        return Map(http, result, responses);
    }

    // ---------- mapping ----------

    private static Guid UserId(HttpContext http) =>
        SessionPrincipal.TryRead(http.User, out var userId, out _) ? userId : throw new InvalidOperationException("Authorized request without a session principal.");

    private static IResult Map(HttpContext http, OpeningBalanceResult result, StoredResponseFactory responses, bool created = false)
    {
        switch (result)
        {
            case OpeningBalanceResult.Succeeded ok:
                return created
                    ? new StoredResult(responses.ForDocument(ok.Detail, StatusCodes.Status201Created),
                        string.Create(CultureInfo.InvariantCulture, $"{DocumentsPath}/{ok.Detail.OpeningBalanceId}"))
                    : new StoredResult(responses.ForDocument(ok.Detail, StatusCodes.Status200OK));
            case OpeningBalanceResult.Posted posted:
                return new StoredResult(posted.Response); // fresh and replayed alike: verbatim
            case OpeningBalanceResult.Invalid invalid:
                var errors = invalid.Issues.GroupBy(i => i.Path, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Select(i => i.Message).ToArray(), StringComparer.Ordinal);
                return Problem(c => Problems.BodyInvalid(c, errors));
            case OpeningBalanceResult.NotFound:
                return Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found", "No opening balance exists with this id."));
            case OpeningBalanceResult.PreconditionRequired:
                return Problem(c => Problems.ForCode(c, ErrorCodes.PreconditionRequired));
            case OpeningBalanceResult.Stale:
                return Problem(c => Problems.ForCode(c, ErrorCodes.StaleVersion));
            case OpeningBalanceResult.InvalidState state:
                return Problem(c => Problems.ForCode(c, ErrorCodes.InvalidStateTransition, state.Message));
            case OpeningBalanceResult.FractionNotAllowed fraction:
                return Problem(c => Problems.ForCode(c, ErrorCodes.FractionNotAllowed,
                    string.Create(CultureInfo.InvariantCulture, $"Variant {fraction.VariantId} has a fractional line quantity but its unit does not allow fractions. Nothing was posted.")));
            case OpeningBalanceResult.KeyReused:
                return Problem(c => Problems.ForCode(c, ErrorCodes.IdempotencyKeyReused));
            case OpeningBalanceResult.OpeningExists exists:
                return Problem(c => Problems.ForCode(c, ErrorCodes.OpeningBalanceExists,
                    string.Create(CultureInfo.InvariantCulture, $"Variant {exists.VariantId} at location {StockLocations.ToWire(exists.Location)} already has an opening balance. Nothing was posted."),
                    exists.Conflicts.Take(StockLimits.MaxOpeningLines)
                        .Select(x => new OpeningBalanceConflictDto(x.VariantId, StockLocations.ToWire(x.Location))).ToList()));
            case OpeningBalanceResult.Busy:
                return Problem(c => Problems.ForCode(c, ErrorCodes.ServiceBusy));
            case OpeningBalanceResult.Defect defect:
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("YapiMarket.Api.Stock")
                    .LogCritical("Opening-balance write rolled back because of a server defect: {Message}", defect.Message);
                return Problem(c => Problems.WriteAsync(c, StatusCodes.Status500InternalServerError, ErrorCodes.InternalError,
                    "Unexpected error", "An unexpected error occurred. Quote the traceId when reporting it."));
            default:
                throw new InvalidOperationException("Unmapped opening-balance result " + result.GetType().Name);
        }
    }

    private static IResult NotFound(long id) =>
        Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found",
            string.Create(CultureInfo.InvariantCulture, $"No opening balance exists with id {id}.")));

    private static IResult Problem(Func<HttpContext, Task> write) => new ProblemResult(write);

    private sealed class ProblemResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }
}

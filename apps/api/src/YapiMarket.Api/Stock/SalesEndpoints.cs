using System.Globalization;
using System.Text.Json;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Catalog;
using YapiMarket.Api.Http;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Api.Stock;

/// <summary>
/// The four sale operations of contract 0.5.6 (ADR-048 D7). Endpoints contain transport concerns only (media type, header and path parsing, body reading, result
/// mapping); every rule lives in <see cref="SaleHandlers"/> and <see cref="ISaleReadQueries"/>. Pipeline before a handler runs: 401, CSRF 403 (cookie),
/// permission 403 (policies), 415, 400; inside the transaction 404, 428, idempotency, 409.
/// </summary>
public static class SalesEndpoints
{
    public const string CreateSale = "createSale";
    public const string ListSales = "listSales";
    public const string GetSale = "getSale";
    public const string CancelSale = "cancelSale";

    private const string SalesPath = "/api/v1/sales";

    private static readonly Dictionary<string, SaleSort> Sorts = BuildSorts();

    private static Dictionary<string, SaleSort> BuildSorts()
    {
        var fields = new Dictionary<string, SaleSortField>
        {
            ["createdAt"] = SaleSortField.CreatedAt,
            ["saleId"] = SaleSortField.SaleId,
            ["status"] = SaleSortField.Status,
        };
        var result = new Dictionary<string, SaleSort>(StringComparer.Ordinal);
        foreach (var (name, field) in fields)
        {
            result[name] = new SaleSort(field, SortDirection.Ascending);
            result["-" + name] = new SaleSort(field, SortDirection.Descending);
        }

        return result;
    }

    public static IEndpointRouteBuilder MapSalesEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1");
        group.MapGet("/sales", ListAsync).WithName(ListSales).RequireAuthorization(Permissions.StockRead);
        group.MapGet("/sales/{saleId}", GetAsync).WithName(GetSale).RequireAuthorization(Permissions.StockRead);
        group.MapPost("/sales", CreateAsync).WithName(CreateSale).RequireAuthorization(Permissions.SalesCreate);
        group.MapPost("/sales/{saleId}/cancel", CancelAsync).WithName(CancelSale).RequireAuthorization(Permissions.SalesCancel);
        return app;
    }

    private static async Task<IResult> ListAsync(HttpContext http, ISaleReadQueries reads, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(Sorts, SaleSort.Default);
        SaleStatus? status = null;
        if (r.OptionalText("status") is { } rawStatus)
        {
            if (SaleStatuses.TryParse(rawStatus, out var parsed)) status = parsed;
            else r.Error("status", "status must be COMPLETED or CANCELLED.");
        }

        // Contract 0.5.22: optional store dates YYYY-MM-DD, from inclusive, to exclusive (no 366-day limit on a paged list).
        DateOnly? from = null, to = null;
        if (r.OptionalText("from") is { } rawFrom)
        {
            if (ReportRange.TryParseDate(rawFrom, out var f)) from = f;
            else r.Error("from", "from must be a store date in the form YYYY-MM-DD.");
        }

        if (r.OptionalText("to") is { } rawTo)
        {
            if (ReportRange.TryParseDate(rawTo, out var t)) to = t;
            else r.Error("to", "to must be a store date in the form YYYY-MM-DD.");
        }

        if (from is { } fd && to is { } td && td <= fd)
        {
            r.Error("to", "to must be later than from (to is exclusive).");
        }

        if (!r.IsValid)
        {
            return Problem(c => Problems.ValidationFailed(c, r.Errors));
        }

        var result = await reads.ListSalesAsync(new SaleListQuery(page, pageSize, sort, status,
            from is { } a ? StoreDay.StartOf(a) : null, to is { } b ? StoreDay.StartOf(b) : null), ct);
        return TypedResults.Ok(new PagedResult<SaleListItemDto>(result.Items.Select(StockDtos.Map).ToList(), result.TotalCount, result.Page, result.PageSize));
    }

    private static async Task<IResult> GetAsync(string saleId, ISaleReadQueries reads, StoredResponseFactory responses, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (StockHeaders.PathId(saleId, errors, StockHeaders.SaleIdName) is not { } id)
        {
            return Problem(c => Problems.ValidationFailed(c, errors));
        }

        var detail = await reads.GetSaleAsync(id, ct);
        return detail is null ? NotFound(id) : new StoredResult(responses.ForSale(detail, StatusCodes.Status200OK));
    }

    private static async Task<IResult> CreateAsync(HttpContext http, SaleHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var key = StockHeaders.IdempotencyKey(http.Request.Headers, errors);
        var body = await SaleBodyReader.ReadCreateAsync(http.Request);
        foreach (var (name, messages) in body.Errors)
        {
            errors[name] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        var result = await handlers.CreateAsync(new CreateSaleCommand(UserId(http), key!, body.Lines), ct);
        return Map(http, result);
    }

    private static async Task<IResult> CancelAsync(HttpContext http, string saleId, SaleHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(saleId, errors, StockHeaders.SaleIdName);
        var key = StockHeaders.IdempotencyKey(http.Request.Headers, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await SaleBodyReader.ReadCancelAsync(http.Request);
        foreach (var (name, messages) in body.Errors)
        {
            errors[name] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        var result = await handlers.CancelAsync(new CancelSaleCommand(UserId(http), id!.Value, ifMatch, key!, body.Reason), ct);
        return Map(http, result);
    }

    private static Guid UserId(HttpContext http) =>
        SessionPrincipal.TryRead(http.User, out var userId, out _) ? userId : throw new InvalidOperationException("Authorized request without a session principal.");

    private static IResult Map(HttpContext http, SaleResult result)
    {
        switch (result)
        {
            case SaleResult.Stored stored:
                // Fresh and replayed alike: verbatim. A 201 also carries Location, rebuilt from the stored body so a replay answers exactly like the first response.
                return new StoredResult(stored.Response, stored.Response.StatusCode == StatusCodes.Status201Created ? LocationOf(stored.Response) : null);
            case SaleResult.Invalid invalid:
                var errors = invalid.Issues.GroupBy(i => i.Path, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Select(i => i.Message).ToArray(), StringComparer.Ordinal);
                return Problem(c => Problems.BodyInvalid(c, errors));
            case SaleResult.NotFound:
                return Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found", "No sale exists with this id."));
            case SaleResult.PreconditionRequired:
                return Problem(c => Problems.ForCode(c, ErrorCodes.PreconditionRequired));
            case SaleResult.Stale:
                return Problem(c => Problems.ForCode(c, ErrorCodes.StaleVersion));
            case SaleResult.InvalidState state:
                return Problem(c => Problems.ForCode(c, ErrorCodes.InvalidStateTransition, state.Message));
            case SaleResult.KeyReused:
                return Problem(c => Problems.ForCode(c, ErrorCodes.IdempotencyKeyReused));
            case SaleResult.VariantInactive inactive:
                return Problem(c => Problems.ForCode(c, ErrorCodes.VariantInactive,
                    string.Create(CultureInfo.InvariantCulture, $"Variant {inactive.VariantId} is inactive and cannot be sold. Nothing was written.")));
            case SaleResult.FractionNotAllowed fraction:
                return Problem(c => Problems.ForCode(c, ErrorCodes.FractionNotAllowed,
                    string.Create(CultureInfo.InvariantCulture, $"Variant {fraction.VariantId} has a fractional line quantity but its unit does not allow fractions. Nothing was written.")));
            case SaleResult.InsufficientStock shortage:
                return Problem(c => Problems.ForCode(c, ErrorCodes.InsufficientStock,
                    string.Create(CultureInfo.InvariantCulture, $"The shelf stock of variant {shortage.VariantId} is lower than the requested quantity. Nothing was written.")));
            case SaleResult.Busy:
                return Problem(c => Problems.ForCode(c, ErrorCodes.ServiceBusy));
            case SaleResult.Defect defect:
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("YapiMarket.Api.Stock")
                    .LogCritical("Sale write rolled back because of a server defect: {Message}", defect.Message);
                return Problem(c => Problems.WriteAsync(c, StatusCodes.Status500InternalServerError, ErrorCodes.InternalError,
                    "Unexpected error", "An unexpected error occurred. Quote the traceId when reporting it."));
            default:
                throw new InvalidOperationException("Unmapped sale result " + result.GetType().Name);
        }
    }

    private static string LocationOf(StoredResponse response)
    {
        using var doc = JsonDocument.Parse(response.Body);
        return string.Create(CultureInfo.InvariantCulture, $"{SalesPath}/{doc.RootElement.GetProperty("saleId").GetInt64()}");
    }

    private static IResult NotFound(long id) =>
        Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found",
            string.Create(CultureInfo.InvariantCulture, $"No sale exists with id {id}.")));

    private static IResult Problem(Func<HttpContext, Task> write) => new ProblemResult(write);

    private sealed class ProblemResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }
}

using System.Globalization;
using System.Text.Json;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Catalog;
using YapiMarket.Api.Http;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Api.Stock;

/// <summary>
/// The six stock count operations of contract 0.5.7 (ADR-024, ADR-048 D7). Endpoints contain transport concerns only (media type, header and path parsing, body reading,
/// result mapping); every rule lives in <see cref="StockCountHandlers"/> and <see cref="IStockCountReadQueries"/>. Pipeline before a handler runs: 401, CSRF 403 (cookie),
/// policy 403, 415 (create only), 400; inside the transaction 404, 428, actor 403, idempotency, 409. Approve, reject and cancel have no body: none is read and the
/// Content-Type is ignored (like <c>postOpeningBalance</c>).
/// </summary>
public static class StockCountEndpoints
{
    public const string CreateStockCount = "createStockCount";
    public const string ListStockCounts = "listStockCounts";
    public const string GetStockCount = "getStockCount";
    public const string ApproveStockCount = "approveStockCount";
    public const string RejectStockCount = "rejectStockCount";
    public const string CancelStockCount = "cancelStockCount";

    private const string CountsPath = "/api/v1/stock-counts";

    private static readonly Dictionary<string, StockCountSort> Sorts = BuildSorts();

    private static Dictionary<string, StockCountSort> BuildSorts()
    {
        var fields = new Dictionary<string, StockCountSortField>
        {
            ["createdAt"] = StockCountSortField.CreatedAt,
            ["stockCountId"] = StockCountSortField.StockCountId,
            ["status"] = StockCountSortField.Status,
        };
        var result = new Dictionary<string, StockCountSort>(StringComparer.Ordinal);
        foreach (var (name, field) in fields)
        {
            result[name] = new StockCountSort(field, SortDirection.Ascending);
            result["-" + name] = new StockCountSort(field, SortDirection.Descending);
        }

        return result;
    }

    public static IEndpointRouteBuilder MapStockCountEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1");
        group.MapGet("/stock-counts", ListAsync).WithName(ListStockCounts).RequireAuthorization(Permissions.StockRead);
        group.MapGet("/stock-counts/{stockCountId}", GetAsync).WithName(GetStockCount).RequireAuthorization(Permissions.StockRead);
        group.MapPost("/stock-counts", CreateAsync).WithName(CreateStockCount).RequireAuthorization(Permissions.StockCountAny);
        group.MapPost("/stock-counts/{stockCountId}/approve", ApproveAsync).WithName(ApproveStockCount).RequireAuthorization(Permissions.StockAdjustApprove);
        group.MapPost("/stock-counts/{stockCountId}/reject", RejectAsync).WithName(RejectStockCount).RequireAuthorization(Permissions.StockAdjustApprove);
        group.MapPost("/stock-counts/{stockCountId}/cancel", CancelAsync).WithName(CancelStockCount).RequireAuthorization(Permissions.StockCountAny);
        return app;
    }

    private static async Task<IResult> ListAsync(HttpContext http, IStockCountReadQueries reads, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(Sorts, StockCountSort.Default);
        StockCountStatus? status = null;
        if (r.OptionalText("status") is { } rawStatus)
        {
            if (StockCountStatuses.TryParse(rawStatus, out var parsed)) status = parsed;
            else r.Error("status", "status must be SUBMITTED, APPROVED, REJECTED or CANCELLED.");
        }

        var mine = false;
        if (r.OptionalText("createdBy") is { } rawCreator)
        {
            if (rawCreator == "me") mine = true;
            else r.Error("createdBy", "createdBy must be me.");
        }

        if (!r.IsValid)
        {
            return Problem(c => Problems.ValidationFailed(c, r.Errors));
        }

        var result = await reads.ListStockCountsAsync(new StockCountListQuery(page, pageSize, sort, status, mine ? UserId(http) : null), ct);
        return TypedResults.Ok(new PagedResult<StockCountListItemDto>(result.Items.Select(StockDtos.Map).ToList(), result.TotalCount, result.Page, result.PageSize));
    }

    private static async Task<IResult> GetAsync(string stockCountId, IStockCountReadQueries reads, StoredResponseFactory responses, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (StockHeaders.PathId(stockCountId, errors, StockHeaders.StockCountIdName) is not { } id)
        {
            return Problem(c => Problems.ValidationFailed(c, errors));
        }

        var detail = await reads.GetStockCountAsync(id, ct);
        return detail is null ? NotFound(id) : new StoredResult(responses.ForStockCount(detail, StatusCodes.Status200OK));
    }

    private static async Task<IResult> CreateAsync(HttpContext http, StockCountHandlers handlers, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var key = StockHeaders.IdempotencyKey(http.Request.Headers, errors);
        var body = await StockCountBodyReader.ReadAsync(http.Request);
        foreach (var (name, messages) in body.Errors)
        {
            errors[name] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        var command = new CreateStockCountCommand(
            UserId(http), key!, body.Lines, Holds(http, Permissions.StockCountShelf), Holds(http, Permissions.StockCountWarehouse));
        return Map(http, await handlers.CreateAsync(command, ct));
    }

    private static async Task<IResult> ApproveAsync(HttpContext http, string stockCountId, StockCountHandlers handlers, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(stockCountId, errors, StockHeaders.StockCountIdName);
        var key = StockHeaders.IdempotencyKey(http.Request.Headers, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        if (errors.Count > 0)
        {
            return Problem(c => Problems.ValidationFailed(c, errors));
        }

        return Map(http, await handlers.ApproveAsync(new ApproveStockCountCommand(UserId(http), id!.Value, ifMatch, key!), ct));
    }

    private static async Task<IResult> RejectAsync(HttpContext http, string stockCountId, StockCountHandlers handlers, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(stockCountId, errors, StockHeaders.StockCountIdName);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        if (errors.Count > 0)
        {
            return Problem(c => Problems.ValidationFailed(c, errors));
        }

        return Map(http, await handlers.RejectAsync(new RejectStockCountCommand(UserId(http), id!.Value, ifMatch), ct));
    }

    private static async Task<IResult> CancelAsync(HttpContext http, string stockCountId, StockCountHandlers handlers, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(stockCountId, errors, StockHeaders.StockCountIdName);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        if (errors.Count > 0)
        {
            return Problem(c => Problems.ValidationFailed(c, errors));
        }

        return Map(http, await handlers.CancelAsync(new CancelStockCountCommand(UserId(http), id!.Value, ifMatch), ct));
    }

    private static Guid UserId(HttpContext http) =>
        SessionPrincipal.TryRead(http.User, out var userId, out _) ? userId : throw new InvalidOperationException("Authorized request without a session principal.");

    /// <summary>Same rule as the policies: any role claim of the session that grants the permission through the shared Application map.</summary>
    private static bool Holds(HttpContext http, string permission) =>
        http.User.Claims.Any(c => c.Type == AuthConstants.RoleClaim && RolePermissionMap.Grants(c.Value, permission));

    private static IResult Map(HttpContext http, StockCountResult result)
    {
        switch (result)
        {
            case StockCountResult.Stored stored:
                // Fresh and replayed alike: verbatim. A 201 also carries Location, rebuilt from the stored body so a replay answers exactly like the first response.
                return new StoredResult(stored.Response, stored.Response.StatusCode == StatusCodes.Status201Created ? LocationOf(stored.Response) : null);
            case StockCountResult.Invalid invalid:
                var errors = invalid.Issues.GroupBy(i => i.Path, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Select(i => i.Message).ToArray(), StringComparer.Ordinal);
                return Problem(c => Problems.BodyInvalid(c, errors));
            case StockCountResult.Forbidden:
                return Problem(Problems.Forbidden);
            case StockCountResult.FourEyesRequired:
                return Problem(c => Problems.ForCode(c, ErrorCodes.FourEyesRequired));
            case StockCountResult.NotFound:
                return Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found", "No stock count exists with this id."));
            case StockCountResult.PreconditionRequired:
                return Problem(c => Problems.ForCode(c, ErrorCodes.PreconditionRequired));
            case StockCountResult.Stale:
                return Problem(c => Problems.ForCode(c, ErrorCodes.StaleVersion));
            case StockCountResult.InvalidState state:
                return Problem(c => Problems.ForCode(c, ErrorCodes.InvalidStateTransition, state.Message));
            case StockCountResult.KeyReused:
                return Problem(c => Problems.ForCode(c, ErrorCodes.IdempotencyKeyReused));
            case StockCountResult.FractionNotAllowed fraction:
                return Problem(c => Problems.ForCode(c, ErrorCodes.FractionNotAllowed,
                    string.Create(CultureInfo.InvariantCulture, $"Variant {fraction.VariantId} has a fractional counted quantity but its unit does not allow fractions. Nothing was written.")));
            case StockCountResult.CountPending pending:
                return Problem(c => Problems.ForCode(c, ErrorCodes.CountPending,
                    string.Create(CultureInfo.InvariantCulture, $"Variant {pending.VariantId} at {StockLocations.ToWire(pending.Location)} already has an open stock count. Nothing was written.")));
            case StockCountResult.InsufficientStock shortage:
                return Problem(c => Problems.ForCode(c, ErrorCodes.InsufficientStock,
                    string.Create(CultureInfo.InvariantCulture, $"Approving would make the available stock of variant {shortage.VariantId} at {StockLocations.ToWire(shortage.Location)} negative. Nothing was posted.")));
            case StockCountResult.QuantityOverflow:
                return Problem(c => Problems.BodyInvalid(c, new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    [StockHeaders.StockCountIdName] = ["Approving would exceed the maximum stock quantity of a location. Nothing was posted."],
                }));
            case StockCountResult.Busy:
                return Problem(c => Problems.ForCode(c, ErrorCodes.ServiceBusy));
            case StockCountResult.Defect defect:
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("YapiMarket.Api.Stock")
                    .LogCritical("Stock count write rolled back because of a server defect: {Message}", defect.Message);
                return Problem(c => Problems.WriteAsync(c, StatusCodes.Status500InternalServerError, ErrorCodes.InternalError,
                    "Unexpected error", "An unexpected error occurred. Quote the traceId when reporting it."));
            default:
                throw new InvalidOperationException("Unmapped stock count result " + result.GetType().Name);
        }
    }

    private static string LocationOf(StoredResponse response)
    {
        using var doc = JsonDocument.Parse(response.Body);
        return string.Create(CultureInfo.InvariantCulture, $"{CountsPath}/{doc.RootElement.GetProperty("stockCountId").GetInt64()}");
    }

    private static IResult NotFound(long id) =>
        Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found",
            string.Create(CultureInfo.InvariantCulture, $"No stock count exists with id {id}.")));

    private static IResult Problem(Func<HttpContext, Task> write) => new ProblemResult(write);

    private sealed class ProblemResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }
}

using System.Globalization;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Catalog;
using YapiMarket.Api.Http;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Api.Stock;

/// <summary>
/// The replenishment request operations of contract 0.5.9 (ADR-049 amendment 1, slice S1: list, get, edit, cancel), 0.5.10 (amendment 2, slice S2: prepare, hold, ship) and 0.5.11
/// (amendment 3, slice S3: shipment list and get, receive, resolve, cancel the remainder). Endpoints contain transport concerns only (media type, header and path
/// parsing, body reading, result mapping); every rule lives in <see cref="ReplenishmentHandlers"/> and <see cref="IReplenishmentReadQueries"/>. Requests are created only by
/// the threshold evaluator. Pipeline before a handler runs: 401, CSRF 403 (cookie), permission 403 (policies), 415 (writes), 400; inside the transaction 404, 428, 409.
/// </summary>
public static class ReplenishmentEndpoints
{
    public const string ListReplenishmentRequests = "listReplenishmentRequests";
    public const string GetReplenishmentRequest = "getReplenishmentRequest";
    public const string ChangeReplenishmentQuantity = "changeReplenishmentQuantity";
    public const string CancelReplenishmentRequest = "cancelReplenishmentRequest";
    public const string PrepareReplenishmentRequest = "prepareReplenishmentRequest";
    public const string HoldReplenishmentRequest = "holdReplenishmentRequest";
    public const string CreateReplenishmentShipment = "createReplenishmentShipment";
    public const string CancelReplenishmentRemainder = "cancelReplenishmentRemainder";
    public const string ListReplenishmentShipments = "listReplenishmentShipments";
    public const string GetReplenishmentShipment = "getReplenishmentShipment";
    public const string ReceiveReplenishmentShipment = "receiveReplenishmentShipment";
    public const string ResolveReplenishmentShipment = "resolveReplenishmentShipment";
    public static readonly string[] ShipmentStatuses = [ReplenishmentShipmentStatuses.InTransit, ReplenishmentShipmentStatuses.Received, ReplenishmentShipmentStatuses.Discrepancy, ReplenishmentShipmentStatuses.Resolved];

    private static readonly Dictionary<string, ReplenishmentShipmentSort> ShipmentSorts = BuildShipmentSorts();

    private static Dictionary<string, ReplenishmentShipmentSort> BuildShipmentSorts()
    {
        var fields = new Dictionary<string, ReplenishmentShipmentSortField>
        {
            ["shippedAt"] = ReplenishmentShipmentSortField.ShippedAt,
            ["replenishmentShipmentId"] = ReplenishmentShipmentSortField.ShipmentId,
            ["status"] = ReplenishmentShipmentSortField.Status,
        };
        var result = new Dictionary<string, ReplenishmentShipmentSort>(StringComparer.Ordinal);
        foreach (var (name, field) in fields)
        {
            result[name] = new ReplenishmentShipmentSort(field, SortDirection.Ascending);
            result["-" + name] = new ReplenishmentShipmentSort(field, SortDirection.Descending);
        }

        return result;
    }

    private static readonly Dictionary<string, ReplenishmentSort> Sorts = BuildSorts();

    private static Dictionary<string, ReplenishmentSort> BuildSorts()
    {
        var fields = new Dictionary<string, ReplenishmentSortField>
        {
            ["createdAt"] = ReplenishmentSortField.CreatedAt,
            ["replenishmentRequestId"] = ReplenishmentSortField.RequestId,
            ["status"] = ReplenishmentSortField.Status,
        };
        var result = new Dictionary<string, ReplenishmentSort>(StringComparer.Ordinal);
        foreach (var (name, field) in fields)
        {
            result[name] = new ReplenishmentSort(field, SortDirection.Ascending);
            result["-" + name] = new ReplenishmentSort(field, SortDirection.Descending);
        }

        return result;
    }

    public static IEndpointRouteBuilder MapReplenishmentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1");
        group.MapGet("/replenishment-requests", ListAsync).WithName(ListReplenishmentRequests).RequireAuthorization(Permissions.StockRead);
        group.MapGet("/replenishment-requests/{replenishmentRequestId}", GetAsync).WithName(GetReplenishmentRequest).RequireAuthorization(Permissions.StockRead);
        group.MapPut("/replenishment-requests/{replenishmentRequestId}/quantity", ChangeQuantityAsync).WithName(ChangeReplenishmentQuantity).RequireAuthorization(Permissions.ReplenishmentEdit);
        group.MapPost("/replenishment-requests/{replenishmentRequestId}/cancel", CancelAsync).WithName(CancelReplenishmentRequest).RequireAuthorization(Permissions.ReplenishmentEdit);
        group.MapPost("/replenishment-requests/{replenishmentRequestId}/prepare", PrepareAsync).WithName(PrepareReplenishmentRequest).RequireAuthorization(Permissions.ReplenishmentFulfil);
        group.MapPost("/replenishment-requests/{replenishmentRequestId}/hold", HoldAsync).WithName(HoldReplenishmentRequest).RequireAuthorization(Permissions.ReplenishmentFulfil);
        group.MapPost("/replenishment-requests/{replenishmentRequestId}/shipments", ShipAsync).WithName(CreateReplenishmentShipment).RequireAuthorization(Permissions.ReplenishmentFulfil);
        group.MapPost("/replenishment-requests/{replenishmentRequestId}/cancel-remainder", CancelRemainderAsync).WithName(CancelReplenishmentRemainder).RequireAuthorization(Permissions.ReplenishmentCancelRemainder);
        group.MapGet("/replenishment-shipments", ListShipmentsAsync).WithName(ListReplenishmentShipments).RequireAuthorization(Permissions.StockRead);
        group.MapGet("/replenishment-shipments/{replenishmentShipmentId}", GetShipmentAsync).WithName(GetReplenishmentShipment).RequireAuthorization(Permissions.StockRead);
        group.MapPost("/replenishment-shipments/{replenishmentShipmentId}/receive", ReceiveAsync).WithName(ReceiveReplenishmentShipment).RequireAuthorization(Permissions.ReplenishmentReceive);
        group.MapPost("/replenishment-shipments/{replenishmentShipmentId}/resolve", ResolveAsync).WithName(ResolveReplenishmentShipment).RequireAuthorization(Permissions.DiscrepancyResolve);
        return app;
    }

    private static async Task<IResult> ListAsync(HttpContext http, IReplenishmentReadQueries reads, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(Sorts, ReplenishmentSort.Default);
        var variantId = r.OptionalId("variantId");

        // `status` is repeatable (any of the given states); exact, case-sensitive; an unknown or empty value is 400.
        var statuses = new List<ReplenishmentStatus>();
        foreach (var raw in http.Request.Query["status"])
        {
            if (ReplenishmentStatuses.TryParse(raw, out var parsed)) statuses.Add(parsed);
            else r.Error("status", $"'{raw}' is not a replenishment status (CREATED, PREPARING, ON_HOLD, PARTIALLY_SHIPPED, SHIPPED, COMPLETED or CANCELLED).");
        }

        if (!r.IsValid)
        {
            return Problem(c => Problems.ValidationFailed(c, r.Errors));
        }

        var result = await reads.ListAsync(new ReplenishmentListQuery(page, pageSize, sort, statuses.Distinct().ToArray(), variantId), ct);
        return TypedResults.Ok(new PagedResult<ReplenishmentRequestListItemDto>(result.Items.Select(StockDtos.Map).ToList(), result.TotalCount, result.Page, result.PageSize));
    }

    private static async Task<IResult> GetAsync(string replenishmentRequestId, IReplenishmentReadQueries reads, StoredResponseFactory responses, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (StockHeaders.PathId(replenishmentRequestId, errors, StockHeaders.ReplenishmentRequestIdName) is not { } id)
        {
            return Problem(c => Problems.ValidationFailed(c, errors));
        }

        var detail = await reads.GetAsync(id, ct);
        return detail is null ? NotFound(id) : new StoredResult(responses.ForReplenishment(detail, StatusCodes.Status200OK));
    }

    private static async Task<IResult> ChangeQuantityAsync(
        HttpContext http, string replenishmentRequestId, ReplenishmentHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(replenishmentRequestId, errors, StockHeaders.ReplenishmentRequestIdName);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await ReplenishmentBodyReader.ReadAsync(http.Request, "quantity");
        foreach (var (name, messages) in body.Errors)
        {
            errors[name] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        return Map(http, responses, await handlers.ChangeQuantityAsync(new ChangeReplenishmentQuantityCommand(UserId(http), id!.Value, ifMatch, body.Value), ct));
    }

    private static async Task<IResult> CancelAsync(
        HttpContext http, string replenishmentRequestId, ReplenishmentHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(replenishmentRequestId, errors, StockHeaders.ReplenishmentRequestIdName);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await ReplenishmentBodyReader.ReadAsync(http.Request, "reason");
        foreach (var (name, messages) in body.Errors)
        {
            errors[name] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        return Map(http, responses, await handlers.CancelAsync(new CancelReplenishmentRequestCommand(UserId(http), id!.Value, ifMatch, body.Value), ct));
    }

    // Body-less like approveStockCount: no Content-Type check, a body (if any) is ignored.
    private static async Task<IResult> PrepareAsync(HttpContext http, string replenishmentRequestId, ReplenishmentHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(replenishmentRequestId, errors, StockHeaders.ReplenishmentRequestIdName);
        var key = StockHeaders.IdempotencyKey(http.Request.Headers, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        if (errors.Count > 0)
        {
            return Problem(c => Problems.ValidationFailed(c, errors));
        }

        return Map(http, responses, await handlers.PrepareAsync(new PrepareReplenishmentCommand(UserId(http), id!.Value, ifMatch, key!), ct));
    }

    private static async Task<IResult> HoldAsync(HttpContext http, string replenishmentRequestId, ReplenishmentHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(replenishmentRequestId, errors, StockHeaders.ReplenishmentRequestIdName);
        var key = StockHeaders.IdempotencyKey(http.Request.Headers, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await ReplenishmentBodyReader.ReadAsync(http.Request, "reason");
        foreach (var (name, messages) in body.Errors)
        {
            errors[name] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        return Map(http, responses, await handlers.HoldAsync(new HoldReplenishmentCommand(UserId(http), id!.Value, ifMatch, key!, body.Value), ct));
    }

    private static async Task<IResult> ShipAsync(HttpContext http, string replenishmentRequestId, ReplenishmentHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(replenishmentRequestId, errors, StockHeaders.ReplenishmentRequestIdName);
        var key = StockHeaders.IdempotencyKey(http.Request.Headers, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await ReplenishmentBodyReader.ReadAsync(http.Request, "quantity");
        foreach (var (name, messages) in body.Errors)
        {
            errors[name] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        return Map(http, responses, await handlers.ShipAsync(new ShipReplenishmentCommand(UserId(http), id!.Value, ifMatch, key!, body.Value), ct));
    }

    private static async Task<IResult> CancelRemainderAsync(HttpContext http, string replenishmentRequestId, ReplenishmentHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(replenishmentRequestId, errors, StockHeaders.ReplenishmentRequestIdName);
        var key = StockHeaders.IdempotencyKey(http.Request.Headers, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await ReplenishmentBodyReader.ReadAsync(http.Request, "reason");
        foreach (var (name, messages) in body.Errors)
        {
            errors[name] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        return Map(http, responses, await handlers.CancelRemainderAsync(new CancelRemainderCommand(UserId(http), id!.Value, ifMatch, key!, body.Value), ct));
    }

    private static async Task<IResult> ReceiveAsync(HttpContext http, string replenishmentShipmentId, ReplenishmentHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(replenishmentShipmentId, errors, StockHeaders.ReplenishmentShipmentIdName);
        var key = StockHeaders.IdempotencyKey(http.Request.Headers, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await ReplenishmentBodyReader.ReadAsync(http.Request, "receivedQuantity");
        foreach (var (name, messages) in body.Errors)
        {
            errors[name] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        return Map(http, responses, await handlers.ReceiveAsync(new ReceiveShipmentCommand(UserId(http), id!.Value, ifMatch, key!, body.Value), ct), Shipment);
    }

    private static async Task<IResult> ResolveAsync(HttpContext http, string replenishmentShipmentId, ReplenishmentHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(replenishmentShipmentId, errors, StockHeaders.ReplenishmentShipmentIdName);
        var key = StockHeaders.IdempotencyKey(http.Request.Headers, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await ReplenishmentBodyReader.ReadMembersAsync(http.Request, "resolution", "reason");
        foreach (var (name, messages) in body.Errors)
        {
            errors[name] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        return Map(http, responses,
            await handlers.ResolveAsync(new ResolveShipmentCommand(UserId(http), id!.Value, ifMatch, key!, body.Values.GetValueOrDefault("resolution"), body.Values.GetValueOrDefault("reason")), ct), Shipment);
    }

    private static async Task<IResult> ListShipmentsAsync(HttpContext http, IReplenishmentReadQueries reads, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(ShipmentSorts, ReplenishmentShipmentSort.Default);
        var variantId = r.OptionalId("variantId");
        long? requestId = null;
        if (r.OptionalText("requestId") is { } rawRequestId)
        {
            if (DocumentIdRules.TryParse(rawRequestId, out var parsedId)) requestId = parsedId;
            else r.Error("requestId", "requestId must be a positive integer (ASCII digits only, 1 to 9007199254740991).");
        }

        // `status` is repeatable (any of the given states); exact, case-sensitive; an unknown or empty value is 400.
        var statuses = new List<string>();
        foreach (var raw in http.Request.Query["status"])
        {
            if (raw is not null && ShipmentStatuses.Contains(raw)) statuses.Add(raw);
            else r.Error("status", $"'{raw}' is not a shipment status (IN_TRANSIT, RECEIVED, DISCREPANCY or RESOLVED).");
        }

        if (!r.IsValid)
        {
            return Problem(c => Problems.ValidationFailed(c, r.Errors));
        }

        var result = await reads.ListShipmentsAsync(new ReplenishmentShipmentListQuery(page, pageSize, sort, statuses.Distinct().ToArray(), variantId, requestId), ct);
        return TypedResults.Ok(new PagedResult<ReplenishmentShipmentDetailDto>(result.Items.Select(StockDtos.Map).ToList(), result.TotalCount, result.Page, result.PageSize));
    }

    private static async Task<IResult> GetShipmentAsync(string replenishmentShipmentId, IReplenishmentReadQueries reads, StoredResponseFactory responses, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (StockHeaders.PathId(replenishmentShipmentId, errors, StockHeaders.ReplenishmentShipmentIdName) is not { } id)
        {
            return Problem(c => Problems.ValidationFailed(c, errors));
        }

        var detail = await reads.GetShipmentAsync(id, ct);
        return detail is null ? NotFound(id, Shipment) : new StoredResult(responses.ForReplenishmentShipment(detail, StatusCodes.Status200OK));
    }

    private static Guid UserId(HttpContext http) =>
        SessionPrincipal.TryRead(http.User, out var userId, out _) ? userId : throw new InvalidOperationException("Authorized request without a session principal.");

    private const string Shipment = "replenishment shipment";

    private static IResult Map(HttpContext http, StoredResponseFactory responses, ReplenishmentResult result, string subject = "replenishment request")
    {
        switch (result)
        {
            case ReplenishmentResult.Succeeded done:
                return new StoredResult(responses.ForReplenishment(done.Detail, StatusCodes.Status200OK));
            case ReplenishmentResult.Stored stored:
                return new StoredResult(stored.Response); // fresh and replayed alike: verbatim (200, or 201 for a shipment)
            case ReplenishmentResult.KeyReused:
                return Problem(c => Problems.ForCode(c, ErrorCodes.IdempotencyKeyReused));
            case ReplenishmentResult.InsufficientStock:
                return Problem(c => Problems.ForCode(c, ErrorCodes.InsufficientStock, "No stock is available at the warehouse for this request. Nothing was reserved."));
            case ReplenishmentResult.QuantityExceedsReserved:
                return Problem(c => Problems.ForCode(c, ErrorCodes.QuantityExceedsReserved));
            case ReplenishmentResult.QuantityExceedsShipped:
                return Problem(c => Problems.ForCode(c, ErrorCodes.QuantityExceedsShipped));
            case ReplenishmentResult.Invalid invalid:
                var errors = invalid.Issues.GroupBy(i => i.Path, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Select(i => i.Message).ToArray(), StringComparer.Ordinal);
                return Problem(c => Problems.BodyInvalid(c, errors));
            case ReplenishmentResult.NotFound:
                return Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found", $"No {subject} exists with this id."));
            case ReplenishmentResult.PreconditionRequired:
                return Problem(c => Problems.ForCode(c, ErrorCodes.PreconditionRequired));
            case ReplenishmentResult.Stale:
                return Problem(c => Problems.ForCode(c, ErrorCodes.StaleVersion));
            case ReplenishmentResult.Locked:
                return Problem(c => Problems.ForCode(c, ErrorCodes.RequestLocked));
            case ReplenishmentResult.InvalidState state:
                return Problem(c => Problems.ForCode(c, ErrorCodes.InvalidStateTransition, state.Message));
            case ReplenishmentResult.FractionNotAllowed:
                return Problem(c => Problems.ForCode(c, ErrorCodes.FractionNotAllowed, "The quantity has fractions but the unit of the variant does not allow them. Nothing was changed."));
            case ReplenishmentResult.Busy:
                return Problem(c => Problems.ForCode(c, ErrorCodes.ServiceBusy));
            case ReplenishmentResult.Defect defect:
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("YapiMarket.Api.Stock")
                    .LogCritical("Replenishment write rolled back because of a server defect: {Message}", defect.Message);
                return Problem(c => Problems.WriteAsync(c, StatusCodes.Status500InternalServerError, ErrorCodes.InternalError,
                    "Unexpected error", "An unexpected error occurred. Quote the traceId when reporting it."));
            default:
                throw new InvalidOperationException("Unmapped replenishment result " + result.GetType().Name);
        }
    }

    private static IResult NotFound(long id, string subject = "replenishment request") =>
        Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found",
            string.Create(CultureInfo.InvariantCulture, $"No {subject} exists with id {id}.")));

    private static IResult Problem(Func<HttpContext, Task> write) => new ProblemResult(write);

    private sealed class ProblemResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }
}

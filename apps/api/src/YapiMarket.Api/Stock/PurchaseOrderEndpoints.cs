using System.Globalization;
using System.Text;
using System.Text.Json;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Catalog;
using YapiMarket.Api.Http;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Api.Stock;

/// <summary>
/// The five purchase order operations of contract 0.5.15 (ADR-050 S3: approve = create an order from pending procurement requests, list, get, close; S4: goods receipt). Endpoints contain
/// transport concerns only (media type, header and path parsing, body reading, result mapping); every rule lives in <see cref="PurchaseOrderHandlers"/> and
/// <see cref="IPurchaseOrderReadQueries"/>. Pipeline before a handler runs: 401, CSRF 403 (cookie), permission 403 (policies), 415, 400; inside the transaction 404, 428,
/// idempotency, 409.
/// </summary>
public static class PurchaseOrderEndpoints
{
    public const string CreatePurchaseOrder = "createPurchaseOrder";
    public const string ListPurchaseOrders = "listPurchaseOrders";
    public const string GetPurchaseOrder = "getPurchaseOrder";
    public const string ClosePurchaseOrder = "closePurchaseOrder";
    public const string CreateGoodsReceipt = "createGoodsReceipt";
    public const string SetPurchaseOrderShipment = "setPurchaseOrderShipment";

    public const string OrderIdName = "purchaseOrderId";
    private const string OrdersPath = "/api/v1/purchase-orders";

    private static readonly Dictionary<string, PurchaseOrderSort> Sorts = BuildSorts();

    private static Dictionary<string, PurchaseOrderSort> BuildSorts()
    {
        var fields = new Dictionary<string, PurchaseOrderSortField>
        {
            ["createdAt"] = PurchaseOrderSortField.CreatedAt,
            ["purchaseOrderId"] = PurchaseOrderSortField.PurchaseOrderId,
            ["status"] = PurchaseOrderSortField.Status,
        };
        var result = new Dictionary<string, PurchaseOrderSort>(StringComparer.Ordinal);
        foreach (var (name, field) in fields)
        {
            result[name] = new PurchaseOrderSort(field, SortDirection.Ascending);
            result["-" + name] = new PurchaseOrderSort(field, SortDirection.Descending);
        }

        return result;
    }

    public static IEndpointRouteBuilder MapPurchaseOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1");
        group.MapGet("/purchase-orders", ListAsync).WithName(ListPurchaseOrders).RequireAuthorization(Permissions.StockRead);
        group.MapGet("/purchase-orders/{purchaseOrderId}", GetAsync).WithName(GetPurchaseOrder).RequireAuthorization(Permissions.StockRead);
        group.MapPost("/purchase-orders", CreateAsync).WithName(CreatePurchaseOrder).RequireAuthorization(Permissions.ProcurementApprove);
        group.MapPost("/purchase-orders/{purchaseOrderId}/close", CloseAsync).WithName(ClosePurchaseOrder).RequireAuthorization(Permissions.PoCloseShort);
        group.MapPost("/purchase-orders/{purchaseOrderId}/receipts", ReceiveAsync).WithName(CreateGoodsReceipt).RequireAuthorization(Permissions.GoodsReceiptConfirm);
        group.MapPut("/purchase-orders/{purchaseOrderId}/shipment", SetShipmentAsync).WithName(SetPurchaseOrderShipment).RequireAuthorization(Permissions.ProcurementApprove);
        return app;
    }

    private static async Task<IResult> SetShipmentAsync(HttpContext http, string purchaseOrderId, PurchaseOrderHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(purchaseOrderId, errors, OrderIdName);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await ShipmentBodyReader.ReadAsync(http.Request);
        foreach (var (name, messages) in body.Errors)
        {
            errors[name] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        return ProcurementEndpoints.Map(http, responses,
            await handlers.SetShipmentAsync(new SetPurchaseOrderShipmentCommand(UserId(http), id!.Value, ifMatch, body.Status, body.Date), ct), "purchase order");
    }

    private static async Task<IResult> ListAsync(HttpContext http, IPurchaseOrderReadQueries reads, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(Sorts, PurchaseOrderSort.Default);
        var supplierId = r.OptionalId("supplierId");

        // `status` is repeatable (any of the given states); exact, case-sensitive; an unknown or empty value is 400.
        var statuses = new List<PurchaseOrderStatus>();
        foreach (var raw in http.Request.Query["status"])
        {
            if (PurchaseOrderStatuses.TryParse(raw, out var parsed)) statuses.Add(parsed);
            else r.Error("status", $"'{raw}' is not a purchase order status (SUBMITTED, PARTIALLY_RECEIVED, COMPLETED, CLOSED_SHORT or CANCELLED).");
        }

        if (!r.IsValid)
        {
            return Problem(c => Problems.ValidationFailed(c, r.Errors));
        }

        var result = await reads.ListAsync(new PurchaseOrderListQuery(page, pageSize, sort, statuses.Distinct().ToArray(), supplierId), ct);
        return TypedResults.Ok(new PagedResult<PurchaseOrderListItemDto>(result.Items.Select(StockDtos.Map).ToList(), result.TotalCount, result.Page, result.PageSize));
    }

    private static async Task<IResult> GetAsync(string purchaseOrderId, IPurchaseOrderReadQueries reads, StoredResponseFactory responses, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (StockHeaders.PathId(purchaseOrderId, errors, OrderIdName) is not { } id)
        {
            return Problem(c => Problems.ValidationFailed(c, errors));
        }

        var detail = await reads.GetAsync(id, ct);
        return detail is null ? NotFound(id) : new StoredResult(responses.ForPurchaseOrder(detail, StatusCodes.Status200OK));
    }

    private static async Task<IResult> CreateAsync(HttpContext http, PurchaseOrderHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var key = StockHeaders.IdempotencyKey(http.Request.Headers, errors);
        var body = await PurchaseOrderBodyReader.ReadCreateAsync(http.Request);
        foreach (var (name, messages) in body.Errors)
        {
            errors[name] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        var result = await handlers.CreateAsync(new CreatePurchaseOrderCommand(UserId(http), key!, body.SupplierId, body.Lines), ct);
        if (result is ProcurementResult.Stored { Response.StatusCode: StatusCodes.Status201Created } created)
        {
            // Fresh and replayed alike: verbatim, with Location rebuilt from the stored body so a replay answers exactly like the first response.
            using var doc = JsonDocument.Parse(created.Response.Body);
            var location = string.Create(CultureInfo.InvariantCulture, $"{OrdersPath}/{doc.RootElement.GetProperty("purchaseOrderId").GetInt64()}");
            return new StoredResult(created.Response, location);
        }

        return ProcurementEndpoints.Map(http, responses, result, "purchase order");
    }

    private static async Task<IResult> CloseAsync(HttpContext http, string purchaseOrderId, PurchaseOrderHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(purchaseOrderId, errors, OrderIdName);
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

        return ProcurementEndpoints.Map(http, responses,
            await handlers.CloseAsync(new ClosePurchaseOrderCommand(UserId(http), id!.Value, ifMatch, key!, body.Value), ct), "purchase order");
    }

    private static async Task<IResult> ReceiveAsync(HttpContext http, string purchaseOrderId, GoodsReceiptHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(purchaseOrderId, errors, OrderIdName);
        var key = StockHeaders.IdempotencyKey(http.Request.Headers, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var body = await GoodsReceiptBodyReader.ReadAsync(http.Request);
        foreach (var (name, messages) in body.Errors)
        {
            errors[name] = messages;
        }

        if (errors.Count > 0 || !body.Readable)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        // 201 fresh and replayed alike, verbatim; no Location: a receipt has no GET of its own (ADR-050 S4 D2).
        return ProcurementEndpoints.Map(http, responses,
            await handlers.ConfirmAsync(new ConfirmGoodsReceiptCommand(UserId(http), id!.Value, ifMatch, key!, body.Note, body.Lines), ct), "purchase order");
    }

    private static Guid UserId(HttpContext http) =>
        SessionPrincipal.TryRead(http.User, out var userId, out _) ? userId : throw new InvalidOperationException("Authorized request without a session principal.");

    private static IResult NotFound(long id) =>
        Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found",
            string.Create(CultureInfo.InvariantCulture, $"No purchase order exists with id {id}.")));

    private static IResult Problem(Func<HttpContext, Task> write) => new ProblemResult(write);

    private sealed class ProblemResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }
}

/// <summary>
/// Result of reading the body of <c>createPurchaseOrder</c>. <see cref="Readable"/> false = malformed JSON, not an object, duplicate member or over the size limit:
/// 400 without <c>errors</c>. Otherwise <see cref="Errors"/> holds the structural problems (unknown members, wrong container types).
/// </summary>
internal sealed record PurchaseOrderBody(bool Readable, int? SupplierId, IReadOnlyList<PurchaseOrderLineRequest>? Lines, Dictionary<string, string[]> Errors);

/// <summary>
/// Strict raw reader of <c>{"supplierId", "lines":[{"procurementRequestId","quantity","version"}]}</c> (contract 0.5.14): at most 262144 bytes, duplicate members rejected,
/// unknown members reported under their sanitised name. Values of the wrong JSON type become an invalid raw value (0 or an empty string) so the validator reports them under
/// the contract key. Content-Type (415) is checked by the caller before this runs.
/// </summary>
internal static class PurchaseOrderBodyReader
{
    public static async Task<PurchaseOrderBody> ReadCreateAsync(HttpRequest request)
    {
        var bytes = await OpeningBalanceBodyReader.ReadLimitedAsync(request);
        if (bytes is null)
        {
            return Unreadable();
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 8,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Unreadable();
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            int? supplierId = null;
            List<PurchaseOrderLineRequest>? lines = null;
            foreach (var member in doc.RootElement.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "supplierId":
                        supplierId = member.Value.ValueKind == JsonValueKind.Null ? null : member.Value.ValueKind == JsonValueKind.Number && member.Value.TryGetInt32(out var id) ? id : 0;
                        break;
                    case "lines":
                        if (member.Value.ValueKind == JsonValueKind.Array)
                        {
                            lines = ReadLines(member.Value, errors);
                        }
                        else if (member.Value.ValueKind != JsonValueKind.Null)
                        {
                            errors["lines"] = ["lines must be an array."];
                        }

                        break;
                    default:
                        errors[AuthRequestBody.SafeName(member.Name)] = ["Unknown member."];
                        break;
                }
            }

            return new PurchaseOrderBody(true, supplierId, lines, errors);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return Unreadable();
        }
    }

    private static PurchaseOrderBody Unreadable() => new(false, null, null, new Dictionary<string, string[]>(StringComparer.Ordinal));

    private static List<PurchaseOrderLineRequest> ReadLines(JsonElement array, Dictionary<string, string[]> errors)
    {
        var lines = new List<PurchaseOrderLineRequest>(array.GetArrayLength());
        var index = 0;
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                lines.Add(null!); // the validator reports "A line must be an object." on lines[i]
                index++;
                continue;
            }

            long requestId = 0;
            string? quantity = null;
            string? version = null;
            foreach (var member in element.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "procurementRequestId":
                        requestId = member.Value.ValueKind == JsonValueKind.Number && member.Value.TryGetInt64(out var id) ? id : 0;
                        break;
                    case "quantity":
                        quantity = Text(member.Value);
                        break;
                    case "version":
                        version = Text(member.Value);
                        break;
                    default:
                        errors[string.Create(CultureInfo.InvariantCulture, $"lines[{index}].{AuthRequestBody.SafeName(member.Name)}")] = ["Unknown member."];
                        break;
                }
            }

            lines.Add(new PurchaseOrderLineRequest(requestId, quantity, version));
            index++;
        }

        return lines;
    }

    /// <summary>JSON string as is, JSON null as null (= missing), any other JSON type as "" (never valid).</summary>
    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null => null,
        _ => string.Empty,
    };
}

internal sealed record ShipmentBody(bool Readable, string? Status, string? Date, Dictionary<string, string[]> Errors);

/// <summary>
/// Strict raw reader of <c>{"shipmentStatus", "expectedDeliveryDate"?}</c> (contract 0.5.16): at most 262144 bytes, duplicate members rejected, unknown members reported.
/// JSON null or a missing <c>expectedDeliveryDate</c> clears the date; a value of the wrong JSON type becomes "" (never valid) so the validator reports it under its key.
/// </summary>
internal static class ShipmentBodyReader
{
    public static async Task<ShipmentBody> ReadAsync(HttpRequest request)
    {
        var bytes = await OpeningBalanceBodyReader.ReadLimitedAsync(request);
        if (bytes is null)
        {
            return Unreadable();
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 8,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Unreadable();
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            string? status = null;
            string? date = null;
            foreach (var member in doc.RootElement.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "shipmentStatus":
                        status = Text(member.Value);
                        break;
                    case "expectedDeliveryDate":
                        date = Text(member.Value);
                        break;
                    default:
                        errors[AuthRequestBody.SafeName(member.Name)] = ["Unknown member."];
                        break;
                }
            }

            return new ShipmentBody(true, status, date, errors);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return Unreadable();
        }
    }

    private static ShipmentBody Unreadable() => new(false, null, null, new Dictionary<string, string[]>(StringComparer.Ordinal));

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null => null,
        _ => string.Empty,
    };
}

/// <summary>Result of reading the body of <c>createGoodsReceipt</c>; same meaning as <see cref="PurchaseOrderBody"/>.</summary>
internal sealed record GoodsReceiptBody(bool Readable, string? Note, IReadOnlyList<GoodsReceiptLineRequest>? Lines, Dictionary<string, string[]> Errors);

/// <summary>
/// Strict raw reader of <c>{"note"?, "lines":[{"lineId","acceptedQuantity","rejectedQuantity","rejectReason"?}]}</c> (contract 0.5.15): at most 262144 bytes, duplicate members rejected,
/// unknown members reported under their sanitised name; values of the wrong JSON type become an invalid raw value so the validator reports them under the contract key.
/// JSON null is the same as a missing member.
/// </summary>
internal static class GoodsReceiptBodyReader
{
    public static async Task<GoodsReceiptBody> ReadAsync(HttpRequest request)
    {
        var bytes = await OpeningBalanceBodyReader.ReadLimitedAsync(request);
        if (bytes is null)
        {
            return Unreadable();
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 8,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Unreadable();
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            string? note = null;
            List<GoodsReceiptLineRequest>? lines = null;
            foreach (var member in doc.RootElement.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "note":
                        note = Text(member.Value);
                        break;
                    case "lines":
                        if (member.Value.ValueKind == JsonValueKind.Array)
                        {
                            lines = ReadLines(member.Value, errors);
                        }
                        else if (member.Value.ValueKind != JsonValueKind.Null)
                        {
                            errors["lines"] = ["lines must be an array."];
                        }

                        break;
                    default:
                        errors[AuthRequestBody.SafeName(member.Name)] = ["Unknown member."];
                        break;
                }
            }

            return new GoodsReceiptBody(true, note, lines, errors);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return Unreadable();
        }
    }

    private static GoodsReceiptBody Unreadable() => new(false, null, null, new Dictionary<string, string[]>(StringComparer.Ordinal));

    private static List<GoodsReceiptLineRequest> ReadLines(JsonElement array, Dictionary<string, string[]> errors)
    {
        var lines = new List<GoodsReceiptLineRequest>(array.GetArrayLength());
        var index = 0;
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                lines.Add(null!); // the validator reports "A line must be an object." on lines[i]
                index++;
                continue;
            }

            long? lineId = null;
            string? accepted = null;
            string? rejected = null;
            string? reason = null;
            foreach (var member in element.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "lineId":
                        lineId = member.Value.ValueKind == JsonValueKind.Null ? null : member.Value.ValueKind == JsonValueKind.Number && member.Value.TryGetInt64(out var id) ? id : 0;
                        break;
                    case "acceptedQuantity":
                        accepted = Text(member.Value);
                        break;
                    case "rejectedQuantity":
                        rejected = Text(member.Value);
                        break;
                    case "rejectReason":
                        reason = Text(member.Value);
                        break;
                    default:
                        errors[string.Create(CultureInfo.InvariantCulture, $"lines[{index}].{AuthRequestBody.SafeName(member.Name)}")] = ["Unknown member."];
                        break;
                }
            }

            lines.Add(new GoodsReceiptLineRequest(lineId, accepted, rejected, reason));
            index++;
        }

        return lines;
    }

    /// <summary>JSON string as is, JSON null as null (= missing), any other JSON type as "" (never valid).</summary>
    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null => null,
        _ => string.Empty,
    };
}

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
/// The procurement request operations of contract 0.5.13 (ADR-050 slice S2: list, get, change the quantity, choose the supplier, reject). Endpoints contain transport
/// concerns only (media type, header and path parsing, body reading, result mapping); every rule lives in <see cref="ProcurementHandlers"/> and
/// <see cref="IProcurementReadQueries"/>. Requests are created only by the threshold evaluator. Pipeline before a handler runs: 401, CSRF 403 (cookie), permission 403
/// (policies), 415 (writes), 400; inside the transaction 404, 428, 409.
/// </summary>
public static class ProcurementEndpoints
{
    public const string ListProcurementRequests = "listProcurementRequests";
    public const string GetProcurementRequest = "getProcurementRequest";
    public const string ChangeProcurementQuantity = "changeProcurementQuantity";
    public const string ChangeProcurementSupplier = "changeProcurementSupplier";
    public const string RejectProcurementRequest = "rejectProcurementRequest";

    public const string RequestIdName = "procurementRequestId";

    private static readonly Dictionary<string, ProcurementSort> Sorts = BuildSorts();

    private static Dictionary<string, ProcurementSort> BuildSorts()
    {
        var fields = new Dictionary<string, ProcurementSortField>
        {
            ["createdAt"] = ProcurementSortField.CreatedAt,
            ["procurementRequestId"] = ProcurementSortField.RequestId,
            ["status"] = ProcurementSortField.Status,
        };
        var result = new Dictionary<string, ProcurementSort>(StringComparer.Ordinal);
        foreach (var (name, field) in fields)
        {
            result[name] = new ProcurementSort(field, SortDirection.Ascending);
            result["-" + name] = new ProcurementSort(field, SortDirection.Descending);
        }

        return result;
    }

    public static IEndpointRouteBuilder MapProcurementEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1");
        group.MapGet("/procurement-requests", ListAsync).WithName(ListProcurementRequests).RequireAuthorization(Permissions.StockRead);
        group.MapGet("/procurement-requests/{procurementRequestId}", GetAsync).WithName(GetProcurementRequest).RequireAuthorization(Permissions.StockRead);
        group.MapPut("/procurement-requests/{procurementRequestId}/quantity", ChangeQuantityAsync).WithName(ChangeProcurementQuantity).RequireAuthorization(Permissions.ProcurementApprove);
        group.MapPut("/procurement-requests/{procurementRequestId}/supplier", ChangeSupplierAsync).WithName(ChangeProcurementSupplier).RequireAuthorization(Permissions.ProcurementApprove);
        group.MapPost("/procurement-requests/{procurementRequestId}/reject", RejectAsync).WithName(RejectProcurementRequest).RequireAuthorization(Permissions.ProcurementApprove);
        return app;
    }

    private static async Task<IResult> ListAsync(HttpContext http, IProcurementReadQueries reads, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        var sort = r.Sort(Sorts, ProcurementSort.Default);
        var variantId = r.OptionalId("variantId");

        // `status` is repeatable (any of the given states); exact, case-sensitive; an unknown or empty value is 400.
        var statuses = new List<ProcurementStatus>();
        foreach (var raw in http.Request.Query["status"])
        {
            if (ProcurementStatuses.TryParse(raw, out var parsed)) statuses.Add(parsed);
            else r.Error("status", $"'{raw}' is not a procurement request status (PENDING_APPROVAL, CONVERTED_TO_PO or REJECTED).");
        }

        if (!r.IsValid)
        {
            return Problem(c => Problems.ValidationFailed(c, r.Errors));
        }

        var result = await reads.ListAsync(new ProcurementListQuery(page, pageSize, sort, statuses.Distinct().ToArray(), variantId), ct);
        return TypedResults.Ok(new PagedResult<ProcurementRequestListItemDto>(result.Items.Select(StockDtos.Map).ToList(), result.TotalCount, result.Page, result.PageSize));
    }

    private static async Task<IResult> GetAsync(string procurementRequestId, IProcurementReadQueries reads, StoredResponseFactory responses, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (StockHeaders.PathId(procurementRequestId, errors, RequestIdName) is not { } id)
        {
            return Problem(c => Problems.ValidationFailed(c, errors));
        }

        var detail = await reads.GetAsync(id, ct);
        return detail is null ? NotFound(id) : new StoredResult(responses.ForProcurement(detail, StatusCodes.Status200OK));
    }

    private static async Task<IResult> ChangeQuantityAsync(HttpContext http, string procurementRequestId, ProcurementHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(procurementRequestId, errors, RequestIdName);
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

        return Map(http, responses, await handlers.ChangeQuantityAsync(new ChangeProcurementQuantityCommand(UserId(http), id!.Value, ifMatch, body.Value), ct));
    }

    private static async Task<IResult> RejectAsync(HttpContext http, string procurementRequestId, ProcurementHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(procurementRequestId, errors, RequestIdName);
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

        return Map(http, responses, await handlers.RejectAsync(new RejectProcurementCommand(UserId(http), id!.Value, ifMatch, body.Value), ct));
    }

    private static async Task<IResult> ChangeSupplierAsync(HttpContext http, string procurementRequestId, ProcurementHandlers handlers, StoredResponseFactory responses, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request))
        {
            return Problem(Problems.UnsupportedMediaType);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = StockHeaders.PathId(procurementRequestId, errors, RequestIdName);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        var supplier = await ReadSupplierBodyAsync(http.Request, errors);
        if (errors.Count > 0 || supplier is null)
        {
            return Problem(c => Problems.BodyInvalid(c, errors));
        }

        return Map(http, responses, await handlers.ChangeSupplierAsync(new ChangeProcurementSupplierCommand(UserId(http), id!.Value, ifMatch, supplier.Value.SupplierId), ct));
    }

    /// <summary>
    /// Strict reader of <c>{"supplierId": 7}</c> or <c>{"supplierId": null}</c> (null clears the selection): at most 262144 bytes, duplicate and unknown members rejected, the
    /// member is required, an integer from 1 to 2147483647. Returns null when the body is unreadable (400 without a member key) or invalid (errors filled).
    /// </summary>
    private static async Task<(int? SupplierId, bool Present)?> ReadSupplierBodyAsync(HttpRequest request, Dictionary<string, string[]> errors)
    {
        var bytes = await OpeningBalanceBodyReader.ReadLimitedAsync(request);
        if (bytes is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            int? supplierId = null;
            var present = false;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Name != "supplierId")
                {
                    errors[AuthRequestBody.SafeName(property.Name)] = ["Unknown member."];
                }
                else
                {
                    present = true;
                    if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var value) && value >= 1)
                    {
                        supplierId = value;
                    }
                    else if (property.Value.ValueKind != JsonValueKind.Null)
                    {
                        errors["supplierId"] = ["supplierId must be an integer from 1 to 2147483647, or null to clear the supplier."];
                    }
                }
            }

            if (!present && !errors.ContainsKey("supplierId"))
            {
                errors["supplierId"] = ["supplierId is required (an integer, or null to clear the supplier)."];
            }

            return (supplierId, present);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static Guid UserId(HttpContext http) =>
        SessionPrincipal.TryRead(http.User, out var userId, out _) ? userId : throw new InvalidOperationException("Authorized request without a session principal.");

    internal static IResult Map(HttpContext http, StoredResponseFactory responses, ProcurementResult result, string subject = "procurement request")
    {
        switch (result)
        {
            case ProcurementResult.Succeeded done:
                return new StoredResult(responses.ForProcurement(done.Detail, StatusCodes.Status200OK));
            case ProcurementResult.Stored stored:
                return new StoredResult(stored.Response); // fresh and replayed alike: verbatim (201 for a new purchase order, 200 for a close)
            case ProcurementResult.KeyReused:
                return Problem(c => Problems.ForCode(c, ErrorCodes.IdempotencyKeyReused));
            case ProcurementResult.Invalid invalid:
                var errors = invalid.Issues.GroupBy(i => i.Path, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Select(i => i.Message).ToArray(), StringComparer.Ordinal);
                return Problem(c => Problems.BodyInvalid(c, errors));
            case ProcurementResult.NotFound:
                return Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found", $"No {subject} exists with this id."));
            case ProcurementResult.PreconditionRequired:
                return Problem(c => Problems.ForCode(c, ErrorCodes.PreconditionRequired));
            case ProcurementResult.Stale:
                return Problem(c => Problems.ForCode(c, ErrorCodes.StaleVersion));
            case ProcurementResult.InvalidState state:
                return Problem(c => Problems.ForCode(c, ErrorCodes.InvalidStateTransition, state.Message));
            case ProcurementResult.VariantInactive inactive:
                return Problem(c => Problems.ForCode(c, ErrorCodes.VariantInactive,
                    string.Create(CultureInfo.InvariantCulture, $"Variant {inactive.VariantId} is inactive and cannot get a new purchase order line. Nothing was written.")));
            case ProcurementResult.FractionNotAllowed:
                return Problem(c => Problems.ForCode(c, ErrorCodes.FractionNotAllowed, "The quantity has fractions but the unit of the variant does not allow them. Nothing was changed."));
            case ProcurementResult.QuantityExceedsOrdered:
                return Problem(c => Problems.ForCode(c, ErrorCodes.QuantityExceedsOrdered));
            case ProcurementResult.SupplierNotMapped:
                return Problem(c => Problems.ForCode(c, ErrorCodes.SupplierNotMapped));
            case ProcurementResult.SupplierInactive:
                return Problem(c => Problems.ForCode(c, ErrorCodes.SupplierInactive));
            case ProcurementResult.Busy:
                return Problem(c => Problems.ForCode(c, ErrorCodes.ServiceBusy));
            case ProcurementResult.Defect defect:
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("YapiMarket.Api.Stock")
                    .LogCritical("Procurement write rolled back because of a server defect: {Message}", defect.Message);
                return Problem(c => Problems.WriteAsync(c, StatusCodes.Status500InternalServerError, ErrorCodes.InternalError,
                    "Unexpected error", "An unexpected error occurred. Quote the traceId when reporting it."));
            default:
                throw new InvalidOperationException("Unmapped procurement result " + result.GetType().Name);
        }
    }

    private static IResult NotFound(long id) =>
        Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found",
            string.Create(CultureInfo.InvariantCulture, $"No procurement request exists with id {id}.")));

    private static IResult Problem(Func<HttpContext, Task> write) => new ProblemResult(write);

    private sealed class ProblemResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }
}

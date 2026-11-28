using System.Globalization;
using System.Text;
using System.Text.Json;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Catalog;
using YapiMarket.Api.Http;
using YapiMarket.Api.Stock;
using YapiMarket.Application;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Stock;
using YapiMarket.Application.Support;
using YapiMarket.Domain.Support;

namespace YapiMarket.Api.Support;

internal sealed record SupportMessageDto(long MessageId, string AuthorRealm, string AuthorDisplayName, bool IsOwn, string Body, DateTime CreatedAt);

internal sealed record SupportEventDto(
    long EventId, string EventType, string? FromStatus, string? ToStatus, string ActorRealm, string ActorDisplayName, string? TraceId, DateTime OccurredAt);

internal sealed record SupportActionDto(
    long EventId, Guid SupportRequestId, int Number, string Title, string EventType, string? FromStatus, string? ToStatus, string ActorRealm,
    string ActorDisplayName, string? TraceId, DateTime OccurredAt);

internal sealed record SupportRequestSummaryDto(
    Guid SupportRequestId, int Number, string Category, string Priority, string Title, string Status, string RequesterDisplayName, bool IsOwn,
    DateTime CreatedAt, DateTime UpdatedAt, string Etag)
{
    public static SupportRequestSummaryDto From(SupportRequestSummary s) => new(
        s.Id, s.Number, s.Category, s.Priority, s.Title, s.Status, s.RequesterDisplayName, s.IsOwn, s.CreatedAt.UtcDateTime, s.UpdatedAt.UtcDateTime, s.ETag.ToHeaderValue());
}

internal sealed record SupportRequestDetailDto(
    Guid SupportRequestId, int Number, string Category, string Priority, string Title, string Status, string RequesterDisplayName, bool IsOwn,
    DateTime CreatedAt, DateTime UpdatedAt, string Etag, string ClientChannel, string? AppVersion, string? Route, string? LastTraceId,
    IReadOnlyList<SupportMessageDto> Messages, IReadOnlyList<SupportEventDto> Events)
{
    public static SupportRequestDetailDto From(SupportRequestDetail d)
    {
        var s = d.Summary;
        return new(
            s.Id, s.Number, s.Category, s.Priority, s.Title, s.Status, s.RequesterDisplayName, s.IsOwn, s.CreatedAt.UtcDateTime, s.UpdatedAt.UtcDateTime, s.ETag.ToHeaderValue(),
            d.ClientChannel, d.AppVersion, d.Route, d.LastTraceId,
            d.Messages.Select(m => new SupportMessageDto(m.Id, m.AuthorRealm, m.AuthorDisplayName, m.IsOwn, m.Body, m.CreatedAt.UtcDateTime)).ToList(),
            d.Events.Select(Event).ToList());
    }

    internal static SupportEventDto Event(SupportEventItem e) =>
        new(e.Id, e.EventType, e.FromStatus, e.ToStatus, e.ActorRealm, e.ActorDisplayName, e.TraceId, e.OccurredAt.UtcDateTime);
}

internal sealed record MessageBody(string Body, string? TraceId);

internal sealed record SupportPageDto(IReadOnlyList<SupportRequestSummaryDto> Items, int TotalCount, int Page, int PageSize);

internal sealed record SupportActionPageDto(IReadOnlyList<SupportActionDto> Items, string? NextCursor);

/// <summary>
/// The five company-side support operations plus <c>listSupportActions</c> of contract 0.5.23 (ADR-057 P2). Pipeline: 401, 403 CSRF (cookie),
/// 403 <c>PASSWORD_CHANGE_REQUIRED</c>, 403 permission (<c>Support.Submit</c>; <c>Support.ViewAll</c> for the actions list), 415 (operations with a body),
/// 400, then in the transaction 404, 403 (reply on another user's request), 428, 409 <c>STALE_VERSION</c>, 409 <c>INVALID_STATE_TRANSITION</c>, 429.
/// No Idempotency-Key (no stock effect; a retry after a lost response is a second request, which the 10 per hour limit bounds).
/// </summary>
public static class SupportEndpoints
{
    public const string CreateSupportRequest = "createSupportRequest";
    public const string ListSupportRequests = "listSupportRequests";
    public const string GetSupportRequest = "getSupportRequest";
    public const string AddSupportMessage = "addSupportMessage";
    public const string CloseSupportRequest = "closeSupportRequest";
    public const string ListSupportActions = "listSupportActions";

    internal const string PathName = "supportRequestId";
    internal const string ActionsCanonical = "support-actions-v1";

    /// <summary>A reply is at most 4000 characters; JSON escapes can need 12 bytes per character (surrogate pair), so the request limit is generous.</summary>
    internal const int MaxBodyBytes = 64 * 1024;

    public static IEndpointRouteBuilder MapSupportEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/support-requests").RequireAuthorization(Permissions.SupportSubmit);
        g.MapGet("", ListAsync).WithName(ListSupportRequests);
        g.MapPost("", CreateAsync).WithName(CreateSupportRequest);
        g.MapGet("/{supportRequestId}", GetAsync).WithName(GetSupportRequest);
        g.MapPost("/{supportRequestId}/messages", AddMessageAsync).WithName(AddSupportMessage);
        g.MapPost("/{supportRequestId}/close", CloseAsync).WithName(CloseSupportRequest);
        app.MapGet("/api/v1/support-actions", ListActionsAsync).WithName(ListSupportActions).RequireAuthorization(Permissions.SupportViewAll);
        return app;
    }

    // ---------- reads ----------

    private static async Task<IResult> ListAsync(HttpContext http, ISupportRequests support, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var page = r.Page();
        var pageSize = r.PageSize();
        string? status = null;
        if (r.OptionalText("status") is { } rawStatus)
        {
            if (SupportVocabulary.Statuses.Contains(rawStatus, StringComparer.Ordinal)) status = rawStatus;
            else r.Error("status", "status must be OPEN, IN_PROGRESS, WAITING_ON_CUSTOMER, RESOLVED or CLOSED (exact, case-sensitive).");
        }

        var all = false;
        if (r.OptionalText("scope") is { } scope)
        {
            if (scope == "own") all = false;
            else if (scope == "all") all = true;
            else r.Error("scope", "scope must be own or all (exact, case-sensitive).");
        }

        if (!r.IsValid) return Problem(c => Problems.ValidationFailed(c, r.Errors));
        var caller = Caller(http);
        if (all && !caller.CanViewAll) return Problem(Problems.Forbidden);

        var result = await support.ListAsync(caller, new SupportListQuery(page, pageSize, status, all), ct);
        return Results.Json(new SupportPageDto(result.Items.Select(SupportRequestSummaryDto.From).ToList(), result.TotalCount, result.Page, result.PageSize));
    }

    private static async Task<IResult> GetAsync(HttpContext http, string supportRequestId, ISupportRequests support, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (PathId(supportRequestId, errors) is not { } id) return Problem(c => Problems.ValidationFailed(c, errors));

        return await support.GetAsync(Caller(http), id, ct) is { } detail ? Json(StatusCodes.Status200OK, detail, null) : NotFound(id);
    }

    private static async Task<IResult> ListActionsAsync(HttpContext http, ISupportRequests support, StockMovementCursorCodec cursors, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var pageSize = r.PageSize();
        long? before = null;
        if (r.OptionalText("cursor") is { } rawCursor)
        {
            if (cursors.TryDecode(rawCursor, ActionsCanonical, out var lastId)) before = lastId;
            else r.Error(StockMovementCursorCodec.ErrorKey, "The cursor is not valid. Restart the list without a cursor.");
        }

        if (!r.IsValid) return Problem(c => Problems.ValidationFailed(c, r.Errors));

        var result = await support.ListActionsAsync(pageSize, before, ct);
        var next = result.HasMore && result.Items.Count > 0 ? cursors.Encode(result.Items[^1].Event.Id, ActionsCanonical) : null;
        return Results.Json(new SupportActionPageDto(
            result.Items.Select(a => new SupportActionDto(
                a.Event.Id, a.SupportRequestId, a.Number, a.Title, a.Event.EventType, a.Event.FromStatus, a.Event.ToStatus, a.Event.ActorRealm,
                a.Event.ActorDisplayName, a.Event.TraceId, a.Event.OccurredAt.UtcDateTime)).ToList(), next));
    }

    // ---------- writes ----------

    private static async Task<IResult> CreateAsync(HttpContext http, ISupportRequests support, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var read = await ReadBodyAsync(http.Request, ["category", "priority", "title", "body", "clientChannel", "appVersion", "route", "lastTraceId"], (root, e) =>
        {
            var category = Text(root, "category", true, e);
            var priority = Text(root, "priority", false, e) ?? "NORMAL";
            var title = Text(root, "title", true, e)?.Trim();
            var body = Text(root, "body", true, e)?.Trim();
            var channel = Text(root, "clientChannel", true, e);
            var appVersion = Text(root, "appVersion", false, e);
            var route = Text(root, "route", false, e);
            var traceId = Text(root, "lastTraceId", false, e);
            Check(e, "category", category, v => SupportVocabulary.Categories.Contains(v, StringComparer.Ordinal), "category must be ERROR, QUESTION, REQUEST or OTHER.");
            Check(e, "priority", priority, v => SupportVocabulary.Priorities.Contains(v, StringComparer.Ordinal), "priority must be LOW, NORMAL or HIGH.");
            Check(e, "title", title, SupportRules.IsValidTitle, "title must be 1 to 120 characters without control or format characters.");
            Check(e, "body", body, SupportRules.IsValidBody, "body must be 1 to 4000 characters without control (except line breaks and tabs) or format characters.");
            Check(e, "clientChannel", channel, v => SupportVocabulary.Channels.Contains(v, StringComparer.Ordinal), "clientChannel must be web or mobile.");
            CheckOptional(e, "appVersion", appVersion, SupportRules.IsValidAppVersion, "appVersion must be a semantic version of at most 32 characters.");
            CheckOptional(e, "route", route, SupportRules.IsValidRoute, "route must be a route template starting with / (printable ASCII, no query string or fragment, at most 200 characters).");
            CheckOptional(e, "lastTraceId", traceId, SupportRules.IsValidTraceId, "lastTraceId must be 1 to 64 characters from A-Z a-z 0-9 . _ : -.");
            return e.Count > 0 ? null : new NewSupportRequest(category!, priority, title!, body!, channel!, appVersion, route, traceId);
        });
        if (read.Failure is { } failure) return Problem(failure);

        var result = await support.CreateAsync(Caller(http), read.Value!, ct);
        return Map(result, Guid.Empty, d => Json(StatusCodes.Status201Created, d, "/api/v1/support-requests/" + d.Summary.Id.ToString("D")));
    }

    private static async Task<IResult> AddMessageAsync(HttpContext http, string supportRequestId, ISupportRequests support, CancellationToken ct)
    {
        if (!AuthRequestBody.IsJsonContentType(http.Request)) return Problem(Problems.UnsupportedMediaType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = PathId(supportRequestId, errors);
        var read = await ReadBodyAsync(http.Request, ["body", "lastTraceId"], (root, e) =>
        {
            var body = Text(root, "body", true, e)?.Trim();
            var traceId = Text(root, "lastTraceId", false, e);
            Check(e, "body", body, SupportRules.IsValidBody, "body must be 1 to 4000 characters without control (except line breaks and tabs) or format characters.");
            CheckOptional(e, "lastTraceId", traceId, SupportRules.IsValidTraceId, "lastTraceId must be 1 to 64 characters from A-Z a-z 0-9 . _ : -.");
            return e.Count > 0 ? null : new MessageBody(body!, traceId);
        });
        if (id is null) return Problem(c => Problems.ValidationFailed(c, errors)); // path first, same answer as get and close
        if (read.Failure is not null) return Problem(c => Problems.BodyInvalid(c, read.Errors));

        return Map(await support.AddMessageAsync(Caller(http), id!.Value, read.Value!.Body, read.Value.TraceId, ct), id.Value, d => Json(StatusCodes.Status201Created, d, null));
    }

    /// <summary>No body: Content-Type is ignored (no 415). Requires If-Match.</summary>
    private static async Task<IResult> CloseAsync(HttpContext http, string supportRequestId, ISupportRequests support, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var id = PathId(supportRequestId, errors);
        var ifMatch = StockHeaders.IfMatch(http.Request.Headers, errors);
        if (errors.Count > 0) return Problem(c => Problems.ValidationFailed(c, errors));

        return Map(await support.CloseAsync(Caller(http), id!.Value, ifMatch, ct), id.Value, d => Json(StatusCodes.Status200OK, d, null));
    }

    // ---------- mapping ----------

    private static SupportCaller Caller(HttpContext http)
    {
        var user = (SessionPrincipal.Cached(http) ?? throw new InvalidOperationException("An authorised support operation has no validated session.")).User;
        var roles = AuthRoles.Normalize(user.Roles);
        return new SupportCaller(user.UserId, user.DisplayName, roles, roles.Any(r => RolePermissionMap.Grants(r, Permissions.SupportViewAll)));
    }

    private static Guid? PathId(string? raw, IDictionary<string, string[]> errors)
    {
        if (Guid.TryParseExact(raw, "D", out var id) && id != Guid.Empty) return id;
        errors[PathName] = ["supportRequestId must be a UUID."];
        return null;
    }

    private static IResult Map(SupportWriteResult result, Guid id, Func<SupportRequestDetail, IResult> success)
    {
        if (result.Failure is not { } failure) return success(result.Detail!);
        return failure switch
        {
            SupportFailure.NotFound => NotFound(id),
            SupportFailure.Forbidden => Problem(Problems.Forbidden),
            SupportFailure.PreconditionRequired => Problem(c => Problems.ForCode(c, ErrorCodes.PreconditionRequired)),
            SupportFailure.Stale => Problem(c => Problems.ForCode(c, ErrorCodes.StaleVersion, "The support request changed since it was read. Re-read it and decide again.")),
            SupportFailure.InvalidState => Problem(c => Problems.ForCode(c, ErrorCodes.InvalidStateTransition, "The support request is closed.")),
            SupportFailure.RateLimited => Problem(c => Problems.RateLimited(c, result.RetryAfterSeconds)),
            SupportFailure.Busy => Problem(c => Problems.ForCode(c, ErrorCodes.ServiceBusy)),
            _ => throw new InvalidOperationException("Unmapped support failure " + failure),
        };
    }

    private static IResult NotFound(Guid id) =>
        Problem(c => Problems.WriteAsync(c, StatusCodes.Status404NotFound, ErrorCodes.NotFound, "Not found",
            id == Guid.Empty ? "No such support request." : string.Create(CultureInfo.InvariantCulture, $"No support request exists with id {id:D}.")));

    private static IResult Json(int status, SupportRequestDetail detail, string? location) =>
        new JsonResult(status, SupportRequestDetailDto.From(detail), detail.Summary.ETag, location);

    private static IResult Problem(Func<HttpContext, Task> write) => new ProblemResult(write);

    private sealed class ProblemResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }

    private sealed class JsonResult(int status, object body, EntityTag tag, string? location) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = tag.ToHeaderValue();
            if (location is not null) httpContext.Response.Headers.Location = location;
            return Results.Json(body, statusCode: status).ExecuteAsync(httpContext);
        }
    }

    // ---------- strict body reader (closed objects, no duplicates, no null, no echo of values) ----------

    private sealed record BodyRead<T>(T? Value, Func<HttpContext, Task>? Failure, IDictionary<string, string[]>? Errors);

    private static async Task<BodyRead<T>> ReadBodyAsync<T>(HttpRequest request, string[] allowed, Func<JsonElement, Dictionary<string, string[]>, T?> bind)
    {
        static BodyRead<T> Invalid(IDictionary<string, string[]>? errors) => new(default, c => Problems.BodyInvalid(c, errors), errors);

        byte[] bytes;
        if (request.ContentLength is > MaxBodyBytes) return Invalid(null);
        using (var buffer = new MemoryStream())
        {
            var chunk = new byte[4096];
            int read;
            while ((read = await request.Body.ReadAsync(chunk, request.HttpContext.RequestAborted)) > 0)
            {
                if (buffer.Length + read > MaxBodyBytes) return Invalid(null);
                buffer.Write(chunk, 0, read);
            }

            bytes = buffer.ToArray();
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8, CommentHandling = JsonCommentHandling.Disallow });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return Invalid(null);

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!allowed.Contains(property.Name, StringComparer.Ordinal)) errors[AuthRequestBody.SafeName(property.Name)] = ["Unknown member."];
            }

            var value = bind(doc.RootElement, errors);
            return errors.Count > 0 || value is null ? Invalid(errors) : new BodyRead<T>(value, null, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return Invalid(null);
        }
    }

    private static string? Text(JsonElement root, string name, bool required, Dictionary<string, string[]> errors)
    {
        if (!root.TryGetProperty(name, out var element))
        {
            if (required) errors[name] = [$"{name} is required."];
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            errors[name] = [$"{name} must be a string."];
            return null;
        }

        return element.GetString();
    }

    private static void Check(Dictionary<string, string[]> errors, string name, string? value, Func<string, bool> valid, string message)
    {
        if (value is not null && !valid(value) && !errors.ContainsKey(name)) errors[name] = [message];
    }

    private static void CheckOptional(Dictionary<string, string[]> errors, string name, string? value, Func<string, bool> valid, string message) =>
        Check(errors, name, value, valid, message);
}

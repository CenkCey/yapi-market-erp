using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using YapiMarket.Domain.Support;
using YapiMarket.Platform.Infrastructure;

namespace YapiMarket.Platform.Api;

// Wire shapes of platform-openapi.yaml 0.2.0. None of them has a member for a requester, author or actor id: requester = display name and roles only.
public sealed record SupportRequestSummaryDto(
    Guid SupportRequestId, int Number, string Category, string Priority, string Title, string Status, string RequesterDisplayName, string[] RequesterRoles,
    DateTime CreatedAt, DateTime UpdatedAt, string Etag)
{
    public static SupportRequestSummaryDto From(SupportRequestView r) =>
        new(r.Id, r.Number, r.Category, r.Priority, r.Title, r.Status, r.RequesterDisplayName, Roles(r.RequesterRoles), r.CreatedAt.UtcDateTime, r.UpdatedAt.UtcDateTime, PlatformSupportEndpoints.Etag(r.Version));

    internal static string[] Roles(string csv) => csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed record SupportMessageDto(long MessageId, string AuthorRealm, string AuthorDisplayName, bool IsOwn, string Body, DateTime CreatedAt);

public sealed record SupportEventDto(long EventId, string EventType, string? FromStatus, string? ToStatus, string? FromPriority, string? ToPriority, string ActorRealm, string ActorDisplayName, string? TraceId, DateTime OccurredAt);

public sealed record SupportRequestDetailDto(
    Guid SupportRequestId, int Number, string Category, string Priority, string Title, string Status, string RequesterDisplayName, string[] RequesterRoles,
    DateTime CreatedAt, DateTime UpdatedAt, string Etag, string ClientChannel, string? AppVersion, string? Route, string? LastTraceId,
    IReadOnlyList<SupportMessageDto> Messages, IReadOnlyList<SupportEventDto> Events);

public sealed record SupportRequestPageDto(IReadOnlyList<SupportRequestSummaryDto> Items, string? NextCursor);

/// <summary>
/// The five support operations of platform-openapi.yaml 0.2.0 under <c>/api/platform/v1/support-requests</c>: listSupportRequests (keyset), getSupportRequest
/// (ETag, writes a deduplicated VIEWED event), addMessage, changeStatus, changePriority. Pipeline before these run: 401, 403 CSRF, 403 PASSWORD_CHANGE_REQUIRED.
/// </summary>
public static partial class PlatformSupportEndpoints
{
    public const string List = "listSupportRequests";
    public const string Get = "getSupportRequest";
    public const string AddMessage = "addMessage";
    public const string ChangeStatus = "changeStatus";
    public const string ChangePriority = "changePriority";
    public const int DefaultPageSize = 25;
    public const int MaxPageSize = 100;
    private const int MessageBodyMaxBytes = 20 * 1024;
    private const string Root = PlatformConstants.Prefix + "/support-requests";

    [GeneratedRegex("""^"[!#-~]{1,128}"$""", RegexOptions.CultureInvariant)]
    private static partial Regex IfMatchPattern();

    /// <summary>Same ETag as the company side: base64 of the 4 Version bytes, quoted.</summary>
    public static string Etag(int version) => "\"" + Convert.ToBase64String(BitConverter.GetBytes(version)) + "\"";

    /// <summary>The Version a well-formed tag stands for; -1 (never current) for any other opaque tag.</summary>
    internal static int VersionOf(string tag)
    {
        try
        {
            var bytes = Convert.FromBase64String(tag[1..^1]);
            return bytes.Length == sizeof(int) ? BitConverter.ToInt32(bytes) : -1;
        }
        catch (FormatException)
        {
            return -1;
        }
    }

    internal static readonly (string Template, string Method)[] Routes =
    [
        (Root, "GET"), (Root + "/{id}", "GET"), (Root + "/{id}/messages", "POST"), (Root + "/{id}/status", "POST"), (Root + "/{id}/priority", "POST"),
    ];

    /// <summary>The one method of a known support route (for 405 + Allow), or null.</summary>
    internal static string? MethodFor(string path) =>
        Routes.FirstOrDefault(r => Regex.IsMatch(path, "^" + Regex.Escape(r.Template).Replace(@"\{id}", "[^/]+") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)).Method;

    public static IEndpointRouteBuilder MapPlatformSupportEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup(Root);
        g.MapGet("", ListAsync).WithName(List);
        g.MapGet("/{id}", GetAsync).WithName(Get);
        g.MapPost("/{id}/messages", AddMessageAsync).WithName(AddMessage);
        g.MapPost("/{id}/status", ChangeStatusAsync).WithName(ChangeStatus);
        g.MapPost("/{id}/priority", ChangePriorityAsync).WithName(ChangePriority);
        return app;
    }

    private static PlatformActor? Agent(HttpContext http) =>
        http.Items[PlatformConstants.SessionItem] is PlatformSessionInfo s ? new PlatformActor(s.User.UserId, s.User.DisplayName) : null;

    private static string? TraceOf(HttpContext http)
    {
        var id = Activity.Current?.Id ?? http.TraceIdentifier;
        return SupportRules.IsValidTraceId(id) ? id : null;
    }

    private static IResult Fail(Func<HttpContext, Task> write) => new WriteResult(write);

    private static IResult Invalid(string key, string message) =>
        Fail(c => PlatformProblems.BodyInvalid(c, new Dictionary<string, string[]> { [key] = [message] }));

    private static bool TryId(string raw, out Guid id) => Guid.TryParseExact(raw, "D", out id) && id != Guid.Empty;

    private static IResult Detail(HttpContext http, int status, SupportRequestDetailDto dto)
    {
        http.Response.Headers.ETag = dto.Etag;
        return Results.Json(dto, statusCode: status);
    }

    private static async Task<SupportRequestDetailDto?> ReadDetailAsync(PlatformSupportStore store, Guid id, Guid agentId, CancellationToken ct)
    {
        if (await store.GetAsync(id, ct) is not { } r)
        {
            return null;
        }

        var messages = await store.MessagesAsync(id, ct);
        var events = await store.EventsAsync(id, ct);
        return new SupportRequestDetailDto(
            r.Id, r.Number, r.Category, r.Priority, r.Title, r.Status, r.RequesterDisplayName, SupportRequestSummaryDto.Roles(r.RequesterRoles),
            r.CreatedAt.UtcDateTime, r.UpdatedAt.UtcDateTime, Etag(r.Version), r.ClientChannel, r.AppVersion, r.Route, r.LastTraceId,
            messages.Select(m => new SupportMessageDto(m.Id, m.AuthorRealm, m.AuthorDisplayName, m.AuthorPlatformUserId == agentId, m.Body, m.CreatedAt.UtcDateTime)).ToList(),
            events.Where(e => e.EventType != SupportVocabulary.EventViewed) // the agent's own view log is not part of the thread
                .Select(e => new SupportEventDto(e.Id, e.EventType, e.FromStatus, e.ToStatus, e.FromPriority, e.ToPriority, e.ActorRealm, e.ActorDisplayName, e.TraceId, e.OccurredAt.UtcDateTime)).ToList());
    }

    // ---------- listSupportRequests ----------

    private static async Task<IResult> ListAsync(HttpContext http, PlatformSupportStore store)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var query = http.Request.Query;
        foreach (var key in query.Keys)
        {
            if (key is not ("status" or "cursor" or "pageSize")) errors["query"] = ["Unknown query parameter."];
            else if (query[key].Count != 1) errors[key] = [$"{key} must be given once."];
        }

        string? status = null;
        if (query.TryGetValue("status", out var s))
        {
            if (SupportVocabulary.Statuses.Contains(s[0]!, StringComparer.Ordinal)) status = s[0];
            else errors["status"] = ["Unknown status."];
        }

        var pageSize = DefaultPageSize;
        if (query.TryGetValue("pageSize", out var ps) && !(int.TryParse(ps[0], NumberStyles.None, CultureInfo.InvariantCulture, out pageSize) && pageSize is >= 1 and <= MaxPageSize))
        {
            errors["pageSize"] = [$"pageSize must be 1 to {MaxPageSize}."];
        }

        (DateTimeOffset, Guid)? after = null;
        if (query.TryGetValue("cursor", out var c))
        {
            if (Cursor.TryDecode(c[0], out var decoded)) after = decoded;
            else errors["cursor"] = ["The cursor is invalid."];
        }

        if (errors.Count > 0)
        {
            return Fail(ctx => PlatformProblems.BodyInvalid(ctx, errors));
        }

        var rows = await store.ListPageAsync(status, after, pageSize + 1, http.RequestAborted);
        var page = rows.Take(pageSize).ToList();
        var next = rows.Count > pageSize ? Cursor.Encode(page[^1].UpdatedAt, page[^1].Id) : null;
        return Results.Ok(new SupportRequestPageDto(page.Select(SupportRequestSummaryDto.From).ToList(), next));
    }

    /// <summary>Opaque keyset cursor: URL-safe base64 of <c>UpdatedAt UTC ticks "." id</c>. Anything else is 400.</summary>
    internal static class Cursor
    {
        public static string Encode(DateTimeOffset updatedAt, Guid id) =>
            Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{updatedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)}.{id:N}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static bool TryDecode(string? raw, out (DateTimeOffset UpdatedAt, Guid Id) value)
        {
            value = default;
            if (string.IsNullOrEmpty(raw) || raw.Length > 512)
            {
                return false;
            }

            try
            {
                var padded = raw.Replace('-', '+').Replace('_', '/');
                padded = padded.PadRight(padded.Length + ((4 - padded.Length % 4) % 4), '=');
                var text = System.Text.Encoding.ASCII.GetString(Convert.FromBase64String(padded));
                var dot = text.IndexOf('.');
                if (dot < 1 || !long.TryParse(text.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || ticks > DateTime.MaxValue.Ticks
                    || !Guid.TryParseExact(text[(dot + 1)..], "N", out var id))
                {
                    return false;
                }

                value = (new DateTimeOffset(ticks, TimeSpan.Zero), id);
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }
    }

    // ---------- getSupportRequest ----------

    private static async Task<IResult> GetAsync(string id, HttpContext http, PlatformSupportStore store, TimeProvider time)
    {
        if (Agent(http) is not { } agent)
        {
            return Fail(PlatformProblems.Unauthenticated);
        }

        if (!TryId(id, out var requestId))
        {
            return Invalid("id", "The id must be a UUID.");
        }

        if (await store.GetAsync(requestId, http.RequestAborted) is null)
        {
            return Fail(PlatformProblems.NotFound);
        }

        await store.RecordViewAsync(requestId, agent, TraceOf(http), time.GetUtcNow(), http.RequestAborted);
        return await ReadDetailAsync(store, requestId, agent.Id, http.RequestAborted) is { } dto ? Detail(http, StatusCodes.Status200OK, dto) : Fail(PlatformProblems.NotFound);
    }

    // ---------- writes ----------

    private static async Task<IResult> AddMessageAsync(string id, HttpContext http, PlatformSupportStore store, TimeProvider time)
    {
        if (!PlatformBody.IsJson(http.Request)) return Fail(PlatformProblems.UnsupportedMediaType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!TryId(id, out var requestId)) errors["id"] = ["The id must be a UUID."];
        var body = await PlatformBody.ReadAsync(http.Request, ["body"], errors, MessageBodyMaxBytes, SupportRules.BodyMaxLength + 1000);
        if (body is null || errors.Count > 0) return Fail(c => PlatformProblems.BodyInvalid(c, errors));
        var text = body["body"].Trim();
        if (!SupportRules.IsValidBody(text)) return Invalid("body", $"body must be 1 to {SupportRules.BodyMaxLength} characters without control or format characters (line breaks and tabs are allowed).");
        if (Agent(http) is not { } agent) return Fail(PlatformProblems.Unauthenticated);

        return await store.PostMessageAsync(requestId, agent, text, time.GetUtcNow(), http.RequestAborted) switch
        {
            SupportOutcome.Ok => Detail(http, StatusCodes.Status201Created, (await ReadDetailAsync(store, requestId, agent.Id, http.RequestAborted))!),
            SupportOutcome.NotFound => Fail(PlatformProblems.NotFound),
            _ => Fail(c => PlatformProblems.InvalidState(c, "The support request is closed and accepts no message.")),
        };
    }

    private static Task<IResult> ChangeStatusAsync(string id, HttpContext http, PlatformSupportStore store, TimeProvider time) =>
        GuardedWriteAsync(id, "status", SupportVocabulary.Statuses, http, store, (rid, version, value, agent, trace, now, ct) => store.ChangeStatusAsync(rid, version, value, agent, trace, now, ct),
            "The status change is not allowed from the current status.", time);

    private static Task<IResult> ChangePriorityAsync(string id, HttpContext http, PlatformSupportStore store, TimeProvider time) =>
        GuardedWriteAsync(id, "priority", SupportVocabulary.Priorities, http, store, (rid, version, value, agent, trace, now, ct) => store.ChangePriorityAsync(rid, version, value, agent, trace, now, ct),
            "The priority cannot change: the request is closed or already has this priority.", time);

    private static async Task<IResult> GuardedWriteAsync(
        string id, string member, IReadOnlyList<string> allowedValues, HttpContext http, PlatformSupportStore store,
        Func<Guid, int, string, PlatformActor, string?, DateTimeOffset, CancellationToken, Task<SupportOutcome>> write, string invalidDetail, TimeProvider time)
    {
        if (!PlatformBody.IsJson(http.Request)) return Fail(PlatformProblems.UnsupportedMediaType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!TryId(id, out var requestId)) errors["id"] = ["The id must be a UUID."];
        var body = await PlatformBody.ReadAsync(http.Request, [member], errors);
        if (body is null || errors.Count > 0) return Fail(c => PlatformProblems.BodyInvalid(c, errors));
        if (!allowedValues.Contains(body[member], StringComparer.Ordinal)) return Invalid(member, $"Unknown {member}.");

        var header = http.Request.Headers.IfMatch;
        if (header.Count > 1 || (header.Count == 1 && !IfMatchPattern().IsMatch(header[0]!))) return Invalid("If-Match", "If-Match must be exactly one strong quoted ETag.");
        if (Agent(http) is not { } agent) return Fail(PlatformProblems.Unauthenticated);
        if (await store.GetAsync(requestId, http.RequestAborted) is null) return Fail(PlatformProblems.NotFound);
        if (header.Count == 0) return Fail(PlatformProblems.PreconditionRequired);

        var outcome = await write(requestId, VersionOf(header[0]!), body[member], agent, TraceOf(http), time.GetUtcNow(), http.RequestAborted);
        return outcome switch
        {
            SupportOutcome.Ok => Detail(http, StatusCodes.Status200OK, (await ReadDetailAsync(store, requestId, agent.Id, http.RequestAborted))!),
            SupportOutcome.NotFound => Fail(PlatformProblems.NotFound),
            SupportOutcome.Stale => Fail(PlatformProblems.SupportStale),
            _ => Fail(c => PlatformProblems.InvalidState(c, invalidDetail)),
        };
    }

    private sealed class WriteResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }
}

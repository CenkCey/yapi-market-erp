using System.Globalization;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Catalog;
using YapiMarket.Api.Http;
using YapiMarket.Application.Audit;
using YapiMarket.Application.Stock;

namespace YapiMarket.Api.Audit;

internal sealed record AuditChangeDto(string Field, string? Old, string? New);

internal sealed record AuditEventDto(
    long Id, DateTime OccurredAt, string EventType, string EntityType, string EntityId, IReadOnlyList<AuditChangeDto> Changes, string? TraceId, UserSummary? Actor);

internal sealed record AuditEventPageDto(IReadOnlyList<AuditEventDto> Items, string? NextCursor);

/// <summary>
/// <c>listAuditEvents</c> (contract 0.5.20, ADR-055). Check order: 401, 403 (<c>Audit.View</c>), 400. Keyset paging by Id descending with the movement cursor codec.
/// </summary>
public static class AuditEndpoints
{
    public const string ListAuditEvents = "listAuditEvents";

    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/audit-events", ListAsync).WithName(ListAuditEvents).RequireAuthorization(Permissions.AuditView);
        return app;
    }

    private static async Task<IResult> ListAsync(HttpContext http, IAuditReadQueries reads, StockMovementCursorCodec cursors, CancellationToken ct)
    {
        var r = new QueryReader(http.Request.Query);
        var pageSize = r.PageSize();

        var types = new List<AuditEventType>();
        if (http.Request.Query.TryGetValue("eventType", out var rawTypes))
        {
            foreach (var raw in rawTypes)
            {
                if (AuditEventTypes.TryParse(raw, out var type)) types.Add(type);
                else r.Error("eventType", "eventType must be an AuditEventType value (exact, case-sensitive).");
            }
        }

        var entityType = r.OptionalText("entityType");
        var entityId = r.OptionalText("entityId");
        if (entityType is not null && (entityType.Length is 0 or > AuditEventFilter.MaxEntityTypeLength))
        {
            r.Error("entityType", $"entityType must be 1..{AuditEventFilter.MaxEntityTypeLength} characters.");
        }

        if (entityId is not null && (entityId.Length is 0 or > AuditEventFilter.MaxEntityIdLength))
        {
            r.Error("entityId", $"entityId must be 1..{AuditEventFilter.MaxEntityIdLength} characters.");
        }

        if ((entityType is null) != (entityId is null))
        {
            r.Error(entityType is null ? "entityType" : "entityId", "entityType and entityId must be given together.");
        }

        Guid? actor = null;
        if (r.OptionalText("actorUserId") is { } rawActor)
        {
            if (Guid.TryParseExact(rawActor, "D", out var parsedActor)) actor = parsedActor;
            else r.Error("actorUserId", "actorUserId must be a UUID.");
        }

        var from = Instant(r, "from");
        var to = Instant(r, "to");
        if (from is { } f && to is { } t && f > t)
        {
            r.Error("to", "to must not be earlier than from.");
        }

        var filter = new AuditEventFilter(types, entityType, entityId, actor, from, to);
        long? before = null;
        if (r.OptionalText("cursor") is { } rawCursor)
        {
            if (cursors.TryDecode(rawCursor, filter.Canonical(), out var lastId)) before = lastId;
            else r.Error(StockMovementCursorCodec.ErrorKey, "The cursor is not valid. Restart the list without a cursor.");
        }

        if (!r.IsValid)
        {
            return new ProblemResult(c => Problems.ValidationFailed(c, r.Errors));
        }

        var result = await reads.ListAsync(new AuditEventQuery(pageSize, before, filter), ct);
        var next = result.HasMore && result.Items.Count > 0 ? cursors.Encode(result.Items[^1].Id, filter.Canonical()) : null;
        return TypedResults.Ok(new AuditEventPageDto(result.Items.Select(Map).ToList(), next));
    }

    /// <summary>UTC instant with a trailing <c>Z</c> (ADR-032); offsets and zone-less values are rejected.</summary>
    private static DateTimeOffset? Instant(QueryReader r, string name)
    {
        if (r.OptionalText(name) is not { } raw)
        {
            return null;
        }

        if (raw.EndsWith('Z') && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value))
        {
            return value;
        }

        r.Error(name, $"{name} must be an ISO 8601 UTC instant ending in Z.");
        return null;
    }

    private sealed class ProblemResult(Func<HttpContext, Task> write) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => write(httpContext);
    }

    private static AuditEventDto Map(AuditEventItem e) => new(
        e.Id, e.OccurredAt.UtcDateTime, e.EventType, e.EntityType, e.EntityId, e.Changes.Select(c => new AuditChangeDto(c.Field, c.Old, c.New)).ToList(), e.TraceId, e.Actor);
}

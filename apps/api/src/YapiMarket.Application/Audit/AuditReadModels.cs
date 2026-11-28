using System.Globalization;
using YapiMarket.Application.Stock;

namespace YapiMarket.Application.Audit;

/// <summary>
/// List filters (AND). <see cref="EventTypes"/> is an OR set; empty = any. <see cref="From"/> is inclusive, <see cref="To"/> exclusive. Part of the cursor binding.
/// </summary>
public sealed record AuditEventFilter(
    IReadOnlyList<AuditEventType> EventTypes, string? EntityType = null, string? EntityId = null, Guid? ActorUserId = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null)
{
    public const int MaxEntityTypeLength = 32;
    public const int MaxEntityIdLength = 64;

    /// <summary>Order-independent canonical text for the cursor fingerprint.</summary>
    public string Canonical() => string.Create(
        CultureInfo.InvariantCulture,
        $"audit-v1|types={string.Join(',', EventTypes.Select(t => t.ToString()).Distinct().Order(StringComparer.Ordinal))}|entityType={EntityType ?? "*"}|entityId={EntityId ?? "*"}" +
        $"|actor={(ActorUserId is { } a ? a.ToString("N") : "*")}|from={(From is { } f ? f.UtcTicks.ToString(CultureInfo.InvariantCulture) : "*")}|to={(To is { } t ? t.UtcTicks.ToString(CultureInfo.InvariantCulture) : "*")}");
}

/// <summary>Newest first (Id descending). <paramref name="BeforeId"/> (from a decoded cursor) returns strictly smaller ids; null = first page.</summary>
public sealed record AuditEventQuery(int PageSize, long? BeforeId, AuditEventFilter Filter);

/// <summary>Read-side change entry (no guard: it mirrors what is stored).</summary>
public sealed record AuditChangeItem(string Field, string? Old, string? New);

public sealed record AuditEventItem(
    long Id, DateTimeOffset OccurredAt, string EventType, string EntityType, string EntityId, IReadOnlyList<AuditChangeItem> Changes, string? TraceId, UserSummary? Actor);

public sealed record AuditEventPage(IReadOnlyList<AuditEventItem> Items, bool HasMore);

public interface IAuditReadQueries
{
    /// <summary>At most <c>PageSize</c> items; <c>HasMore</c> says whether older rows exist. The actor display name is joined at read time.</summary>
    Task<AuditEventPage> ListAsync(AuditEventQuery query, CancellationToken cancellationToken = default);
}

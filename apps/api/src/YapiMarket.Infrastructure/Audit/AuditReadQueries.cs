using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Audit;
using YapiMarket.Application.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Audit;

/// <summary>Keyset read of the audit log (ADR-031, ADR-055): newest first by Id; the actor display name is joined at read time.</summary>
internal sealed class AuditReadQueries(YapiMarketDbContext db) : IAuditReadQueries
{
    public async Task<AuditEventPage> ListAsync(AuditEventQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var f = query.Filter;
        IQueryable<AuditEvent> q = db.AuditEvents.AsNoTracking();
        if (query.BeforeId is long before)
        {
            q = q.Where(e => e.Id < before);
        }

        if (f.EventTypes.Count > 0)
        {
            var names = f.EventTypes.Select(t => t.ToString()).Distinct().ToList();
            q = q.Where(e => names.Contains(e.EventType));
        }

        if (f.EntityType is { } entityType)
        {
            q = q.Where(e => e.EntityType == entityType);
        }

        if (f.EntityId is { } entityId)
        {
            q = q.Where(e => e.EntityId == entityId);
        }

        if (f.ActorUserId is { } actor)
        {
            q = q.Where(e => e.ActorUserId == actor);
        }

        if (f.From is { } from)
        {
            q = q.Where(e => e.OccurredAt >= from);
        }

        if (f.To is { } to)
        {
            q = q.Where(e => e.OccurredAt < to);
        }

        var rows = await (
            from e in q.OrderByDescending(e => e.Id).Take(query.PageSize + 1)
            join u in db.Users on e.ActorUserId equals u.Id into users
            from u in users.DefaultIfEmpty()
            orderby e.Id descending
            select new { e.Id, e.OccurredAt, e.EventType, e.EntityType, e.EntityId, e.Changes, e.TraceId, e.ActorUserId, DisplayName = u == null ? null : u.DisplayName })
            .ToListAsync(cancellationToken);

        var items = rows.Take(query.PageSize).Select(r => new AuditEventItem(
            r.Id, r.OccurredAt, r.EventType, r.EntityType, r.EntityId, ParseChanges(r.Changes), r.TraceId,
            r.ActorUserId is { } id && r.DisplayName is { } name ? new UserSummary(id, name) : null)).ToList();
        return new AuditEventPage(items, rows.Count > query.PageSize);
    }

    private static IReadOnlyList<AuditChangeItem> ParseChanges(string json) =>
        JsonSerializer.Deserialize<List<AuditLog.Wire>>(json)?.Select(w => new AuditChangeItem(w.Field, w.Old, w.New)).ToList() ?? [];
}

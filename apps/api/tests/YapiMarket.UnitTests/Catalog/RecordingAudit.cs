using YapiMarket.Application.Audit;

namespace YapiMarket.UnitTests.Catalog;

/// <summary>In-memory audit port and actor for the catalog handler tests (ADR-055 S4).</summary>
internal sealed class RecordingAudit : IAuditLog, IAuditActor
{
    public sealed record Row(AuditEventType Type, string EntityType, string EntityId, IReadOnlyList<AuditChange> Changes, Guid? Actor);

    public List<Row> Rows { get; } = [];

    public Guid? UserId { get; set; } = Guid.NewGuid();

    public void Append(AuditEventType type, string entityType, string entityId, IReadOnlyList<AuditChange> changes, Guid? actorUserId) =>
        Rows.Add(new Row(type, entityType, entityId, changes, actorUserId));
}

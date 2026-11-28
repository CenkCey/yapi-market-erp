namespace YapiMarket.Infrastructure.Audit;

/// <summary>
/// One row of the append-only audit log (ADR-055). Inserted only by the audit writer inside the command transaction; never updated or deleted
/// (trigger TR_AuditEvents_AppendOnly, <c>StockWriteGuardInterceptor</c>, grants v12). <see cref="Changes"/> is a JSON array <c>[{field, old, new}]</c>
/// already whitelisted by the caller: no passwords, hashes, stamps, tokens, IPs or e-mail. Lives in Infrastructure until the API layer decides on a Domain type.
/// </summary>
public class AuditEvent
{
    public AuditEvent(Guid? actorUserId, string eventType, string entityType, string entityId, string changes = "[]", string? traceId = null)
    {
        ActorUserId = actorUserId;
        EventType = eventType;
        EntityType = entityType;
        EntityId = entityId;
        Changes = changes;
        TraceId = traceId;
    }

    public long Id { get; private set; }
    /// <summary>Set by the database (SYSUTCDATETIME default).</summary>
    public DateTimeOffset OccurredAt { get; private set; }
    /// <summary>Null = system.</summary>
    public Guid? ActorUserId { get; private set; }
    public string EventType { get; private set; }
    public string EntityType { get; private set; }
    public string EntityId { get; private set; }
    public string Changes { get; private set; }
    public string? TraceId { get; private set; }
}

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using YapiMarket.Application.Audit;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Audit;

/// <summary>
/// The only writer of <c>AuditEvents</c> (ADR-055, guarded by <c>WritePathArchitectureTests</c>). It adds the row to the request's DbContext and never calls
/// SaveChanges, so the row is committed or rolled back together with the caller's transaction.
/// </summary>
internal sealed class AuditLog(YapiMarketDbContext db) : IAuditLog
{
    private const int MaxTraceIdLength = 64;

    internal sealed record Wire([property: JsonPropertyName("field")] string Field, [property: JsonPropertyName("old")] string? Old, [property: JsonPropertyName("new")] string? New);

    public void Append(AuditEventType type, string entityType, string entityId, IReadOnlyList<AuditChange> changes, Guid? actorUserId)
    {
        if (!Enum.IsDefined(type))
        {
            throw new ArgumentOutOfRangeException(nameof(type));
        }

        ArgumentException.ThrowIfNullOrEmpty(entityType);
        ArgumentException.ThrowIfNullOrEmpty(entityId);
        ArgumentNullException.ThrowIfNull(changes);
        if (entityType.Length > AuditEventFilter.MaxEntityTypeLength || entityId.Length > AuditEventFilter.MaxEntityIdLength)
        {
            throw new ArgumentException("entityType (max 32) or entityId (max 64) is too long.");
        }

        var json = JsonSerializer.Serialize(changes.Select(c => new Wire(c.Field, c.Old, c.New)));
        // Same value as ProblemDetails.traceId (Activity id; HttpContext.TraceIdentifier is only the fallback there). No Activity (background work) = null.
        var trace = Activity.Current?.Id;
        if (trace is { Length: > MaxTraceIdLength })
        {
            trace = trace[..MaxTraceIdLength];
        }

        db.AuditEvents.Add(new AuditEvent(actorUserId, type.ToString(), entityType, entityId, json, trace));
    }
}

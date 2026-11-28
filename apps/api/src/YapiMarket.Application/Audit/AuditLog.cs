using System.Text.RegularExpressions;

namespace YapiMarket.Application.Audit;

/// <summary>Closed set of audit event types (ADR-055). Stored and sent by member name; add members only together with a contract change.</summary>
public enum AuditEventType
{
    UserCreated,
    UserDisplayNameChanged,
    UserRolesChanged,
    UserDeactivated,
    UserReactivated,
    UserPasswordReset,
    UserSessionsRevoked,
    OwnPasswordChanged,
    VariantPriceChanged,
    StockPolicyChanged,
    VariantActivationChanged,
    VariantUnitChanged,
    SupplierChanged,
    SupplierMappingReplaced,
}

public static class AuditEventTypes
{
    private static readonly HashSet<string> Names = new(Enum.GetNames<AuditEventType>(), StringComparer.Ordinal);

    /// <summary>Exact, case-sensitive member name only (numbers and other casings are rejected).</summary>
    public static bool TryParse(string? value, out AuditEventType type)
    {
        type = default;
        return value is not null && Names.Contains(value) && Enum.TryParse(value, ignoreCase: false, out type);
    }
}

/// <summary>
/// One field change of an audit row. The field name is guarded: it may never name a secret (password, hash, stamp, token). Values are the caller's
/// already-whitelisted display strings; callers must never put secrets, IPs or e-mail in them (ADR-055).
/// </summary>
public sealed record AuditChange
{
    public const int MaxFieldLength = 64;

    private static readonly Regex Shape = new(@"\A[A-Za-z][A-Za-z0-9_.]*\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly string[] Forbidden = ["password", "hash", "stamp", "token", "secret", "pwd", "email"];

    public AuditChange(string field, string? old, string? @new)
    {
        if (!IsAllowedField(field))
        {
            throw new ArgumentException("Audit field name is empty, malformed or names a secret (password, hash, stamp, token).", nameof(field));
        }

        Field = field;
        Old = old;
        New = @new;
    }

    public string Field { get; }

    public string? Old { get; }

    public string? New { get; }

    public static bool IsAllowedField(string? field) =>
        !string.IsNullOrEmpty(field) && field.Length <= MaxFieldLength && Shape.IsMatch(field)
        && !Forbidden.Any(f => field.Contains(f, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Append-only audit log port (ADR-055). It only adds the row to the current unit of work: no SaveChanges of its own, so the row commits or rolls
/// back with the caller's transaction. There is no update, delete or read method here.
/// </summary>
public interface IAuditLog
{
    /// <param name="actorUserId">Null means the system.</param>
    void Append(AuditEventType type, string entityType, string entityId, IReadOnlyList<AuditChange> changes, Guid? actorUserId);
}

/// <summary>The authenticated caller of the current request (ADR-055 S4: catalog audit rows carry the actor). Null means the system or no session.</summary>
public interface IAuditActor
{
    Guid? UserId { get; }
}

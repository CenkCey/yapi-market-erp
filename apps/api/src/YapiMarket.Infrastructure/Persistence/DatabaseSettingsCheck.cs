using Microsoft.EntityFrameworkCore;

namespace YapiMarket.Infrastructure.Persistence;

/// <summary>
/// Read-only checks of database-level settings that migrations establish once but cannot guard afterwards
/// (a migration recorded in <c>__EFMigrationsHistory</c> never re-runs, so a later manual change goes unnoticed).
/// Intended for startup/health checks; the caller decides whether a failed check is fatal or a warning.
/// </summary>
public static class DatabaseSettingsCheck
{
    /// <summary>
    /// True when READ_COMMITTED_SNAPSHOT is ON for the connected database (ADR-011). Changes nothing.
    /// Returns false when the database row cannot be read.
    /// </summary>
    public static async Task<bool> IsReadCommittedSnapshotOnAsync(DbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var on = await db.Database
            .SqlQuery<bool>($"SELECT CAST(is_read_committed_snapshot_on AS bit) AS [Value] FROM sys.databases WHERE name = DB_NAME()")
            .ToListAsync(ct);
        return on.Count == 1 && on[0];
    }
}

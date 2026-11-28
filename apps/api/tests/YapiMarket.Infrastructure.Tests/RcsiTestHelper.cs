using Microsoft.Data.SqlClient;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Test-only RCSI helpers. Operate exclusively on throwaway <see cref="LocalDbTestDatabase"/> instances.</summary>
internal static class RcsiTestHelper
{
    private const string Master = @"Server=(localdb)\MSSQLLocalDB;Database=master;Trusted_Connection=True;TrustServerCertificate=True";

    /// <summary>Flips RCSI on a throwaway test database, disconnecting any other sessions (test databases only).</summary>
    public static async Task SetReadCommittedSnapshotAsync(LocalDbTestDatabase db, bool on, CancellationToken ct)
    {
        SqlConnection.ClearAllPools();
        await using var conn = new SqlConnection(Master);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"ALTER DATABASE [{db.Name}] SET READ_COMMITTED_SNAPSHOT {(on ? "ON" : "OFF")} WITH ROLLBACK IMMEDIATE";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Reads sys.databases from master, so it never counts as a session inside the test database.</summary>
    public static async Task<bool> IsOnAsync(LocalDbTestDatabase db, CancellationToken ct)
    {
        await using var conn = new SqlConnection(Master);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = @n";
        cmd.Parameters.AddWithValue("@n", db.Name);
        return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }
}

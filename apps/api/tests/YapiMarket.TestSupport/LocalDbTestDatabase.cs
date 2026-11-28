using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Persistence.Seed;

namespace YapiMarket.TestSupport;

/// <summary>
/// Throwaway, uniquely named LocalDB database for DB-touching tests (ADR-016). No test-framework types.
/// Usage: var db = await LocalDbTestDatabase.CreateAsync(seed: true); ... await db.DisposeAsync();
/// Only ever drops the database it created (name prefix YapiMarket_Test_).
/// </summary>
public sealed class LocalDbTestDatabase : IAsyncDisposable
{
    private const string Server = @"(localdb)\MSSQLLocalDB";
    private const string Prefix = "YapiMarket_Test_";
    private const string MasterConnectionString =
        $"Server={Server};Database=master;Trusted_Connection=True;TrustServerCertificate=True";

    private LocalDbTestDatabase(string name)
    {
        Name = name;
        ConnectionString =
            $"Server={Server};Database={name};Trusted_Connection=True;TrustServerCertificate=True";
    }

    public string Name { get; }
    public string ConnectionString { get; }

    /// <summary>
    /// Creates the database (EF creates it with RCSI ON, see CreateEmptyAsync) and applies all migrations. The EnableReadCommittedSnapshot migration (ADR-011) additionally guarantees that the database
    /// ends with READ_COMMITTED_SNAPSHOT ON, so every LocalDB-backed test runs under RCSI (production parity).
    /// </summary>
    public static async Task<LocalDbTestDatabase> CreateAsync(bool seed = false, CancellationToken ct = default)
    {
        var db = new LocalDbTestDatabase(Prefix + Guid.NewGuid().ToString("N"));
        try
        {
            await using var context = db.CreateContext();
            await context.Database.MigrateAsync(ct); // creates the database and applies migrations
            if (seed)
            {
                await DemoCatalogSeeder.SeedAsync(context, ct);
            }
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }

        return db;
    }

    /// <summary>
    /// Creates an empty database with a plain <c>CREATE DATABASE</c> (no migrations). Unlike a database that EF creates itself
    /// (EF's SQL Server creator runs <c>ALTER DATABASE … SET READ_COMMITTED_SNAPSHOT ON</c> on non-Azure engines), a plain
    /// database has RCSI OFF, like one created by hand or by a DBA. Used to test the EnableReadCommittedSnapshot migration.
    /// </summary>
    public static async Task<LocalDbTestDatabase> CreateEmptyAsync(CancellationToken ct = default)
    {
        var db = new LocalDbTestDatabase(Prefix + Guid.NewGuid().ToString("N"));
        try
        {
            await using var conn = new SqlConnection(MasterConnectionString);
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE [{db.Name}]";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }

        return db;
    }

    /// <summary>
    /// <see cref="CreateEmptyAsync"/> (RCSI OFF) followed by migrations up to <paramref name="targetMigration"/> (inclusive), to test
    /// a later migration step in isolation. The caller applies the rest with <c>CreateContext().Database.MigrateAsync()</c>.
    /// </summary>
    public static async Task<LocalDbTestDatabase> CreateAtMigrationAsync(string targetMigration, CancellationToken ct = default)
    {
        var db = await CreateEmptyAsync(ct);
        try
        {
            await using var context = db.CreateContext();
            await context.GetService<IMigrator>().MigrateAsync(targetMigration, ct);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
        return db;
    }

    public YapiMarketDbContext CreateContext() =>
        DesignTimeDbContextFactory.CreateDbContext(ConnectionString);

    /// <summary>
    /// A context with the production-style retrying execution strategy (ADR-011) that additionally treats <paramref name="extraTransientErrors"/>
    /// as transient, so tests can inject a fault with <c>THROW &lt;number&gt;, ...</c> (numbers &gt;= 50000) and observe the retry.
    /// </summary>
    public YapiMarketDbContext CreateContextWithRetry(int[] extraTransientErrors, int maxRetryCount = 3)
    {
        var options = new DbContextOptionsBuilder<YapiMarketDbContext>()
            .UseSqlServer(ConnectionString, sql => sql.EnableRetryOnFailure(maxRetryCount, TimeSpan.FromMilliseconds(50), extraTransientErrors))
            .Options;
        return new YapiMarketDbContext(options);
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await using var conn = new SqlConnection(MasterConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"IF DB_ID(N'{Name}') IS NOT NULL BEGIN ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Name}]; END";
        await cmd.ExecuteNonQueryAsync();
    }
}

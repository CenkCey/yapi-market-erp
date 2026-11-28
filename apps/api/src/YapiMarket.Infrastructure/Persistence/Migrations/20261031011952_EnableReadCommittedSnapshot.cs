using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ADR-011: READ_COMMITTED_SNAPSHOT ON for the application database. Empty model diff; hand-written SQL.
    /// <list type="bullet">
    /// <item>Runs OUTSIDE the migration transaction (<c>suppressTransaction</c>): ALTER DATABASE is not allowed inside a
    /// multi-statement transaction (Msg 226). In generated scripts it therefore sits between, not inside, the
    /// BEGIN TRANSACTION / COMMIT blocks of the neighbouring migrations.</item>
    /// <item>Idempotent: only alters when the option is still OFF.</item>
    /// <item><c>WITH NO_WAIT</c> and no <c>ROLLBACK IMMEDIATE</c>/<c>AFTER</c>: it never disconnects other sessions. SQL Server
    /// needs exclusive access to flip the option; if other sessions stay connected it waits about 20 s and then fails with
    /// Msg 5070, the option stays OFF and the migration fails loudly (it is not recorded in the history, so it is retried on the next run).
    /// Deploy procedure: stop the API (maintenance window) before applying migrations to a persistent database.</item>
    /// <item>The migration connection needs ALTER permission on the target database (db_owner or equivalent).</item>
    /// <item>After this migration is recorded in <c>__EFMigrationsHistory</c> it never runs again; use
    /// <c>DatabaseSettingsCheck.IsReadCommittedSnapshotOnAsync</c> to detect a later manual switch-off.</item>
    /// </list>
    /// </summary>
    public partial class EnableReadCommittedSnapshot : Migration
    {
        /// <summary>The batch executed by <see cref="Up"/> (exposed so tests can re-run it directly).</summary>
        public const string EnableSql =
            "IF (SELECT is_read_committed_snapshot_on FROM sys.databases WHERE name = DB_NAME()) = 0\n" +
            "    ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH NO_WAIT;";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(EnableSql, suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Intentionally a no-op. Rolling this migration back does NOT turn RCSI off: switching it off would silently
            // violate ADR-011 and change the concurrency semantics of every query (the conditional refresh-token consume and
            // all stock locking assume it). Disabling RCSI is a deliberate DBA action, never a migration rollback.
        }
    }
}

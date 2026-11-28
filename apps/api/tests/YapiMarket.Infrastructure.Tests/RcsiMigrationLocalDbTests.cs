using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Persistence.Migrations;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// EnableReadCommittedSnapshot migration (ADR-011) and DatabaseSettingsCheck against throwaway LocalDB databases.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class RcsiMigrationLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string BeforeRcsi = "20261031010604_AddIdentityAndSessions";
    private const string RcsiMigration = "20261031011952_EnableReadCommittedSnapshot";

    [Fact]
    public async Task Migration_turns_rcsi_on_for_a_plain_database_that_has_it_off()
    {
        // A database created outside EF (by hand / a DBA) has RCSI OFF; EF itself creates databases with RCSI ON.
        await using var db = await LocalDbTestDatabase.CreateEmptyAsync(Ct);
        Assert.False(await RcsiTestHelper.IsOnAsync(db, Ct));

        await using var ctx = db.CreateContext();
        await ctx.Database.MigrateAsync(Ct);

        Assert.Empty(await ctx.Database.GetPendingMigrationsAsync(Ct));
        Assert.Contains(RcsiMigration, await ctx.Database.GetAppliedMigrationsAsync(Ct));
        Assert.True(await RcsiTestHelper.IsOnAsync(db, Ct));
        Assert.True(await DatabaseSettingsCheck.IsReadCommittedSnapshotOnAsync(ctx, Ct));
    }

    [Fact]
    public async Task Fixture_database_has_rcsi_on_all_migrations_applied_and_the_check_reports_it()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();

        Assert.Empty(await ctx.Database.GetPendingMigrationsAsync(Ct));
        Assert.Contains(RcsiMigration, await ctx.Database.GetAppliedMigrationsAsync(Ct));
        Assert.True(await RcsiTestHelper.IsOnAsync(db, Ct));
        Assert.True(await DatabaseSettingsCheck.IsReadCommittedSnapshotOnAsync(ctx, Ct));
    }

    [Fact]
    public async Task Second_migrate_and_direct_re_execution_of_the_batch_are_idempotent()
    {
        await using var db = await LocalDbTestDatabase.CreateEmptyAsync(Ct); // RCSI OFF: the first migrate really performs the ALTER
        await using var ctx = db.CreateContext();

        await ctx.Database.MigrateAsync(Ct);
        Assert.True(await RcsiTestHelper.IsOnAsync(db, Ct));
        await ctx.Database.MigrateAsync(Ct); // second run: nothing pending
        Assert.Empty(await ctx.Database.GetPendingMigrationsAsync(Ct));
        Assert.True(await RcsiTestHelper.IsOnAsync(db, Ct));

        // The migration's own batch, run again (also with a live session connected): the IF guard skips the ALTER.
        for (var i = 0; i < 2; i++)
        {
            await ctx.Database.ExecuteSqlRawAsync(EnableReadCommittedSnapshot.EnableSql, Ct);
            Assert.True(await RcsiTestHelper.IsOnAsync(db, Ct));
        }
    }

    [Fact]
    public async Task Rcsi_step_fails_explicitly_when_another_session_stays_connected_and_does_not_kill_it()
    {
        // Takes about 20 s: SQL Server itself waits that long for exclusive access, then fails with Msg 5070.
        await using var db = await LocalDbTestDatabase.CreateAtMigrationAsync(BeforeRcsi, Ct);
        Assert.False(await RcsiTestHelper.IsOnAsync(db, Ct));

        await using var other = new SqlConnection(db.ConnectionString + ";Pooling=False");
        await other.OpenAsync(Ct);
        await using var tx = (SqlTransaction)await other.BeginTransactionAsync(Ct);
        await using (var hold = other.CreateCommand())
        {
            hold.Transaction = tx;
            hold.CommandText = "SELECT COUNT(*) FROM Roles WITH (HOLDLOCK)"; // open transaction with a shared lock
            await hold.ExecuteScalarAsync(Ct);
        }

        await using var ctx = db.CreateContext();
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<SqlException>(() => ctx.Database.MigrateAsync(Ct));
        sw.Stop();

        Assert.Equal(5070, ex.Number);
        Assert.InRange(sw.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(60)); // bounded by the server (~20 s), not by us
        Assert.False(await RcsiTestHelper.IsOnAsync(db, Ct));                // option unchanged
        Assert.DoesNotContain(RcsiMigration, await ctx.Database.GetAppliedMigrationsAsync(Ct)); // not recorded: retried next run

        // The other session was not killed: same connection, same transaction, still usable.
        Assert.Equal(System.Data.ConnectionState.Open, other.State);
        await using (var again = other.CreateCommand())
        {
            again.Transaction = tx;
            again.CommandText = "SELECT COUNT(*) FROM Roles";
            Assert.Equal(5, (int)(await again.ExecuteScalarAsync(Ct))!);
        }

        await tx.CommitAsync(Ct);
        await other.CloseAsync();

        // With the other session gone, the retry succeeds.
        SqlConnection.ClearAllPools();
        await ctx.Database.MigrateAsync(Ct);
        Assert.True(await RcsiTestHelper.IsOnAsync(db, Ct));
        Assert.Empty(await ctx.Database.GetPendingMigrationsAsync(Ct));
    }

    [Fact]
    public async Task Manually_switched_off_rcsi_is_not_re_enabled_by_migrate_but_the_check_detects_it()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await RcsiTestHelper.SetReadCommittedSnapshotAsync(db, on: false, Ct); // throwaway DB, no other sessions matter

        await using var ctx = db.CreateContext();
        await ctx.Database.MigrateAsync(Ct); // history says "done": nothing runs
        Assert.False(await RcsiTestHelper.IsOnAsync(db, Ct));
        Assert.False(await DatabaseSettingsCheck.IsReadCommittedSnapshotOnAsync(ctx, Ct));
    }

    [Fact]
    public async Task Migration_down_is_a_no_op_for_the_setting()
    {
        var m = new EnableReadCommittedSnapshot();
        Assert.Empty(m.DownOperations);
        var up = Assert.Single(m.UpOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>());
        Assert.True(up.SuppressTransaction);
        Assert.Contains("WITH NO_WAIT", up.Sql);
        Assert.DoesNotContain("ROLLBACK", up.Sql);
        await Task.CompletedTask;
    }
}

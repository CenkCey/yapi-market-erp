using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>SaveChanges write-path guard (ADR-042 D-1) and the startup/health queries (D-3, D-4) on LocalDB.</summary>
[Trait("Category", "LocalDb")]
public sealed class StockGuardAndHealthLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StockMovement Opening(Guid user, int variant) =>
        StockMovement.CreateOpening(variant, StockLocationCode.Warehouse, Quantity.From(1m),
            new MovementReference(MovementReferenceType.OpeningBalance, 1, 1), user, DateTimeOffset.UtcNow).Value;

    // ---------- interceptor (no database needed: the guard fires before any SQL, so the connection is never opened) ----------

    private static YapiMarketDbContext Offline() => DesignTimeDbContextFactory.CreateDbContext("Server=(localdb)\\none;Database=never_opened");

    [Fact]
    public async Task Added_StockMovement_is_rejected_through_SaveChanges_sync_and_async()
    {
        await using var ctx = Offline();
        ctx.StockMovements.Add(Opening(Guid.NewGuid(), 1));

        Assert.Throws<StockWritePathViolationException>(() => ctx.SaveChanges());
        await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
    }

    [Theory]
    [InlineData(EntityState.Modified)]
    [InlineData(EntityState.Deleted)]
    public async Task Modified_or_deleted_StockMovement_is_rejected(EntityState state)
    {
        await using var ctx = Offline();
        var movement = Opening(Guid.NewGuid(), 1);
        typeof(StockMovement).GetProperty(nameof(StockMovement.Id))!.SetValue(movement, 7L); // a persisted key, so Attach does not treat it as new
        ctx.StockMovements.Attach(movement);
        ctx.Entry(movement).State = state;

        await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
    }

    [Theory]
    [InlineData(EntityState.Modified)]
    [InlineData(EntityState.Deleted)]
    public async Task Modified_or_deleted_StockBalance_is_rejected(EntityState state)
    {
        await using var ctx = Offline();
        var balance = StockBalance.Open(1, StockLocationCode.Warehouse);
        ctx.StockBalances.Attach(balance);
        ctx.Entry(balance).State = state;

        await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
    }

    [Theory]
    [InlineData("1.000", "0.000")]
    [InlineData("5.000", "2.000")]
    public async Task Added_StockBalance_with_a_non_zero_quantity_is_rejected(string onHand, string reserved)
    {
        await using var ctx = Offline();
        var balance = StockBalance.Restore(1, StockLocationCode.Warehouse, Quantity.From(decimal.Parse(onHand, System.Globalization.CultureInfo.InvariantCulture)),
            Quantity.From(decimal.Parse(reserved, System.Globalization.CultureInfo.InvariantCulture))).Value;
        ctx.StockBalances.Add(balance);

        await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task The_guard_is_on_every_context_including_the_retrying_test_context()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContextWithRetry([]);
        ctx.StockMovements.Add(Opening(Guid.NewGuid(), 1));

        await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Zero_balance_rows_are_still_created_and_the_ledger_still_posts_with_the_guard_on()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
        var variants = await StockTestData.AddVariantsAsync(ctx, 2, ct: Ct); // EnsureAsync + SaveChanges of Added zero rows
        Assert.Equal(6, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockBalances", Ct));

        var s = new StockTestServices(ctx);
        var (doc, etag) = await StockTestData.CreateDraftAsync(s, user.Id, [(variants[0], StockLocationCode.Warehouse, 4m), (variants[1], StockLocationCode.ShelfArea, 2m)], Ct);
        Assert.IsType<PostFlowResult.Posted>(await StockTestData.PostOpeningAsync(s, user.Id, doc.Id, "guard-ok", etag, ct: Ct));
        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockMovements", Ct));
        Assert.Empty(await StockDbChecks.ReconcileAsync(db.ConnectionString, Ct));
    }

    // ---------- health queries ----------

    [Fact]
    public async Task Missing_balance_rows_are_counted_per_variant()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var variants = await StockTestData.AddVariantsAsync(ctx, 3, ct: Ct);
        Assert.Equal(0, await StockIntegrityChecks.CountVariantsMissingBalanceRowsAsync(ctx, Ct));

        await StockDbChecks.ExecuteAsync(db.ConnectionString, $"DELETE FROM dbo.StockBalances WHERE VariantId = {variants[0]} AND LocationId = 3", Ct);
        Assert.Equal(1, await StockIntegrityChecks.CountVariantsMissingBalanceRowsAsync(ctx, Ct));
        await StockDbChecks.ExecuteAsync(db.ConnectionString, $"DELETE FROM dbo.StockBalances WHERE VariantId = {variants[1]}", Ct);
        Assert.Equal(2, await StockIntegrityChecks.CountVariantsMissingBalanceRowsAsync(ctx, Ct));
    }

    [Fact]
    public async Task Reconciliation_is_empty_after_a_post_and_names_the_variant_and_location_of_a_drifted_balance()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
        var variants = await StockTestData.AddVariantsAsync(ctx, 2, ct: Ct);
        var s = new StockTestServices(ctx);
        var (doc, etag) = await StockTestData.CreateDraftAsync(s, user.Id, [(variants[0], StockLocationCode.Warehouse, 4m), (variants[1], StockLocationCode.ShelfArea, 2m)], Ct);
        await StockTestData.PostOpeningAsync(s, user.Id, doc.Id, "recon", etag, ct: Ct);
        await using var read = db.CreateContext();
        Assert.Empty(await StockIntegrityChecks.ReconcileAsync(read, Ct));

        await StockDbChecks.ExecuteAsync(db.ConnectionString, $"UPDATE dbo.StockBalances SET OnHand = 9 WHERE VariantId = {variants[0]} AND LocationId = 2", Ct); // bypass: simulated corruption
        var mismatch = Assert.Single(await StockIntegrityChecks.ReconcileAsync(read, Ct));
        Assert.Equal(new StockReconciliationMismatch(variants[0], StockLocationIds.Warehouse, 9m, 4m), mismatch);
    }

    [Fact]
    public async Task Pending_migrations_are_reported_and_stop_the_other_checks_and_a_fully_migrated_database_has_none()
    {
        await using var behind = await LocalDbTestDatabase.CreateAtMigrationAsync("20261031011952_EnableReadCommittedSnapshot", Ct);
        await using (var ctx = behind.CreateContext())
        {
            var finding = Assert.Single(await StartupIntegrityCheck.RunAsync(ctx, Ct));
            Assert.Equal(StartupIntegrityCheck.PendingMigrations, finding.Code);
            Assert.Contains("20261101142450_AddStockCore", finding.Message, StringComparison.Ordinal);
        }

        await using var current = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx2 = current.CreateContext();
        Assert.DoesNotContain(await StartupIntegrityCheck.RunAsync(ctx2, Ct), f => f.Code == StartupIntegrityCheck.PendingMigrations);
    }

    [Fact]
    public async Task Probe_reports_a_disabled_trigger_and_the_privileged_test_login()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();

        var probe = await StartupIntegrityCheck.ProbeAsync(ctx, Ct);
        Assert.True(probe.TriggerEnabled);
        Assert.True(probe.IsDbOwner); // the LocalDB test login owns the throwaway database
        Assert.True(probe.CanUpdate && probe.CanDelete && probe.CanAlter);

        await StockDbChecks.ExecuteAsync(db.ConnectionString, "DISABLE TRIGGER dbo.TR_StockMovements_AppendOnly ON dbo.StockMovements", Ct);
        var after = await StartupIntegrityCheck.RunAsync(ctx, Ct);
        Assert.Contains(after, f => f.Code == StartupIntegrityCheck.TriggerMissingOrDisabled);
        Assert.Contains(after, f => f.Code == StartupIntegrityCheck.RuntimePrincipalIsOwner);
        Assert.Contains(after, f => f.Code == StartupIntegrityCheck.LedgerWritable);
    }

    [Fact]
    public void Evaluate_is_clean_only_for_an_enabled_trigger_and_an_unprivileged_principal()
    {
        Assert.Empty(StartupIntegrityCheck.Evaluate(new LedgerHardeningProbe(true, false, false, false, false, false)));
        Assert.Equal([StartupIntegrityCheck.TriggerMissingOrDisabled], StartupIntegrityCheck.Evaluate(new(false, false, false, false, false, false)).Select(f => f.Code));
        Assert.Equal([StartupIntegrityCheck.RuntimePrincipalIsOwner], StartupIntegrityCheck.Evaluate(new(true, false, true, false, false, false)).Select(f => f.Code));
        Assert.Equal([StartupIntegrityCheck.LedgerWritable], StartupIntegrityCheck.Evaluate(new(true, false, false, false, false, true)).Select(f => f.Code));
        Assert.Equal([StartupIntegrityCheck.LedgerWritable], StartupIntegrityCheck.Evaluate(new(true, false, false, true, true, false)).Select(f => f.Code));
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task Enforce_warns_in_Development_and_is_fatal_elsewhere()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext(); // privileged login: findings guaranteed

        var log = new ListLogger();
        var findings = await StartupIntegrityCheck.EnforceAsync(ctx, isDevelopment: true, log, Ct);
        Assert.NotEmpty(findings);
        Assert.All(log.Entries, e => Assert.Equal(LogLevel.Warning, e.Level));
        Assert.Equal(findings.Count, log.Entries.Count);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => StartupIntegrityCheck.EnforceAsync(ctx, isDevelopment: false, new ListLogger(), Ct));
        Assert.Contains(StartupIntegrityCheck.RuntimePrincipalIsOwner, ex.Message, StringComparison.Ordinal);
    }
}

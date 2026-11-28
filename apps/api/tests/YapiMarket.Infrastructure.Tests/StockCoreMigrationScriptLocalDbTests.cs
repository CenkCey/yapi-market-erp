using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// M7: the idempotent review script for [previous .. AddStockCore] (what an operator would run) executed on a real LocalDB database
/// that already holds catalog rows, twice. Throwaway database only (ADR-016).
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class StockCoreMigrationScriptLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string AddStockCoreId = "20261101142450_AddStockCore";
    private const string PreviousMigrationId = "20261031011952_EnableReadCommittedSnapshot";

    private static readonly string[] StockTables =
        ["IdempotencyRecords", "OpeningBalanceLines", "OpeningBalances", "StockBalances", "StockLocations", "StockMovements"];

    private static readonly string[] ExpectedIndexes =
    [
        "IX_IdempotencyRecords_CreatedAt", "UX_IdempotencyRecords_User_Operation_Key",
        "IX_OpeningBalanceLines_LocationId", "IX_OpeningBalanceLines_VariantId", "UX_OpeningBalanceLines_Document_Variant_Location",
        "IX_OpeningBalances_CancelledByUserId", "IX_OpeningBalances_CreatedAt_OpeningBalanceId", "IX_OpeningBalances_CreatedByUserId",
        "IX_OpeningBalances_PostedByUserId", "IX_OpeningBalances_Status_CreatedAt",
        "IX_StockBalances_LocationId", "UX_StockLocations_Code",
        "IX_StockMovements_CreatedByUserId", "IX_StockMovements_FromLocationId_MovementId", "IX_StockMovements_ReversalOfMovementId",
        "IX_StockMovements_ToLocationId_MovementId", "IX_StockMovements_VariantId_MovementId", "UX_StockMovements_Opening",
    ];

    private static string[] SplitBatches(string script) =>
        Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)
            .Where(b => !string.IsNullOrWhiteSpace(b)).ToArray();

    private static async Task RunBatches(string connectionString, IEnumerable<string> batches)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(Ct);
        foreach (var batch in batches)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = batch;
            await cmd.ExecuteNonQueryAsync(Ct);
        }
    }

    private static Task<T> Scalar<T>(string cs, string sql) => StockDbChecks.ScalarAsync<T>(cs, sql, Ct);

    /// <summary>Content of the pre-existing catalog (explicit columns: Units gains a column in this migration).</summary>
    private static Task<string> CatalogFingerprint(string cs) => Scalar<string>(cs, """
        SELECT
          ISNULL((SELECT STRING_AGG(CONCAT(Id, '/', Code, '/', Name) COLLATE DATABASE_DEFAULT, ';') WITHIN GROUP (ORDER BY Id) FROM dbo.Units), '') + '#' +
          ISNULL((SELECT STRING_AGG(CONCAT(Id, '/', Name) COLLATE DATABASE_DEFAULT, ';') WITHIN GROUP (ORDER BY Id) FROM dbo.Brands), '') + '#' +
          ISNULL((SELECT STRING_AGG(CONCAT(Id, '/', Name) COLLATE DATABASE_DEFAULT, ';') WITHIN GROUP (ORDER BY Id) FROM dbo.Categories), '') + '#' +
          ISNULL((SELECT STRING_AGG(CONCAT(Id, '/', Name, '/', CategoryId, '/', BrandId) COLLATE DATABASE_DEFAULT, ';') WITHIN GROUP (ORDER BY Id) FROM dbo.ProductFamilies), '') + '#' +
          ISNULL((SELECT STRING_AGG(CONCAT(VariantId, '/', ProductFamilyId, '/', UnitId, '/', Sku, '/', SalesPrice, '/', IsActive) COLLATE DATABASE_DEFAULT, ';') WITHIN GROUP (ORDER BY VariantId) FROM dbo.ProductVariants), '')
        """);

    [Fact]
    public async Task Idempotent_script_runs_on_a_populated_previous_schema_and_a_second_time_changes_nothing()
    {
        await using var db = await LocalDbTestDatabase.CreateAtMigrationAsync(PreviousMigrationId, Ct);
        var cs = db.ConnectionString;

        await StockDbChecks.ExecuteAsync(cs, """
            INSERT INTO dbo.Units (Code, Name) VALUES (N'PCS', N'Adet'), (N'KG', N'Kilogram'), (N'M', N'Metre');
            INSERT INTO dbo.Brands (Name) VALUES (N'Marka A');
            INSERT INTO dbo.Categories (Name) VALUES (N'Hirdavat');
            INSERT INTO dbo.ProductFamilies (Name, CategoryId, BrandId) SELECT N'Vida', MIN(c.Id), MIN(b.Id) FROM dbo.Categories c CROSS JOIN dbo.Brands b;
            INSERT INTO dbo.ProductVariants (ProductFamilyId, UnitId, Sku, SalesPrice, IsActive)
                SELECT f.Id, u.Id, CONCAT(N'SKU-', u.Code, N'-', n.n), 10.5 + n.n, CASE WHEN n.n = 3 THEN 0 ELSE 1 END
                FROM dbo.ProductFamilies f CROSS JOIN dbo.Units u CROSS JOIN (VALUES (1), (2), (3)) n(n);
            """, Ct);
        const int variants = 9;
        Assert.Equal(variants, await Scalar<int>(cs, "SELECT COUNT(*) FROM dbo.ProductVariants"));
        var catalogBefore = await CatalogFingerprint(cs);
        Assert.Equal(0, await Scalar<int>(cs, $"SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'{AddStockCoreId}'"));

        string script;
        await using (var ctx = db.CreateContext())
        {
            script = ctx.GetService<IMigrator>().GenerateScript(PreviousMigrationId, AddStockCoreId, MigrationsSqlGenerationOptions.Idempotent);
        }

        // The Up direction of the script is guard-free: the Down guard (50902) belongs to the rollback only.
        Assert.DoesNotContain("50902", script, StringComparison.Ordinal);
        Assert.Contains("TR_StockMovements_AppendOnly", script, StringComparison.Ordinal);
        var batches = SplitBatches(script);
        Assert.NotEmpty(batches); // EF 10 emits one transactional batch (BEGIN TRANSACTION ... COMMIT; GO) for a from..to range

        // ---- run 1 ----
        await RunBatches(cs, batches);
        await AssertStockCoreInPlace(cs, variants, catalogBefore);
        var historyAfterRun1 = await Scalar<string>(cs, "SELECT STRING_AGG(MigrationId, ',') WITHIN GROUP (ORDER BY MigrationId) FROM dbo.__EFMigrationsHistory");
        Assert.Contains(AddStockCoreId, historyAfterRun1, StringComparison.Ordinal);

        // ---- run 2: the same script again ----
        await RunBatches(cs, batches);
        await AssertStockCoreInPlace(cs, variants, catalogBefore);
        Assert.Equal(historyAfterRun1, await Scalar<string>(cs, "SELECT STRING_AGG(MigrationId, ',') WITHIN GROUP (ORDER BY MigrationId) FROM dbo.__EFMigrationsHistory"));
        Assert.Equal(1, await Scalar<int>(cs, $"SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'{AddStockCoreId}'"));

        // The script result is the same schema EF itself would have produced: nothing is pending.
        await using var verify = db.CreateContext();
        Assert.Equal(["20261109154704_AddCatalogRowVersions", "AddCatalogAttributes", "AddVariantAttributeValues", "AddShelvesAndStockPolicy", "AddSalesAndSaleMovementRules", "AddStockCounts", "AddReplenishmentRequests", "AddReplenishmentShipments", "AddReplenishmentReceipts", "AddSuppliers", "AddProcurementRequestsAndOrders", "AddPurchaseOrderShipment", "AddAuditEvents", "AddUserManagementColumns", "AddSupportSchema", "AddSupportPriorityEvent", "AddPlatformMfa", "HardenPlatformMfaChallenge"], (await verify.Database.GetPendingMigrationsAsync(Ct)).Select(m => m[(m.IndexOf('_') + 1)..] is "AddCatalogAttributes" or "AddVariantAttributeValues" or "AddShelvesAndStockPolicy" or "AddSalesAndSaleMovementRules" or "AddStockCounts" or "AddReplenishmentRequests" or "AddReplenishmentShipments" or "AddReplenishmentReceipts" or "AddSuppliers" or "AddProcurementRequestsAndOrders" or "AddPurchaseOrderShipment" or "AddAuditEvents" or "AddUserManagementColumns" or "AddSupportSchema" or "AddSupportPriorityEvent" or "AddPlatformMfa" or "HardenPlatformMfaChallenge" ? m[(m.IndexOf('_') + 1)..] : m)); // only migrations after AddStockCore remain
    }

    private static async Task AssertStockCoreInPlace(string cs, int variants, string catalogBefore)
    {
        Assert.Equal(1, await Scalar<int>(cs, $"SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'{AddStockCoreId}'"));

        // Tables (whole schema equals the expected list) and indexes.
        var tables = (await Scalar<string>(cs, "SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY name COLLATE Latin1_General_BIN2) FROM sys.tables WHERE name <> N'__EFMigrationsHistory'")).Split(',');
        Assert.Equal(ExpectedSchema.Tables.Where(t => !t.Contains("Attribute", StringComparison.Ordinal) && t is not ("Shelves" or "VariantShelfAssignments" or "Sales" or "SaleLines" or "StockCounts" or "StockCountLines" or "ReplenishmentRequests" or "ReplenishmentEvents" or "ReplenishmentShipments" or "Suppliers" or "VariantSuppliers" or "ProcurementRequests" or "ProcurementEvents" or "PurchaseOrders" or "PurchaseOrderLines" or "GoodsReceipts" or "GoodsReceiptLines" or "AuditEvents" or "PlatformSessions" or "PlatformUsers" or "PlatformMfaChallenges" or "PlatformRecoveryCodes" or "SupportEvents" or "SupportMessages" or "SupportRequests")), tables); // attribute tables arrive with AddCatalogAttributes, after this script
        foreach (var table in StockTables)
        {
            Assert.Equal(1, await Scalar<int>(cs, $"SELECT COUNT(*) FROM sys.tables WHERE name = N'{table}'"));
        }

        var indexes = (await Scalar<string>(cs,
            "SELECT STRING_AGG(i.name, ',') WITHIN GROUP (ORDER BY i.name COLLATE Latin1_General_BIN2) FROM sys.indexes i " +
            "WHERE i.object_id IN (SELECT object_id FROM sys.tables WHERE name IN (N'IdempotencyRecords', N'OpeningBalanceLines', N'OpeningBalances', N'StockBalances', N'StockLocations', N'StockMovements')) " +
            "AND i.is_primary_key = 0 AND i.type > 0")).Split(',');
        Assert.Equal(ExpectedIndexes.Order(StringComparer.Ordinal).ToArray(), indexes);

        // Append-only trigger present and enabled.
        Assert.Equal(1, await Scalar<int>(cs, "SELECT COUNT(*) FROM sys.triggers WHERE name = N'TR_StockMovements_AppendOnly' AND is_disabled = 0 AND parent_id = OBJECT_ID(N'dbo.StockMovements')"));

        // Seeded locations and zero balances: exactly once.
        Assert.Equal(8, await Scalar<int>(cs, "SELECT COUNT(*) FROM dbo.StockLocations"));
        Assert.Equal(8, await Scalar<int>(cs, "SELECT COUNT(DISTINCT LocationId) FROM dbo.StockLocations"));
        Assert.Equal(3 * variants, await Scalar<int>(cs, "SELECT COUNT(*) FROM dbo.StockBalances"));
        Assert.Equal(0, await Scalar<int>(cs, "SELECT COUNT(*) FROM dbo.StockBalances WHERE OnHand <> 0 OR Reserved <> 0"));
        Assert.Equal(0, await Scalar<int>(cs, "SELECT COUNT(*) FROM dbo.ProductVariants v WHERE (SELECT COUNT(DISTINCT LocationId) FROM dbo.StockBalances b WHERE b.VariantId = v.VariantId AND b.LocationId IN (1, 2, 3)) <> 3"));
        Assert.Equal(0, await Scalar<int>(cs, "SELECT COUNT(*) FROM dbo.StockMovements") + await Scalar<int>(cs, "SELECT COUNT(*) FROM dbo.OpeningBalances")
            + await Scalar<int>(cs, "SELECT COUNT(*) FROM dbo.OpeningBalanceLines") + await Scalar<int>(cs, "SELECT COUNT(*) FROM dbo.IdempotencyRecords"));

        // M1: every pre-existing unit gets AllowsFractionalQuantity = 0 (also KG and M); admins set the flags afterwards.
        Assert.Equal(1, await Scalar<int>(cs, "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Units') AND name = N'AllowsFractionalQuantity'"));
        Assert.Equal(3, await Scalar<int>(cs, "SELECT COUNT(*) FROM dbo.Units"));
        Assert.Equal(3, await Scalar<int>(cs, "SELECT COUNT(*) FROM dbo.Units WHERE AllowsFractionalQuantity = 0"));

        Assert.Equal(catalogBefore, await CatalogFingerprint(cs));
    }
}

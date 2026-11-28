using System.Reflection;
using System.Text.RegularExpressions;
using YapiMarket.Application.Auth;
using YapiMarket.Domain.Stock;

namespace YapiMarket.UnitTests.Architecture;

/// <summary>
/// ADR-042 D-1 guards without a new package: (1) project direction, Domain/Application know neither EF Core nor Infrastructure;
/// (2) source scan, only <c>StockLedger</c> updates <c>StockBalances</c> and inserts <c>StockMovements</c>. The SaveChanges interceptor is S3-B.
/// </summary>
public class WritePathArchitectureTests
{
    private static readonly string[] ForbiddenReferencePrefixes =
        ["Microsoft.EntityFrameworkCore", "YapiMarket.Infrastructure", "YapiMarket.Api", "Microsoft.Data.SqlClient"];

    [Theory]
    [InlineData(typeof(StockBalance))]
    [InlineData(typeof(RolePermissionMap))]
    public void Domain_and_Application_do_not_reference_EF_Core_Infrastructure_or_Api(Type anchor)
    {
        var references = anchor.Assembly.GetReferencedAssemblies().Select(a => a.Name ?? "").ToArray();

        Assert.DoesNotContain(references, r => ForbiddenReferencePrefixes.Any(p => r.StartsWith(p, StringComparison.Ordinal)));
        Assert.Contains("System.Runtime", references); // sanity: the reference list is real
    }

    [Fact]
    public void Domain_does_not_reference_Application()
    {
        Assert.DoesNotContain(typeof(StockBalance).Assembly.GetReferencedAssemblies(), a => a.Name == "YapiMarket.Application");
    }

    [Fact]
    public void StockBalance_Apply_is_not_public()
    {
        Assert.Null(typeof(StockBalance).GetMethod("Apply", BindingFlags.Public | BindingFlags.Instance));
        Assert.NotNull(typeof(StockBalance).GetMethod("Apply", BindingFlags.NonPublic | BindingFlags.Instance));
    }

    // ---- source scan ---------------------------------------------------------------------------------------------------------

    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static string Table(string name) => @"(?:\[?dbo\]?\.)?\[?" + name + @"\]?\b";

    private static readonly Regex BalanceSqlWrite =
        new(@"\b(?:UPDATE|DELETE\s+FROM|MERGE(?:\s+INTO)?|TRUNCATE\s+TABLE)\s+" + Table("StockBalances"), Opts);

    private static readonly Regex MovementSqlInsert = new(@"\bINSERT\s+INTO\s+" + Table("StockMovements"), Opts);

    private static readonly Regex MovementSqlMutate =
        new(@"\b(?:UPDATE|DELETE\s+FROM|MERGE(?:\s+INTO)?|TRUNCATE\s+TABLE)\s+" + Table("StockMovements"), Opts);

    private static readonly Regex BalanceEfMutate =
        new(@"\.StockBalances\s*\.\s*(?:Update|UpdateRange|Remove|RemoveRange|ExecuteUpdate|ExecuteUpdateAsync|ExecuteDelete|ExecuteDeleteAsync)\b");

    private static readonly Regex MovementEfMutate =
        new(@"\.StockMovements\s*\.\s*(?:Add|AddRange|AddAsync|AddRangeAsync|Attach|Update|UpdateRange|Remove|RemoveRange|ExecuteUpdate|ExecuteUpdateAsync|ExecuteDelete|ExecuteDeleteAsync)\b");

    private static readonly Regex BalanceEfAdd = new(@"\.StockBalances\s*\.\s*(?:Add|AddRange|AddAsync|AddRangeAsync|Attach)\b");

    private const string Ledger = "StockLedger.cs";

    private static string SrcDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "YapiMarket.slnx")) && Directory.Exists(Path.Combine(dir.FullName, "src")))
            {
                return Path.Combine(dir.FullName, "src");
            }
        }

        throw new InvalidOperationException("apps/api/src was not found above " + AppContext.BaseDirectory);
    }

    private static List<(string File, string Code)> Sources()
    {
        var src = SrcDirectory();
        var result = new List<(string, string)>();
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(src, file).Replace('\\', '/');
            if (relative.Contains("/obj/") || relative.Contains("/bin/") || relative.Contains("/Migrations/"))
            {
                continue;
            }

            var code = string.Join('\n', File.ReadLines(file).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            result.Add((relative, code));
        }

        return result;
    }

    private static List<string> Offenders(Regex pattern, params string[] allowedFiles) =>
        Sources().Where(s => pattern.IsMatch(s.Code) && !allowedFiles.Contains(Path.GetFileName(s.File))).Select(s => s.File).ToList();

    [Fact]
    public void Only_StockLedger_updates_deletes_or_merges_StockBalances_in_SQL()
    {
        Assert.Empty(Offenders(BalanceSqlWrite, Ledger));
    }

    [Fact]
    public void Only_StockLedger_inserts_StockMovements_in_SQL_and_nobody_updates_or_deletes_them()
    {
        Assert.Empty(Offenders(MovementSqlInsert, Ledger));
        Assert.Empty(Offenders(MovementSqlMutate));
    }

    [Fact]
    public void No_code_mutates_StockMovements_or_StockBalances_through_EF_sets_except_zero_row_creation()
    {
        Assert.Empty(Offenders(MovementEfMutate));
        Assert.Empty(Offenders(BalanceEfMutate));
        Assert.Empty(Offenders(BalanceEfAdd, "StockBalanceRows.cs")); // zero rows only (ADR-042 D-1); the S3-B interceptor enforces zero quantities
    }


    // ---- ADR-049 amendment 1: only the threshold evaluator creates replenishment requests -------------------------------------------

    private static readonly Regex ReplenishmentSqlWrite =
        new(@"\b(?:INSERT\s+INTO|UPDATE|DELETE\s+FROM|MERGE(?:\s+INTO)?|TRUNCATE\s+TABLE)\s+" + Table("ReplenishmentRequests"), Opts);

    private static readonly Regex ReplenishmentEfAdd =
        new(@"\.(?:ReplenishmentRequests|Set<ReplenishmentRequest>\(\))\s*\.\s*(?:Add|AddRange|AddAsync|AddRangeAsync|Attach)\b");

    private static readonly Regex ReplenishmentCreateCall = new(@"\bReplenishmentRequest\s*\.\s*Create\s*\(");

    private static readonly Regex ReplenishmentNew = new(@"\bnew\s+ReplenishmentRequest\s*(?:\(\s*\))?\s*[{(]");

    [Fact]
    public void Only_the_threshold_evaluator_and_its_store_create_replenishment_requests()
    {
        Assert.Empty(Offenders(ReplenishmentSqlWrite)); // requests are never written with SQL; EF Add is the one path
        Assert.Empty(Offenders(ReplenishmentEfAdd, "ReplenishmentEvaluatorStore.cs"));
        Assert.Empty(Offenders(ReplenishmentCreateCall, "ShelfReplenishmentEvaluator.cs"));
        Assert.Empty(Offenders(ReplenishmentNew, "ReplenishmentRequest.cs")); // the Domain file builds it in its factory (target-typed new) and nowhere else
    }

    [Fact]
    public void Replenishment_scan_is_not_vacuous_it_sees_the_evaluator_paths_and_rejects_samples()
    {
        Assert.Matches(ReplenishmentEfAdd, Sources().Single(s => Path.GetFileName(s.File) == "ReplenishmentEvaluatorStore.cs").Code);
        Assert.Matches(ReplenishmentCreateCall, Sources().Single(s => Path.GetFileName(s.File) == "ShelfReplenishmentEvaluator.cs").Code);

        Assert.Matches(ReplenishmentSqlWrite, "INSERT INTO [dbo].[ReplenishmentRequests] (VariantId) VALUES (1)");
        Assert.Matches(ReplenishmentEfAdd, "_db.ReplenishmentRequests.Add(r);");
        Assert.Matches(ReplenishmentEfAdd, "db.Set<ReplenishmentRequest>().AddRange(rs);");
        Assert.Matches(ReplenishmentCreateCall, "var r = ReplenishmentRequest.Create(1, q);");
        Assert.Matches(ReplenishmentNew, "var r = new ReplenishmentRequest { VariantId = 1 };");
        Assert.DoesNotMatch(ReplenishmentSqlWrite, "SELECT 1 FROM [dbo].[ReplenishmentRequests] WITH (UPDLOCK)");
    }
    // ---- ADR-050: only the warehouse rule of the evaluator creates procurement requests ----------------------------------------------

    private static readonly Regex ProcurementSqlWrite =
        new(@"\b(?:INSERT\s+INTO|UPDATE|DELETE\s+FROM|MERGE(?:\s+INTO)?|TRUNCATE\s+TABLE)\s+" + Table("ProcurementRequests"), Opts);

    private static readonly Regex ProcurementEfAdd =
        new(@"\.(?:ProcurementRequests|Set<ProcurementRequestRow>\(\))\s*\.\s*(?:Add|AddRange|AddAsync|AddRangeAsync|Attach)\b");

    private static readonly Regex ProcurementNew = new(@"\bnew\s+ProcurementRequestRow\s*(?:\(\s*\))?\s*[{(]");

    private static readonly Regex ProcurementEfBulkOrRemove =
        new(@"\.(?:ProcurementRequests|Set<ProcurementRequestRow>\(\))\s*\.\s*(?:Remove|RemoveRange|ExecuteUpdate|ExecuteUpdateAsync|ExecuteDelete|ExecuteDeleteAsync)\b");

    [Fact]
    public void Nobody_removes_or_bulk_updates_procurement_requests_through_EF_sets()
    {
        Assert.Empty(Offenders(ProcurementEfBulkOrRemove)); // rows are never deleted; status changes go through the tracked row
        Assert.Matches(ProcurementEfBulkOrRemove, "db.ProcurementRequests.ExecuteDeleteAsync()");
        Assert.Matches(ProcurementEfBulkOrRemove, "db.Set<ProcurementRequestRow>().Remove(r);");
    }

    [Fact]
    public void Only_the_procurement_evaluator_store_creates_procurement_requests()
    {
        Assert.Empty(Offenders(ProcurementSqlWrite)); // never written with SQL; the tracked row is updated by EF in ProcurementRepository
        Assert.Empty(Offenders(ProcurementEfAdd, "ProcurementEvaluatorStore.cs"));
        Assert.Empty(Offenders(ProcurementNew, "ProcurementEvaluatorStore.cs"));
    }

    [Fact]
    public void Procurement_scan_is_not_vacuous_it_sees_the_evaluator_path_and_rejects_samples()
    {
        var store = Sources().Single(s => Path.GetFileName(s.File) == "ProcurementEvaluatorStore.cs").Code;
        Assert.Matches(ProcurementEfAdd, store);
        Assert.Matches(ProcurementNew, store);

        Assert.Matches(ProcurementSqlWrite, "INSERT INTO [dbo].[ProcurementRequests] (VariantId) VALUES (1)");
        Assert.Matches(ProcurementSqlWrite, "UPDATE ProcurementRequests SET Status = 'REJECTED'");
        Assert.Matches(ProcurementEfAdd, "_db.ProcurementRequests.Add(r);");
        Assert.Matches(ProcurementEfAdd, "db.Set<ProcurementRequestRow>().AddRange(rs);");
        Assert.Matches(ProcurementNew, "var r = new ProcurementRequestRow { VariantId = 1 };");
        Assert.DoesNotMatch(ProcurementSqlWrite, "SELECT [ProcurementRequestId] FROM [dbo].[ProcurementRequests] WITH (UPDLOCK, ROWLOCK)");
    }

    // ---- ADR-050 S3: only PurchaseOrderRepository (called by the approval handler after it holds W(v) and V(v)) writes purchase orders and their lines ----

    private static readonly Regex PurchaseOrderSqlWrite =
        new(@"\b(?:INSERT\s+INTO|UPDATE|DELETE\s+FROM|MERGE(?:\s+INTO)?|TRUNCATE\s+TABLE)\s+(?:" + Table("PurchaseOrders") + "|" + Table("PurchaseOrderLines") + ")", Opts);

    private static readonly Regex PurchaseOrderEfAdd =
        new(@"\.(?:PurchaseOrders|PurchaseOrderLines|Set<PurchaseOrderRow>\(\)|Set<PurchaseOrderLineRow>\(\))\s*\.\s*(?:Add|AddRange|AddAsync|AddRangeAsync|Attach)\b");

    private static readonly Regex PurchaseOrderNew = new(@"\bnew\s+PurchaseOrder(?:Line)?Row\s*(?:\(\s*\))?\s*[{(]");

    [Fact]
    public void Only_the_purchase_order_repository_creates_purchase_orders_and_lines()
    {
        Assert.Empty(Offenders(PurchaseOrderSqlWrite)); // never written with SQL; tracked rows are updated by EF in PurchaseOrderRepository
        Assert.Empty(Offenders(PurchaseOrderEfAdd, "PurchaseOrderRepository.cs"));
        Assert.Empty(Offenders(PurchaseOrderNew, "PurchaseOrderRepository.cs"));

        var repository = Sources().Single(s => Path.GetFileName(s.File) == "PurchaseOrderRepository.cs").Code; // the scan is not vacuous
        Assert.Matches(PurchaseOrderEfAdd, repository);
        Assert.Matches(PurchaseOrderNew, repository);
        Assert.Matches(PurchaseOrderSqlWrite, "UPDATE [dbo].[PurchaseOrderLines] SET ClosedQuantity = 1");
        Assert.DoesNotMatch(PurchaseOrderSqlWrite, "SELECT [PurchaseOrderId] FROM [dbo].[PurchaseOrders] WITH (UPDLOCK, ROWLOCK)");
    }

    // ---- ADR-050 S4: only PurchaseOrderRepository (called by the goods receipt handler after it holds W(v) and V(v)) inserts goods receipts and their lines ----

    private static readonly Regex GoodsReceiptSqlWrite =
        new(@"\b(?:INSERT\s+INTO|UPDATE|DELETE\s+FROM|MERGE(?:\s+INTO)?|TRUNCATE\s+TABLE)\s+(?:" + Table("GoodsReceipts") + "|" + Table("GoodsReceiptLines") + ")", Opts);

    private static readonly Regex GoodsReceiptEfAdd =
        new(@"\.(?:GoodsReceipts|GoodsReceiptLines|Set<GoodsReceiptRow>\(\)|Set<GoodsReceiptLineRow>\(\))\s*\.\s*(?:Add|AddRange|AddAsync|AddRangeAsync|Attach)\b");

    private static readonly Regex GoodsReceiptNew = new(@"\bnew\s+GoodsReceipt(?:Line)?Row\s*(?:\(\s*\))?\s*[{(]");

    [Fact]
    public void Only_the_purchase_order_repository_inserts_goods_receipts_and_lines()
    {
        Assert.Empty(Offenders(GoodsReceiptSqlWrite)); // append-only tables, never written with SQL
        Assert.Empty(Offenders(GoodsReceiptEfAdd, "PurchaseOrderRepository.cs"));
        Assert.Empty(Offenders(GoodsReceiptNew, "PurchaseOrderRepository.cs"));

        var repository = Sources().Single(s => Path.GetFileName(s.File) == "PurchaseOrderRepository.cs").Code; // the scan is not vacuous
        Assert.Matches(GoodsReceiptEfAdd, repository);
        Assert.Matches(GoodsReceiptNew, repository);
        Assert.Matches(GoodsReceiptSqlWrite, "INSERT INTO [dbo].[GoodsReceiptLines] (GoodsReceiptId) VALUES (1)");
        Assert.DoesNotMatch(GoodsReceiptSqlWrite, "SELECT [GoodsReceiptId] FROM [dbo].[GoodsReceipts]");
    }


    // ---- ADR-055: the audit log is append-only; only the AuditLog writer inserts rows, nobody updates or deletes them -----------------------------------

    private static readonly Regex AuditSqlWrite =
        new(@"\b(?:INSERT\s+INTO|UPDATE|DELETE\s+FROM|MERGE(?:\s+INTO)?|TRUNCATE\s+TABLE)\s+" + Table("AuditEvents"), Opts);

    private static readonly Regex AuditEfAdd =
        new(@"\.(?:AuditEvents|Set<AuditEvent>\(\))\s*\.\s*(?:Add|AddRange|AddAsync|AddRangeAsync|Attach)\b");

    private static readonly Regex AuditEfMutate =
        new(@"\.(?:AuditEvents|Set<AuditEvent>\(\))\s*\.\s*(?:Update|UpdateRange|Remove|RemoveRange|ExecuteUpdate|ExecuteUpdateAsync|ExecuteDelete|ExecuteDeleteAsync)\b");

    private static readonly Regex AuditNew = new(@"\bnew\s+AuditEvent\s*[({]");

    [Fact]
    public void Only_the_AuditLog_writer_inserts_audit_events_and_nobody_updates_or_deletes_them()
    {
        Assert.Empty(Offenders(AuditSqlWrite)); // never written with SQL, not even by the writer (EF Add only)
        Assert.Empty(Offenders(AuditEfMutate));
        Assert.Empty(Offenders(AuditEfAdd, "AuditLog.cs"));
        Assert.Empty(Offenders(AuditNew, "AuditLog.cs"));

        var writer = Sources().Single(s => Path.GetFileName(s.File) == "AuditLog.cs" && s.File.Contains("Infrastructure", StringComparison.Ordinal)).Code; // the scan is not vacuous
        Assert.Matches(AuditEfAdd, writer);
        Assert.Matches(AuditNew, writer);

        Assert.Matches(AuditSqlWrite, "INSERT INTO [dbo].[AuditEvents] (EventType) VALUES ('x')");
        Assert.Matches(AuditSqlWrite, "UPDATE AuditEvents SET Changes = '[]'");
        Assert.Matches(AuditSqlWrite, "delete from dbo.AuditEvents");
        Assert.Matches(AuditEfMutate, "db.AuditEvents.ExecuteDeleteAsync()");
        Assert.Matches(AuditEfMutate, "_db.Set<AuditEvent>().Remove(e);");
        Assert.Matches(AuditEfMutate, "db.AuditEvents.Update(e);");
        Assert.Matches(AuditEfAdd, "db.AuditEvents.Add(e);");
        Assert.Matches(AuditEfAdd, "db.Set<AuditEvent>().AddRange(es);");
        Assert.Matches(AuditNew, "var e = new AuditEvent(null, \"x\", \"y\", \"1\");");
        Assert.DoesNotMatch(AuditSqlWrite, "SELECT 1 FROM [dbo].[AuditEvents] WHERE Id = 1");
        Assert.DoesNotMatch(AuditNew, "return new AuditEventPage(items, false);");
    }

    // ---- ADR-019 / ADR-047: catalog master data is never deleted; only the catalog stores (and the demo seeder) create it --------------------------

    private const string CatalogEntities = "ProductVariant|ProductFamily|Brand|Category|Supplier|Shelf|Unit";

    private const string CatalogSets = "ProductVariants|ProductFamilies|Brands|Categories|Suppliers|Shelves|Units";

    private static readonly Regex CatalogSqlWrite =
        new(@"\b(?:INSERT\s+INTO|UPDATE|DELETE\s+FROM|MERGE(?:\s+INTO)?|TRUNCATE\s+TABLE)\s+(?:" + string.Join("|", CatalogSets.Split('|').Select(Table)) + ")", Opts);

    private static readonly Regex CatalogEfRemove =
        new(@"\.(?:" + CatalogSets + "|Set<(?:" + CatalogEntities + @")>\(\))\s*\.\s*(?:Remove|RemoveRange|ExecuteDelete|ExecuteDeleteAsync)\b");

    private static readonly Regex CatalogEfAdd =
        new(@"\.(?:" + CatalogSets + "|Set<(?:" + CatalogEntities + @")>\(\))\s*\.\s*(?:Add|AddRange|AddAsync|AddRangeAsync|Attach)\b");

    [Fact]
    public void Catalog_master_data_is_never_deleted_or_written_with_SQL()
    {
        Assert.Empty(Offenders(CatalogSqlWrite, "EfCatalogWriteStore.cs")); // only its no-op row lock (SET Sku = Sku); changes go through tracked EF entities (ADR-047)
        Assert.Empty(Offenders(CatalogEfRemove)); // no hard delete of SKUs, families, brands, categories, suppliers, shelves or units (ADR-019)
        Assert.Matches(CatalogEfRemove, "db.ProductVariants.Remove(v);");
        Assert.Matches(CatalogEfRemove, "db.Set<Supplier>().RemoveRange(s);");
        Assert.Matches(CatalogSqlWrite, "DELETE FROM [dbo].[ProductVariants] WHERE VariantId = 1");
        Assert.DoesNotMatch(CatalogSqlWrite, "SELECT 1 FROM [dbo].[ProductVariants] WITH (UPDLOCK, ROWLOCK)");
    }

    [Fact]
    public void Only_the_catalog_stores_and_the_demo_seeder_create_catalog_master_data()
    {
        var stores = new[] { "EfCatalogWriteStore.cs", "EfCatalogAttributeStore.cs", "EfCatalogShelfStore.cs", "EfSupplierStore.cs", "DemoCatalogSeeder.cs" };
        var offenders = Sources().Where(s => CatalogEfAdd.IsMatch(s.Code) && !stores.Contains(Path.GetFileName(s.File))).Select(s => s.File).ToList();
        Assert.Empty(offenders);

        var write = Sources().Single(s => Path.GetFileName(s.File) == "EfCatalogWriteStore.cs").Code; // the scan is not vacuous
        Assert.Matches(CatalogEfAdd, write);
        Assert.Matches(CatalogEfAdd, "db.Set<Shelf>().Add(shelf);");
    }
    // ---- ADR-055: user, role and credential writes live in three places; every user write appends exactly one audit row --------------------------

    private static readonly Regex UsersEfMutate =
        new(@"\.Users\s*\.\s*(?:Add|AddRange|AddAsync|AddRangeAsync|Attach|Update|UpdateRange|Remove|RemoveRange|ExecuteUpdate|ExecuteUpdateAsync|ExecuteDelete|ExecuteDeleteAsync)\b"
            + @"|\.Users\s*\.\s*Where\([^;]*?\)\s*\.\s*(?:ExecuteUpdate|ExecuteUpdateAsync|ExecuteDelete|ExecuteDeleteAsync)\b", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex UserRolesEfMutate =
        new(@"\.UserRoles\s*\.\s*(?:Add|AddRange|AddAsync|AddRangeAsync|Attach|Update|UpdateRange|Remove|RemoveRange|ExecuteUpdate|ExecuteUpdateAsync|ExecuteDelete|ExecuteDeleteAsync)\b"
            + @"|\.UserRoles\s*\.\s*Where\([^;]*?\)\s*\.\s*(?:ExecuteUpdate|ExecuteUpdateAsync|ExecuteDelete|ExecuteDeleteAsync)\b", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex UsersSqlWrite =
        new(@"\b(?:INSERT\s+INTO|UPDATE|DELETE\s+FROM|MERGE(?:\s+INTO)?|TRUNCATE\s+TABLE)\s+" + Table("Users"), Opts);

    private static readonly Regex SessionStampWrite =
        new(@"\.AuthSessions\b[^;]*?\.SetProperty\(\s*\w+\s*=>\s*\w+\.UserSecurityStamp\b", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    [Fact]
    public void Only_the_user_administration_the_first_manager_provisioner_and_the_authenticator_write_users_roles_and_session_stamps()
    {
        Assert.Empty(Offenders(UsersEfMutate, "UserAdministration.cs", "ManagerAccountProvisioner.cs"));
        Assert.Empty(Offenders(UserRolesEfMutate, "UserAdministration.cs", "ManagerAccountProvisioner.cs"));
        Assert.Empty(Offenders(UsersSqlWrite, "UserAuthenticator.cs")); // login counters and the verified rehash only
        Assert.Empty(Offenders(SessionStampWrite, "UserAdministration.cs"));
        Assert.Matches(UsersEfMutate, "db.Users.Add(u);");
        Assert.Matches(UserRolesEfMutate, "_db.UserRoles.Add(link);");
        Assert.Matches(UserRolesEfMutate, "await _db.UserRoles.Where(ur => ur.UserId == id).ExecuteDeleteAsync(ct);");
        Assert.Matches(UsersEfMutate, "await _db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false), ct);");
        Assert.DoesNotMatch(UserRolesEfMutate, "var n = await _db.UserRoles.AsNoTracking().CountAsync(ct);");
        Assert.DoesNotMatch(UsersEfMutate, "_db.Users.Any(u => u.Id == s.UserId)).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastSeenAt, now), ct);");
        Assert.Matches(UsersSqlWrite, "UPDATE [Users] SET [AccessFailedCount] = 0");
        Assert.Matches(SessionStampWrite, "_db.AuthSessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.UserSecurityStamp, stamp), ct)");
    }

    [Fact]
    public void Every_user_write_appends_exactly_one_audit_row_and_the_service_cannot_log()
    {
        var code = Sources().Single(s => s.File.EndsWith("Infrastructure/Identity/UserAdministration.cs", StringComparison.Ordinal)).Code;
        foreach (var type in new[]
                 {
                     "UserCreated", "UserDisplayNameChanged", "UserRolesChanged", "UserDeactivated", "UserReactivated", "UserPasswordReset",
                     "UserSessionsRevoked", "OwnPasswordChanged",
                 })
        {
            Assert.Single(Regex.Matches(code, @"_audit\.Append\(\s*AuditEventType\." + type + @"\b"));
        }

        Assert.Equal(8, Regex.Matches(code, @"_audit\.Append\(").Count);
        Assert.DoesNotContain("ILogger", code, StringComparison.Ordinal); // a service that handles passwords has no logger to leak them through
    }

    [Fact]
    public void Source_scan_is_not_vacuous_it_sees_the_ledger_writes_and_rejects_samples()
    {
        var ledger = Sources().Single(s => Path.GetFileName(s.File) == Ledger).Code;
        Assert.Matches(BalanceSqlWrite, ledger);
        Assert.Matches(MovementSqlInsert, ledger);

        Assert.Matches(BalanceSqlWrite, "UPDATE [dbo].[StockBalances] SET OnHand = 1");
        Assert.Matches(BalanceSqlWrite, "delete from StockBalances");
        Assert.Matches(MovementSqlMutate, "UPDATE dbo.StockMovements SET Quantity = 1");
        Assert.Matches(MovementEfMutate, "db.StockMovements.Add(m);");
        Assert.Matches(BalanceEfMutate, "_db.StockBalances.ExecuteUpdateAsync(x => x)");
        Assert.DoesNotMatch(BalanceSqlWrite, "SELECT 1 FROM [dbo].[StockBalances] WITH (UPDLOCK)");
    }
}

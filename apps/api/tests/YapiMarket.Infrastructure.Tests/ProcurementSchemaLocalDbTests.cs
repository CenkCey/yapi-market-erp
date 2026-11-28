using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// ADR-050 S2 schema (migration AddProcurementRequestsAndOrders): request status shapes and the one-pending-per-variant index, append-only events and receipts,
/// the empty PO/receipt tables' CHECKs and indexes, PURCHASE_RECEIPT movement rules, the Incoming SQL, the integrity queries, the write guard and the guarded Down.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class ProcurementSchemaLocalDbTests
{
    private const string PreviousMigrationId = "20261116231358_AddSuppliers";
    private const string Now = "SYSDATETIMEOFFSET() AT TIME ZONE 'UTC'";
    private const string Later = "DATEADD(SECOND, 5, SYSDATETIMEOFFSET()) AT TIME ZONE 'UTC'";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task Rejected(string cs, string sql, int number, string expectedText)
    {
        var ex = await Assert.ThrowsAsync<SqlException>(() => StockDbChecks.ExecuteAsync(cs, sql, Ct));
        Assert.Equal(number, ex.Number);
        Assert.Contains(expectedText.Split('|'), alt => ex.Message.Contains(alt, StringComparison.Ordinal));
    }

    private static async Task<(Guid UserId, int[] Variants, int SupplierId)> ArrangeAsync(LocalDbTestDatabase db, int variants, bool rawUser = false)
    {
        await using var ctx = db.CreateContext();
        var user = new YapiMarket.Infrastructure.Identity.AppUser { Id = Guid.NewGuid() };
        if (rawUser) // an old-schema database lacks the columns the EF user mapping now writes
        {
            await StockDbChecks.ExecuteAsync(db.ConnectionString, $"INSERT INTO dbo.Users (Id, UserName, NormalizedUserName, DisplayName, IsActive, CreatedAt, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount) VALUES ('{user.Id}', 'a', 'A', 'A', 1, SYSUTCDATETIME(), 0, 0, 0, 1, 0)", Ct);
        }
        else
        {
            user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
        }

        var ids = await StockTestData.AddVariantsAsync(ctx, variants, ct: Ct);
        var supplier = new YapiMarket.Domain.Catalog.Supplier("S-1", "Tedarikci", null, null, null, null);
        ctx.Set<YapiMarket.Domain.Catalog.Supplier>().Add(supplier);
        await ctx.SaveChangesAsync(Ct);
        return (user.Id, ids, supplier.Id);
    }

    private static string Request(int variant, string status = "PENDING_APPROVAL", string quantity = "10", string supplier = "NULL", Guid? by = null, string reason = "NULL", string trigger = "SALE")
    {
        var converted = status == "CONVERTED_TO_PO" ? $"{Later}, '{by}'" : "NULL, NULL";
        var rejected = status == "REJECTED" ? $"{Later}, {(by is null ? "NULL" : $"'{by}'")}" : "NULL, NULL";
        return "INSERT INTO dbo.ProcurementRequests (VariantId, Status, Quantity, SupplierId, TriggerType, TriggerReferenceId, ProjectedAtTrigger, MinimumAtTrigger, CreatedAt, ConvertedAt, ConvertedByUserId, RejectedAt, RejectedByUserId, RejectReason) " +
               $"VALUES ({variant}, '{status}', {quantity}, {supplier}, '{trigger}', 1, -3, 5, {Now}, {converted}, {rejected}, {reason})";
    }

    private static string Event(long request, string type, string oldQ = "NULL", string newQ = "NULL", string oldS = "NULL", string newS = "NULL", string reason = "NULL", string po = "NULL") =>
        "INSERT INTO dbo.ProcurementEvents (ProcurementRequestId, EventType, OldQuantity, NewQuantity, OldSupplierId, NewSupplierId, Reason, PurchaseOrderId, ActorUserId, OccurredAt) " +
        $"VALUES ({request}, '{type}', {oldQ}, {newQ}, {oldS}, {newS}, {reason}, {po}, NULL, {Now})";

    private static string Order(int supplier, Guid user, string status = "SUBMITTED", string reason = "NULL")
    {
        var closed = status is "SUBMITTED" or "PARTIALLY_RECEIVED" ? "NULL, NULL" : $"{Later}, '{user}'";
        return "INSERT INTO dbo.PurchaseOrders (SupplierId, Status, CreatedAt, CreatedByUserId, ClosedAt, ClosedByUserId, CloseReason) " +
               $"VALUES ({supplier}, '{status}', {Now}, '{user}', {closed}, {reason})";
    }

    private static string Line(long order, int variant, long request, string ordered = "10", string received = "0", string closed = "0") =>
        "INSERT INTO dbo.PurchaseOrderLines (PurchaseOrderId, VariantId, ProcurementRequestId, OrderedQuantity, ReceivedQuantity, ClosedQuantity) " +
        $"VALUES ({order}, {variant}, {request}, {ordered}, {received}, {closed})";

    private static string Receipt(long order, Guid user) =>
        $"INSERT INTO dbo.GoodsReceipts (PurchaseOrderId, ReceivedAt, ReceivedByUserId, Note) VALUES ({order}, {Now}, '{user}', NULL)";

    private static string ReceiptLine(long receipt, long line, string accepted = "4", string rejected = "0", string reason = "NULL") =>
        $"INSERT INTO dbo.GoodsReceiptLines (GoodsReceiptId, PurchaseOrderLineId, AcceptedQuantity, RejectedQuantity, RejectReason) VALUES ({receipt}, {line}, {accepted}, {rejected}, {reason})";

    private static string Movement(Guid user, int variant, long receipt, string? line, string type = "PURCHASE_RECEIPT", int from = 5, int to = 2, string refType = "GOODS_RECEIPT", string quantity = "4") =>
        "INSERT INTO dbo.StockMovements (MovementType, VariantId, FromLocationId, ToLocationId, Quantity, ReversalOfMovementId, CreatedByUserId, OccurredAt, ReferenceId, ReferenceLineId, ReferenceType) " +
        $"VALUES ('{type}', {variant}, {from}, {to}, {quantity}, NULL, '{user}', {Now}, {receipt}, {line ?? "NULL"}, '{refType}')";

    private static Task<long> Last(string cs, string table, string id) => StockDbChecks.ScalarAsync<long>(cs, $"SELECT MAX({id}) FROM dbo.{table}", Ct);

    [Fact]
    public async Task Request_status_shapes_hold_and_at_most_one_request_per_variant_is_pending()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v, sup) = await ArrangeAsync(db, 3);
        var bad = v[2]; // never pending, so the unique index cannot fire before a CHECK
        const string shape = "CK_ProcurementRequests_Status_Shape";

        await StockDbChecks.ExecuteAsync(cs, Request(v[0]), Ct);
        await Rejected(cs, Request(v[0]), 2601, ProcurementIndexes.Pending); // the filtered unique index (a unique-index violation, not a key violation)
        await StockDbChecks.ExecuteAsync(cs, Request(v[1], "REJECTED", by: user, reason: "N'gerek yok'"), Ct);
        await StockDbChecks.ExecuteAsync(cs, Request(v[1], "REJECTED", by: user, reason: "N'tekrar'"), Ct); // decided rows are unlimited
        await StockDbChecks.ExecuteAsync(cs, Request(v[1], "CONVERTED_TO_PO", supplier: sup.ToString(System.Globalization.CultureInfo.InvariantCulture), by: user), Ct);
        await StockDbChecks.ExecuteAsync(cs, Request(v[1]), Ct); // the next stock event re-triggers after a decision (P4)

        await Rejected(cs, Request(bad, "REJECTED", by: user), 547, shape); // reason is mandatory
        await Rejected(cs, Request(bad, "REJECTED", by: user, reason: "N''"), 547, shape);
        await Rejected(cs, Request(bad, "REJECTED", reason: "N'x'"), 547, shape); // actor is mandatory
        await Rejected(cs, Request(bad, "CONVERTED_TO_PO", by: user), 547, shape); // a converted request has its supplier
        await Rejected(cs, Request(bad, reason: "N'x'"), 547, shape); // pending carries no reject data
        await Rejected(cs, Request(bad, "CANCELLED"), 547, "CK_ProcurementRequests_Status");
        await Rejected(cs, Request(bad, quantity: "0"), 547, "CK_ProcurementRequests_Quantity_Range");
        await Rejected(cs, Request(bad, quantity: "1000000000"), 547, "CK_ProcurementRequests_Quantity_Range|Arithmetic overflow");
        await Rejected(cs, Request(bad, trigger: "MANUAL"), 547, "CK_ProcurementRequests_TriggerType");
        await Rejected(cs, Request(bad, supplier: "9999"), 547, "FK_ProcurementRequests_Suppliers_SupplierId");
        await Rejected(cs, Request(99999), 547, "FK_ProcurementRequests_ProductVariants_VariantId");
        foreach (var t in new[] { "REPLENISHMENT_EDIT", "PO_CLOSE", "GOODS_RECEIPT", "RECEIPT" })
        {
            await StockDbChecks.ExecuteAsync(cs, Request(v[1], "REJECTED", by: user, reason: "N'x'", trigger: t), Ct);
        }
    }

    [Fact]
    public async Task Events_have_their_own_shapes_and_are_append_only()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v, sup) = await ArrangeAsync(db, 1);
        await StockDbChecks.ExecuteAsync(cs, Request(v[0]), Ct);
        var r = await Last(cs, "ProcurementRequests", "ProcurementRequestId");
        await StockDbChecks.ExecuteAsync(cs, Order(sup, user), Ct);
        var po = (await Last(cs, "PurchaseOrders", "PurchaseOrderId")).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var s = sup.ToString(System.Globalization.CultureInfo.InvariantCulture);

        await StockDbChecks.ExecuteAsync(cs, Event(r, "CREATED", newQ: "10"), Ct);
        await StockDbChecks.ExecuteAsync(cs, Event(r, "QUANTITY_CHANGED", oldQ: "10", newQ: "12"), Ct);
        await StockDbChecks.ExecuteAsync(cs, Event(r, "SUPPLIER_CHANGED", newS: s), Ct);
        await StockDbChecks.ExecuteAsync(cs, Event(r, "SUPPLIER_CHANGED", oldS: s), Ct);
        await StockDbChecks.ExecuteAsync(cs, Event(r, "REJECTED", reason: "N'gerek yok'"), Ct);
        await StockDbChecks.ExecuteAsync(cs, Event(r, "CONVERTED_TO_PO", newQ: "12", newS: s, po: po), Ct);

        await Rejected(cs, Event(r, "QUANTITY_CHANGED", oldQ: "10", newQ: "10"), 547, "CK_ProcurementEvents_Shape");
        await Rejected(cs, Event(r, "SUPPLIER_CHANGED", oldS: s, newS: s), 547, "CK_ProcurementEvents_Shape");
        await Rejected(cs, Event(r, "SUPPLIER_CHANGED"), 547, "CK_ProcurementEvents_Shape");
        await Rejected(cs, Event(r, "CREATED", oldQ: "1", newQ: "10"), 547, "CK_ProcurementEvents_Shape");
        await Rejected(cs, Event(r, "REJECTED"), 547, "CK_ProcurementEvents_Reason");
        await Rejected(cs, Event(r, "CREATED", newQ: "10", reason: "N'x'"), 547, "CK_ProcurementEvents_Reason");
        await Rejected(cs, Event(r, "CONVERTED_TO_PO", newQ: "12", newS: s), 547, "CK_ProcurementEvents_PurchaseOrderId");
        await Rejected(cs, Event(r, "CREATED", newQ: "10", po: po), 547, "CK_ProcurementEvents_PurchaseOrderId");
        await Rejected(cs, Event(r, "CREATED", newQ: "0"), 547, "CK_ProcurementEvents_Quantities_Range");
        await Rejected(cs, Event(r, "CANCELLED"), 547, "CK_ProcurementEvents_EventType");
        await Rejected(cs, Event(9999, "CREATED", newQ: "1"), 547, "FK_ProcurementEvents_ProcurementRequests_ProcurementRequestId");

        await Rejected(cs, "UPDATE dbo.ProcurementEvents SET ActorUserId = NULL", 50910, "append-only");
        await Rejected(cs, "DELETE FROM dbo.ProcurementEvents", 50910, "append-only");
        Assert.Equal(6, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ProcurementEvents", Ct));
    }

    [Fact]
    public async Task Orders_lines_and_receipts_enforce_their_shapes_the_incoming_sql_and_the_integrity_queries()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v, sup) = await ArrangeAsync(db, 3);

        // Header status shapes.
        await StockDbChecks.ExecuteAsync(cs, Order(sup, user), Ct);
        await StockDbChecks.ExecuteAsync(cs, Order(sup, user, "PARTIALLY_RECEIVED"), Ct);
        await StockDbChecks.ExecuteAsync(cs, Order(sup, user, "COMPLETED"), Ct);
        await StockDbChecks.ExecuteAsync(cs, Order(sup, user, "CLOSED_SHORT", "N'eksik geldi'"), Ct);
        await StockDbChecks.ExecuteAsync(cs, Order(sup, user, "CANCELLED", "N'vazgectik'"), Ct);
        await Rejected(cs, Order(sup, user, "CLOSED_SHORT"), 547, "CK_PurchaseOrders_Status_Shape"); // reason mandatory
        await Rejected(cs, Order(sup, user, "COMPLETED", "N'x'"), 547, "CK_PurchaseOrders_Status_Shape"); // COMPLETED has no reason
        await Rejected(cs, Order(sup, user, "SUBMITTED", "N'x'"), 547, "CK_PurchaseOrders_Status_Shape");
        await Rejected(cs, Order(sup, user, "DRAFT"), 547, "CK_PurchaseOrders_Status"); // P3: no draft/in-transit states
        await Rejected(cs, Order(9999, user), 547, "FK_PurchaseOrders_Suppliers_SupplierId");

        // ADR-050 shipment: existing/default rows are AWAITING_SHIPMENT with no date; IN_TRANSIT + date allowed; other values rejected.
        Assert.Equal(5, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.PurchaseOrders WHERE ShipmentStatus = 'AWAITING_SHIPMENT' AND ExpectedDeliveryDate IS NULL", Ct));
        await StockDbChecks.ExecuteAsync(cs, "UPDATE dbo.PurchaseOrders SET ShipmentStatus = 'IN_TRANSIT', ExpectedDeliveryDate = '2026-12-01' WHERE PurchaseOrderId = 1", Ct);
        await Rejected(cs, "UPDATE dbo.PurchaseOrders SET ShipmentStatus = 'DELIVERED' WHERE PurchaseOrderId = 1", 547, "CK_PurchaseOrders_ShipmentStatus");
        await Rejected(cs, "UPDATE dbo.PurchaseOrders SET ShipmentStatus = NULL WHERE PurchaseOrderId = 1", 515, "ShipmentStatus");

        // Lines on order 1 (SUBMITTED): CHECK 0 <= Received + Closed <= Ordered, unique request, unique variant per order.
        await StockDbChecks.ExecuteAsync(cs, Request(v[0], "CONVERTED_TO_PO", supplier: sup.ToString(System.Globalization.CultureInfo.InvariantCulture), by: user), Ct);
        var r0 = await Last(cs, "ProcurementRequests", "ProcurementRequestId");
        await StockDbChecks.ExecuteAsync(cs, Request(v[1], "CONVERTED_TO_PO", supplier: sup.ToString(System.Globalization.CultureInfo.InvariantCulture), by: user), Ct);
        var r1 = await Last(cs, "ProcurementRequests", "ProcurementRequestId");
        await StockDbChecks.ExecuteAsync(cs, Line(1, v[0], r0, "10", "4", "6"), Ct); // received + closed = ordered
        await StockDbChecks.ExecuteAsync(cs, Line(1, v[1], r1, "8", "0", "0"), Ct);
        await Rejected(cs, Line(2, v[0], r0), 2601, "UX_PurchaseOrderLines_ProcurementRequestId|IX_PurchaseOrderLines");
        await StockDbChecks.ExecuteAsync(cs, Request(v[0]), Ct);
        var r2 = await Last(cs, "ProcurementRequests", "ProcurementRequestId");
        await Rejected(cs, Line(1, v[0], r2), 2601, "UX_PurchaseOrderLines_PurchaseOrderId_VariantId");
        await Rejected(cs, Line(2, v[2], r2, "10", "6", "5"), 547, "CK_PurchaseOrderLines_Received_Closed_Range");
        await Rejected(cs, Line(2, v[2], r2, "10", "-1"), 547, "CK_PurchaseOrderLines_Received_Closed_Range");
        await Rejected(cs, Line(2, v[2], r2, "0"), 547, "CK_PurchaseOrderLines_Ordered_Range");
        await Rejected(cs, Line(9999, v[2], r2), 547, "FK_PurchaseOrderLines_PurchaseOrders_PurchaseOrderId");
        await Rejected(cs, "UPDATE dbo.PurchaseOrderLines SET ReceivedQuantity = 7 WHERE PurchaseOrderLineId = 1", 547, "CK_PurchaseOrderLines_Received_Closed_Range"); // 7 + 6 > 10

        // The one Incoming definition: sum(Ordered - Received - Closed).
        Assert.Equal(8m, await StockDbChecks.ScalarAsync<decimal>(cs, $"SELECT SUM(Incoming) FROM ({ProcurementSql.IncomingByVariant}) AS i", Ct));
        await using var ctx = db.CreateContext();
        var incoming = await ctx.Database.SqlQueryRaw<IncomingRow>($"SELECT [VariantId], CAST(SUM([OrderedQuantity] - [ReceivedQuantity] - [ClosedQuantity]) AS decimal(18,3)) AS [Incoming] FROM [dbo].[PurchaseOrderLines] GROUP BY [VariantId]").ToListAsync(Ct);
        Assert.Equal([(v[0], 0m), (v[1], 8m)], incoming.OrderBy(x => x.VariantId).Select(x => (x.VariantId, x.Incoming)).ToArray());

        // Receipts: append-only, reject reason rules, unique line per receipt, one PURCHASE_RECEIPT movement per receipt line.
        await StockDbChecks.ExecuteAsync(cs, Receipt(1, user), Ct);
        await StockDbChecks.ExecuteAsync(cs, ReceiptLine(1, 1, "4"), Ct);
        await StockDbChecks.ExecuteAsync(cs, ReceiptLine(1, 2, "0", "3", "N'kirik'"), Ct); // everything rejected: no movement, no stock
        await StockDbChecks.ExecuteAsync(cs, Receipt(1, user), Ct); // receipt 2: no line yet, so the CHECKs below fire before the unique index
        await Rejected(cs, ReceiptLine(1, 1, "1"), 2601, "UX_GoodsReceiptLines_GoodsReceiptId_PurchaseOrderLineId");
        await Rejected(cs, ReceiptLine(2, 2, "0", "0"), 547, "CK_GoodsReceiptLines_Quantities");
        await Rejected(cs, ReceiptLine(2, 2, "1", "2"), 547, "CK_GoodsReceiptLines_RejectReason");
        await Rejected(cs, ReceiptLine(2, 2, "1", "0", "N'x'"), 547, "CK_GoodsReceiptLines_RejectReason");
        await Rejected(cs, ReceiptLine(2, 2, "-1", "2", "N'x'"), 547, "CK_GoodsReceiptLines_Quantities");
        await Rejected(cs, "UPDATE dbo.GoodsReceipts SET Note = N'x'", 50912, "append-only");
        await Rejected(cs, "DELETE FROM dbo.GoodsReceipts WHERE GoodsReceiptId = 2", 50912, "append-only");
        await Rejected(cs, "UPDATE dbo.GoodsReceiptLines SET AcceptedQuantity = 5", 50913, "append-only");
        await Rejected(cs, "DELETE FROM dbo.GoodsReceiptLines", 50913, "append-only");

        await StockDbChecks.ExecuteAsync(cs, Movement(user, v[0], 1, "1"), Ct);
        await Rejected(cs, Movement(user, v[0], 1, "1"), 2601, StockMovementIndexes.PurchaseReceiptLine);
        await Rejected(cs, Movement(user, v[0], 1, null), 547, "CK_StockMovements_PurchaseReceipt_Shape");
        await Rejected(cs, Movement(user, v[0], 1, "9", from: 2, to: 5), 547, "CK_StockMovements_PurchaseReceipt_Shape"); // wrong direction
        await Rejected(cs, Movement(user, v[0], 1, "9", to: 1), 547, "CK_StockMovements_PurchaseReceipt_Shape"); // goods go to the warehouse
        await Rejected(cs, Movement(user, v[0], 1, "9", refType: "SALE"), 547, "CK_StockMovements_PurchaseReceipt_Shape|CK_StockMovements_Sale"); // a PURCHASE_RECEIPT references a GOODS_RECEIPT
        await Rejected(cs, Movement(user, v[0], 1, "9", type: "TRANSFER_RETURN", from: 3, to: 2), 547, "CK_StockMovements_PurchaseReceipt_Shape|CK_StockMovements_TransferLeg_Shape"); // only PURCHASE_RECEIPT uses GOODS_RECEIPT

        // Integrity: line 1 says Received 4 and has accepted 4 and one movement of 4; line 2 says Received 0 and accepted 0.
        await StockDbChecks.ExecuteAsync(cs, "UPDATE dbo.PurchaseOrderLines SET ReceivedQuantity = 4, ClosedQuantity = 6 WHERE PurchaseOrderLineId = 1", Ct);
        Assert.Empty(await StockIntegrityChecks.FindPurchaseReceivedMismatchesAsync(ctx, Ct));
        await StockDbChecks.ExecuteAsync(cs, "UPDATE dbo.PurchaseOrderLines SET ReceivedQuantity = 3, ClosedQuantity = 7 WHERE PurchaseOrderLineId = 1", Ct);
        Assert.Equal(new PurchaseReceivedMismatch(1, 3m, 4m, 4m), Assert.Single(await StockIntegrityChecks.FindPurchaseReceivedMismatchesAsync(ctx, Ct)));
        await StockDbChecks.ExecuteAsync(cs, "UPDATE dbo.PurchaseOrderLines SET ReceivedQuantity = 4, ClosedQuantity = 6 WHERE PurchaseOrderLineId = 1", Ct);

        // S2 review carry-over: a PURCHASE_RECEIPT movement whose receipt line does not exist is found (the check above starts at the lines and cannot see it).
        Assert.Empty(await StockIntegrityChecks.FindOrphanPurchaseReceiptsAsync(ctx, Ct));
        await StockDbChecks.ExecuteAsync(cs, Movement(user, v[1], 1, "99", quantity: "2"), Ct);
        var orphan = Assert.Single(await StockIntegrityChecks.FindOrphanPurchaseReceiptsAsync(ctx, Ct));
        Assert.Equal(99L, orphan.ReferenceLineId);

        // A finished order must not carry open quantity: line 2 (8 ordered, 0 received) sits on order 1 (SUBMITTED) = fine; cancel it and the leak shows.
        Assert.Empty(await StockIntegrityChecks.FindClosedOrdersWithOpenQuantityAsync(ctx, Ct));
        await StockDbChecks.ExecuteAsync(cs, "UPDATE dbo.PurchaseOrders SET Status = 'CANCELLED', ClosedAt = SYSDATETIMEOFFSET() AT TIME ZONE 'UTC', ClosedByUserId = CreatedByUserId, CloseReason = N'x' WHERE PurchaseOrderId = 1", Ct);
        var leak = Assert.Single(await StockIntegrityChecks.FindClosedOrdersWithOpenQuantityAsync(ctx, Ct));
        Assert.Equal(new ClosedOrderOpenMismatch(1, "CANCELLED", 8m), leak);
    }

    [Fact]
    public async Task The_write_guard_rejects_changes_to_append_only_procurement_rows_and_deletes_of_the_rest()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (user, v, sup) = await ArrangeAsync(db, 1);
        await using var ctx = db.CreateContext();
        var request = new ProcurementRequestRow { VariantId = v[0], Quantity = Quantity.From(5m), TriggerType = "SALE", MinimumAtTrigger = Quantity.From(2m), ProjectedAtTrigger = -1m, CreatedAt = DateTimeOffset.UtcNow };
        ctx.ProcurementRequests.Add(request);
        await ctx.SaveChangesAsync(Ct);
        ctx.ProcurementEvents.Add(new ProcurementEventRow { ProcurementRequestId = request.Id, Type = "CREATED", NewQuantity = Quantity.From(5m), OccurredAt = DateTimeOffset.UtcNow });
        request.Quantity = Quantity.From(6m);
        request.SupplierId = sup;
        await ctx.SaveChangesAsync(Ct); // Added event + Modified request are legal
        Assert.Equal(6m, (await ctx.ProcurementRequests.AsNoTracking().SingleAsync(Ct)).Quantity.Value);

        var evt = await ctx.ProcurementEvents.SingleAsync(Ct);
        evt.NewQuantity = Quantity.From(9m);
        await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
        ctx.ChangeTracker.Clear();
        ctx.ProcurementRequests.Remove(await ctx.ProcurementRequests.SingleAsync(Ct));
        await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
        ctx.ChangeTracker.Clear();

        // Optimistic concurrency: a stale RowVersion is refused.
        await using var a = db.CreateContext();
        await using var b = db.CreateContext();
        var ra = await a.ProcurementRequests.SingleAsync(Ct);
        var rb = await b.ProcurementRequests.SingleAsync(Ct);
        ra.Quantity = Quantity.From(7m);
        await a.SaveChangesAsync(Ct);
        rb.Quantity = Quantity.From(8m);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => b.SaveChangesAsync(Ct));
        
    }

    [Fact]
    public async Task AddPurchaseOrderShipment_on_existing_orders_keeps_them_valid_as_AWAITING_SHIPMENT_without_a_date()
    {
        await using var db = await LocalDbTestDatabase.CreateAtMigrationAsync("20261116233238_AddProcurementRequestsAndOrders", Ct);
        var cs = db.ConnectionString;
        var (user, _, sup) = await ArrangeAsync(db, 1, rawUser: true);
        foreach (var status in new[] { "SUBMITTED", "PARTIALLY_RECEIVED", "COMPLETED" })
        {
            await StockDbChecks.ExecuteAsync(cs, Order(sup, user, status), Ct);
        }

        await using (var ctx = db.CreateContext())
        {
            await ctx.Database.MigrateAsync(Ct);
        }

        Assert.Equal(3, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.PurchaseOrders WHERE ShipmentStatus = 'AWAITING_SHIPMENT' AND ExpectedDeliveryDate IS NULL", Ct));
        await StockDbChecks.ExecuteAsync(cs, "UPDATE dbo.PurchaseOrders SET ShipmentStatus = 'IN_TRANSIT', ExpectedDeliveryDate = '2026-12-01' WHERE Status = 'PARTIALLY_RECEIVED'", Ct);
    }

    [Fact]
    public async Task Down_is_refused_once_procurement_data_exists_and_otherwise_removes_the_tables_and_returns()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (_, v, _) = await ArrangeAsync(db, 1);

        await using (var ctx = db.CreateContext())
        {
            await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct);
        }

        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE name IN (N'ProcurementRequests', N'PurchaseOrders', N'GoodsReceipts')", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UX_StockMovements_PurchaseReceipt_Line'", Ct));
        await Rejected(cs, Movement(Guid.Empty, v[0], 1, "1"), 547, "CK_StockMovements_MovementType|CK_StockMovements_ReferenceType|FK_"); // the old CHECKs are back
        await using (var ctx = db.CreateContext())
        {
            await ctx.Database.MigrateAsync(Ct);
            Assert.Empty(await ctx.Database.GetPendingMigrationsAsync(Ct));
        }

        await StockDbChecks.ExecuteAsync(cs, Request(v[0]), Ct);
        await using (var ctx = db.CreateContext())
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct));
            Assert.Equal(50911, ex.Number);
        }

        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ProcurementRequests", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UX_StockMovements_PurchaseReceipt_Line'", Ct));
    }

    private sealed record IncomingRow(int VariantId, decimal Incoming);

    private static class ProcurementIndexes
    {
        public const string Pending = "UX_ProcurementRequests_Pending_Variant";
    }

    private static class StockMovementIndexes
    {
        public const string PurchaseReceiptLine = "UX_StockMovements_PurchaseReceipt_Line";
    }
}

using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// Schema of ADR-049 amendment 3 (S3, migration AddReplenishmentReceipts): CancelledQuantity and the per-state request CHECKs, S3 event shapes, the shipment
/// receipt/resolution shapes with the forward-only trigger, the receipt/return/loss movement rules and the (ReferenceId, MovementType) unique index, the transit and
/// shipped integrity queries, the EF mapping, the S2-data upgrade and the guarded Down.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class ReplenishmentReceiptSchemaLocalDbTests
{
    private const string PreviousMigrationId = "20261116154051_AddReplenishmentShipments";
    private const string Now = "SYSDATETIMEOFFSET() AT TIME ZONE 'UTC'";
    private const string Later = "DATEADD(SECOND, 5, SYSDATETIMEOFFSET()) AT TIME ZONE 'UTC'";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<SqlException> Rejected(string cs, string sql, int number, string expectedText)
    {
        var ex = await Assert.ThrowsAsync<SqlException>(() => StockDbChecks.ExecuteAsync(cs, sql, Ct));
        Assert.Equal(number, ex.Number);
        Assert.Contains(expectedText.Split('|'), alt => ex.Message.Contains(alt, StringComparison.Ordinal));
        return ex;
    }

    private static async Task<(Guid UserId, int[] Variants)> ArrangeAsync(LocalDbTestDatabase db, int variants)
    {
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
        return (user.Id, await StockTestData.AddVariantsAsync(ctx, variants, ct: Ct));
    }

    private static string InsertRequest(
        int variant, string status = "CREATED", string quantity = "10", string reserved = "0", string shipped = "0", string cancelled = "0", Guid? preparedBy = null, Guid? cancelUser = null, string trigger = "SALE")
    {
        var open = status is "COMPLETED" or "CANCELLED" ? 0 : 1;
        var at = preparedBy is null ? "NULL" : Later; // not Now: two SYSDATETIMEOFFSET() calls in one INSERT can differ by microseconds
        var by = preparedBy is null ? "NULL" : $"'{preparedBy}'";
        var cancel = status == "CANCELLED" ? $"{Later}, {(cancelUser is null ? "NULL" : $"'{cancelUser}'")}, N'gerek kalmadi'" : "NULL, NULL, NULL";
        return "INSERT INTO dbo.ReplenishmentRequests (VariantId, Status, IsOpen, InitialQuantity, Quantity, TriggerType, TriggerReferenceId, ShelfQuantityAtTrigger, ShelfMinimumAtTrigger, CancelledAt, CancelledByUserId, CancelReason, CreatedAt, ReservedQuantity, ShippedQuantity, CancelledQuantity, PreparedAt, PreparedByUserId) " +
               $"VALUES ({variant}, '{status}', {open}, {quantity}, {quantity}, '{trigger}', 1, 2, 5, {cancel}, {Now}, {reserved}, {shipped}, {cancelled}, {at}, {by})";
    }

    private static string InsertShipment(long request, int variant, Guid user, string quantity = "4") =>
        "INSERT INTO dbo.ReplenishmentShipments (ReplenishmentRequestId, VariantId, Quantity, Status, ShippedAt, ShippedByUserId) " +
        $"VALUES ({request}, {variant}, {quantity}, 'IN_TRANSIT', {Now}, '{user}')";

    private static string InsertEvent(long request, string type, string oldQ = "NULL", string newQ = "NULL", string reason = "NULL", string shipment = "NULL") =>
        "INSERT INTO dbo.ReplenishmentEvents (ReplenishmentRequestId, EventType, OldQuantity, NewQuantity, ActorUserId, OccurredAt, Reason, ShipmentId) " +
        $"VALUES ({request}, '{type}', {oldQ}, {newQ}, NULL, {Now}, {reason}, {shipment})";

    private static string InsertMovement(Guid user, int variant, string type, int from, int to, string refType = "REPLENISHMENT_SHIPMENT", string refId = "1", string reversal = "NULL") =>
        "INSERT INTO dbo.StockMovements (MovementType, VariantId, FromLocationId, ToLocationId, Quantity, ReversalOfMovementId, CreatedByUserId, OccurredAt, ReferenceId, ReferenceLineId, ReferenceType) " +
        $"VALUES ('{type}', {variant}, {from}, {to}, 4, {reversal}, '{user}', {Now}, {refId}, NULL, '{refType}')";

    private static string Receive(string received, string discrepancy, string status, Guid user, string at = Later) =>
        $"UPDATE dbo.ReplenishmentShipments SET Status = '{status}', ReceivedQuantity = {received}, DiscrepancyQuantity = {discrepancy}, ReceivedAt = {at}, ReceivedByUserId = '{user}'";

    private static string Resolve(string resolution, string reason, Guid user, string at = "DATEADD(SECOND, 10, SYSDATETIMEOFFSET()) AT TIME ZONE 'UTC'") =>
        $"UPDATE dbo.ReplenishmentShipments SET Status = 'RESOLVED', Resolution = {resolution}, ResolutionReason = {reason}, ResolvedAt = {at}, ResolvedByUserId = '{user}'";

    private static async Task<(long Request, long Shipment)> ArrangeShipmentAsync(string cs, int variant, Guid user, string quantity = "4")
    {
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(variant, "PARTIALLY_SHIPPED", shipped: quantity, preparedBy: user), Ct);
        var request = await StockDbChecks.ScalarAsync<long>(cs, $"SELECT ReplenishmentRequestId FROM dbo.ReplenishmentRequests WHERE VariantId = {variant}", Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertShipment(request, variant, user, quantity), Ct);
        return (request, await StockDbChecks.ScalarAsync<long>(cs, $"SELECT ReplenishmentShipmentId FROM dbo.ReplenishmentShipments WHERE VariantId = {variant}", Ct));
    }

    [Fact]
    public async Task Request_cancelled_quantity_checks_accept_every_legal_shape_and_reject_the_illegal_ones()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v) = await ArrangeAsync(db, 3);
        const string quantities = "CK_ReplenishmentRequests_Status_Quantities";
        const string range = "CK_ReplenishmentRequests_Reserved_Shipped_Range";
        var bad = v[2]; // no open request, so the unique index never fires before the CHECKs

        // Legal: cancel-remainder leaves SHIPPED (a shipment is in transit), COMPLETED (received) or CANCELLED (nothing shipped, whole quantity cancelled); an S2 SHIPPED row stays legal.
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[0], "SHIPPED", shipped: "6", cancelled: "4", preparedBy: user), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[1], "SHIPPED", shipped: "10", preparedBy: user), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(bad, "COMPLETED", shipped: "6", cancelled: "4", preparedBy: user), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(bad, "COMPLETED", shipped: "10", preparedBy: user), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(bad, "CANCELLED", cancelled: "10", cancelUser: user), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(bad, "CANCELLED", cancelUser: user), Ct); // S1 cancel: no cancelled quantity

        await Rejected(cs, InsertRequest(bad, "CREATED", cancelled: "1"), 547, quantities);
        await Rejected(cs, InsertRequest(bad, "PREPARING", reserved: "1", cancelled: "1", preparedBy: user), 547, quantities);
        await Rejected(cs, InsertRequest(bad, "ON_HOLD", cancelled: "1", preparedBy: user), 547, quantities);
        await Rejected(cs, InsertRequest(bad, "PARTIALLY_SHIPPED", shipped: "4", cancelled: "2", preparedBy: user), 547, quantities);
        await Rejected(cs, InsertRequest(bad, "SHIPPED", shipped: "6", cancelled: "3", preparedBy: user), 547, quantities); // 9 <> 10
        await Rejected(cs, InsertRequest(bad, "SHIPPED", cancelled: "10", preparedBy: user), 547, quantities); // nothing shipped: that is CANCELLED
        await Rejected(cs, InsertRequest(bad, "COMPLETED", shipped: "6", cancelled: "3", preparedBy: user), 547, quantities);
        await Rejected(cs, InsertRequest(bad, "COMPLETED", cancelled: "10", preparedBy: user), 547, quantities);
        await Rejected(cs, InsertRequest(bad, "COMPLETED", shipped: "6", cancelled: "4", reserved: "1", preparedBy: user), 547, range + "|" + quantities);
        await Rejected(cs, InsertRequest(bad, "CANCELLED", shipped: "4", cancelled: "6", cancelUser: user), 547, quantities); // shipped goods cannot be cancelled away

        await Rejected(cs, InsertRequest(bad, "PARTIALLY_SHIPPED", reserved: "2", shipped: "4", cancelled: "5", preparedBy: user), 547, range); // 11 > 10
        await Rejected(cs, InsertRequest(bad, "SHIPPED", shipped: "11", cancelled: "-1", preparedBy: user), 547, range);
        await Rejected(cs, InsertRequest(bad, "CANCELLED", cancelled: "10.001", cancelUser: user), 547, range);

        // S3 trigger types are accepted, unknown ones are not.
        foreach (var trigger in new[] { "RECEIPT", "REMAINDER_CANCEL", "DISCREPANCY_RESOLUTION" })
        {
            await StockDbChecks.ExecuteAsync(cs, InsertRequest(bad, "CANCELLED", cancelUser: user, trigger: trigger), Ct);
        }

        await Rejected(cs, InsertRequest(bad, "CANCELLED", cancelUser: user, trigger: "MANUAL"), 547, "CK_ReplenishmentRequests_TriggerType");
        Assert.Equal(0m, await StockDbChecks.ScalarAsync<decimal>(cs, "SELECT SUM(CancelledQuantity) FROM dbo.ReplenishmentRequests WHERE VariantId = " + v[1], Ct));
    }

    [Fact]
    public async Task S3_events_have_their_own_shapes_reason_and_shipment_rules()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v) = await ArrangeAsync(db, 1);
        var (request, shipment) = await ArrangeShipmentAsync(cs, v[0], user);
        var s = shipment.ToString(System.Globalization.CultureInfo.InvariantCulture);

        await StockDbChecks.ExecuteAsync(cs, InsertEvent(request, "COMPLETED"), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertEvent(request, "COMPLETED", shipment: s), Ct); // the receipt that closed the request
        await StockDbChecks.ExecuteAsync(cs, InsertEvent(request, "REMAINDER_CANCELLED", newQ: "6", reason: "N'tedarik yok'"), Ct);

        await Rejected(cs, InsertEvent(request, "REMAINDER_CANCELLED", newQ: "6"), 547, "CK_ReplenishmentEvents_Reason");
        await Rejected(cs, InsertEvent(request, "REMAINDER_CANCELLED", newQ: "6", reason: "N''"), 547, "CK_ReplenishmentEvents_Reason");
        await Rejected(cs, InsertEvent(request, "REMAINDER_CANCELLED", reason: "N'x'"), 547, "CK_ReplenishmentEvents_Shape"); // the cancelled quantity is mandatory
        await Rejected(cs, InsertEvent(request, "REMAINDER_CANCELLED", newQ: "0", reason: "N'x'"), 547, "CK_ReplenishmentEvents_Quantities_Range");
        await Rejected(cs, InsertEvent(request, "REMAINDER_CANCELLED", newQ: "6", reason: "N'x'", shipment: s), 547, "CK_ReplenishmentEvents_ShipmentId");
        await Rejected(cs, InsertEvent(request, "COMPLETED", reason: "N'x'"), 547, "CK_ReplenishmentEvents_Reason");
        await Rejected(cs, InsertEvent(request, "COMPLETED", shipment: "9999"), 547, "FK_ReplenishmentEvents_ReplenishmentShipments_ShipmentId");
        await Rejected(cs, InsertEvent(request, "CREATED", newQ: "5", reason: "N'x'"), 547, "CK_ReplenishmentEvents_Reason");
        await Rejected(cs, InsertEvent(request, "RECEIVED"), 547, "CK_ReplenishmentEvents_EventType|CK_ReplenishmentEvents_Shape");
    }

    [Fact]
    public async Task Shipment_receipt_and_resolution_shapes_hold_and_the_trigger_only_lets_a_row_move_forward()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v) = await ArrangeAsync(db, 3);
        const string receipt = "CK_ReplenishmentShipments_Receipt_Shape";
        const string resolution = "CK_ReplenishmentShipments_Resolution_Shape";

        // ---- full receipt ----
        await ArrangeShipmentAsync(cs, v[0], user);
        await Rejected(cs, Receive("3", "0", "RECEIVED", user), 547, receipt); // received <> quantity
        await Rejected(cs, Receive("4", "1", "RECEIVED", user), 547, receipt); // discrepancy on a full receipt
        await Rejected(cs, Receive("4", "0", "DISCREPANCY", user), 547, receipt); // a discrepancy needs received < quantity
        await Rejected(cs, Receive("4", "NULL", "RECEIVED", user), 547, receipt);
        await Rejected(cs, Receive("2", "1", "DISCREPANCY", user), 547, receipt); // 4 - 2 <> 1
        await Rejected(cs, Receive("-1", "5", "DISCREPANCY", user), 547, receipt);
        await Rejected(cs, Receive("4", "0", "RECEIVED", user, at: "DATEADD(DAY, -1, SYSDATETIMEOFFSET()) AT TIME ZONE 'UTC'"), 547, receipt); // before shipping
        await Rejected(cs, Receive("4", "0", "RECEIVED", user, at: "SYSDATETIMEOFFSET() AT TIME ZONE 'Turkey Standard Time'"), 547, "CK_ReplenishmentShipments_ReceivedAt_Utc|CK_ReplenishmentShipments_Receipt_Shape");
        await Rejected(cs, Receive("4", "0", "RECEIVED", Guid.NewGuid()), 547, "FK_ReplenishmentShipments_Users_ReceivedByUserId");
        await Rejected(cs, "UPDATE dbo.ReplenishmentShipments SET ReceivedQuantity = 4", 547, receipt); // columns without a status move
        await Rejected(cs, "UPDATE dbo.ReplenishmentShipments SET Status = 'RESOLVED'", 547, receipt + "|" + resolution);
        await StockDbChecks.ExecuteAsync(cs, Receive("4", "0", "RECEIVED", user), Ct);
        // The trigger: RECEIVED is final. A same-status update and any receipt-column change are refused; checks hold for them, so only the trigger can fire.
        await Rejected(cs, "UPDATE dbo.ReplenishmentShipments SET Status = 'RECEIVED'", 50908, "forward only");
        await Rejected(cs, "UPDATE dbo.ReplenishmentShipments SET ReceivedAt = DATEADD(SECOND, 1, ReceivedAt)", 50906, "immutable");
        await Rejected(cs, "UPDATE dbo.ReplenishmentShipments SET Quantity = 5, ReceivedQuantity = 5", 50906, "immutable");
        await Rejected(cs, "UPDATE dbo.ReplenishmentShipments SET VariantId = " + v[1], 50906, "immutable|FK_");
        await Rejected(cs, "DELETE FROM dbo.ReplenishmentShipments", 50906, "never deleted");

        // ---- short receipt (0 allowed) and resolution ----
        await ArrangeShipmentAsync(cs, v[1], user, "10");
        var short1 = $"WHERE VariantId = {v[1]}";
        await StockDbChecks.ExecuteAsync(cs, Receive("0", "10", "DISCREPANCY", user) + " " + short1, Ct);
        await Rejected(cs, "UPDATE dbo.ReplenishmentShipments SET Resolution = 'WRITE_OFF' " + short1, 547, resolution); // resolution data without RESOLVED
        await Rejected(cs, "UPDATE dbo.ReplenishmentShipments SET Status = 'DISCREPANCY' " + short1, 50908, "forward only"); // same status
        await Rejected(cs, Resolve("'DONATE'", "N'x'", user) + " " + short1, 547, resolution);
        await Rejected(cs, Resolve("'WRITE_OFF'", "NULL", user) + " " + short1, 547, resolution);
        await Rejected(cs, Resolve("'WRITE_OFF'", "N''", user) + " " + short1, 547, resolution);
        await Rejected(cs, Resolve("'WRITE_OFF'", "N'x'", user, at: "DATEADD(DAY, -1, SYSDATETIMEOFFSET()) AT TIME ZONE 'UTC'") + " " + short1, 547, resolution);
        await Rejected(cs, Resolve("'WRITE_OFF'", "N'x'", Guid.NewGuid()) + " " + short1, 547, "FK_ReplenishmentShipments_Users_ResolvedByUserId");
        await Rejected(cs, Resolve("'WRITE_OFF'", "N'x'", user, at: "SYSDATETIMEOFFSET() AT TIME ZONE 'Turkey Standard Time'") + " " + short1, 547, "CK_ReplenishmentShipments_ResolvedAt_Utc|CK_ReplenishmentShipments_Resolution_Shape");
        await Rejected(cs, Resolve("'WRITE_OFF'", "N'x'", user) + ", ReceivedQuantity = 1, DiscrepancyQuantity = 9 " + short1, 50906, "immutable"); // receipt columns frozen once received
        await StockDbChecks.ExecuteAsync(cs, Resolve("'RETURN_TO_WAREHOUSE'", "N'raf bozuk'", user) + " " + short1, Ct);
        // RESOLVED is final: cannot be reopened or re-resolved (checks pass for these, only the trigger fires).
        await Rejected(cs, "UPDATE dbo.ReplenishmentShipments SET Status = 'DISCREPANCY', Resolution = NULL, ResolutionReason = NULL, ResolvedAt = NULL, ResolvedByUserId = NULL " + short1, 50908, "forward only");
        await Rejected(cs, "UPDATE dbo.ReplenishmentShipments SET Resolution = 'WRITE_OFF' " + short1, 50908, "forward only");

        // ---- a row that is still in transit cannot jump to RESOLVED, and IN_TRANSIT updates that change nothing are refused ----
        await ArrangeShipmentAsync(cs, v[2], user);
        await Rejected(cs, Resolve("'WRITE_OFF'", "N'x'", user) + $" WHERE VariantId = {v[2]}", 547, receipt);
        await Rejected(cs, $"UPDATE dbo.ReplenishmentShipments SET Status = 'IN_TRANSIT' WHERE VariantId = {v[2]}", 50908, "forward only");
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, $"SELECT COUNT(*) FROM dbo.ReplenishmentShipments WHERE VariantId = {v[1]} AND Status = 'RESOLVED' AND Resolution = 'RETURN_TO_WAREHOUSE'", Ct));
    }

    [Fact]
    public async Task Receipt_return_and_loss_movements_have_shapes_and_one_movement_per_shipment_and_type()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v) = await ArrangeAsync(db, 2);
        const string leg = "CK_StockMovements_TransferLeg_Shape";
        const string index = "UX_StockMovements_ReplenishmentShipment";

        await StockDbChecks.ExecuteAsync(cs, InsertMovement(user, v[0], "TRANSFER_DISPATCH", 2, 3), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertMovement(user, v[0], "TRANSFER_RECEIPT", 3, 1), Ct); // same shipment, other type: fine
        await StockDbChecks.ExecuteAsync(cs, InsertMovement(user, v[0], "TRANSFER_RETURN", 3, 2), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertMovement(user, v[0], "TRANSFER_LOSS", 3, 7), Ct);
        foreach (var (type, from, to) in new[] { ("TRANSFER_DISPATCH", 2, 3), ("TRANSFER_RECEIPT", 3, 1), ("TRANSFER_RETURN", 3, 2), ("TRANSFER_LOSS", 3, 7) })
        {
            await Rejected(cs, InsertMovement(user, v[1], type, from, to), 2601, index); // a second movement of a type for one shipment, even for another variant
        }

        await StockDbChecks.ExecuteAsync(cs, InsertMovement(user, v[0], "TRANSFER_RECEIPT", 3, 1, refId: "2"), Ct); // another shipment
        await Rejected(cs, InsertMovement(user, v[0], "TRANSFER_RECEIPT", 2, 1, refId: "3"), 547, leg);
        await Rejected(cs, InsertMovement(user, v[0], "TRANSFER_RECEIPT", 3, 2, refId: "3"), 547, leg);
        await Rejected(cs, InsertMovement(user, v[0], "TRANSFER_RETURN", 3, 1, refId: "3"), 547, leg);
        await Rejected(cs, InsertMovement(user, v[0], "TRANSFER_RETURN", 1, 2, refId: "3"), 547, leg);
        await Rejected(cs, InsertMovement(user, v[0], "TRANSFER_LOSS", 3, 1, refId: "3"), 547, leg);
        await Rejected(cs, InsertMovement(user, v[0], "TRANSFER_LOSS", 3, 6, refId: "3"), 547, leg); // CUSTOMER is not LOSS
        await Rejected(cs, InsertMovement(user, v[0], "TRANSFER_RECEIPT", 3, 1, refType: "SALE", refId: "3"), 547, leg);
        await Rejected(cs, InsertMovement(user, v[0], "TRANSFER_LOSS", 3, 7, refId: "3", reversal: "(SELECT MIN(MovementId) FROM dbo.StockMovements)"), 547, leg);
        await Rejected(cs, InsertMovement(user, v[0], "TRANSFER_RECEIPT", 3, 1, refId: "0"), 547, "CK_StockMovements_ReferenceId_Positive");
        await Rejected(cs, InsertMovement(user, v[0], "SALE", 1, 6, refId: "3"), 547, "CK_StockMovements_TransferDispatch_Shape|CK_StockMovements_Sale_Shape"); // the reference belongs to transfer types only

        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UX_StockMovements_TransferDispatch'", Ct)); // replaced by the per-type index
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs,
            "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UX_StockMovements_ReplenishmentShipment' AND is_unique = 1 AND filter_definition = N'([ReferenceType]=''REPLENISHMENT_SHIPMENT'')'", Ct));
    }

    [Fact]
    public async Task The_transit_and_shipped_integrity_queries_find_every_difference()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v) = await ArrangeAsync(db, 3);
        await using var ctx = db.CreateContext();

        Assert.Empty(await StockIntegrityChecks.FindTransitMismatchesAsync(ctx, Ct));
        Assert.Empty(await StockIntegrityChecks.FindShippedMismatchesAsync(ctx, Ct));

        // v0: 4 in transit but TRANSIT knows nothing: transit mismatch. The request says shipped 4: consistent with its shipment.
        var (r0, s0) = await ArrangeShipmentAsync(cs, v[0], user);
        Assert.Equal(new TransitMismatch(v[0], 4m, 0m), Assert.Single(await StockIntegrityChecks.FindTransitMismatchesAsync(ctx, Ct)));
        Assert.Empty(await StockIntegrityChecks.FindShippedMismatchesAsync(ctx, Ct));
        Assert.Contains(StartupIntegrityCheck.TransitMismatch, (await StartupIntegrityCheck.RunAsync(ctx, Ct)).Select(f => f.Code));

        await StockDbChecks.ExecuteAsync(cs, $"UPDATE dbo.StockBalances SET OnHand = 4 WHERE VariantId = {v[0]} AND LocationId = 3", Ct);
        Assert.Empty(await StockIntegrityChecks.FindTransitMismatchesAsync(ctx, Ct));
        Assert.DoesNotContain(StartupIntegrityCheck.TransitMismatch, (await StartupIntegrityCheck.RunAsync(ctx, Ct)).Select(f => f.Code));

        // Short receipt: 1 arrives, 3 stay in transit as an open discrepancy (still counted); the 1 left TRANSIT.
        await StockDbChecks.ExecuteAsync(cs, Receive("1", "3", "DISCREPANCY", user), Ct);
        Assert.Equal(new TransitMismatch(v[0], 3m, 4m), Assert.Single(await StockIntegrityChecks.FindTransitMismatchesAsync(ctx, Ct)));
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE dbo.StockBalances SET OnHand = 3 WHERE VariantId = {v[0]} AND LocationId = 3", Ct);
        Assert.Empty(await StockIntegrityChecks.FindTransitMismatchesAsync(ctx, Ct));

        // Resolved: nothing in transit any more.
        await StockDbChecks.ExecuteAsync(cs, Resolve("'WRITE_OFF'", "N'kayip'", user), Ct);
        Assert.Equal(new TransitMismatch(v[0], 0m, 3m), Assert.Single(await StockIntegrityChecks.FindTransitMismatchesAsync(ctx, Ct)));
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE dbo.StockBalances SET OnHand = 0 WHERE VariantId = {v[0]} AND LocationId = 3", Ct);
        Assert.Empty(await StockIntegrityChecks.FindTransitMismatchesAsync(ctx, Ct));

        // TRANSIT stock without any shipment (leak) and a second in-transit shipment of another variant do not hide each other.
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE dbo.StockBalances SET OnHand = 2 WHERE VariantId = {v[1]} AND LocationId = 3", Ct);
        await ArrangeShipmentAsync(cs, v[2], user, "5");
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE dbo.StockBalances SET OnHand = 5 WHERE VariantId = {v[2]} AND LocationId = 3", Ct);
        Assert.Equal(new TransitMismatch(v[1], 0m, 2m), Assert.Single(await StockIntegrityChecks.FindTransitMismatchesAsync(ctx, Ct)));

        // Shipped: a request that claims more (or less) than its shipments, open or closed, is found.
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE dbo.ReplenishmentRequests SET ShippedQuantity = 5, Status = 'PARTIALLY_SHIPPED' WHERE ReplenishmentRequestId = {r0}", Ct);
        Assert.Equal(new ShippedMismatch(r0, 5m, 4m), Assert.Single(await StockIntegrityChecks.FindShippedMismatchesAsync(ctx, Ct)));
        Assert.Contains(StartupIntegrityCheck.ShippedQuantityMismatch, (await StartupIntegrityCheck.RunAsync(ctx, Ct)).Select(f => f.Code));
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[1], "COMPLETED", shipped: "10", preparedBy: user), Ct); // closed, shipped 10, no shipment rows
        Assert.Equal(new[] { r0, await StockDbChecks.ScalarAsync<long>(cs, "SELECT ReplenishmentRequestId FROM dbo.ReplenishmentRequests WHERE Status = 'COMPLETED'", Ct) },
            (await StockIntegrityChecks.FindShippedMismatchesAsync(ctx, Ct)).Select(m => m.RequestId).Order().ToArray());
        Assert.NotEqual(0L, s0);
    }

    [Fact]
    public async Task Requests_and_shipments_round_trip_through_the_mapping_and_the_write_guard_allows_only_forward_columns()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (user, v) = await ArrangeAsync(db, 1);
        var request = new ReplenishmentRequest
        {
            VariantId = v[0], Status = ReplenishmentStatus.Created, IsOpen = true, InitialQuantity = Quantity.From(10m), Quantity = Quantity.From(10m),
            TriggerType = ReplenishmentTriggerType.Sale, TriggerReferenceId = 3, ShelfQuantityAtTrigger = Quantity.From(1m), ShelfMinimumAtTrigger = Quantity.From(4m), CreatedAt = DateTimeOffset.UtcNow,
        };
        await using (var ctx = db.CreateContext())
        {
            ctx.ReplenishmentRequests.Add(request);
            await ctx.SaveChangesAsync(Ct);
            Assert.Equal(0m, await StockDbChecks.ScalarAsync<decimal>(db.ConnectionString, "SELECT CancelledQuantity FROM dbo.ReplenishmentRequests", Ct)); // shadow default
        }

        long shipmentId;
        await using (var ctx = db.CreateContext())
        {
            var loaded = await ctx.ReplenishmentRequests.SingleAsync(Ct);
            loaded.Status = ReplenishmentStatus.PartiallyShipped;
            loaded.ShippedQuantity = Quantity.From(4m);
            loaded.PreparedAt = DateTimeOffset.UtcNow;
            loaded.PreparedByUserId = user;
            var shipment = new ReplenishmentShipment { ReplenishmentRequestId = loaded.Id, VariantId = v[0], Quantity = Quantity.From(4m), ShippedAt = DateTimeOffset.UtcNow, ShippedByUserId = user };
            ctx.ReplenishmentShipments.Add(shipment);
            await ctx.SaveChangesAsync(Ct);
            shipmentId = shipment.Id;
        }

        // Receive short through EF: only status and receipt columns change, so the guard lets it through and the trigger accepts the forward move.
        await using (var ctx = db.CreateContext())
        {
            var s = await ctx.ReplenishmentShipments.SingleAsync(Ct);
            s.Status = ReplenishmentShipment.StatusDiscrepancy;
            s.ReceivedQuantity = Quantity.From(1m);
            s.DiscrepancyQuantity = Quantity.From(3m);
            s.ReceivedAt = DateTimeOffset.UtcNow.AddSeconds(5);
            s.ReceivedByUserId = user;
            await ctx.SaveChangesAsync(Ct);
        }

        await using (var ctx = db.CreateContext())
        {
            var s = await ctx.ReplenishmentShipments.SingleAsync(Ct);
            Assert.Equal((shipmentId, 1m, 3m), (s.Id, s.ReceivedQuantity!.Value.Value, s.DiscrepancyQuantity!.Value.Value));
            Assert.Null(s.Resolution);
            s.Status = ReplenishmentShipment.StatusResolved;
            s.Resolution = ReplenishmentShipment.ResolutionWriteOff;
            s.ResolutionReason = "kayip";
            s.ResolvedAt = DateTimeOffset.UtcNow.AddSeconds(10);
            s.ResolvedByUserId = user;
            await ctx.SaveChangesAsync(Ct);
            var ex = await Record.ExceptionAsync(async () =>
            {
                s.ResolutionReason = "baska neden"; // RESOLVED is final: the checks hold, so only the database trigger refuses
                await ctx.SaveChangesAsync(Ct);
            });
            Assert.Equal(50908, Assert.IsType<SqlException>(Assert.IsAssignableFrom<DbUpdateException>(ex).InnerException).Number);
        }

        await using (var ctx = db.CreateContext())
        {
            (await ctx.ReplenishmentShipments.SingleAsync(Ct)).Quantity = Quantity.From(1m);
            await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
        }

        await using (var ctx = db.CreateContext())
        {
            (await ctx.ReplenishmentShipments.SingleAsync(Ct)).ShippedAt = DateTimeOffset.UtcNow;
            await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
        }

        await using (var ctx = db.CreateContext())
        {
            ctx.ReplenishmentShipments.Remove(await ctx.ReplenishmentShipments.SingleAsync(Ct));
            await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
        }

        // The request's cancelled quantity is a shadow property today (Domain gets the property later): readable and writable by name.
        await using (var ctx = db.CreateContext())
        {
            var loaded = await ctx.ReplenishmentRequests.SingleAsync(Ct);
            loaded.Status = ReplenishmentStatus.Shipped;
            ctx.Entry(loaded).Property("CancelledQuantity").CurrentValue = Quantity.From(6m);
            await ctx.SaveChangesAsync(Ct);
            Assert.Equal(6m, await StockDbChecks.ScalarAsync<decimal>(db.ConnectionString, "SELECT CancelledQuantity FROM dbo.ReplenishmentRequests", Ct));
        }
    }

    [Fact]
    public async Task S2_data_upgrades_untouched_down_keeps_it_and_is_refused_once_S3_data_exists()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v) = await ArrangeAsync(db, 2);

        // S2-shaped data created at the head schema (CancelledQuantity 0): a PARTIALLY_SHIPPED request with an in-transit shipment and its dispatch movement, and a CANCELLED request.
        var (request, shipment) = await ArrangeShipmentAsync(cs, v[0], user);
        await StockDbChecks.ExecuteAsync(cs, InsertMovement(user, v[0], "TRANSFER_DISPATCH", 2, 3, refId: shipment.ToString(System.Globalization.CultureInfo.InvariantCulture)), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[1], "CANCELLED", cancelUser: user), Ct);
        await using (var ctx = db.CreateContext())
        {
            await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct);
        }

        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ReplenishmentRequests') AND name = N'CancelledQuantity'", Ct));

        await using (var ctx = db.CreateContext())
        {
            await ctx.Database.MigrateAsync(Ct);
        }

        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ReplenishmentRequests WHERE CancelledQuantity = 0", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ReplenishmentShipments WHERE Status = 'IN_TRANSIT' AND ReceivedQuantity IS NULL AND Resolution IS NULL", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UX_StockMovements_ReplenishmentShipment'", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UX_StockMovements_TransferDispatch'", Ct));
        await using (var ctx = db.CreateContext())
        {
            Assert.Empty(await ctx.Database.GetPendingMigrationsAsync(Ct));
        }

        // S2 data only: Down works, keeps every S2 row, and restores the S2 append-only trigger and dispatch index.
        await using (var ctx = db.CreateContext())
        {
            await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct);
        }

        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ReplenishmentShipments", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.StockMovements WHERE MovementType = 'TRANSFER_DISPATCH'", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UX_StockMovements_TransferDispatch'", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UX_StockMovements_ReplenishmentShipment'", Ct));
        var s2 = await Assert.ThrowsAsync<SqlException>(() => StockDbChecks.ExecuteAsync(cs, "UPDATE dbo.ReplenishmentShipments SET Quantity = 1", Ct));
        Assert.Equal(50906, s2.Number);
        Assert.Contains("append-only", s2.Message, StringComparison.Ordinal);
        await using (var ctx = db.CreateContext())
        {
            await ctx.Database.MigrateAsync(Ct);
        }

        // S3 data present: Down is refused with 50909 and changes nothing.
        await StockDbChecks.ExecuteAsync(cs, Receive("4", "0", "RECEIVED", user), Ct);
        await using (var ctx = db.CreateContext())
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct));
            Assert.Equal(50909, ex.Number);
        }

        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ReplenishmentShipments WHERE Status = 'RECEIVED'", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ReplenishmentRequests') AND name = N'CancelledQuantity'", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UX_StockMovements_ReplenishmentShipment'", Ct));
        Assert.True(request >= 1);
    }
}

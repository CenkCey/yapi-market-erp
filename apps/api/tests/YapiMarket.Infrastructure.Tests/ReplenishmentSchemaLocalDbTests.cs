using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Replenishment schema (ADR-049 S1, migration AddReplenishmentRequests): EF round trip, CHECKs, the open-request filtered unique index, the append-only events and the guarded Down.</summary>
[Trait("Category", "LocalDb")]
public sealed class ReplenishmentSchemaLocalDbTests
{
    private const string PreviousMigrationId = "20261111000219_AddStockCounts";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<SqlException> Rejected(string cs, string sql, int number, string expectedText)
    {
        var ex = await Assert.ThrowsAsync<SqlException>(() => StockDbChecks.ExecuteAsync(cs, sql, Ct));
        Assert.Equal(number, ex.Number);
        Assert.Contains(expectedText, ex.Message, StringComparison.Ordinal);
        return ex;
    }

    private static async Task<(Guid UserId, int[] Variants)> ArrangeAsync(LocalDbTestDatabase db, int variants = 2)
    {
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
        return (user.Id, await StockTestData.AddVariantsAsync(ctx, variants, ct: Ct));
    }

    private const string Now = "SYSDATETIMEOFFSET() AT TIME ZONE 'UTC'";
    // A cancel time must not precede CreatedAt; two SYSDATETIMEOFFSET() calls in one INSERT can differ by microseconds.
    private const string Later = "DATEADD(SECOND, 1, SYSDATETIMEOFFSET()) AT TIME ZONE 'UTC'";

    private static string InsertRequest(
        int variant, string status = "CREATED", int? isOpen = null, string quantity = "10", string initial = "10", string trigger = "SALE", string reference = "1",
        string shelf = "2", string minimum = "5", string cancel = "NULL, NULL, NULL")
    {
        var open = isOpen ?? (status is "COMPLETED" or "CANCELLED" ? 0 : 1);
        return "INSERT INTO dbo.ReplenishmentRequests (VariantId, Status, IsOpen, InitialQuantity, Quantity, TriggerType, TriggerReferenceId, ShelfQuantityAtTrigger, ShelfMinimumAtTrigger, CancelledAt, CancelledByUserId, CancelReason, CreatedAt) " +
               $"VALUES ({variant}, '{status}', {open}, {initial}, {quantity}, '{trigger}', {reference}, {shelf}, {minimum}, {cancel}, {Now})";
    }

    private static string CancelData(Guid user) => $"{Later}, '{user}', N'gerek kalmadi'";

    private static string InsertEvent(long request, string type = "CREATED", string oldQ = "NULL", string newQ = "10", string actor = "NULL") =>
        "INSERT INTO dbo.ReplenishmentEvents (ReplenishmentRequestId, EventType, OldQuantity, NewQuantity, ActorUserId, OccurredAt) " +
        $"VALUES ({request}, '{type}', {oldQ}, {newQ}, {actor}, {Now})";

    [Fact]
    public async Task Request_and_events_round_trip_through_the_mapping_and_the_events_cannot_be_modified_through_EF()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (user, variants) = await ArrangeAsync(db, 1);
        var request = new ReplenishmentRequest
        {
            VariantId = variants[0], Status = ReplenishmentStatus.Created, IsOpen = true, InitialQuantity = Quantity.From(12.5m), Quantity = Quantity.From(12.5m),
            TriggerType = ReplenishmentTriggerType.CountApproval, TriggerReferenceId = 7, ShelfQuantityAtTrigger = Quantity.From(1m), ShelfMinimumAtTrigger = Quantity.From(3m),
            CreatedAt = DateTimeOffset.UtcNow,
        };

        await using (var ctx = db.CreateContext())
        {
            ctx.ReplenishmentRequests.Add(request);
            await ctx.SaveChangesAsync(Ct);
            Assert.True(request.Id >= 1 && request.RowVersion.Length == 8);
            ctx.ReplenishmentEvents.Add(new ReplenishmentEvent { ReplenishmentRequestId = request.Id, Type = ReplenishmentEventType.Created, NewQuantity = Quantity.From(12.5m), OccurredAt = DateTimeOffset.UtcNow });
            await ctx.SaveChangesAsync(Ct);
        }

        byte[] before;
        await using (var ctx = db.CreateContext())
        {
            var loaded = await ctx.ReplenishmentRequests.SingleAsync(Ct);
            before = loaded.RowVersion;
            Assert.Equal(ReplenishmentTriggerType.CountApproval, loaded.TriggerType);
            Assert.Equal(12.5m, loaded.Quantity.Value);
            loaded.Quantity = Quantity.From(20m);
            ctx.ReplenishmentEvents.Add(new ReplenishmentEvent
            {
                ReplenishmentRequestId = loaded.Id, Type = ReplenishmentEventType.QuantityChanged, OldQuantity = Quantity.From(12.5m), NewQuantity = Quantity.From(20m), ActorUserId = user, OccurredAt = DateTimeOffset.UtcNow,
            });
            await ctx.SaveChangesAsync(Ct);
        }

        await using (var ctx = db.CreateContext())
        {
            var loaded = await ctx.ReplenishmentRequests.AsNoTracking().SingleAsync(Ct);
            Assert.Equal(20m, loaded.Quantity.Value);
            Assert.Equal(12.5m, loaded.InitialQuantity.Value);
            Assert.NotEqual(before, loaded.RowVersion);
            var events = await ctx.ReplenishmentEvents.AsNoTracking().OrderBy(e => e.Id).ToListAsync(Ct);
            Assert.Equal([ReplenishmentEventType.Created, ReplenishmentEventType.QuantityChanged], events.Select(e => e.Type));
            Assert.Null(events[0].OldQuantity);
            Assert.Null(events[0].ActorUserId);
            Assert.Equal(12.5m, events[1].OldQuantity!.Value.Value);
        }

        await using (var ctx = db.CreateContext())
        {
            var evt = await ctx.ReplenishmentEvents.FirstAsync(Ct);
            evt.NewQuantity = Quantity.From(1m);
            await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
        }

        await using (var ctx = db.CreateContext())
        {
            ctx.ReplenishmentEvents.Remove(await ctx.ReplenishmentEvents.FirstAsync(Ct));
            await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
        }
    }

    [Fact]
    public async Task A_stale_rowversion_update_is_a_concurrency_conflict()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (_, variants) = await ArrangeAsync(db, 1);
        await StockDbChecks.ExecuteAsync(db.ConnectionString, InsertRequest(variants[0]), Ct);

        await using var a = db.CreateContext();
        await using var b = db.CreateContext();
        var first = await a.ReplenishmentRequests.SingleAsync(Ct);
        var second = await b.ReplenishmentRequests.SingleAsync(Ct);
        first.Quantity = Quantity.From(11m);
        await a.SaveChangesAsync(Ct);
        second.Quantity = Quantity.From(12m);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => b.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Request_checks_open_flag_unique_index_and_foreign_keys_reject_bad_rows()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, variants) = await ArrangeAsync(db);
        var (v1, v2) = (variants[0], variants[1]);

        await Rejected(cs, InsertRequest(v1, "DONE"), 547, "CK_ReplenishmentRequests_" /* Status or IsOpen_Matches_Status: both fail */);
        await Rejected(cs, InsertRequest(v1, trigger: "MANUAL"), 547, "CK_ReplenishmentRequests_TriggerType");
        await Rejected(cs, InsertRequest(v1, quantity: "0"), 547, "CK_ReplenishmentRequests_Quantity_Range");
        await Rejected(cs, InsertRequest(v1, quantity: "1000000000"), 547, "CK_ReplenishmentRequests_Quantity_Range");
        await Rejected(cs, InsertRequest(v1, initial: "-1"), 547, "CK_ReplenishmentRequests_InitialQuantity_Range");
        await Rejected(cs, InsertRequest(v1, shelf: "-1"), 547, "CK_ReplenishmentRequests_ShelfAtTrigger_NonNegative");
        await Rejected(cs, InsertRequest(v1, minimum: "-0.001"), 547, "CK_ReplenishmentRequests_ShelfAtTrigger_NonNegative");
        await Rejected(cs, InsertRequest(v1, reference: "0"), 547, "CK_ReplenishmentRequests_TriggerReferenceId_Positive");
        // IsOpen tied to Status, both directions, for every state.
        foreach (var status in new[] { "CREATED", "PREPARING", "ON_HOLD", "PARTIALLY_SHIPPED", "SHIPPED" })
        {
            await Rejected(cs, InsertRequest(v1, status, isOpen: 0), 547, "CK_ReplenishmentRequests_" /* S2 per-state CHECKs may fire first for the S2 states */);
        }

        await Rejected(cs, InsertRequest(v1, "COMPLETED", isOpen: 1), 547, "CK_ReplenishmentRequests_" /* COMPLETED also needs shipped quantities (S3): either CHECK may fire first */);
        await Rejected(cs, InsertRequest(v1, "CANCELLED", isOpen: 1, cancel: CancelData(user)), 547, "CK_ReplenishmentRequests_IsOpen_Matches_Status");
        // Cancel audit.
        await Rejected(cs, InsertRequest(v1, "CANCELLED"), 547, "CK_ReplenishmentRequests_Status_Audit_Consistent"); // no time, no reason
        await Rejected(cs, InsertRequest(v1, "CANCELLED", cancel: $"{Later}, NULL, N''"), 547, "CK_ReplenishmentRequests_Status_Audit_Consistent"); // empty reason
        await Rejected(cs, InsertRequest(v1, cancel: CancelData(user)), 547, "CK_ReplenishmentRequests_Status_Audit_Consistent"); // CREATED with cancel data
        await Rejected(cs, InsertRequest(v1, "CANCELLED", cancel: $"DATEADD(DAY, -1, {Now}), '{user}', N'x'"), 547, "CK_ReplenishmentRequests_Status_Audit_Consistent"); // cancelled before creation
        await Rejected(cs, InsertRequest(999999), 547, "FK_ReplenishmentRequests_ProductVariants_VariantId");
        await Rejected(cs, InsertRequest(v1, "CANCELLED", cancel: $"{Later}, '{Guid.NewGuid()}', N'x'"), 547, "FK_ReplenishmentRequests_Users_CancelledByUserId");

        // One open request per variant; closed ones may repeat; another variant is independent.
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v1), Ct);
        await Rejected(cs, InsertRequest(v1), 2601, "UX_ReplenishmentRequests_Open_Variant");
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v2), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v1, "CANCELLED", cancel: CancelData(user)), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v1, "CANCELLED", cancel: $"{Later}, NULL, N'sistem'"), Ct); // system cancel (no actor) is allowed
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v1, "CANCELLED", cancel: CancelData(user)), Ct); // closed requests repeat (COMPLETED rows need shipped quantities since S3: see the shipment schema tests)
        // Closing frees the slot: cancel the open one, then a new one fits (the D2 "request recreated after cancel" case).
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE dbo.ReplenishmentRequests SET Status = 'CANCELLED', IsOpen = 0, CancelledAt = {Now}, CancelledByUserId = '{user}', CancelReason = N'x' WHERE VariantId = {v1} AND IsOpen = 1", Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v1), Ct);
        // Status and IsOpen cannot drift apart by UPDATE either.
        await Rejected(cs, $"UPDATE dbo.ReplenishmentRequests SET IsOpen = 0 WHERE VariantId = {v2}", 547, "CK_ReplenishmentRequests_IsOpen_Matches_Status");
    }

    [Fact]
    public async Task Event_checks_and_foreign_keys_reject_bad_rows_and_the_table_is_append_only()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, variants) = await ArrangeAsync(db, 1);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(variants[0]), Ct);
        var request = await StockDbChecks.ScalarAsync<long>(cs, "SELECT ReplenishmentRequestId FROM dbo.ReplenishmentRequests", Ct);

        await Rejected(cs, InsertEvent(request, "EDITED"), 547, "CK_ReplenishmentEvents_EventType");
        await Rejected(cs, InsertEvent(request, newQ: "NULL"), 547, "CK_ReplenishmentEvents_Shape"); // CREATED needs the new quantity
        await Rejected(cs, InsertEvent(request, oldQ: "5"), 547, "CK_ReplenishmentEvents_Shape"); // CREATED has no old quantity
        await Rejected(cs, InsertEvent(request, "QUANTITY_CHANGED", oldQ: "NULL", newQ: "5"), 547, "CK_ReplenishmentEvents_Shape");
        await Rejected(cs, InsertEvent(request, "QUANTITY_CHANGED", oldQ: "5", newQ: "5"), 547, "CK_ReplenishmentEvents_Shape"); // no-op edit writes no event
        await Rejected(cs, InsertEvent(request, "CANCELLED", newQ: "5"), 547, "CK_ReplenishmentEvents_Shape");
        await Rejected(cs, InsertEvent(request, newQ: "0"), 547, "CK_ReplenishmentEvents_Quantities_Range");
        await Rejected(cs, InsertEvent(request, "QUANTITY_CHANGED", oldQ: "5", newQ: "1000000000"), 547, "CK_ReplenishmentEvents_Quantities_Range");
        await Rejected(cs, InsertEvent(request + 100), 547, "FK_ReplenishmentEvents_ReplenishmentRequests_ReplenishmentRequestId");
        await Rejected(cs, InsertEvent(request, actor: $"'{Guid.NewGuid()}'"), 547, "FK_ReplenishmentEvents_Users_ActorUserId");

        await StockDbChecks.ExecuteAsync(cs, InsertEvent(request), Ct); // system actor
        await StockDbChecks.ExecuteAsync(cs, InsertEvent(request, "QUANTITY_CHANGED", "10", "15", $"'{user}'"), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertEvent(request, "CANCELLED", "NULL", "NULL", $"'{user}'"), Ct);

        await Rejected(cs, "UPDATE dbo.ReplenishmentEvents SET OccurredAt = SYSDATETIMEOFFSET() AT TIME ZONE 'UTC'", 50905, "append-only");
        await Rejected(cs, "UPDATE dbo.ReplenishmentEvents SET ActorUserId = NULL WHERE 1 = 0 OR ReplenishmentEventId > 0", 50905, "append-only");
        await Rejected(cs, "DELETE FROM dbo.ReplenishmentEvents", 50905, "append-only");
        Assert.Equal(3, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ReplenishmentEvents", Ct));
        // Requests with events cannot be deleted (Restrict).
        await Rejected(cs, "DELETE FROM dbo.ReplenishmentRequests", 547, "FK_ReplenishmentEvents_ReplenishmentRequests_ReplenishmentRequestId");
    }

    [Fact]
    public async Task Down_is_refused_while_requests_exist_and_otherwise_removes_the_objects_and_up_restores_them()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (_, variants) = await ArrangeAsync(db, 1);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(variants[0]), Ct);

        await using (var ctx = db.CreateContext())
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct));
            Assert.Equal(50904, ex.Number);
        }

        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ReplenishmentRequests", Ct)); // untouched

        await StockDbChecks.ExecuteAsync(cs, "DELETE FROM dbo.ReplenishmentRequests", Ct);
        await using (var ctx = db.CreateContext())
        {
            await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct);
        }

        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE name IN (N'ReplenishmentRequests', N'ReplenishmentEvents')", Ct));
        await using (var ctx = db.CreateContext())
        {
            await ctx.Database.MigrateAsync(Ct);
        }

        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE name IN (N'ReplenishmentRequests', N'ReplenishmentEvents')", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.triggers WHERE name = N'TR_ReplenishmentEvents_AppendOnly' AND is_disabled = 0", Ct));
    }
}

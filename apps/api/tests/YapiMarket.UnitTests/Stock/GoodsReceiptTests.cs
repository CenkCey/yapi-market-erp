using YapiMarket.Application.Auth;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.UnitTests.Stock;

/// <summary>ADR-050 slice S4: the goods receipt state rules, request validation, request hash, permission and the lock flow of <see cref="GoodsReceiptHandlers"/> (fakes, no database).</summary>
public class GoodsReceiptTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid User = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Quantity Q(decimal v) => Quantity.From(v);

    // ---------- rules ----------

    [Theory]
    [InlineData(PurchaseOrderStatus.Submitted, true)]
    [InlineData(PurchaseOrderStatus.PartiallyReceived, true)]
    [InlineData(PurchaseOrderStatus.Completed, false)]
    [InlineData(PurchaseOrderStatus.ClosedShort, false)]
    [InlineData(PurchaseOrderStatus.Cancelled, false)]
    public void Only_open_orders_take_a_receipt(PurchaseOrderStatus status, bool allowed)
    {
        var result = PurchaseOrderRules.RequireReceivable(status);

        Assert.Equal(allowed, result.IsSuccess);
        if (!allowed) Assert.Equal(StockErrorCodes.InvalidStateTransition, result.Error.Code);
    }

    [Theory]
    [InlineData(PurchaseOrderStatus.Submitted, 5.0, 5.0, PurchaseOrderStatus.PartiallyReceived)]
    [InlineData(PurchaseOrderStatus.PartiallyReceived, 0.001, 9.999, PurchaseOrderStatus.PartiallyReceived)]
    [InlineData(PurchaseOrderStatus.Submitted, 0.0, 10.0, PurchaseOrderStatus.Completed)]
    [InlineData(PurchaseOrderStatus.PartiallyReceived, 0.0, 10.0, PurchaseOrderStatus.Completed)]
    [InlineData(PurchaseOrderStatus.Submitted, 5.0, 0.0, PurchaseOrderStatus.Submitted)] // only rejected goods: nothing received yet, so a later close still cancels
    [InlineData(PurchaseOrderStatus.PartiallyReceived, 5.0, 0.0, PurchaseOrderStatus.PartiallyReceived)]
    public void The_status_after_a_receipt(PurchaseOrderStatus current, double openAfter, double receivedAfter, PurchaseOrderStatus expected) =>
        Assert.Equal(expected, PurchaseOrderRules.ReceivedStatus(current, Q((decimal)openAfter), Q((decimal)receivedAfter)));

    [Fact]
    public void Completed_wins_over_everything_when_nothing_is_open()
    {
        Assert.Equal(PurchaseOrderStatus.Completed, PurchaseOrderRules.ReceivedStatus(PurchaseOrderStatus.Submitted, Quantity.Zero, Q(1m)));
    }

    [Fact]
    public void GoodsReceipt_Confirm_is_held_by_Manager_and_Warehouse_only_and_declared_in_the_contract()
    {
        Assert.Contains(AuthPermissions.GoodsReceiptConfirm, AuthPermissions.DeclaredInContract);
        Assert.Equal("GoodsReceipt.Confirm", AuthPermissions.GoodsReceiptConfirm);
        foreach (var role in AuthRoles.All)
        {
            Assert.Equal(role is "Manager" or "Warehouse", RolePermissionMap.Grants(role, AuthPermissions.GoodsReceiptConfirm));
        }
    }

    // ---------- validation ----------

    private static GoodsReceiptLineRequest Line(long id = 1, string? accepted = "5.000", string? rejected = "0.000", string? reason = null) => new(id, accepted, rejected, reason);

    private static ConfirmGoodsReceiptCommand Cmd(IReadOnlyList<GoodsReceiptLineRequest>? lines = null, string? note = null, EntityTag? ifMatch = null) =>
        new(User, 500, ifMatch, "key-1", note, lines ?? [Line()]);

    private static string[] Paths(ConfirmGoodsReceiptCommand c) => GoodsReceiptHandlers.Validate(c).Issues.Select(i => i.Path).ToArray();

    [Fact]
    public void A_valid_command_yields_typed_lines_a_trimmed_note_and_a_trimmed_reason_only_for_rejections()
    {
        var (issues, note, lines) = GoodsReceiptHandlers.Validate(Cmd([Line(5, "2.000", "1.500", "  torn "), Line(6, "0.001")], " note "));

        Assert.Empty(issues);
        Assert.Equal("note", note);
        Assert.Equal(("torn", Q(1.5m)), (lines[0].RejectReason, lines[0].Rejected));
        Assert.Null(lines[1].RejectReason);
    }

    [Theory]
    [InlineData("0.000", "0.000", null, "lines[0].acceptedQuantity")]
    [InlineData("1.000", "1.000", null, "lines[0].rejectReason")]
    [InlineData("1.000", "1.000", "   ", "lines[0].rejectReason")]
    [InlineData("1.000", "0.000", "why", "lines[0].rejectReason")]
    [InlineData(null, "0.000", null, "lines[0].acceptedQuantity")]
    [InlineData("1.000", null, null, "lines[0].rejectedQuantity")]
    [InlineData("1", "0.000", null, "lines[0].acceptedQuantity")]
    [InlineData("1.000", "-1.000", null, "lines[0].rejectedQuantity")]
    [InlineData("1000000000.000", "0.000", null, "lines[0].acceptedQuantity")]
    public void Quantity_and_reason_rules_are_reported_under_their_keys(string? accepted, string? rejected, string? reason, string path) =>
        Assert.Equal([path], Paths(Cmd([Line(1, accepted, rejected, reason)])));

    [Fact]
    public void Note_lines_ids_and_duplicates_are_validated_with_the_contract_keys()
    {
        Assert.Equal(["note"], Paths(Cmd(note: "   ")));
        Assert.Equal(["note"], Paths(Cmd(note: new string('x', 501))));
        Assert.Empty(Paths(Cmd(note: new string('x', 500))));
        Assert.Equal(["lines"], Paths(new ConfirmGoodsReceiptCommand(User, 1, null, "k", null, null)));
        Assert.Equal(["lines"], Paths(Cmd([])));
        Assert.Equal(["lines"], Paths(Cmd(Enumerable.Range(1, 101).Select(i => Line(i)).ToArray())));
        Assert.Equal(["lines[0].lineId"], Paths(Cmd([Line(0)])));
        Assert.Equal(["lines[0].lineId"], Paths(Cmd([Line(9007199254740992L)])));
        Assert.Equal(["lines[1].lineId"], Paths(Cmd([Line(7), Line(7)])));
        Assert.Equal(["lines[0]"], Paths(Cmd([null!])));
        Assert.Equal(["lines[0].rejectReason"], Paths(Cmd([Line(1, "1.000", "1.000", new string('r', 501))])));
    }

    [Fact]
    public void A_missing_line_id_is_REQUIRED_and_a_non_positive_one_is_OUT_OF_RANGE()
    {
        var missing = GoodsReceiptHandlers.Validate(Cmd([new GoodsReceiptLineRequest(null, "1.000", "0.000", null)])).Issues.Single();
        var zero = GoodsReceiptHandlers.Validate(Cmd([Line(0)])).Issues.Single();

        Assert.Equal(("lines[0].lineId", ValidationIssueCodes.Required), (missing.Path, missing.Code));
        Assert.Equal(("lines[0].lineId", ValidationIssueCodes.OutOfRange), (zero.Path, zero.Code));
    }

    [Fact]
    public void Every_problem_of_a_line_is_reported_at_once()
    {
        Assert.Equal(["note", "lines[0].lineId", "lines[0].acceptedQuantity", "lines[0].rejectedQuantity"], Paths(Cmd([Line(0, null, null)], "  ")));
    }

    // ---------- request hash ----------

    private static GoodsReceiptLineInput Input(long id, decimal accepted, decimal rejected = 0m, string? reason = null) => new(id, Q(accepted), Q(rejected), reason);

    [Fact]
    public void The_hash_ignores_the_line_order_and_sees_every_other_difference()
    {
        var a = Input(1, 5m);
        var b = Input(2, 6m, 1m, "torn");
        var hash = RequestHash.ForGoodsReceipt(7, "n", [a, b]);

        Assert.Equal(hash, RequestHash.ForGoodsReceipt(7, "n", [b, a]));
        Assert.NotEqual(hash, RequestHash.ForGoodsReceipt(8, "n", [a, b]));
        Assert.NotEqual(hash, RequestHash.ForGoodsReceipt(7, null, [a, b]));
        Assert.NotEqual(hash, RequestHash.ForGoodsReceipt(7, "m", [a, b]));
        Assert.NotEqual(hash, RequestHash.ForGoodsReceipt(7, "n", [a]));
        Assert.NotEqual(hash, RequestHash.ForGoodsReceipt(7, "n", [Input(1, 5.5m), b]));
        Assert.NotEqual(hash, RequestHash.ForGoodsReceipt(7, "n", [a, Input(2, 6m, 2m, "torn")]));
        Assert.NotEqual(hash, RequestHash.ForGoodsReceipt(7, "n", [a, Input(2, 6m, 1m, "other")]));
        Assert.NotEqual(hash, RequestHash.ForPurchaseOrderClose(7, "n"));
    }

    // ---------- handler ----------

    private sealed class World
    {
        public List<string> Calls { get; } = [];
        public IdempotencyBeginResult Begin { get; set; } = new IdempotencyBeginResult.Proceed();
        public PurchaseOrderStatus OrderStatus { get; set; } = PurchaseOrderStatus.Submitted;
        public byte OrderVersion { get; set; } = 1;
        public bool Fractions { get; set; }
        public List<PurchaseOrderLineRecord> Lines { get; set; } = [new(1, 11, Q(10m), Quantity.Zero, Quantity.Zero), new(2, 12, Q(5m), Quantity.Zero, Quantity.Zero)];
        public LedgerPostResult Post { get; set; } = new LedgerPostResult.Posted([1]);
        public List<StockMovement> Posted { get; } = [];
        public PurchaseOrderStatus? SavedStatus { get; set; }
        public Dictionary<long, Quantity>? SavedAccepted { get; set; }
        public List<NewGoodsReceiptLine> AddedLines { get; } = [];
        public bool Committed { get; set; }
        public EntityTag OrderTag => EntityTag.FromRowVersion([OrderVersion]);
    }

    private sealed class Runner(World world) : ITransactionRunner
    {
        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default)
        {
            var outcome = await work(cancellationToken);
            world.Calls.Add(outcome.Commit ? "Commit" : "Rollback");
            world.Committed = outcome.Commit;
            return outcome.Result;
        }
    }

    private sealed class Orders(World world) : IPurchaseOrderRepository
    {
        public Task<bool> ExistsAsync(long purchaseOrderId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Exists");
            return Task.FromResult(purchaseOrderId != 404);
        }

        public Task<IReadOnlyDictionary<long, int>> GetRequestVariantIdsAsync(IReadOnlyCollection<long> requestIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<int>> GetLineVariantIdsAsync(long purchaseOrderId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LineVariants");
            return Task.FromResult<IReadOnlyList<int>>(world.Lines.Select(l => l.VariantId).Distinct().Order().ToList());
        }

        public Task LockWarehouseBalanceAsync(int variantId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"W{variantId}");
            return Task.CompletedTask;
        }

        public Task<bool> IsVariantActiveAsync(int variantId, CancellationToken cancellationToken = default) => throw new NotSupportedException(); // an inactive variant can be received (ADR-019)

        public Task LockVariantAsync(int variantId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"V{variantId}");
            return Task.CompletedTask;
        }

        public Task<PurchaseOrderRecord?> GetForUpdateAsync(long purchaseOrderId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockOrder");
            return Task.FromResult<PurchaseOrderRecord?>(purchaseOrderId == 404 ? null : new PurchaseOrderRecord(purchaseOrderId, 7, world.OrderStatus, world.OrderTag));
        }

        public Task<IReadOnlyList<PurchaseOrderLineRecord>> GetLinesForUpdateAsync(long purchaseOrderId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockLines");
            return Task.FromResult<IReadOnlyList<PurchaseOrderLineRecord>>(world.Lines);
        }

        public Task<(long PurchaseOrderId, EntityTag ETag)> AddAsync(int supplierId, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task AddLinesAsync(long purchaseOrderId, IReadOnlyList<NewPurchaseOrderLine> lines, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<EntityTag> SaveClosedAsync(long purchaseOrderId, PurchaseOrderStatus status, string reason, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<EntityTag> SaveShipmentAsync(long purchaseOrderId, string shipmentStatus, DateOnly? expectedDeliveryDate, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class Receipts(World world) : IGoodsReceiptRepository
    {
        public Task<bool> UnitAllowsFractionsAsync(int variantId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"Unit{variantId}");
            return Task.FromResult(world.Fractions);
        }

        public Task<StoredGoodsReceipt> AddAsync(
            long purchaseOrderId, Guid actorUserId, string? note, DateTimeOffset at, IReadOnlyList<NewGoodsReceiptLine> lines, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("AddReceipt:" + note + ":" + string.Join(",", lines.Select(l => $"{l.PurchaseOrderLineId}={l.Accepted}/{l.Rejected}")));
            world.AddedLines.AddRange(lines);
            return Task.FromResult(new StoredGoodsReceipt(900, lines.ToDictionary(l => l.PurchaseOrderLineId, l => 9000 + l.PurchaseOrderLineId)));
        }

        public Task<EntityTag> SaveReceivedAsync(
            long purchaseOrderId, IReadOnlyDictionary<long, Quantity> acceptedByLineId, PurchaseOrderStatus status, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"SaveReceived:{PurchaseOrderStatuses.ToWire(status)}:{string.Join(",", acceptedByLineId.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}"))}");
            world.SavedStatus = status;
            world.SavedAccepted = acceptedByLineId.ToDictionary(p => p.Key, p => p.Value);
            world.OrderStatus = status;
            world.OrderVersion++;
            return Task.FromResult(world.OrderTag);
        }
    }

    private sealed class Ledger(World world) : IStockLedger
    {
        public Task<LedgerPostResult> PostAsync(IReadOnlyList<StockMovement> movements, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Post:" + string.Join(",", movements.Select(m => $"{MovementTypes.ToWire(m.Type)}/{m.VariantId}/{m.Quantity}/{m.Reference.Id}/{m.Reference.LineId}")));
            world.Posted.AddRange(movements);
            return Task.FromResult(world.Post);
        }

        public Task<bool> ReserveAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> ReleaseAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Reads(World world) : IPurchaseOrderReadQueries
    {
        public Task<PurchaseOrderDetail?> GetAsync(long purchaseOrderId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Read");
            var unit = new StockUnitSummary(1, "ADET", "Adet", false);
            var lines = world.Lines.Select(l => new PurchaseOrderLineView(l.LineId, l.VariantId, "SKU", "Family", unit, l.LineId, l.Ordered, l.Received, l.Closed)).ToList();
            return Task.FromResult<PurchaseOrderDetail?>(new PurchaseOrderDetail(
                purchaseOrderId, new SupplierSummary(7, "S", "Supplier", true), world.OrderStatus, lines, Now, new UserSummary(User, "U"), null, null, null, world.OrderTag));
        }

        public Task<PagedResult<PurchaseOrderListItem>> ListAsync(PurchaseOrderListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Idempotency(World world) : IIdempotencyStore
    {
        public Task<IdempotencyBeginResult> BeginAsync(IdempotencyScope scope, string requestHash, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Begin");
            return Task.FromResult(world.Begin);
        }

        public Task CompleteAsync(IdempotencyScope scope, string requestHash, StoredResponse response, DateTimeOffset createdAt, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"Complete:{response.StatusCode}");
            return Task.CompletedTask;
        }
    }

    private sealed class Responses : IStoredResponseFactory
    {
        public StoredResponse ForPostedOpeningBalance(OpeningBalanceDetail document) => throw new NotSupportedException();

        public StoredResponse ForDocument(OpeningBalanceDetail document, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForSale(SaleDetail sale, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForStockCount(StockCountDetail count, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForReplenishment(ReplenishmentRequestDetail request, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForReplenishmentShipment(ReplenishmentShipmentDetail shipment, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForPurchaseOrder(PurchaseOrderDetail order, int statusCode) =>
            new(statusCode, "application/json", $"{{\"status\":\"{PurchaseOrderStatuses.ToWire(order.Status)}\"}}", order.ETag.ToHeaderValue());
    }

    private sealed class Evaluator(World world) : IStockThresholdEvaluator
    {
        public Task EvaluateAsync(IReadOnlyCollection<int> variantIds, ThresholdTrigger trigger, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"Evaluate:{trigger.Type}:{trigger.ReferenceId}:{string.Join(",", variantIds)}");
            return Task.CompletedTask;
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class BusyRunner : ITransactionRunner
    {
        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default) => throw new ServiceBusyException("busy");
    }

    private static GoodsReceiptHandlers Handlers(World world, ITransactionRunner? runner = null) =>
        new(runner ?? new Runner(world), new Orders(world), new Receipts(world), new Reads(world), new Ledger(world), new Idempotency(world), new Responses(), new Evaluator(world), new FixedClock(Now));

    private static EntityTag Tag(byte version) => EntityTag.FromRowVersion([version]);

    private static ConfirmGoodsReceiptCommand Receive(EntityTag? ifMatch, params GoodsReceiptLineRequest[] lines) =>
        new(User, 500, ifMatch, "key-r", " delivery ", lines.Length == 0 ? [Line(2, "5.000"), Line(1, "10.000")] : lines);

    [Fact]
    public async Task A_full_receipt_locks_header_then_every_W_then_every_V_then_the_lines_and_writes_in_the_documented_order()
    {
        var world = new World();

        var result = await Handlers(world).ConfirmAsync(Receive(Tag(1)), Ct);

        var stored = Assert.IsType<ProcurementResult.Stored>(result);
        Assert.Equal((201, false), (stored.Response.StatusCode, stored.Replayed));
        Assert.Equal(
            ["LockOrder", "Begin", "LineVariants", "W11", "W12", "V11", "V12", "LockLines", "Unit11", "Unit12",
                "AddReceipt:delivery:1=10.000/0.000,2=5.000/0.000", "Post:PURCHASE_RECEIPT/11/10.000/900/9001,PURCHASE_RECEIPT/12/5.000/900/9002",
                "SaveReceived:COMPLETED:1=10.000,2=5.000", "Evaluate:GoodsReceipt:900:11,12", "Read", "Complete:201", "Commit"],
            world.Calls);
        Assert.Equal(PurchaseOrderStatus.Completed, world.SavedStatus);
        Assert.All(world.Posted, m => Assert.Equal((StockLocationCode.Supplier, StockLocationCode.Warehouse), (m.From, m.To)));
        Assert.True(world.Committed);
    }

    [Fact]
    public async Task A_partial_receipt_is_PARTIALLY_RECEIVED_a_rejected_quantity_stays_open_and_only_accepted_goods_are_posted_and_evaluated()
    {
        var world = new World();

        await Handlers(world).ConfirmAsync(Receive(Tag(1), Line(1, "4.000", "6.000", "torn"), Line(2, "0.000", "5.000", "wrong")), Ct);

        Assert.Equal(PurchaseOrderStatus.PartiallyReceived, world.SavedStatus); // open after = 10 - 4 + 5 = 11, nothing completes
        Assert.Equal([(1L, Q(4m))], world.SavedAccepted!.Select(p => (p.Key, p.Value)));
        var movement = Assert.Single(world.Posted);
        Assert.Equal((11, Q(4m)), (movement.VariantId, movement.Quantity));
        Assert.Contains("Evaluate:GoodsReceipt:900:11", world.Calls);
        Assert.Equal(2, world.AddedLines.Count); // the rejected-only line is stored too
        Assert.Equal(["torn", "wrong"], world.AddedLines.Select(l => l.RejectReason));
    }

    [Fact]
    public async Task A_receipt_of_only_rejected_goods_posts_nothing_skips_the_evaluator_keeps_the_status_but_still_saves_the_header()
    {
        var world = new World();

        var result = await Handlers(world).ConfirmAsync(Receive(Tag(1), Line(1, "0.000", "3.000", "torn")), Ct);

        Assert.Equal(201, Assert.IsType<ProcurementResult.Stored>(result).Response.StatusCode);
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Post", StringComparison.Ordinal) || c.StartsWith("Evaluate", StringComparison.Ordinal));
        Assert.Contains("SaveReceived:SUBMITTED:", world.Calls);
        Assert.Equal(PurchaseOrderStatus.Submitted, world.SavedStatus);
        Assert.Equal(2, world.OrderVersion); // the ETag moved
        Assert.True(world.Committed);
    }

    [Fact]
    public async Task Answers_404_and_428_without_a_lock_and_409_when_stale_or_final()
    {
        var missing = new World();
        Assert.IsType<ProcurementResult.PreconditionRequired>(await Handlers(missing).ConfirmAsync(Receive(null), Ct));
        Assert.Equal(["Exists", "Rollback"], missing.Calls);

        var unknown = new World();
        Assert.IsType<ProcurementResult.NotFound>(await Handlers(unknown).ConfirmAsync(Receive(null) with { PurchaseOrderId = 404 }, Ct));
        Assert.IsType<ProcurementResult.NotFound>(await Handlers(unknown).ConfirmAsync(Receive(Tag(1)) with { PurchaseOrderId = 404 }, Ct));

        var stale = new World { OrderVersion = 9 };
        Assert.IsType<ProcurementResult.Stale>(await Handlers(stale).ConfirmAsync(Receive(Tag(1)), Ct));

        var final = new World { OrderStatus = PurchaseOrderStatus.Cancelled };
        Assert.IsType<ProcurementResult.InvalidState>(await Handlers(final).ConfirmAsync(Receive(Tag(1)), Ct));

        var both = new World { OrderVersion = 9, OrderStatus = PurchaseOrderStatus.Completed }; // stale wins over state
        Assert.IsType<ProcurementResult.Stale>(await Handlers(both).ConfirmAsync(Receive(Tag(1)), Ct));
        foreach (var world in new[] { stale, final, both })
        {
            Assert.DoesNotContain(world.Calls, c => c.StartsWith("AddReceipt", StringComparison.Ordinal) || c.StartsWith("Post", StringComparison.Ordinal));
            Assert.False(world.Committed);
        }
    }

    [Fact]
    public async Task An_unknown_line_is_a_400_after_state_then_fraction_then_quantity_exceeds_ordered_are_409_and_nothing_is_written()
    {
        var unknown = new World();
        var invalid = Assert.IsType<ProcurementResult.Invalid>(await Handlers(unknown).ConfirmAsync(Receive(Tag(1), Line(1, "1.000"), Line(99, "1.000")), Ct));
        Assert.Equal(("lines[1].lineId", ValidationIssueCodes.UnknownLine), (invalid.Issues.Single().Path, invalid.Issues.Single().Code));

        var fraction = new World();
        Assert.IsType<ProcurementResult.FractionNotAllowed>(await Handlers(fraction).ConfirmAsync(Receive(Tag(1), Line(1, "1.500")), Ct));
        var fractionOnRejected = new World();
        Assert.IsType<ProcurementResult.FractionNotAllowed>(await Handlers(fractionOnRejected).ConfirmAsync(Receive(Tag(1), Line(1, "1.000", "0.500", "x")), Ct));

        var exceeds = new World();
        Assert.IsType<ProcurementResult.QuantityExceedsOrdered>(await Handlers(exceeds).ConfirmAsync(Receive(Tag(1), Line(1, "11.000")), Ct));
        var together = new World();
        Assert.IsType<ProcurementResult.QuantityExceedsOrdered>(await Handlers(together).ConfirmAsync(Receive(Tag(1), Line(1, "6.000", "5.000", "x")), Ct));
        var exact = new World();
        Assert.IsType<ProcurementResult.Stored>(await Handlers(exact).ConfirmAsync(Receive(Tag(1), Line(1, "6.000", "4.000", "x")), Ct));

        // fraction beats exceeds (contract check order): 99.500 on an integer unit is FRACTION_NOT_ALLOWED
        var both = new World();
        Assert.IsType<ProcurementResult.FractionNotAllowed>(await Handlers(both).ConfirmAsync(Receive(Tag(1), Line(1, "99.500")), Ct));

        foreach (var world in new[] { unknown, fraction, fractionOnRejected, exceeds, together, both })
        {
            Assert.DoesNotContain(world.Calls, c => c.StartsWith("AddReceipt", StringComparison.Ordinal) || c.StartsWith("Post", StringComparison.Ordinal) || c.StartsWith("SaveReceived", StringComparison.Ordinal));
            Assert.False(world.Committed);
        }
    }

    [Fact]
    public async Task The_open_quantity_is_ordered_minus_received_minus_closed_and_fractions_pass_on_a_fractional_unit()
    {
        var world = new World { Fractions = true, Lines = [new(1, 11, Q(10m), Q(4m), Q(2m)), new(2, 12, Q(5m), Quantity.Zero, Quantity.Zero)] };

        Assert.IsType<ProcurementResult.QuantityExceedsOrdered>(await Handlers(world).ConfirmAsync(Receive(Tag(1), Line(1, "4.001")), Ct));
        var ok = await Handlers(world).ConfirmAsync(Receive(Tag(1), Line(1, "3.500", "0.500", "x")), Ct);

        Assert.IsType<ProcurementResult.Stored>(ok);
        Assert.Equal(PurchaseOrderStatus.PartiallyReceived, world.SavedStatus);
    }

    [Fact]
    public async Task Replay_key_reuse_and_busy_write_nothing_and_take_no_variant_lock()
    {
        var replay = new World { Begin = new IdempotencyBeginResult.Replay(new StoredResponse(201, "application/json", "{}", "\"x\"")), OrderVersion = 9 };
        var reused = new World { Begin = new IdempotencyBeginResult.KeyReused() };
        var busy = new World { Begin = new IdempotencyBeginResult.Busy() };

        Assert.True(Assert.IsType<ProcurementResult.Stored>(await Handlers(replay).ConfirmAsync(Receive(Tag(1)), Ct)).Replayed); // whatever the ETag is now
        Assert.IsType<ProcurementResult.KeyReused>(await Handlers(reused).ConfirmAsync(Receive(Tag(1)), Ct));
        Assert.IsType<ProcurementResult.Busy>(await Handlers(busy).ConfirmAsync(Receive(Tag(1)), Ct));
        foreach (var world in new[] { replay, reused, busy }) Assert.Equal(["LockOrder", "Begin", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task A_refused_ledger_post_is_a_defect_and_rolls_back_before_the_order_is_saved()
    {
        var world = new World { Post = new LedgerPostResult.Invalid(new DomainError(StockErrorCodes.QuantityOverflow, "x")) };

        var result = await Handlers(world).ConfirmAsync(Receive(Tag(1)), Ct);

        Assert.IsType<ProcurementResult.Defect>(result);
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("SaveReceived", StringComparison.Ordinal));
        Assert.False(world.Committed);
    }

    [Fact]
    public async Task A_validation_problem_never_opens_a_transaction_and_a_busy_runner_is_503_not_an_exception()
    {
        var world = new World();

        var invalid = await Handlers(world).ConfirmAsync(Receive(Tag(1), Line(1, "0.000", "0.000")), Ct);

        Assert.IsType<ProcurementResult.Invalid>(invalid);
        Assert.Empty(world.Calls);
        Assert.IsType<ProcurementResult.Busy>(await Handlers(new World(), new BusyRunner()).ConfirmAsync(Receive(Tag(1)), Ct));
    }
}

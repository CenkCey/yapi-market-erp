using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.UnitTests.Stock;

/// <summary>ADR-050 slice S2: the warehouse rule (pure decision, evaluator flow, order after the shelf rule), PURCHASE_RECEIPT in the ledger vocabulary and the lock flow of the procurement edits (fakes, no database).</summary>
public class ProcurementTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid User = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly ThresholdTrigger Trigger = new(ReplenishmentTriggerType.Sale, 77);

    private static Quantity Q(decimal v) => Quantity.From(v);

    private static ProcurementFacts Facts(
        int id = 1, bool active = true, decimal? min = 10m, decimal? target = 30m, decimal onHand = 10m, decimal reserved = 0m, decimal committed = 0m,
        decimal incoming = 0m, bool pending = false, int? supplier = null) =>
        new(id, active, min is { } m ? Q(m) : null, target is { } t ? Q(t) : null, Q(onHand), Q(reserved), Q(committed), Q(incoming), pending, supplier);

    // ---------- the rule ----------

    [Fact]
    public void F05_a_shelf_commitment_of_10_against_10_in_the_warehouse_suggests_30_and_a_shelf_edit_to_4_turns_it_into_24()
    {
        var created = ProcurementEvaluator.Decide(Facts(onHand: 10m, committed: 10m), Trigger, Now)!;
        Assert.Equal(Q(30m), created.Quantity);
        Assert.Equal(0m, created.ProjectedAtTrigger); // 10 - 0 - 10 + 0
        Assert.Equal(Q(10m), created.MinimumAtTrigger);
        Assert.Equal(Q(30m), ProcurementRules.Suggest(30m, 0m));

        var projectedAfterEdit = ProcurementRules.Projected(Q(10m), Q(0m), Q(4m), Q(0m));
        Assert.Equal(Q(24m), ProcurementRules.Suggest(30m, projectedAfterEdit)); // the stored quantity stays 30; only the derived suggestion moves
    }

    [Theory]
    [InlineData("10.000", true)] // exactly the minimum
    [InlineData("10.001", false)] // minimum + 0.001
    [InlineData("9.999", true)]
    [InlineData("0.000", true)]
    public void The_boundary_is_on_hand_at_or_below_the_minimum(string onHand, bool creates)
    {
        var request = ProcurementEvaluator.Decide(Facts(onHand: decimal.Parse(onHand, System.Globalization.CultureInfo.InvariantCulture)), Trigger, Now);

        Assert.Equal(creates, request is not null);
    }

    [Fact]
    public void Commitments_make_the_projected_stock_trigger_even_when_the_physical_stock_is_above_the_minimum()
    {
        Assert.NotNull(ProcurementEvaluator.Decide(Facts(onHand: 20m, committed: 10m), Trigger, Now)); // projected 10 <= min 10
        Assert.Null(ProcurementEvaluator.Decide(Facts(onHand: 20m, committed: 9.999m), Trigger, Now)); // projected 10.001
        Assert.NotNull(ProcurementEvaluator.Decide(Facts(onHand: 20m, reserved: 11m), Trigger, Now)); // reserved stock is not available either
    }

    [Fact]
    public void Incoming_orders_reduce_the_need_and_can_cancel_the_request_even_below_the_physical_minimum()
    {
        Assert.Equal(Q(10m), ProcurementEvaluator.Decide(Facts(onHand: 10m, incoming: 10m), Trigger, Now)!.Quantity); // 30 - (10 + 10)
        Assert.Null(ProcurementEvaluator.Decide(Facts(onHand: 10m, incoming: 20m), Trigger, Now)); // need 0: no request
        Assert.Null(ProcurementEvaluator.Decide(Facts(onHand: 10m, incoming: 25m), Trigger, Now)); // negative need: no request
    }

    [Fact]
    public void A_negative_projected_stock_adds_to_the_need_and_is_stored_as_it_is()
    {
        var request = ProcurementEvaluator.Decide(Facts(onHand: 5m, committed: 12m), Trigger, Now)!;

        Assert.Equal(-7m, request.ProjectedAtTrigger);
        Assert.Equal(Q(37m), request.Quantity); // 30 - (-7)
    }

    [Theory]
    [InlineData(false, 10, 30, false)] // inactive variant
    [InlineData(true, null, 30, false)] // no minimum
    [InlineData(true, 10, null, false)] // no target
    [InlineData(true, 10, 10, false)] // target - projected = 0
    [InlineData(true, 10, 9, false)] // target below projected
    [InlineData(true, 0, 5, true)] // a zero minimum is a real minimum
    public void No_request_without_a_complete_policy_an_active_variant_and_a_need_above_zero(bool active, int? min, int? target, bool creates)
    {
        var fact = Facts(active: active, min: min, target: target, onHand: min is null ? 10m : Math.Min(min.Value, 10m));

        Assert.Equal(creates, ProcurementEvaluator.Decide(fact, Trigger, Now) is not null);
    }

    [Fact]
    public void A_pending_request_blocks_a_second_one_and_the_default_supplier_only_preselects()
    {
        Assert.Null(ProcurementEvaluator.Decide(Facts(pending: true), Trigger, Now));
        Assert.Equal(7, ProcurementEvaluator.Decide(Facts(supplier: 7), Trigger, Now)!.SupplierId);
        Assert.Null(ProcurementEvaluator.Decide(Facts(), Trigger, Now)!.SupplierId);
    }

    [Fact]
    public void The_suggestion_is_zero_without_a_target_and_is_capped_at_the_line_bound()
    {
        Assert.Equal(Quantity.Zero, ProcurementRules.Suggest(null, 0m));
        Assert.Equal(Quantity.Zero, ProcurementRules.Suggest(5m, 5m));
        Assert.Equal(Q(StockLimits.MaxOpeningLineQuantity), ProcurementRules.Suggest(999_999_999m, -999_999_999m));
    }

    [Fact]
    public void The_trigger_type_and_reference_are_stored_on_the_request()
    {
        var request = ProcurementEvaluator.Decide(Facts(), new ThresholdTrigger(ReplenishmentTriggerType.ReplenishmentEdit, 12), Now)!;

        Assert.Equal((ReplenishmentTriggerType.ReplenishmentEdit, 12L, Now), (request.Trigger, request.TriggerReferenceId, request.CreatedAt));
    }

    // ---------- evaluator flow ----------

    private sealed class ProcurementStore(params ProcurementFacts[] facts) : IProcurementEvaluatorStore
    {
        public List<string> Log { get; } = [];
        public List<int[]> Locked { get; } = [];
        public List<NewProcurementRequest[]> Added { get; } = [];

        public Task<IReadOnlyList<ProcurementFacts>> LockAndReadAsync(IReadOnlyList<int> ascendingVariantIds, CancellationToken cancellationToken = default)
        {
            Log.Add("procurement-read");
            Locked.Add(ascendingVariantIds.ToArray());
            return Task.FromResult<IReadOnlyList<ProcurementFacts>>(facts.Where(f => ascendingVariantIds.Contains(f.VariantId)).Reverse().ToList());
        }

        public Task AddAsync(IReadOnlyList<NewProcurementRequest> requests, CancellationToken cancellationToken = default)
        {
            Log.Add("procurement-add");
            Added.Add(requests.ToArray());
            return Task.CompletedTask;
        }
    }

    private sealed class ShelfStore(List<string> log, params ThresholdFacts[] facts) : IReplenishmentEvaluatorStore
    {
        public Task<IReadOnlyList<ThresholdFacts>> LockAndReadAsync(IReadOnlyList<int> ascendingVariantIds, CancellationToken cancellationToken = default)
        {
            log.Add("shelf-read");
            return Task.FromResult<IReadOnlyList<ThresholdFacts>>(facts.Where(f => ascendingVariantIds.Contains(f.VariantId)).ToList());
        }

        public Task AddAsync(IReadOnlyList<ReplenishmentRequest> requests, CancellationToken cancellationToken = default)
        {
            log.Add("shelf-add");
            return Task.CompletedTask;
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task The_evaluator_sorts_and_deduplicates_the_ids_and_creates_in_ascending_order()
    {
        var store = new ProcurementStore(Facts(id: 5), Facts(id: 9, onHand: 50m), Facts(id: 2, active: false), Facts(id: 7, pending: true), Facts(id: 8));
        var evaluator = new ProcurementEvaluator(store, new FixedClock(Now));

        await evaluator.EvaluateAsync([9, 5, 7, 5, 2, 9, 8], Trigger, Ct);

        Assert.Equal([2, 5, 7, 8, 9], store.Locked.Single());
        Assert.Equal([5, 8], store.Added.Single().Select(r => r.VariantId));
    }

    [Fact]
    public async Task The_evaluator_returns_before_the_store_for_no_ids_and_writes_nothing_when_nothing_qualifies()
    {
        var store = new ProcurementStore(Facts(id: 1, onHand: 99m));
        var evaluator = new ProcurementEvaluator(store, new FixedClock(Now));

        await evaluator.EvaluateAsync([], Trigger, Ct);
        await evaluator.EvaluateAsync([1], Trigger, Ct);

        Assert.Single(store.Locked);
        Assert.Empty(store.Added);
    }

    [Fact]
    public async Task The_warehouse_rule_runs_after_the_shelf_rule_has_flushed_its_requests()
    {
        var procurement = new ProcurementStore(Facts(id: 1));
        var shelfFacts = new ThresholdFacts(1, true, Q(5m), Q(10m), Q(5m), Quantity.Zero, false);
        var shelf = new ShelfReplenishmentEvaluator(new ShelfStore(procurement.Log, shelfFacts), new FixedClock(Now));
        var both = new StockThresholdEvaluator(shelf, new ProcurementEvaluator(procurement, new FixedClock(Now)));

        await both.EvaluateAsync([1], Trigger, Ct);

        Assert.Equal(["shelf-read", "shelf-add", "procurement-read", "procurement-add"], procurement.Log);
    }

    [Theory]
    [InlineData(ReplenishmentTriggerType.ReplenishmentEdit)]
    [InlineData(ReplenishmentTriggerType.PoClose)]
    [InlineData(ReplenishmentTriggerType.GoodsReceipt)]
    public async Task Procurement_only_triggers_skip_the_shelf_rule_and_still_run_the_warehouse_rule(ReplenishmentTriggerType type)
    {
        var procurement = new ProcurementStore(Facts(id: 1));
        var shelfFacts = new ThresholdFacts(1, true, Q(5m), Q(10m), Q(5m), Quantity.Zero, false);
        var shelf = new ShelfReplenishmentEvaluator(new ShelfStore(procurement.Log, shelfFacts), new FixedClock(Now));

        await new StockThresholdEvaluator(shelf, new ProcurementEvaluator(procurement, new FixedClock(Now))).EvaluateAsync([1], new ThresholdTrigger(type, 3), Ct);

        Assert.Equal(["procurement-read", "procurement-add"], procurement.Log);
        Assert.False(ReplenishmentTriggerTypes.IsShelfTrigger(type));
    }

    [Fact]
    public void Trigger_types_round_trip_and_only_the_nine_shelf_triggers_are_shelf_triggers()
    {
        foreach (var type in Enum.GetValues<ReplenishmentTriggerType>())
        {
            Assert.True(ReplenishmentTriggerTypes.TryParse(ReplenishmentTriggerTypes.ToWire(type), out var back));
            Assert.Equal(type, back);
        }

        Assert.Equal(9, Enum.GetValues<ReplenishmentTriggerType>().Count(ReplenishmentTriggerTypes.IsShelfTrigger));
        Assert.Equal(["REPLENISHMENT_EDIT", "PO_CLOSE", "GOODS_RECEIPT"], Enum.GetValues<ReplenishmentTriggerType>().Where(t => !ReplenishmentTriggerTypes.IsShelfTrigger(t)).Select(ReplenishmentTriggerTypes.ToWire));
    }

    [Fact]
    public void Procurement_status_and_event_wire_values_round_trip_and_unknown_values_are_rejected()
    {
        foreach (var status in Enum.GetValues<ProcurementStatus>())
        {
            Assert.True(ProcurementStatuses.TryParse(ProcurementStatuses.ToWire(status), out var back));
            Assert.Equal(status, back);
        }

        foreach (var type in Enum.GetValues<ProcurementEventType>())
        {
            Assert.True(ProcurementEventTypes.TryParse(ProcurementEventTypes.ToWire(type), out var back));
            Assert.Equal(type, back);
        }

        Assert.False(ProcurementStatuses.TryParse("pending_approval", out _)); // exact, case-sensitive
        Assert.False(ProcurementStatuses.TryParse(null, out _));
        Assert.False(ProcurementEventTypes.TryParse("CANCELLED", out _)); // P4: no CANCELLED for procurement requests
    }

    // ---------- PURCHASE_RECEIPT in the ledger vocabulary ----------

    [Fact]
    public void A_purchase_receipt_moves_from_SUPPLIER_to_WAREHOUSE_with_a_GOODS_RECEIPT_reference_and_only_the_warehouse_leg_has_a_balance()
    {
        var movement = StockMovement.CreatePurchaseReceipt(5, Q(12.5m), 40, 41, User, Now);

        Assert.True(movement.IsSuccess);
        Assert.Equal(("PURCHASE_RECEIPT", StockLocationCode.Supplier, StockLocationCode.Warehouse), (MovementTypes.ToWire(movement.Value.Type), movement.Value.From, movement.Value.To));
        Assert.Equal(new MovementReference(MovementReferenceType.GoodsReceipt, 40, 41), movement.Value.Reference);
        Assert.Equal("GOODS_RECEIPT", MovementReferenceTypes.ToWire(MovementReferenceType.GoodsReceipt));
        var leg = Assert.Single(movement.Value.BalanceLegs());
        Assert.Equal((StockLocationCode.Warehouse, LegDirection.Incoming, Q(12.5m), false), (leg.Location, leg.Direction, leg.Quantity, leg.ConsumesReservation));
        Assert.True(MovementTypes.TryParse("PURCHASE_RECEIPT", out var parsed));
        Assert.Equal(MovementType.PurchaseReceipt, parsed);
    }

    [Fact]
    public void A_purchase_receipt_with_wrong_locations_reference_line_or_reversal_is_refused()
    {
        var ok = new MovementReference(MovementReferenceType.GoodsReceipt, 40, 41);
        Assert.False(StockMovement.Create(MovementType.PurchaseReceipt, 5, StockLocationCode.ExternalOpening, StockLocationCode.Warehouse, Q(1m), ok, User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.PurchaseReceipt, 5, StockLocationCode.Supplier, StockLocationCode.ShelfArea, Q(1m), ok, User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.PurchaseReceipt, 5, StockLocationCode.Supplier, StockLocationCode.Warehouse, Q(1m), new MovementReference(MovementReferenceType.GoodsReceipt, 40, null), User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.PurchaseReceipt, 5, StockLocationCode.Supplier, StockLocationCode.Warehouse, Q(1m), new MovementReference(MovementReferenceType.Sale, 40, 41), User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.PurchaseReceipt, 5, StockLocationCode.Supplier, StockLocationCode.Warehouse, Q(1m), ok, User, Now, reversalOfMovementId: 3).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.PurchaseReceipt, 5, StockLocationCode.Supplier, StockLocationCode.Warehouse, Quantity.Zero, ok, User, Now).IsSuccess);
        // the GOODS_RECEIPT reference belongs to this movement type only
        Assert.False(StockMovement.Create(MovementType.Opening, 5, StockLocationCode.ExternalOpening, StockLocationCode.Warehouse, Q(1m), ok, User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.TransferReceipt, 5, StockLocationCode.Transit, StockLocationCode.ShelfArea, Q(1m), ok, User, Now).IsSuccess);
    }

    // ---------- handlers: the lock flow of the three edits ----------

    private sealed class World
    {
        public List<string> Calls { get; } = [];
        public ProcurementStatus Status { get; set; } = ProcurementStatus.PendingApproval;
        public Quantity Quantity { get; set; } = Q(30m);
        public int? SupplierId { get; set; }
        public bool Exists { get; set; } = true;
        public bool Fractions { get; set; }
        public SupplierCheck Supplier { get; set; } = SupplierCheck.Ok;
        public int Version { get; set; } = 1;
        public bool Committed { get; set; }
        public EntityTag Tag => EntityTag.FromRowVersion([(byte)Version]);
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

    private sealed class BusyRunner : ITransactionRunner
    {
        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default) =>
            throw new ServiceBusyException("busy");
    }

    private sealed class Repository(World world) : IProcurementRepository
    {
        public Task<bool> ExistsAsync(long requestId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Exists");
            return Task.FromResult(world.Exists);
        }

        public Task<int?> GetVariantIdAsync(long requestId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("GetVariantId");
            return Task.FromResult<int?>(world.Exists ? 1 : null);
        }

        public Task LockWarehouseBalanceAsync(int variantId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockWarehouse");
            return Task.CompletedTask;
        }

        public Task<ProcurementRecord?> GetForUpdateAsync(long requestId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockRequest");
            return Task.FromResult<ProcurementRecord?>(new ProcurementRecord(requestId, 1, world.Status, world.Quantity, world.SupplierId, world.Tag));
        }

        public Task<bool> UnitAllowsFractionsAsync(int variantId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Unit");
            return Task.FromResult(world.Fractions);
        }

        public Task<SupplierCheck> CheckSupplierAsync(int variantId, int supplierId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockSupplier");
            return Task.FromResult(world.Supplier);
        }

        public Task<EntityTag> SaveQuantityAsync(long requestId, Quantity oldQuantity, Quantity newQuantity, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"SaveQuantity:{oldQuantity}>{newQuantity}");
            world.Quantity = newQuantity;
            world.Version++;
            return Task.FromResult(world.Tag);
        }

        public Task<EntityTag> SaveSupplierAsync(long requestId, int? oldSupplierId, int? newSupplierId, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"SaveSupplier:{oldSupplierId}>{newSupplierId}");
            world.SupplierId = newSupplierId;
            world.Version++;
            return Task.FromResult(world.Tag);
        }

        public Task SaveConvertedAsync(long requestId, int supplierId, Quantity ordered, long purchaseOrderId, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"SaveConverted:{ordered}@{purchaseOrderId}");
            world.Status = ProcurementStatus.ConvertedToPo;
            world.Version++;
            return Task.CompletedTask;
        }

        public Task<EntityTag> SaveRejectAsync(long requestId, string reason, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"SaveReject:{reason}");
            world.Status = ProcurementStatus.Rejected;
            world.Version++;
            return Task.FromResult(world.Tag);
        }
    }

    private sealed class Reads(World world) : IProcurementReadQueries
    {
        public Task<ProcurementRequestDetail?> GetAsync(long requestId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Read");
            return Task.FromResult<ProcurementRequestDetail?>(new ProcurementRequestDetail(
                requestId, 1, "SKU", "Family", new StockUnitSummary(1, "ADET", "Adet", world.Fractions), true, world.Status, world.Quantity, Q(30m), null,
                ReplenishmentTriggerType.Sale, null, 0m, Q(10m), new ProcurementNeedView(Q(10m), Quantity.Zero, Q(10m), Quantity.Zero, 0m, Q(10m), Q(30m)), Now,
                null, null, null, null, null, [], world.Tag));
        }

        public Task<PagedResult<ProcurementRequestListItem>> ListAsync(ProcurementListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static ProcurementHandlers Handlers(World world, bool busy = false) =>
        new(busy ? new BusyRunner() : new Runner(world), new Repository(world), new Reads(world), new FixedClock(Now));

    private static ChangeProcurementQuantityCommand Change(EntityTag? ifMatch, string? quantity = "25.000") => new(User, 9, ifMatch, quantity);

    [Fact]
    public async Task Quantity_edit_reads_the_variant_unlocked_then_takes_W_then_the_request_row_then_compares_the_ETag_then_saves()
    {
        var world = new World();
        var before = world.Tag;

        var result = await Handlers(world).ChangeQuantityAsync(Change(before), Ct);

        var done = Assert.IsType<ProcurementResult.Succeeded>(result);
        Assert.Equal(["GetVariantId", "LockWarehouse", "LockRequest", "Unit", "SaveQuantity:30.000>25.000", "Read", "Commit"], world.Calls);
        Assert.NotEqual(before, done.Detail.ETag);
        Assert.Equal(Q(25m), world.Quantity);
    }

    [Fact]
    public async Task Without_If_Match_the_answer_is_404_or_428_before_any_lock()
    {
        var world = new World();

        Assert.IsType<ProcurementResult.PreconditionRequired>(await Handlers(world).ChangeQuantityAsync(Change(null), Ct));
        world.Exists = false;
        Assert.IsType<ProcurementResult.NotFound>(await Handlers(world).RejectAsync(new RejectProcurementCommand(User, 9, null, "x"), Ct));

        Assert.Equal(["Exists", "Rollback", "Exists", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task A_stale_ETag_is_checked_under_the_lock_before_the_state_and_changes_nothing()
    {
        var world = new World { Status = ProcurementStatus.Rejected };
        var old = EntityTag.FromRowVersion([9]);

        Assert.IsType<ProcurementResult.Stale>(await Handlers(world).ChangeQuantityAsync(Change(old), Ct));
        Assert.Equal(["GetVariantId", "LockWarehouse", "LockRequest", "Rollback"], world.Calls);
        Assert.False(world.Committed);

        world.Calls.Clear();
        Assert.IsType<ProcurementResult.InvalidState>(await Handlers(world).ChangeQuantityAsync(Change(world.Tag), Ct));
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Save", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_same_quantity_commits_without_a_save_and_keeps_the_ETag()
    {
        var world = new World();

        var done = Assert.IsType<ProcurementResult.Succeeded>(await Handlers(world).ChangeQuantityAsync(Change(world.Tag, "30.000"), Ct));

        Assert.Equal(["GetVariantId", "LockWarehouse", "LockRequest", "Unit", "Read", "Commit"], world.Calls);
        Assert.Equal(EntityTag.FromRowVersion([1]), done.Detail.ETag);
    }

    [Theory]
    [InlineData(null, "REQUIRED")]
    [InlineData("25", "INVALID_FORMAT")]
    [InlineData("0.000", "NOT_POSITIVE")]
    [InlineData("1000000000.000", "EXCEEDS_MAXIMUM")]
    public async Task Malformed_quantity_is_a_400_before_the_transaction(string? quantity, string code)
    {
        var world = new World { Status = ProcurementStatus.Rejected }; // would be a 409 if the shape were not checked first

        var invalid = Assert.IsType<ProcurementResult.Invalid>(await Handlers(world).ChangeQuantityAsync(Change(null, quantity), Ct));

        Assert.Equal(("quantity", code), (invalid.Issues.Single().Path, invalid.Issues.Single().Code));
        Assert.Empty(world.Calls);
    }

    [Fact]
    public async Task A_fraction_on_an_integral_unit_is_409_and_allowed_on_a_fractional_unit()
    {
        var world = new World();
        Assert.IsType<ProcurementResult.FractionNotAllowed>(await Handlers(world).ChangeQuantityAsync(Change(world.Tag, "2.500"), Ct));
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Save", StringComparison.Ordinal));

        world.Fractions = true;
        Assert.IsType<ProcurementResult.Succeeded>(await Handlers(world).ChangeQuantityAsync(Change(world.Tag, "2.500"), Ct));
        Assert.Equal(Q(2.5m), world.Quantity);
    }

    [Fact]
    public async Task A_busy_runner_is_a_busy_result()
    {
        Assert.IsType<ProcurementResult.Busy>(await Handlers(new World(), busy: true).ChangeQuantityAsync(Change(EntityTag.FromRowVersion([1])), Ct));
    }

    [Fact]
    public async Task Supplier_edit_checks_the_supplier_row_after_the_request_row_and_maps_the_conflicts()
    {
        var world = new World();
        var handlers = Handlers(world);

        var ok = await handlers.ChangeSupplierAsync(new ChangeProcurementSupplierCommand(User, 9, world.Tag, 7), Ct);

        Assert.IsType<ProcurementResult.Succeeded>(ok);
        Assert.Equal(["GetVariantId", "LockWarehouse", "LockRequest", "LockSupplier", "SaveSupplier:>7", "Read", "Commit"], world.Calls);

        world.Calls.Clear();
        world.Supplier = SupplierCheck.NotMapped;
        Assert.IsType<ProcurementResult.SupplierNotMapped>(await handlers.ChangeSupplierAsync(new ChangeProcurementSupplierCommand(User, 9, world.Tag, 8), Ct));
        world.Supplier = SupplierCheck.Inactive;
        Assert.IsType<ProcurementResult.SupplierInactive>(await handlers.ChangeSupplierAsync(new ChangeProcurementSupplierCommand(User, 9, world.Tag, 8), Ct));
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Save", StringComparison.Ordinal));
        Assert.Equal(7, world.SupplierId);
    }

    [Fact]
    public async Task Choosing_the_current_supplier_is_a_no_op_and_null_clears_without_a_supplier_check()
    {
        var world = new World { SupplierId = 7 };
        var handlers = Handlers(world);

        var same = Assert.IsType<ProcurementResult.Succeeded>(await handlers.ChangeSupplierAsync(new ChangeProcurementSupplierCommand(User, 9, world.Tag, 7), Ct));
        Assert.Equal(EntityTag.FromRowVersion([1]), same.Detail.ETag);
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Save", StringComparison.Ordinal) || c == "LockSupplier");

        world.Calls.Clear();
        Assert.IsType<ProcurementResult.Succeeded>(await handlers.ChangeSupplierAsync(new ChangeProcurementSupplierCommand(User, 9, world.Tag, null), Ct));
        Assert.Contains("SaveSupplier:7>", world.Calls);
        Assert.DoesNotContain("LockSupplier", world.Calls);
        Assert.Null(world.SupplierId);
    }

    [Fact]
    public async Task A_non_positive_supplier_id_is_a_400_before_the_transaction()
    {
        var world = new World();

        var invalid = Assert.IsType<ProcurementResult.Invalid>(await Handlers(world).ChangeSupplierAsync(new ChangeProcurementSupplierCommand(User, 9, world.Tag, 0), Ct));

        Assert.Equal("supplierId", invalid.Issues.Single().Path);
        Assert.Empty(world.Calls);
    }

    [Fact]
    public async Task Reject_trims_the_reason_validates_it_before_the_transaction_and_a_second_reject_is_an_invalid_transition()
    {
        var world = new World();
        var handlers = Handlers(world);

        foreach (var bad in new[] { null, "", "   ", new string('x', 501) })
        {
            var invalid = Assert.IsType<ProcurementResult.Invalid>(await handlers.RejectAsync(new RejectProcurementCommand(User, 9, world.Tag, bad), Ct));
            Assert.Equal("reason", invalid.Issues.Single().Path);
        }

        Assert.Empty(world.Calls);

        Assert.IsType<ProcurementResult.Succeeded>(await handlers.RejectAsync(new RejectProcurementCommand(User, 9, world.Tag, "  ordered by phone  "), Ct));
        Assert.Contains("SaveReject:ordered by phone", world.Calls);
        Assert.IsType<ProcurementResult.InvalidState>(await handlers.RejectAsync(new RejectProcurementCommand(User, 9, world.Tag, "again"), Ct));
    }
}

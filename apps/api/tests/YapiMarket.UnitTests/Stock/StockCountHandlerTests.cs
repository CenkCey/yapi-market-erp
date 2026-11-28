using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using static YapiMarket.UnitTests.Stock.StockTestData;

namespace YapiMarket.UnitTests.Stock;

/// <summary>
/// Handler tests of the four stock count writes with recording fakes (ADR-024, ADR-048 D3/D4/D5/D8): the exact check order, the call sequence (lock order), commit versus
/// rollback, idempotency mapping, ledger result mapping and the re-entrancy of the transaction delegate. The real transaction, locks and SQL are covered by the LocalDB
/// tests (pending until the StockCount mapping exists).
/// </summary>
public class StockCountHandlerTests
{
    private const long CountId = 8001;
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private sealed class TransientTestException : Exception;

    private sealed class World
    {
        public List<string> Calls { get; } = [];
        public bool CountExists { get; set; } = true;
        public StockCountStatus Status { get; set; } = StockCountStatus.Submitted;
        public int Version { get; set; } = 1;
        public IdempotencyBeginResult Begin { get; set; } = new IdempotencyBeginResult.Proceed();
        public LedgerPostResult? Ledger { get; set; }
        public bool ThrowTransientOnFirstLedgerCall { get; set; }
        public bool ThrowBusy { get; set; }
        public bool ThrowOpenConflictOnAdd { get; set; }
        public (int VariantId, StockLocationCode Location)? OpenLine { get; set; }
        public string? ReadETagOverride { get; set; }
        public StockCount? Current { get; set; }
        public List<StockMovement> Posted { get; } = [];
        public IdempotencyScope? BeginScope { get; set; }
        public string? BeginHash { get; set; }
        public List<StoredResponse> Completed { get; } = [];
        public List<int[]> ThresholdCalls { get; } = [];
        public List<ThresholdTrigger> Triggers { get; } = [];
        public int LedgerCalls { get; set; }
        public int SaveCalls { get; set; }

        /// <summary>Committed facts read under the lock. 10042 integral (shelf 5, warehouse 10), 10043 inactive integral, 10120 fractional (shelf 1.5, warehouse 20.5).</summary>
        public Dictionary<int, StockCountVariantInfo> Facts { get; } = new()
        {
            [10042] = new(true, false, Q("5.000"), Q("10.000")),
            [10043] = new(false, false, Q("0.000"), Q("0.000")),
            [10120] = new(true, true, Q("1.500"), Q("20.500")),
        };

        public EntityTag ETag => Tag(Version);

        public static EntityTag Tag(int version) =>
            EntityTag.TryParse($"\"v{version}\"", out var tag) ? tag : throw new InvalidOperationException();

        public StockCountHandlers Handlers() => new(
            new Runner(this), new Repository(this), new Existence(), new Variants(this), new LedgerFake(this), new Idempotency(this),
            new Reads(this), new Factory(this), new Threshold(this), new FixedClock());

        /// <summary>The counter is <see cref="User"/>; lines: 10042 shelf 5 to 3 (shortage 2), 10120 warehouse 10 to 12.5 (surplus 2.5), 10042 warehouse 7 to 7 (nothing).</summary>
        public StockCount LoadPersisted()
        {
            var count = StockCount.Create(
                [
                    new(10042, StockLocationCode.ShelfArea, Q("5.000"), Q("3.000"), StockCountReason.Damage, null),
                    new(10120, StockLocationCode.Warehouse, Q("10.000"), Q("12.500"), StockCountReason.Count, null),
                    new(10042, StockLocationCode.Warehouse, Q("7.000"), Q("7.000"), StockCountReason.Count, null),
                ], User, Now).Value;
            Persist(count);
            if (Status == StockCountStatus.Cancelled)
            {
                Assert.True(count.Cancel(User, Now).IsSuccess);
            }
            else if (Status == StockCountStatus.Approved)
            {
                Assert.True(count.Approve(OtherUser, Now).IsSuccess);
            }
            else if (Status == StockCountStatus.Rejected)
            {
                Assert.True(count.Reject(OtherUser, Now).IsSuccess);
            }

            return count;
        }

        public static void Persist(StockCount count)
        {
            count.Id = CountId;
            long next = 15000;
            foreach (var line in count.Lines)
            {
                line.Id = ++next;
            }
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Runner(World world) : ITransactionRunner
    {
        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default)
        {
            if (world.ThrowBusy)
            {
                throw new ServiceBusyException("busy");
            }

            for (var attempt = 1; ; attempt++)
            {
                TransactionOutcome<T> outcome;
                try
                {
                    outcome = await work(cancellationToken);
                }
                catch (TransientTestException) when (attempt == 1)
                {
                    world.Calls.Add("Retry");
                    continue;
                }

                world.Calls.Add(outcome.Commit ? "Commit" : "Rollback");
                return outcome.Result;
            }
        }
    }

    private sealed class Repository(World world) : IStockCountRepository
    {
        public Task<EntityTag> AddAsync(StockCount count, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Add");
            if (world.ThrowOpenConflictOnAdd)
            {
                throw new OpenCountLineConflictException();
            }

            World.Persist(count);
            world.Current = count;
            world.Version = 1;
            return Task.FromResult(world.ETag);
        }

        public Task<bool> ExistsAsync(long stockCountId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Exists");
            return Task.FromResult(world.CountExists && stockCountId == CountId);
        }

        public Task<VersionedStockCount?> GetForUpdateAsync(long stockCountId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("GetForUpdate");
            if (!world.CountExists || stockCountId != CountId)
            {
                return Task.FromResult<VersionedStockCount?>(null);
            }

            var count = world.LoadPersisted(); // a fresh instance per call, like a cleared change tracker
            world.Current = count;
            return Task.FromResult<VersionedStockCount?>(new VersionedStockCount(count, world.ETag));
        }

        public Task<EntityTag> SaveAsync(StockCount count, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Save");
            world.SaveCalls++;
            world.Current = count;
            world.Version++;
            return Task.FromResult(world.ETag);
        }

        public Task<(int VariantId, StockLocationCode Location)?> FindOpenLineAsync(
            IReadOnlyList<(int VariantId, StockLocationCode Location)> keys, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("FindOpen");
            return Task.FromResult(world.OpenLine is { } open && keys.Contains(open) ? world.OpenLine : null);
        }
    }

    /// <summary>Lock-free existence check: every variant of <see cref="StockTestData.Fractions"/> exists.</summary>
    private sealed class Existence : IVariantQuantityRules
    {
        public Task<IReadOnlyDictionary<int, bool>> GetAllowsFractionalAsync(IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<int, bool>>(Fractions.Where(p => variantIds.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value));

        public Task<IReadOnlyDictionary<int, bool>> LockAndGetAllowsFractionalAsync(IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The count handler locks through IStockCountVariantReader.");
    }

    private sealed class Variants(World world) : IStockCountVariantReader
    {
        public Task<IReadOnlyDictionary<int, StockCountVariantInfo>> LockAndGetAsync(IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockVariants");
            Assert.Equal(variantIds.Order().ToArray(), variantIds.ToArray()); // ascending, the contractual lock order
            return Task.FromResult<IReadOnlyDictionary<int, StockCountVariantInfo>>(world.Facts.Where(p => variantIds.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value));
        }
    }

    private sealed class LedgerFake(World world) : IStockLedger
    {
        public Task<bool> ReserveAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> ReleaseAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LedgerPostResult> PostAsync(IReadOnlyList<StockMovement> movements, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Ledger");
            world.LedgerCalls++;
            if (world.ThrowTransientOnFirstLedgerCall && world.LedgerCalls == 1)
            {
                throw new TransientTestException();
            }

            world.Posted.Clear();
            world.Posted.AddRange(movements);
            return Task.FromResult(world.Ledger ?? new LedgerPostResult.Posted(movements.Select((_, i) => (long)(9000 + i)).ToList()));
        }
    }

    private sealed class Idempotency(World world) : IIdempotencyStore
    {
        public Task<IdempotencyBeginResult> BeginAsync(IdempotencyScope scope, string requestHash, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Begin");
            world.BeginScope = scope;
            world.BeginHash = requestHash;
            return Task.FromResult(world.Begin);
        }

        public Task CompleteAsync(IdempotencyScope scope, string requestHash, StoredResponse response, DateTimeOffset createdAt, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Complete");
            world.Completed.Add(response);
            return Task.CompletedTask;
        }
    }

    private sealed class Reads(World world) : IStockCountReadQueries
    {
        public Task<StockCountDetail?> GetStockCountAsync(long stockCountId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Read");
            var c = world.Current!;
            var etag = world.ReadETagOverride is { } text && EntityTag.TryParse(text, out var forced) ? forced : world.ETag;
            return Task.FromResult<StockCountDetail?>(new StockCountDetail(
                c.Id, c.Status,
                c.Lines.Select(l => new StockCountLineView(
                    l.Id, l.VariantId, "SKU", "Family", new StockUnitSummary(1, "PCS", "Adet", false), true, l.Location, l.SystemQuantity, l.CountedQuantity, l.Reason, l.Note)).ToList(),
                Now, new UserSummary(User, "U"), c.ClosedAt, c.ClosedByUserId is { } id ? new UserSummary(id, "U") : null, etag));
        }

        public Task<PagedResult<StockCountListItem>> ListStockCountsAsync(StockCountListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Factory(World world) : IStoredResponseFactory
    {
        public StoredResponse ForPostedOpeningBalance(OpeningBalanceDetail document) => throw new NotSupportedException();

        public StoredResponse ForSale(SaleDetail sale, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForStockCount(StockCountDetail count, int statusCode)
        {
            world.Calls.Add("Factory");
            return new StoredResponse(statusCode, "application/json", $"{{\"stockCountId\":{count.StockCountId},\"status\":\"{count.Status}\"}}", count.ETag.ToHeaderValue());
        }

        public StoredResponse ForReplenishment(ReplenishmentRequestDetail request, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForReplenishmentShipment(ReplenishmentShipmentDetail shipment, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForPurchaseOrder(PurchaseOrderDetail order, int statusCode) => throw new NotSupportedException();
    }

    private sealed class Threshold(World world) : IStockThresholdEvaluator
    {
        public Task EvaluateAsync(IReadOnlyCollection<int> variantIds, ThresholdTrigger trigger, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Threshold");
            world.ThresholdCalls.Add(variantIds.ToArray());
            world.Triggers.Add(trigger);
            return Task.CompletedTask;
        }
    }

    private static StockCountLineRequest Req(int variantId = 10042, string location = "SHELF_AREA", string counted = "3.000", string reason = "COUNT", string? note = null) =>
        new(variantId, location, counted, reason, note);

    private static CreateStockCountCommand Create(
        string key = "key-1", bool shelf = true, bool warehouse = true, params StockCountLineRequest[] lines) =>
        new(User, key, lines.Length == 0 ? [Req()] : lines, shelf, warehouse);

    private static ApproveStockCountCommand Approve(EntityTag? ifMatch, string key = "key-1", Guid? by = null, long id = CountId) => new(by ?? OtherUser, id, ifMatch, key);

    private static RejectStockCountCommand Reject(EntityTag? ifMatch, Guid? by = null, long id = CountId) => new(by ?? OtherUser, id, ifMatch);

    private static CancelStockCountCommand Cancel(EntityTag? ifMatch, Guid? by = null, long id = CountId) => new(by ?? User, id, ifMatch);

    // ---------- create ----------

    [Fact]
    public async Task Create_runs_idempotency_then_locks_then_checks_then_inserts_then_stores_and_commits_without_touching_the_ledger()
    {
        var world = new World();

        var result = await world.Handlers().CreateAsync(Create("k", true, true, Req(10120, "WAREHOUSE", "12.500"), Req(10042, "SHELF_AREA", "3.000")), Ct);

        var stored = Assert.IsType<StockCountResult.Stored>(result);
        Assert.False(stored.Replayed);
        Assert.Equal(201, stored.Response.StatusCode);
        Assert.Equal(["Begin", "LockVariants", "FindOpen", "Add", "Read", "Factory", "Complete", "Commit"], world.Calls); // no Ledger, no Threshold: a count moves no stock
        Assert.Equal(new IdempotencyScope(User, "createStockCount", "k"), world.BeginScope);
        Assert.Single(world.Completed);
    }

    [Fact]
    public async Task Create_records_the_system_quantity_read_under_the_lock_per_location_and_orders_lines_by_variant_then_location()
    {
        var world = new World();

        await world.Handlers().CreateAsync(
            Create("k", true, true, Req(10120, "WAREHOUSE", "12.500"), Req(10042, "WAREHOUSE", "1.000"), Req(10042, "SHELF_AREA", "3.000")), Ct);

        Assert.Equal(
            [(10042, StockLocationCode.ShelfArea, "5.000"), (10042, StockLocationCode.Warehouse, "10.000"), (10120, StockLocationCode.Warehouse, "20.500")],
            world.Current!.Lines.Select(l => (l.VariantId, l.Location, l.SystemQuantity.ToString())));
        Assert.Equal(User, world.Current.CreatedByUserId);
        Assert.Equal(StockCountStatus.Submitted, world.Current.Status);
    }

    [Fact]
    public async Task Create_of_an_inactive_variant_is_allowed_its_stock_can_still_be_counted()
    {
        var world = new World();

        var result = await world.Handlers().CreateAsync(Create("k", true, true, Req(10043, "WAREHOUSE", "0.000")), Ct);

        Assert.IsType<StockCountResult.Stored>(result);
    }

    [Fact]
    public async Task Create_with_invalid_lines_is_400_without_entering_the_transaction()
    {
        var world = new World();

        var result = await world.Handlers().CreateAsync(
            Create("k", true, true, Req(99999), Req(10042, "TRANSIT"), Req(10043, "WAREHOUSE", "x"), Req(10120, "WAREHOUSE", "1.000", "OTHER")), Ct);

        var invalid = Assert.IsType<StockCountResult.Invalid>(result);
        Assert.Equal(
            ["lines[0].variantId", "lines[1].location", "lines[2].countedQuantity", "lines[3].note"],
            invalid.Issues.Select(i => i.Path).Order());
        Assert.Empty(world.Calls);
    }

    [Theory]
    [InlineData(false, true, "SHELF_AREA")]
    [InlineData(true, false, "WAREHOUSE")]
    [InlineData(false, false, "SHELF_AREA")]
    public async Task Create_checks_the_count_permission_per_line_location_403_before_any_lock(bool shelf, bool warehouse, string location)
    {
        var world = new World();

        var result = await world.Handlers().CreateAsync(Create("k", shelf, warehouse, Req(10042, location)), Ct);

        Assert.IsType<StockCountResult.Forbidden>(result);
        Assert.Empty(world.Calls);
    }

    [Fact]
    public async Task Create_with_both_locations_needs_both_permissions()
    {
        var shelfOnly = new World();
        var both = new World();

        Assert.IsType<StockCountResult.Forbidden>(await shelfOnly.Handlers().CreateAsync(
            Create("k", true, false, Req(10042, "SHELF_AREA"), Req(10042, "WAREHOUSE")), Ct));
        Assert.IsType<StockCountResult.Stored>(await both.Handlers().CreateAsync(
            Create("k", true, true, Req(10042, "SHELF_AREA"), Req(10042, "WAREHOUSE")), Ct));
    }

    [Fact]
    public async Task Create_validation_comes_before_the_permission_check()
    {
        var world = new World();

        var result = await world.Handlers().CreateAsync(Create("k", false, false, Req(99999, "WAREHOUSE")), Ct);

        Assert.IsType<StockCountResult.Invalid>(result);
    }

    [Fact]
    public async Task Create_replay_key_reused_and_busy_are_mapped_and_roll_back_without_locks()
    {
        var stored = new StoredResponse(201, "application/json", "{}", "\"v1\"");
        var replay = new World { Begin = new IdempotencyBeginResult.Replay(stored) };
        var reused = new World { Begin = new IdempotencyBeginResult.KeyReused() };
        var busy = new World { Begin = new IdempotencyBeginResult.Busy() };

        Assert.True(Assert.IsType<StockCountResult.Stored>(await replay.Handlers().CreateAsync(Create(), Ct)).Replayed);
        Assert.IsType<StockCountResult.KeyReused>(await reused.Handlers().CreateAsync(Create(), Ct));
        Assert.IsType<StockCountResult.Busy>(await busy.Handlers().CreateAsync(Create(), Ct));
        Assert.All(new[] { replay, reused, busy }, w => Assert.Equal(["Begin", "Rollback"], w.Calls));
    }

    [Fact]
    public async Task Create_fraction_on_an_integral_unit_is_409_naming_the_first_variant_and_writes_nothing()
    {
        var world = new World();

        var result = await world.Handlers().CreateAsync(Create("k", true, true, Req(10120, "WAREHOUSE", "1.500"), Req(10042, "SHELF_AREA", "1.500")), Ct);

        Assert.Equal(10042, Assert.IsType<StockCountResult.FractionNotAllowed>(result).VariantId);
        Assert.DoesNotContain("Add", world.Calls);
        Assert.Equal("Rollback", world.Calls[^1]);
    }

    [Fact]
    public async Task Create_on_an_open_variant_and_location_is_count_pending_409_and_writes_nothing()
    {
        var world = new World { OpenLine = (10042, StockLocationCode.Warehouse) };

        var result = await world.Handlers().CreateAsync(Create("k", true, true, Req(10042, "SHELF_AREA"), Req(10042, "WAREHOUSE")), Ct);

        var pending = Assert.IsType<StockCountResult.CountPending>(result);
        Assert.Equal((10042, StockLocationCode.Warehouse), (pending.VariantId, pending.Location));
        Assert.Equal(["Begin", "LockVariants", "FindOpen", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Create_the_same_variant_at_another_location_is_not_pending()
    {
        var world = new World { OpenLine = (10042, StockLocationCode.Warehouse) };

        var result = await world.Handlers().CreateAsync(Create("k", true, true, Req(10042, "SHELF_AREA")), Ct);

        Assert.IsType<StockCountResult.Stored>(result);
    }

    [Fact]
    public async Task Create_read_back_that_does_not_match_the_saved_etag_is_a_defect_and_stores_nothing()
    {
        var world = new World { ReadETagOverride = "\"other\"" };

        var result = await world.Handlers().CreateAsync(Create(), Ct);

        Assert.IsType<StockCountResult.Defect>(result);
        Assert.Empty(world.Completed);
        Assert.Equal("Rollback", world.Calls[^1]);
    }

    [Fact]
    public async Task Create_survives_a_deadlock_retry_and_commits_exactly_once()
    {
        var world = new World();
        var sawRetry = false;
        // The ledger is not used by create, so the transient fault is injected through the first variant lock instead.
        var handlers = new StockCountHandlers(
            new Runner(world), new Repository(world), new Existence(), new FlakyVariants(world, () => sawRetry, () => sawRetry = true), new LedgerFake(world),
            new Idempotency(world), new Reads(world), new Factory(world), new Threshold(world), new FixedClock());

        var result = await handlers.CreateAsync(Create(), Ct);

        Assert.False(Assert.IsType<StockCountResult.Stored>(result).Replayed);
        Assert.Equal(1, world.Calls.Count(c => c == "Commit"));
        Assert.Contains("Retry", world.Calls);
        Assert.Single(world.Completed);
    }

    private sealed class FlakyVariants(World world, Func<bool> alreadyFailed, Action markFailed) : IStockCountVariantReader
    {
        public Task<IReadOnlyDictionary<int, StockCountVariantInfo>> LockAndGetAsync(IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default)
        {
            if (!alreadyFailed())
            {
                markFailed();
                throw new TransientTestException();
            }

            return new Variants(world).LockAndGetAsync(variantIds, cancellationToken);
        }
    }

    [Fact]
    public async Task Create_busy_runner_maps_to_busy()
    {
        var world = new World { ThrowBusy = true };

        Assert.IsType<StockCountResult.Busy>(await world.Handlers().CreateAsync(Create(), Ct));
    }

    [Fact]
    public async Task Create_hash_ignores_the_line_order_and_covers_the_content()
    {
        var a = new World();
        var b = new World();
        var c = new World();

        await a.Handlers().CreateAsync(Create("k", true, true, Req(10042, "SHELF_AREA", "3.000"), Req(10120, "WAREHOUSE", "1.000")), Ct);
        await b.Handlers().CreateAsync(Create("k", true, true, Req(10120, "WAREHOUSE", "1.000"), Req(10042, "SHELF_AREA", "3.000")), Ct);
        await c.Handlers().CreateAsync(Create("k", true, true, Req(10042, "SHELF_AREA", "4.000"), Req(10120, "WAREHOUSE", "1.000")), Ct);

        Assert.Equal(a.BeginHash, b.BeginHash);
        Assert.NotEqual(a.BeginHash, c.BeginHash);
        Assert.Matches("^[0-9a-f]{64}$", a.BeginHash!);
    }

    // ---------- approve ----------

    [Fact]
    public async Task Approve_without_if_match_is_404_or_428_from_the_lock_free_existence_check()
    {
        var known = new World();
        var unknown = new World { CountExists = false };

        Assert.IsType<StockCountResult.PreconditionRequired>(await known.Handlers().ApproveAsync(Approve(null), Ct));
        Assert.IsType<StockCountResult.NotFound>(await unknown.Handlers().ApproveAsync(Approve(null), Ct));

        Assert.Equal(["Exists", "Rollback"], known.Calls);
        Assert.Equal(["Exists", "Rollback"], unknown.Calls);
    }

    [Fact]
    public async Task Approve_unknown_count_with_if_match_is_404_after_the_locking_read()
    {
        var world = new World { CountExists = false };

        Assert.IsType<StockCountResult.NotFound>(await world.Handlers().ApproveAsync(Approve(World.Tag(1)), Ct));
        Assert.Equal(["GetForUpdate", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Approve_by_the_counter_is_four_eyes_required_before_idempotency_etag_and_state()
    {
        var world = new World { Status = StockCountStatus.Approved, Version = 2 };

        var result = await world.Handlers().ApproveAsync(Approve(World.Tag(1), by: User), Ct);

        Assert.IsType<StockCountResult.FourEyesRequired>(result);
        Assert.Equal(["GetForUpdate", "Rollback"], world.Calls); // no Begin: the stale tag and the closed state are not even looked at
    }

    [Fact]
    public async Task Approve_replay_returns_the_stored_response_and_writes_nothing()
    {
        var stored = new StoredResponse(200, "application/json", "{}", "\"v2\"");
        var world = new World { Begin = new IdempotencyBeginResult.Replay(stored) };

        var result = await world.Handlers().ApproveAsync(Approve(World.Tag(1)), Ct);

        Assert.True(Assert.IsType<StockCountResult.Stored>(result).Replayed);
        Assert.Equal(["GetForUpdate", "Begin", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Approve_key_reused_and_busy_are_mapped_and_roll_back()
    {
        var reused = new World { Begin = new IdempotencyBeginResult.KeyReused() };
        var busy = new World { Begin = new IdempotencyBeginResult.Busy() };

        Assert.IsType<StockCountResult.KeyReused>(await reused.Handlers().ApproveAsync(Approve(World.Tag(1)), Ct));
        Assert.IsType<StockCountResult.Busy>(await busy.Handlers().ApproveAsync(Approve(World.Tag(1)), Ct));
        Assert.DoesNotContain("Ledger", reused.Calls.Concat(busy.Calls));
    }

    [Fact]
    public async Task Approve_stale_etag_is_409_before_the_state_and_the_ledger()
    {
        var world = new World { Status = StockCountStatus.Approved, Version = 2 };

        var result = await world.Handlers().ApproveAsync(Approve(World.Tag(1)), Ct);

        Assert.IsType<StockCountResult.Stale>(result);
        Assert.Equal(["GetForUpdate", "Begin", "Rollback"], world.Calls);
    }

    [Theory]
    [InlineData(StockCountStatus.Approved)]
    [InlineData(StockCountStatus.Rejected)]
    [InlineData(StockCountStatus.Cancelled)]
    public async Task Approve_of_a_closed_count_with_the_current_etag_is_invalid_state_and_posts_nothing(StockCountStatus status)
    {
        var world = new World { Status = status, Version = 2 };

        var result = await world.Handlers().ApproveAsync(Approve(World.Tag(2)), Ct);

        Assert.IsType<StockCountResult.InvalidState>(result);
        Assert.DoesNotContain("Ledger", world.Calls);
        Assert.DoesNotContain("Save", world.Calls);
        Assert.Equal("Rollback", world.Calls[^1]);
    }

    [Fact]
    public async Task Approve_posts_only_the_differences_then_threshold_then_saves_and_commits_with_the_new_etag()
    {
        var world = new World();

        var result = await world.Handlers().ApproveAsync(Approve(World.Tag(1), "k2"), Ct);

        var stored = Assert.IsType<StockCountResult.Stored>(result);
        Assert.False(stored.Replayed);
        Assert.Equal(200, stored.Response.StatusCode);
        Assert.Equal("\"v2\"", stored.Response.ETag);
        Assert.Equal(["GetForUpdate", "Begin", "Ledger", "Threshold", "Save", "Read", "Factory", "Complete", "Commit"], world.Calls);
        Assert.Equal(new IdempotencyScope(OtherUser, "approveStockCount", "k2"), world.BeginScope);
        Assert.Equal(RequestHash.ForStockCountApprove(CountId), world.BeginHash);
        Assert.Equal(
            [(10042, StockLocationCode.ShelfArea, StockLocationCode.Adjustment, "2.000"), (10120, StockLocationCode.Adjustment, StockLocationCode.Warehouse, "2.500")],
            world.Posted.Select(m => (m.VariantId, m.From, m.To, m.Quantity.ToString()))); // the 7 -> 7 line posts nothing
        Assert.All(world.Posted, m => Assert.Equal((MovementType.Adjustment, OtherUser), (m.Type, m.CreatedByUserId)));
        Assert.Equal([10042, 10120], world.ThresholdCalls.Single());
        Assert.Equal(ReplenishmentTriggerType.CountApproval, world.Triggers.Single().Type);
        Assert.Equal(StockCountStatus.Approved, world.Current!.Status);
    }

    [Fact]
    public async Task Approve_of_a_count_without_differences_skips_the_ledger_and_the_threshold_but_still_approves()
    {
        var world = new World();
        // Same shape, all differences zero: counted equals system on every line.
        var handlers = new StockCountHandlers(
            new Runner(world), new ZeroDifferenceRepository(world), new Existence(), new Variants(world), new LedgerFake(world), new Idempotency(world),
            new Reads(world), new Factory(world), new Threshold(world), new FixedClock());

        var result = await handlers.ApproveAsync(Approve(World.Tag(1)), Ct);

        Assert.IsType<StockCountResult.Stored>(result);
        Assert.Equal(["Begin", "Save", "Read", "Factory", "Complete", "Commit"], world.Calls.Where(c => c != "GetForUpdate"));
        Assert.Equal(0, world.LedgerCalls);
        Assert.Empty(world.ThresholdCalls);
    }

    private sealed class ZeroDifferenceRepository(World world) : IStockCountRepository
    {
        private readonly Repository _inner = new(world);

        public Task<EntityTag> AddAsync(StockCount count, CancellationToken cancellationToken = default) => _inner.AddAsync(count, cancellationToken);

        public Task<bool> ExistsAsync(long stockCountId, CancellationToken cancellationToken = default) => _inner.ExistsAsync(stockCountId, cancellationToken);

        public Task<VersionedStockCount?> GetForUpdateAsync(long stockCountId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("GetForUpdate");
            var count = StockCount.Create([new(10042, StockLocationCode.ShelfArea, Q("5.000"), Q("5.000"), StockCountReason.Count, null)], User, Now).Value;
            World.Persist(count);
            world.Current = count;
            return Task.FromResult<VersionedStockCount?>(new VersionedStockCount(count, world.ETag));
        }

        public Task<EntityTag> SaveAsync(StockCount count, CancellationToken cancellationToken = default) => _inner.SaveAsync(count, cancellationToken);

        public Task<(int VariantId, StockLocationCode Location)?> FindOpenLineAsync(
            IReadOnlyList<(int VariantId, StockLocationCode Location)> keys, CancellationToken cancellationToken = default) => _inner.FindOpenLineAsync(keys, cancellationToken);
    }

    [Fact]
    public async Task Approve_ledger_shortage_is_409_insufficient_stock_naming_the_location_and_nothing_is_saved_or_stored()
    {
        var world = new World { Ledger = new LedgerPostResult.InsufficientStock(10042, StockLocationCode.ShelfArea, Q("2.000")) };

        var result = await world.Handlers().ApproveAsync(Approve(World.Tag(1)), Ct);

        var shortage = Assert.IsType<StockCountResult.InsufficientStock>(result);
        Assert.Equal((10042, StockLocationCode.ShelfArea), (shortage.VariantId, shortage.Location));
        Assert.DoesNotContain("Save", world.Calls);
        Assert.DoesNotContain("Threshold", world.Calls);
        Assert.Empty(world.Completed);
        Assert.Equal("Rollback", world.Calls[^1]);
    }

    [Fact]
    public async Task Approve_any_other_ledger_refusal_is_a_defect()
    {
        var world = new World { Ledger = new LedgerPostResult.Invalid(new DomainError(StockErrorCodes.BalanceInvariantViolation, "x")) };

        Assert.IsType<StockCountResult.Defect>(await world.Handlers().ApproveAsync(Approve(World.Tag(1)), Ct));
        Assert.Empty(world.Completed);
    }

    [Fact]
    public async Task Approve_balance_overflow_is_a_client_visible_result_not_a_defect()
    {
        var world = new World { Ledger = new LedgerPostResult.Invalid(new DomainError(StockErrorCodes.QuantityOverflow, "OnHand would exceed decimal(18,3).")) };

        var result = await world.Handlers().ApproveAsync(Approve(World.Tag(1)), Ct);

        Assert.IsType<StockCountResult.QuantityOverflow>(result);
        Assert.DoesNotContain("Save", world.Calls);
        Assert.Empty(world.Completed);
        Assert.Equal("Rollback", world.Calls[^1]);
    }

    [Fact]
    public async Task Create_unique_index_backstop_is_count_pending_not_a_server_error()
    {
        var world = new World { ThrowOpenConflictOnAdd = true };

        var result = await world.Handlers().CreateAsync(Create("k", true, true, Req(10120, "WAREHOUSE", "1.000"), Req(10042, "SHELF_AREA", "3.000")), Ct);

        var pending = Assert.IsType<StockCountResult.CountPending>(result);
        Assert.Equal((10042, StockLocationCode.ShelfArea), (pending.VariantId, pending.Location));
        Assert.Equal("Rollback", world.Calls[^1]);
        Assert.Empty(world.Completed);
    }

    [Fact]
    public async Task Approve_survives_a_deadlock_retry_and_commits_exactly_once()
    {
        var world = new World { ThrowTransientOnFirstLedgerCall = true };

        var result = await world.Handlers().ApproveAsync(Approve(World.Tag(1)), Ct);

        Assert.False(Assert.IsType<StockCountResult.Stored>(result).Replayed);
        Assert.Equal(1, world.Calls.Count(c => c == "Commit"));
        Assert.Contains("Retry", world.Calls);
        Assert.Equal(2, world.LedgerCalls);
        Assert.Single(world.Completed);
    }

    [Fact]
    public async Task Approve_hash_covers_the_count_but_not_if_match_or_the_user()
    {
        var a = new World();
        var b = new World { Version = 7 };

        await a.Handlers().ApproveAsync(Approve(World.Tag(1)), Ct);
        await b.Handlers().ApproveAsync(Approve(World.Tag(7)), Ct);

        Assert.Equal(a.BeginHash, b.BeginHash);
    }

    // ---------- reject ----------

    [Fact]
    public async Task Reject_without_if_match_is_404_or_428()
    {
        var known = new World();
        var unknown = new World { CountExists = false };

        Assert.IsType<StockCountResult.PreconditionRequired>(await known.Handlers().RejectAsync(Reject(null), Ct));
        Assert.IsType<StockCountResult.NotFound>(await unknown.Handlers().RejectAsync(Reject(null), Ct));
    }

    [Fact]
    public async Task Reject_by_the_counter_is_four_eyes_required_before_the_etag_check()
    {
        var world = new World();

        Assert.IsType<StockCountResult.FourEyesRequired>(await world.Handlers().RejectAsync(Reject(World.Tag(99), by: User), Ct));
        Assert.Equal(["GetForUpdate", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Reject_stale_etag_then_state_then_success_without_ledger_or_idempotency()
    {
        var stale = new World { Version = 2 };
        var closed = new World { Status = StockCountStatus.Cancelled, Version = 2 };
        var ok = new World();

        Assert.IsType<StockCountResult.Stale>(await stale.Handlers().RejectAsync(Reject(World.Tag(1)), Ct));
        Assert.IsType<StockCountResult.InvalidState>(await closed.Handlers().RejectAsync(Reject(World.Tag(2)), Ct));
        var stored = Assert.IsType<StockCountResult.Stored>(await ok.Handlers().RejectAsync(Reject(World.Tag(1)), Ct));

        Assert.Equal(200, stored.Response.StatusCode);
        Assert.Equal(["GetForUpdate", "Save", "Read", "Factory", "Commit"], ok.Calls);
        Assert.Equal(0, ok.LedgerCalls);
        Assert.Empty(ok.Completed); // no idempotency record for reject
        Assert.Equal(StockCountStatus.Rejected, ok.Current!.Status);
    }

    // ---------- cancel ----------

    [Fact]
    public async Task Cancel_by_someone_else_is_403_forbidden_before_the_etag_check()
    {
        var world = new World();

        Assert.IsType<StockCountResult.Forbidden>(await world.Handlers().CancelAsync(Cancel(World.Tag(99), by: OtherUser), Ct));
        Assert.Equal(["GetForUpdate", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Cancel_by_the_counter_frees_the_lines_and_commits_without_ledger_or_idempotency()
    {
        var world = new World();

        var result = await world.Handlers().CancelAsync(Cancel(World.Tag(1)), Ct);

        Assert.Equal(200, Assert.IsType<StockCountResult.Stored>(result).Response.StatusCode);
        Assert.Equal(["GetForUpdate", "Save", "Read", "Factory", "Commit"], world.Calls);
        Assert.Equal(StockCountStatus.Cancelled, world.Current!.Status);
        Assert.All(world.Current.Lines, l => Assert.False(l.IsOpen));
        Assert.Equal(0, world.LedgerCalls);
    }

    [Fact]
    public async Task Cancel_without_if_match_stale_and_closed_are_mapped()
    {
        var none = new World();
        var stale = new World { Version = 2 };
        var closed = new World { Status = StockCountStatus.Approved, Version = 2 };

        Assert.IsType<StockCountResult.PreconditionRequired>(await none.Handlers().CancelAsync(Cancel(null), Ct));
        Assert.IsType<StockCountResult.Stale>(await stale.Handlers().CancelAsync(Cancel(World.Tag(1)), Ct));
        Assert.IsType<StockCountResult.InvalidState>(await closed.Handlers().CancelAsync(Cancel(World.Tag(2)), Ct));
    }

    [Fact]
    public async Task Decisions_on_busy_runner_map_to_busy()
    {
        var world = new World { ThrowBusy = true };

        Assert.IsType<StockCountResult.Busy>(await world.Handlers().ApproveAsync(Approve(World.Tag(1)), Ct));
        Assert.IsType<StockCountResult.Busy>(await world.Handlers().RejectAsync(Reject(World.Tag(1)), Ct));
        Assert.IsType<StockCountResult.Busy>(await world.Handlers().CancelAsync(Cancel(World.Tag(1)), Ct));
    }
}

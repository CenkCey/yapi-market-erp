using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using static YapiMarket.UnitTests.Stock.StockTestData;

namespace YapiMarket.UnitTests.Stock;

/// <summary>
/// Handler tests of createSale and cancelSale with recording fakes (ADR-048 D4/D5): the exact check order, the call sequence (lock order), commit versus
/// rollback, idempotency mapping, ledger result mapping and the re-entrancy of the transaction delegate. The real transaction, locks and SQL are covered by the
/// LocalDB tests (pending until the Sales mapping exists).
/// </summary>
public class SaleHandlerTests
{
    private const long SaleId = 9001;
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private sealed class TransientTestException : Exception;

    private sealed class World
    {
        public List<string> Calls { get; } = [];
        public bool SaleExists { get; set; } = true;
        public SaleStatus Status { get; set; } = SaleStatus.Completed;
        public int Version { get; set; } = 1;
        public IdempotencyBeginResult Begin { get; set; } = new IdempotencyBeginResult.Proceed();
        public LedgerPostResult? Ledger { get; set; }
        public bool ThrowTransientOnFirstLedgerCall { get; set; }
        public bool ThrowBusy { get; set; }
        public string? ReadETagOverride { get; set; }
        public Sale? Current { get; set; }
        public List<StockMovement> Posted { get; } = [];
        public IdempotencyScope? BeginScope { get; set; }
        public string? BeginHash { get; set; }
        public List<StoredResponse> Completed { get; } = [];
        public List<int[]> ThresholdCalls { get; } = [];
        public List<ThresholdTrigger> Triggers { get; } = [];
        public int LedgerCalls { get; set; }

        /// <summary>Committed facts read under the lock. 10042 integral 245.50, 10043 INACTIVE, 10120 fractional 20.50.</summary>
        public Dictionary<int, SaleVariantInfo> Facts { get; } = new()
        {
            [10042] = new(true, false, 245.50m),
            [10043] = new(false, false, 10.00m),
            [10120] = new(true, true, 20.50m),
        };

        public EntityTag ETag => Tag(Version);

        public static EntityTag Tag(int version) =>
            EntityTag.TryParse($"\"v{version}\"", out var tag) ? tag : throw new InvalidOperationException();

        public SaleHandlers Handlers() => new(
            new Runner(this), new Repository(this), new Existence(), new Variants(this), new LedgerFake(this), new Idempotency(this),
            new Reads(this), new Factory(this), new Threshold(this), new FixedClock());

        public Sale LoadPersisted()
        {
            var sale = Sale.Create([new SaleLineInput(10042, Q("2.000"), 245.50m), new SaleLineInput(10120, Q("1.500"), 20.50m)], User, Now).Value;
            Persist(sale);
            if (Status == SaleStatus.Cancelled)
            {
                Assert.True(sale.Cancel(User, "earlier", Now, sale.Lines.ToDictionary(l => l.Id, l => l.Id + 100000)).IsSuccess);
            }

            return sale;
        }

        public static void Persist(Sale sale)
        {
            sale.Id = SaleId;
            long next = 12000;
            foreach (var line in sale.Lines)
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
                    world.Calls.Add("Retry"); // like a deadlock victim: the whole delegate runs again from the start
                    continue;
                }

                world.Calls.Add(outcome.Commit ? "Commit" : "Rollback");
                return outcome.Result;
            }
        }
    }

    private sealed class Repository(World world) : ISaleRepository
    {
        public Task<EntityTag> AddAsync(Sale sale, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Add");
            World.Persist(sale);
            world.Current = sale;
            world.Version = 1;
            return Task.FromResult(world.ETag);
        }

        public Task<bool> ExistsAsync(long saleId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Exists");
            return Task.FromResult(world.SaleExists && saleId == SaleId);
        }

        public Task<VersionedSale?> GetForUpdateAsync(long saleId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("GetForUpdate");
            if (!world.SaleExists || saleId != SaleId)
            {
                return Task.FromResult<VersionedSale?>(null);
            }

            var sale = world.LoadPersisted(); // a fresh instance per call, like a cleared change tracker
            world.Current = sale;
            return Task.FromResult<VersionedSale?>(new VersionedSale(sale, world.ETag));
        }

        public Task<EntityTag> SaveAsync(Sale sale, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Save");
            world.Current = sale;
            world.Version++;
            return Task.FromResult(world.ETag);
        }

        public Task<IReadOnlyDictionary<long, long>> GetSaleMovementIdsAsync(long saleId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("MovementIds");
            return Task.FromResult<IReadOnlyDictionary<long, long>>(world.Current!.Lines.ToDictionary(l => l.Id, l => l.Id + 100000));
        }
    }

    /// <summary>Lock-free existence check: every variant of <see cref="StockTestData.Fractions"/> exists.</summary>
    private sealed class Existence : IVariantQuantityRules
    {
        public Task<IReadOnlyDictionary<int, bool>> GetAllowsFractionalAsync(IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<int, bool>>(Fractions.Where(p => variantIds.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value));

        public Task<IReadOnlyDictionary<int, bool>> LockAndGetAllowsFractionalAsync(IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The sale handler locks through ISaleVariantReader.");
    }

    private sealed class Variants(World world) : ISaleVariantReader
    {
        public Task<IReadOnlyDictionary<int, SaleVariantInfo>> LockAndGetAsync(IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockVariants");
            Assert.Equal(variantIds.Order().ToArray(), variantIds.ToArray()); // ascending, the contractual lock order
            return Task.FromResult<IReadOnlyDictionary<int, SaleVariantInfo>>(world.Facts.Where(p => variantIds.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value));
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

    private sealed class Reads(World world) : ISaleReadQueries
    {
        public Task<SaleDetail?> GetSaleAsync(long saleId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Read");
            var s = world.Current!;
            var etag = world.ReadETagOverride is { } text && EntityTag.TryParse(text, out var forced) ? forced : world.ETag;
            return Task.FromResult<SaleDetail?>(new SaleDetail(
                s.Id, s.Status,
                s.Lines.Select(l => new SaleLineView(l.Id, l.VariantId, "SKU", "Family", new StockUnitSummary(1, "PCS", "Adet", false), true, l.Quantity, l.UnitPrice)).ToList(),
                Now, new UserSummary(User, "U"), s.CancelledAt, s.CancelledByUserId is { } c ? new UserSummary(c, "U") : null, s.CancelReason, etag));
        }

        public Task<PagedResult<SaleListItem>> ListSalesAsync(SaleListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Factory(World world) : IStoredResponseFactory
    {
        public StoredResponse ForPostedOpeningBalance(OpeningBalanceDetail document) => throw new NotSupportedException();

        public StoredResponse ForStockCount(StockCountDetail count, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForReplenishment(ReplenishmentRequestDetail request, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForReplenishmentShipment(ReplenishmentShipmentDetail shipment, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForPurchaseOrder(PurchaseOrderDetail order, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForSale(SaleDetail sale, int statusCode)
        {
            world.Calls.Add("Factory");
            return new StoredResponse(statusCode, "application/json", $"{{\"saleId\":{sale.SaleId},\"status\":\"{sale.Status}\"}}", sale.ETag.ToHeaderValue());
        }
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

    private static CreateSaleCommand Create(string key = "key-1", params SaleLineRequest[] lines) =>
        new(User, key, lines.Length == 0 ? [new SaleLineRequest(10042, "2.000")] : lines);

    private static CancelSaleCommand Cancel(EntityTag? ifMatch, string key = "key-1", string? reason = "Customer changed mind", long saleId = SaleId) =>
        new(User, saleId, ifMatch, key, reason);

    // ---------- create ----------

    [Fact]
    public async Task Create_runs_idempotency_then_locks_then_writes_then_threshold_then_stores_and_commits()
    {
        var world = new World();

        var result = await world.Handlers().CreateAsync(Create("k", new SaleLineRequest(10120, "1.500"), new SaleLineRequest(10042, "2.000")), Ct);

        var stored = Assert.IsType<SaleResult.Stored>(result);
        Assert.False(stored.Replayed);
        Assert.Equal(201, stored.Response.StatusCode);
        Assert.Equal(["Begin", "LockVariants", "Add", "Ledger", "Threshold", "Read", "Factory", "Complete", "Commit"], world.Calls);
        Assert.Equal(new IdempotencyScope(User, "createSale", "k"), world.BeginScope);
        Assert.Equal([10042, 10120], world.ThresholdCalls.Single());
        Assert.Equal(ReplenishmentTriggerType.Sale, world.Triggers.Single().Type);
        Assert.Single(world.Completed);
    }

    [Fact]
    public async Task Create_writes_sale_movements_from_shelf_to_customer_and_copies_the_price_read_under_the_lock()
    {
        var world = new World();

        await world.Handlers().CreateAsync(Create("k", new SaleLineRequest(10120, "1.500"), new SaleLineRequest(10042, "2.000")), Ct);

        Assert.Equal([10042, 10120], world.Posted.Select(m => m.VariantId));
        Assert.All(world.Posted, m => Assert.Equal((MovementType.Sale, StockLocationCode.ShelfArea, StockLocationCode.Customer), (m.Type, m.From, m.To)));
        Assert.Equal(245.50m, world.Current!.Lines.Single(l => l.VariantId == 10042).UnitPrice);
        Assert.Equal(20.50m, world.Current.Lines.Single(l => l.VariantId == 10120).UnitPrice);
        Assert.Equal(User, world.Current.CreatedByUserId);
    }

    [Fact]
    public async Task Create_with_invalid_lines_is_400_without_entering_the_transaction()
    {
        var world = new World();

        var result = await world.Handlers().CreateAsync(
            Create("k", new SaleLineRequest(99999, "1.000"), new SaleLineRequest(10042, "0.000"), new SaleLineRequest(10043, "x")), Ct);

        var invalid = Assert.IsType<SaleResult.Invalid>(result);
        Assert.Equal(
            ["lines[0].variantId", "lines[1].quantity", "lines[2].quantity"],
            invalid.Issues.Select(i => i.Path).Order());
        Assert.Empty(world.Calls);
    }

    [Fact]
    public async Task Create_without_lines_or_with_a_null_line_reports_the_contract_keys()
    {
        var world = new World();

        var missing = await world.Handlers().CreateAsync(new CreateSaleCommand(User, "k", null), Ct);
        var nullLine = await world.Handlers().CreateAsync(new CreateSaleCommand(User, "k", [null!]), Ct);

        Assert.Equal("lines", Assert.Single(Assert.IsType<SaleResult.Invalid>(missing).Issues).Path);
        Assert.Equal("lines[0]", Assert.Single(Assert.IsType<SaleResult.Invalid>(nullLine).Issues).Path);
    }

    [Fact]
    public async Task Create_duplicate_variant_is_400_on_the_later_occurrence()
    {
        var world = new World();

        var result = await world.Handlers().CreateAsync(Create("k", new SaleLineRequest(10042, "1.000"), new SaleLineRequest(10042, "2.000")), Ct);

        var issue = Assert.Single(Assert.IsType<SaleResult.Invalid>(result).Issues);
        Assert.Equal(("lines[1].variantId", ValidationIssueCodes.Duplicate), (issue.Path, issue.Code));
    }

    [Fact]
    public async Task Create_replay_returns_the_stored_response_and_writes_nothing()
    {
        var stored = new StoredResponse(201, "application/json", "{\"saleId\":9001}", "\"v1\"");
        var world = new World { Begin = new IdempotencyBeginResult.Replay(stored) };

        var result = await world.Handlers().CreateAsync(Create(), Ct);

        var replay = Assert.IsType<SaleResult.Stored>(result);
        Assert.True(replay.Replayed);
        Assert.Same(stored, replay.Response);
        Assert.Equal(["Begin", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Create_key_reused_and_idempotency_busy_roll_back_before_any_lock()
    {
        var reused = new World { Begin = new IdempotencyBeginResult.KeyReused() };
        var busy = new World { Begin = new IdempotencyBeginResult.Busy() };

        Assert.IsType<SaleResult.KeyReused>(await reused.Handlers().CreateAsync(Create(), Ct));
        Assert.IsType<SaleResult.Busy>(await busy.Handlers().CreateAsync(Create(), Ct));

        Assert.Equal(["Begin", "Rollback"], reused.Calls);
        Assert.Equal(["Begin", "Rollback"], busy.Calls);
    }

    [Fact]
    public async Task Create_runner_busy_is_mapped_to_busy()
    {
        var world = new World { ThrowBusy = true };

        Assert.IsType<SaleResult.Busy>(await world.Handlers().CreateAsync(Create(), Ct));
    }

    [Fact]
    public async Task Create_inactive_variant_is_409_naming_the_first_one_and_nothing_is_written()
    {
        var world = new World();

        var result = await world.Handlers().CreateAsync(Create("k", new SaleLineRequest(10120, "1.500"), new SaleLineRequest(10043, "1.000")), Ct);

        Assert.Equal(10043, Assert.IsType<SaleResult.VariantInactive>(result).VariantId);
        Assert.Equal(["Begin", "LockVariants", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Create_fraction_on_an_integral_unit_is_409_judged_on_the_committed_unit()
    {
        var world = new World();
        world.Facts[10120] = new SaleVariantInfo(true, false, 20.50m); // the unit changed to integral after validation

        var result = await world.Handlers().CreateAsync(Create("k", new SaleLineRequest(10120, "1.500")), Ct);

        Assert.Equal(10120, Assert.IsType<SaleResult.FractionNotAllowed>(result).VariantId);
        Assert.Equal(["Begin", "LockVariants", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Create_inactive_variant_is_checked_before_the_ledger_is_reached()
    {
        var world = new World();
        world.Ledger = new LedgerPostResult.InsufficientStock(10042, StockLocationCode.ShelfArea, Q("1.000"));

        var inactive = await world.Handlers().CreateAsync(Create("k", new SaleLineRequest(10042, "1.000"), new SaleLineRequest(10043, "1.000")), Ct);

        Assert.IsType<SaleResult.VariantInactive>(inactive);
        Assert.DoesNotContain("Ledger", world.Calls);
    }

    [Fact]
    public async Task Create_insufficient_stock_is_409_names_the_variant_and_rolls_back_the_inserted_sale()
    {
        var world = new World { Ledger = new LedgerPostResult.InsufficientStock(10042, StockLocationCode.ShelfArea, Q("2.000")) };

        var result = await world.Handlers().CreateAsync(Create(), Ct);

        Assert.Equal(10042, Assert.IsType<SaleResult.InsufficientStock>(result).VariantId);
        Assert.Equal(["Begin", "LockVariants", "Add", "Ledger", "Rollback"], world.Calls);
        Assert.Empty(world.Completed);
        Assert.Empty(world.ThresholdCalls);
    }

    [Fact]
    public async Task Create_any_other_ledger_refusal_is_a_defect_and_nothing_is_stored()
    {
        var world = new World { Ledger = new LedgerPostResult.Invalid(new DomainError(StockErrorCodes.QuantityOverflow, "x")) };

        var result = await world.Handlers().CreateAsync(Create(), Ct);

        Assert.IsType<SaleResult.Defect>(result);
        Assert.Contains("Rollback", world.Calls);
        Assert.Empty(world.Completed);
    }

    [Fact]
    public async Task Create_read_back_with_another_etag_is_a_defect_and_rolls_back()
    {
        var world = new World { ReadETagOverride = "\"other\"" };

        var result = await world.Handlers().CreateAsync(Create(), Ct);

        Assert.IsType<SaleResult.Defect>(result);
        Assert.Equal("Rollback", world.Calls[^1]);
        Assert.Empty(world.Completed);
    }

    [Fact]
    public async Task Create_hash_ignores_the_order_of_lines_but_not_their_quantities_or_variants()
    {
        var a = new World();
        var b = new World();
        var c = new World();
        var d = new World();

        await a.Handlers().CreateAsync(Create("k", new SaleLineRequest(10042, "2.000"), new SaleLineRequest(10120, "1.500")), Ct);
        await b.Handlers().CreateAsync(Create("k", new SaleLineRequest(10120, "1.500"), new SaleLineRequest(10042, "2.000")), Ct);
        await c.Handlers().CreateAsync(Create("k", new SaleLineRequest(10042, "3.000"), new SaleLineRequest(10120, "1.500")), Ct);
        await d.Handlers().CreateAsync(Create("k", new SaleLineRequest(10042, "2.000")), Ct);

        Assert.Equal(a.BeginHash, b.BeginHash);
        Assert.NotEqual(a.BeginHash, c.BeginHash);
        Assert.NotEqual(a.BeginHash, d.BeginHash);
        Assert.Matches("^[0-9a-f]{64}$", a.BeginHash!);
    }

    [Fact]
    public async Task Create_survives_a_deadlock_retry_and_commits_exactly_once()
    {
        var world = new World { ThrowTransientOnFirstLedgerCall = true };

        var result = await world.Handlers().CreateAsync(Create(), Ct);

        Assert.False(Assert.IsType<SaleResult.Stored>(result).Replayed);
        Assert.Equal(1, world.Calls.Count(c => c == "Commit"));
        Assert.Contains("Retry", world.Calls);
        Assert.Single(world.Completed);
    }

    // ---------- cancel ----------

    [Fact]
    public async Task Cancel_without_if_match_is_404_or_428_from_the_lock_free_existence_check()
    {
        var known = new World();
        var unknown = new World { SaleExists = false };

        Assert.IsType<SaleResult.PreconditionRequired>(await known.Handlers().CancelAsync(Cancel(ifMatch: null), Ct));
        Assert.IsType<SaleResult.NotFound>(await unknown.Handlers().CancelAsync(Cancel(ifMatch: null), Ct));

        Assert.Equal(["Exists", "Rollback"], known.Calls); // no sale row lock, no Begin
        Assert.Equal(["Exists", "Rollback"], unknown.Calls);
    }

    [Fact]
    public async Task Cancel_unknown_sale_with_if_match_is_404_after_the_locking_read()
    {
        var world = new World { SaleExists = false };

        Assert.IsType<SaleResult.NotFound>(await world.Handlers().CancelAsync(Cancel(World.Tag(1)), Ct));
        Assert.Equal(["GetForUpdate", "Rollback"], world.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Cancel_without_a_reason_is_400_before_the_transaction(string? reason)
    {
        var world = new World();

        var result = await world.Handlers().CancelAsync(Cancel(World.Tag(1), reason: reason), Ct);

        Assert.Equal("reason", Assert.Single(Assert.IsType<SaleResult.Invalid>(result).Issues).Path);
        Assert.Empty(world.Calls);
    }

    [Fact]
    public async Task Cancel_replay_returns_the_stored_response_and_writes_nothing()
    {
        var stored = new StoredResponse(200, "application/json", "{}", "\"v2\"");
        var world = new World { Begin = new IdempotencyBeginResult.Replay(stored) };

        var result = await world.Handlers().CancelAsync(Cancel(World.Tag(1)), Ct);

        Assert.True(Assert.IsType<SaleResult.Stored>(result).Replayed);
        Assert.Equal(["GetForUpdate", "Begin", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Cancel_key_reused_and_busy_are_mapped_and_roll_back()
    {
        var reused = new World { Begin = new IdempotencyBeginResult.KeyReused() };
        var busy = new World { Begin = new IdempotencyBeginResult.Busy() };

        Assert.IsType<SaleResult.KeyReused>(await reused.Handlers().CancelAsync(Cancel(World.Tag(1)), Ct));
        Assert.IsType<SaleResult.Busy>(await busy.Handlers().CancelAsync(Cancel(World.Tag(1)), Ct));
        Assert.DoesNotContain("Ledger", reused.Calls.Concat(busy.Calls));
    }

    [Fact]
    public async Task Cancel_stale_etag_is_409_before_the_state_and_the_ledger()
    {
        var world = new World { Status = SaleStatus.Cancelled, Version = 2 };

        var result = await world.Handlers().CancelAsync(Cancel(World.Tag(1)), Ct);

        Assert.IsType<SaleResult.Stale>(result);
        Assert.Equal(["GetForUpdate", "Begin", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Cancel_of_an_already_cancelled_sale_with_the_current_etag_is_invalid_state_and_posts_nothing()
    {
        var world = new World { Status = SaleStatus.Cancelled, Version = 2 };

        var result = await world.Handlers().CancelAsync(Cancel(World.Tag(2)), Ct);

        Assert.IsType<SaleResult.InvalidState>(result);
        Assert.DoesNotContain("Ledger", world.Calls);
        Assert.DoesNotContain("Save", world.Calls);
        Assert.Equal("Rollback", world.Calls[^1]);
    }

    [Fact]
    public async Task Cancel_posts_one_reversal_per_line_then_saves_and_commits_with_the_new_etag()
    {
        var world = new World();

        var result = await world.Handlers().CancelAsync(Cancel(World.Tag(1), "k2", "  Wrong item  "), Ct);

        var stored = Assert.IsType<SaleResult.Stored>(result);
        Assert.False(stored.Replayed);
        Assert.Equal(200, stored.Response.StatusCode);
        Assert.Equal("\"v2\"", stored.Response.ETag);
        Assert.Equal(["GetForUpdate", "Begin", "MovementIds", "Ledger", "Threshold", "Save", "Read", "Factory", "Complete", "Commit"], world.Calls);
        Assert.Equal(new IdempotencyScope(User, "cancelSale", "k2"), world.BeginScope);
        Assert.Equal("Wrong item", world.Current!.CancelReason);
        Assert.Equal([10042, 10120], world.Posted.Select(m => m.VariantId));
        Assert.All(world.Posted, m =>
        {
            Assert.Equal((MovementType.SaleReversal, StockLocationCode.Customer, StockLocationCode.ShelfArea), (m.Type, m.From, m.To));
            Assert.Equal(m.Reference.LineId!.Value + 100000, m.ReversalOfMovementId);
        });
        Assert.Equal([10042, 10120], world.ThresholdCalls.Single());
        Assert.Equal(ReplenishmentTriggerType.SaleCancel, world.Triggers.Single().Type);
    }

    [Fact]
    public async Task Cancel_ledger_refusal_is_a_defect_and_nothing_is_stored()
    {
        var world = new World { Ledger = new LedgerPostResult.InsufficientStock(10042, StockLocationCode.ShelfArea, Q("1.000")) };

        var result = await world.Handlers().CancelAsync(Cancel(World.Tag(1)), Ct);

        Assert.IsType<SaleResult.Defect>(result);
        Assert.DoesNotContain("Save", world.Calls);
        Assert.Empty(world.Completed);
    }

    [Fact]
    public async Task Cancel_hash_covers_the_sale_and_the_trimmed_reason_but_not_if_match()
    {
        var a = new World();
        var b = new World();
        var c = new World();
        var d = new World();

        await a.Handlers().CancelAsync(Cancel(World.Tag(1), reason: "Wrong item"), Ct);
        await b.Handlers().CancelAsync(Cancel(World.Tag(1), reason: "  Wrong item "), Ct);
        await c.Handlers().CancelAsync(Cancel(World.Tag(1), reason: "Other"), Ct);
        d.Version = 7;
        await d.Handlers().CancelAsync(Cancel(World.Tag(7), reason: "Wrong item"), Ct);

        Assert.Equal(a.BeginHash, b.BeginHash);
        Assert.NotEqual(a.BeginHash, c.BeginHash);
        Assert.Equal(a.BeginHash, d.BeginHash);
        Assert.NotEqual(RequestHash.ForSaleCancel(1, "Wrong item"), RequestHash.ForSaleCancel(2, "Wrong item"));
    }

    [Fact]
    public void Create_and_cancel_hashes_never_collide_with_the_body_less_hash_version()
    {
        Assert.NotEqual(RequestHash.ForSaleCancel(501, "x"), RequestHash.ForOpeningBalanceAction(StockOperations.PostOpeningBalance, 501));
        Assert.NotEqual(RequestHash.ForSaleCreate([new SaleLineInput(1, Q("1.000"), 0m)]), RequestHash.ForSaleCreate([new SaleLineInput(1, Q("1.001"), 0m)]));
    }
}

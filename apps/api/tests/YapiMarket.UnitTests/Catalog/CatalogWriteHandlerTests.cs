using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.UnitTests.Catalog;

/// <summary>Validation boundaries and the lock-plan restart of <see cref="CatalogWriteHandlers"/> over in-memory fakes (no database).</summary>
public class CatalogWriteHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Len(int n) => new('x', n);

    private static EntityTag Tag(int v) => EntityTag.TryParse($"\"v{v}\"", out var t) ? t : throw new InvalidOperationException();

    private static Dictionary<string, string[]> Errors<T>(CatalogWriteResult<T> result) =>
        ((CatalogFailure.Invalid)((CatalogWriteResult<T>.Failed)result).Failure).Errors.ToDictionary(e => e.Key, e => e.Value);

    private static CatalogFailure FailureOf<T>(CatalogWriteResult<T> result) => Assert.IsType<CatalogWriteResult<T>.Failed>(result).Failure;

    // ---------- fakes ----------

    private sealed class Runner : ITransactionRunner
    {
        public bool ThrowBusy { get; set; }

        public int Runs { get; private set; }

        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default)
        {
            Runs++;
            if (ThrowBusy) throw new ServiceBusyException("busy");
            return (await work(cancellationToken)).Result;
        }
    }

    private sealed class Store : ICatalogWriteStore
    {
        /// <summary>Unit ids <c>PeekVariantAsync</c> returns, one per call (the last one repeats); the LOCKED variant always has <see cref="LockedUnit"/>.</summary>
        public Queue<int> Peeks { get; } = new([1]);

        public int LockedUnit { get; set; } = 1;
        public List<string> Calls { get; } = [];
        public int Added { get; private set; }
        public RecordingAudit Audit { get; } = new();

        public FakeShelfStore Shelves { get; }

        public bool LockedActive { get; set; } = true;

        public decimal? LockedShelfMinimum { get; set; }

        public Store() => Shelves = new FakeShelfStore(Calls);

        public List<AttributeRule> Rules { get; } = [];
        public HashSet<int> ExistingValueDefinitions { get; } = [];
        public bool FamilyHasValues { get; set; }
        public int FamilyCategoryId { get; set; } = 1;
        public IReadOnlyList<AttributeValueInput>? Replaced { get; private set; }

        public Task<IReadOnlyList<AttributeRule>> LockCategoryRulesAsync(int categoryId, CancellationToken ct = default)
        {
            Calls.Add("LockRules");
            return Task.FromResult<IReadOnlyList<AttributeRule>>(Rules);
        }

        public Task<IReadOnlySet<int>> GetValueDefinitionIdsAsync(int variantId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlySet<int>>(ExistingValueDefinitions);

        public Task ReplaceAttributeValuesAsync(int variantId, IReadOnlyList<AttributeValueInput> values, CancellationToken ct = default)
        {
            Calls.Add("ReplaceValues");
            Replaced = values;
            return Task.CompletedTask;
        }

        public Task<bool> FamilyHasAttributeValuesAsync(int productFamilyId, CancellationToken ct = default) => Task.FromResult(FamilyHasValues);

        public Task<bool> BrandExistsAsync(int brandId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> CategoryExistsAsync(int categoryId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> UnitExistsAsync(int unitId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> FamilyExistsAsync(int productFamilyId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> VariantExistsAsync(int variantId, CancellationToken ct = default) => Task.FromResult(true);

        public bool UnitAllowsFractions { get; set; } = true;

        public Task<bool> UnitAllowsFractionsAsync(int unitId, CancellationToken ct = default) => Task.FromResult(UnitAllowsFractions);

        public Task<string?> UnitCodeAsync(int unitId, CancellationToken ct = default) => Task.FromResult<string?>("U" + unitId);

        public Task<(int ProductFamilyId, int UnitId)?> PeekVariantAsync(int variantId, CancellationToken ct = default)
        {
            Calls.Add("Peek");
            var unit = Peeks.Count > 1 ? Peeks.Dequeue() : Peeks.Peek();
            return Task.FromResult<(int, int)?>((7, unit));
        }

        public Task<bool> SkuTakenAsync(string sku, int exceptVariantId, CancellationToken ct = default) => Task.FromResult(false);

        public Task<Versioned<Brand>?> LockBrandAsync(int brandId, CancellationToken ct = default) =>
            Task.FromResult<Versioned<Brand>?>(new(new Brand("B"), Tag(1)));

        public Task<Versioned<ProductFamily>?> LockFamilyAsync(int productFamilyId, CancellationToken ct = default)
        {
            Calls.Add("LockFamily");
            return Task.FromResult<Versioned<ProductFamily>?>(new(new ProductFamily("F", FamilyCategoryId), Tag(1)));
        }

        public Task<Versioned<ProductVariant>?> LockVariantAsync(int variantId, CancellationToken ct = default)
        {
            Calls.Add("LockVariant");
            return Task.FromResult<Versioned<ProductVariant>?>(new(PolicyVariant(), Tag(1)));
        }

        public Task LockWarehouseBalanceAsync(int variantId, CancellationToken ct = default)
        {
            Calls.Add("LockWarehouse");
            return Task.CompletedTask;
        }

        public Task LockVariantBalancesAsync(int variantId, CancellationToken ct = default)
        {
            Calls.Add("LockBalances");
            return Task.CompletedTask;
        }

        private ProductVariant PolicyVariant()
        {
            var v = new ProductVariant(7, LockedUnit, "SKU", 10m, LockedActive);
            v.SetStockPolicy(LockedShelfMinimum, null, null, null);
            return v;
        }

        public Task<string?> UnitChangeBlockerAsync(int variantId, CancellationToken ct = default) => Task.FromResult<string?>(null);

        public void Add(Brand brand) => Added++;

        public void Add(ProductFamily family) => Added++;

        public void Add(ProductVariant variant) => Added++;

        public Task<CatalogSave> SaveAsync(CancellationToken ct = default) => Task.FromResult(CatalogSave.Saved);

        public Task AddZeroBalancesAsync(int variantId, CancellationToken ct = default) => Task.CompletedTask;

        public Task<EntityTag> BumpVariantAsync(int variantId, CancellationToken ct = default) => Task.FromResult(Tag(2));

        public EntityTag TagOf(object entity) => Tag(1);

        public Task<FamilyView?> GetFamilyAsync(int productFamilyId, CancellationToken ct = default) =>
            Task.FromResult<FamilyView?>(new(new ProductFamilySummary(1, "F", null, new CategorySummary(1, "C")), Tag(2)));

        public Task<EntityTag?> GetVariantTagAsync(int variantId, CancellationToken ct = default) => Task.FromResult<EntityTag?>(Tag(1));

        public Task<IReadOnlyDictionary<int, EntityTag>> GetBrandTagsAsync(IReadOnlyCollection<int> brandIds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<int, EntityTag>>(new Dictionary<int, EntityTag>());
    }

    private sealed class Queries : ICatalogQueries
    {
        public Task<ProductVariantDetail?> GetVariantByIdAsync(int variantId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ProductVariantDetail?>(new ProductVariantDetail(variantId, "SKU", 10m, true, new UnitSummary(1, "U", "U", false),
                new ProductFamilySummary(7, "F", null, new CategorySummary(1, "C"))));

        public Task<PagedResult<ProductVariantListItem>> ListVariantsAsync(VariantListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<PagedResult<CategoryListItem>> ListCategoriesAsync(CategoryListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<PagedResult<BrandListItem>> ListBrandsAsync(BrandListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<PagedResult<UnitListItem>> ListUnitsAsync(UnitListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static (CatalogWriteHandlers Handlers, Store Store, Runner Runner) Make()
    {
        var store = new Store();
        var runner = new Runner();
        return (new CatalogWriteHandlers(runner, store, new Queries(), store.Shelves, new NoOpStockThresholdEvaluator(), TimeProvider.System, store.Audit, store.Audit), store, runner);
    }

    // ---------- price boundaries (MoneyAmount, strictly greater than zero, decimal(18,2)) ----------

    [Theory]
    [InlineData("0.01", true)]
    [InlineData("9999999999999999.99", true)] // 16 integer digits: the largest decimal(18,2)
    [InlineData("0.00", false)]
    [InlineData("10000000000000000.00", false)] // 17 integer digits
    [InlineData("-1.00", false)]
    [InlineData("1", false)]
    [InlineData("1.5", false)]
    [InlineData("1.505", false)]
    [InlineData("01.00", false)]
    [InlineData("1e2", false)]
    [InlineData(" 1.00", false)]
    [InlineData("", false)]
    public async Task Variant_price_boundaries(string price, bool valid)
    {
        var (handlers, _, _) = Make();

        var result = await handlers.CreateVariantAsync(1, new VariantBody("SKU-1", 1, price), Ct);

        if (valid)
        {
            Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(result);
        }
        else
        {
            Assert.Contains("salesPrice", Errors(result).Keys);
        }
    }

    // ---------- text boundaries ----------

    [Theory]
    [InlineData(1, true)]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public async Task Sku_length_boundaries(int length, bool valid)
    {
        var (handlers, _, _) = Make();

        var result = await handlers.CreateVariantAsync(1, new VariantBody(Len(length), 1, "1.00"), Ct);

        Assert.Equal(valid, result is CatalogWriteResult<ProductVariantDetail>.Succeeded);
        if (!valid) Assert.Contains("sku", Errors(result).Keys);
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public async Task Brand_name_length_boundaries(int length, bool valid)
    {
        var (handlers, _, _) = Make();

        var result = await handlers.CreateBrandAsync(new BrandBody(Len(length)), Ct);

        Assert.Equal(valid, result is CatalogWriteResult<BrandListItem>.Succeeded);
        if (!valid) Assert.Contains("name", Errors(result).Keys);
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(201, false)]
    public async Task Family_name_length_boundaries(int length, bool valid)
    {
        var (handlers, _, _) = Make();

        var result = await handlers.CreateFamilyAsync(new FamilyBody(Len(length), 1, null), Ct);

        Assert.Equal(valid, result is CatalogWriteResult<ProductFamilySummary>.Succeeded);
        if (!valid) Assert.Contains("name", Errors(result).Keys);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n")]
    public async Task Blank_text_is_rejected_for_brand_family_and_sku_and_nothing_is_added(string blank)
    {
        var (handlers, store, _) = Make();

        Assert.Contains("name", Errors(await handlers.CreateBrandAsync(new BrandBody(blank), Ct)).Keys);
        Assert.Contains("name", Errors(await handlers.CreateFamilyAsync(new FamilyBody(blank, 1, null), Ct)).Keys);
        Assert.Contains("sku", Errors(await handlers.CreateVariantAsync(1, new VariantBody(blank, 1, "1.00"), Ct)).Keys);
        Assert.Equal(0, store.Added);
    }

    [Fact]
    public async Task Text_is_trimmed_before_the_length_check()
    {
        var (handlers, _, _) = Make();

        Assert.IsType<CatalogWriteResult<BrandListItem>.Succeeded>(await handlers.CreateBrandAsync(new BrandBody("  " + Len(100) + "  "), Ct));
    }

    // ---------- lock plan and restart ----------

    [Fact]
    public async Task Update_without_unit_change_locks_the_family_then_the_variant_and_never_the_balances()
    {
        var (handlers, store, _) = Make();

        var result = await handlers.UpdateVariantAsync(5, Tag(1), new VariantBody("SKU", 1, "11.00"), Ct);

        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(result);
        Assert.Equal(["Peek", "LockFamily", "LockVariant", "LockRules"], store.Calls);
    }

    [Fact]
    public async Task Update_with_unit_change_locks_the_balances_then_the_family_then_the_variant()
    {
        var (handlers, store, _) = Make();

        var result = await handlers.UpdateVariantAsync(5, Tag(1), new VariantBody("SKU", 2, "11.00"), Ct);

        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(result);
        Assert.Equal(["Peek", "LockBalances", "LockFamily", "LockVariant", "LockRules"], store.Calls);
    }

    [Fact]
    public async Task A_unit_changed_between_plan_and_lock_replans_once_with_the_balance_locks_and_then_succeeds()
    {
        var (handlers, store, runner) = Make();
        // the request asks for unit 2; the first peek says "already 2" (no change planned) but the locked row still has unit 1 -> replan
        store.Peeks.Clear();
        store.Peeks.Enqueue(2);
        store.Peeks.Enqueue(1);

        var result = await handlers.UpdateVariantAsync(5, Tag(1), new VariantBody("SKU", 2, "11.00"), Ct);

        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(result);
        Assert.Equal(2, runner.Runs);
        Assert.Equal(["Peek", "LockFamily", "LockVariant", "Peek", "LockBalances", "LockFamily", "LockVariant", "LockRules"], store.Calls);
    }

    [Fact]
    public async Task Replan_exhaustion_is_Busy_after_three_attempts()
    {
        var (handlers, store, runner) = Make();
        store.Peeks.Clear();
        store.Peeks.Enqueue(2); // every attempt plans "no unit change" while the locked unit is 1 and the request says 2

        var result = await handlers.UpdateVariantAsync(5, Tag(1), new VariantBody("SKU", 2, "11.00"), Ct);

        Assert.IsType<CatalogFailure.Busy>(FailureOf(result));
        Assert.Equal(3, runner.Runs);
        Assert.DoesNotContain("LockBalances", store.Calls);
    }

    [Fact]
    public async Task A_busy_runner_is_Busy_for_every_write()
    {
        var (handlers, _, runner) = Make();
        runner.ThrowBusy = true;

        Assert.IsType<CatalogFailure.Busy>(FailureOf(await handlers.CreateBrandAsync(new BrandBody("B"), Ct)));
        Assert.IsType<CatalogFailure.Busy>(FailureOf(await handlers.UpdateBrandAsync(1, Tag(1), new BrandBody("B"), Ct)));
        Assert.IsType<CatalogFailure.Busy>(FailureOf(await handlers.CreateFamilyAsync(new FamilyBody("F", 1, null), Ct)));
        Assert.IsType<CatalogFailure.Busy>(FailureOf(await handlers.UpdateFamilyAsync(1, Tag(1), new FamilyBody("F", 1, null), Ct)));
        Assert.IsType<CatalogFailure.Busy>(FailureOf(await handlers.CreateVariantAsync(1, new VariantBody("S", 1, "1.00"), Ct)));
        Assert.IsType<CatalogFailure.Busy>(FailureOf(await handlers.UpdateVariantAsync(1, Tag(1), new VariantBody("S", 1, "1.00"), Ct)));
        Assert.IsType<CatalogFailure.Busy>(FailureOf(await handlers.SetVariantActiveAsync(1, Tag(1), false, Ct)));
    }

    [Fact]
    public async Task A_stale_tag_wins_over_invalid_semantics_and_a_missing_tag_is_428_without_any_lock()
    {
        var (handlers, store, _) = Make();

        var stale = await handlers.UpdateVariantAsync(5, Tag(9), new VariantBody("", 1, "0.00"), Ct);
        Assert.IsType<CatalogFailure.Stale>(FailureOf(stale));

        store.Calls.Clear();
        var missing = await handlers.UpdateVariantAsync(5, null, new VariantBody("S", 1, "1.00"), Ct);
        Assert.IsType<CatalogFailure.PreconditionRequired>(FailureOf(missing));
        Assert.Equal(["Peek"], store.Calls);
    }

    // ---------- attribute values (S3) ----------

    private static AttributeRule Rule(int id, AttributeType type, bool required = false, params (int Id, string Value, bool Active)[] options) =>
        new(id, "k" + id, "N" + id, type, required, options.Select(o => new AttributeOptionView(o.Id, o.Value, o.Active)).ToList());

    private static AttributeValueInput V(int definition, int? option, string? value) => new(definition, option, value);

    [Theory]
    [InlineData(AttributeType.Text, "x", true)]
    [InlineData(AttributeType.Text, "  x  ", true)]
    [InlineData(AttributeType.Text, "   ", false)]
    [InlineData(AttributeType.Number, "0", true)]
    [InlineData(AttributeType.Number, "-12.5", true)]
    [InlineData(AttributeType.Number, "123456789012.123456", true)]
    [InlineData(AttributeType.Number, "1234567890123", false)] // 13 integer digits
    [InlineData(AttributeType.Number, "1.1234567", false)] // 7 fraction digits
    [InlineData(AttributeType.Number, "01", false)]
    [InlineData(AttributeType.Number, "1e3", false)]
    [InlineData(AttributeType.Number, "1,5", false)]
    [InlineData(AttributeType.Number, "+1", false)]
    [InlineData(AttributeType.Number, "-0", false)]
    [InlineData(AttributeType.Number, "1.", false)]
    [InlineData(AttributeType.Boolean, "true", true)]
    [InlineData(AttributeType.Boolean, "false", true)]
    [InlineData(AttributeType.Boolean, "True", false)]
    [InlineData(AttributeType.Boolean, "1", false)]
    public async Task Replace_values_by_type(AttributeType type, string value, bool valid)
    {
        var (handlers, store, _) = Make();
        store.Rules.Add(Rule(21, type));

        var result = await handlers.ReplaceVariantAttributesAsync(5, Tag(1), [V(21, null, value)], Ct);

        Assert.Equal(valid, result is CatalogWriteResult<ProductVariantDetail>.Succeeded);
        if (!valid) Assert.Contains("values[0].value", Errors(result).Keys);
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(201, false)]
    public async Task Text_value_length_boundaries(int length, bool valid)
    {
        var (handlers, store, _) = Make();
        store.Rules.Add(Rule(21, AttributeType.Text));

        var result = await handlers.ReplaceVariantAttributesAsync(5, Tag(1), [V(21, null, Len(length))], Ct);

        Assert.Equal(valid, result is CatalogWriteResult<ProductVariantDetail>.Succeeded);
    }

    [Fact]
    public async Task Option_values_need_an_active_option_of_the_definition_and_no_text()
    {
        var (handlers, store, _) = Make();
        store.Rules.Add(Rule(21, AttributeType.Option, false, (31, "Gri", true), (32, "Eski", false)));

        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.ReplaceVariantAttributesAsync(5, Tag(1), [V(21, 31, null)], Ct));
        Assert.Contains("values[0].optionId", Errors(await handlers.ReplaceVariantAttributesAsync(5, Tag(1), [V(21, 32, null)], Ct)).Keys); // inactive
        Assert.Contains("values[0].optionId", Errors(await handlers.ReplaceVariantAttributesAsync(5, Tag(1), [V(21, 99, null)], Ct)).Keys); // other definition's / unknown
        Assert.Contains("values[0].optionId", Errors(await handlers.ReplaceVariantAttributesAsync(5, Tag(1), [V(21, null, null)], Ct)).Keys);
        Assert.Contains("values[0].value", Errors(await handlers.ReplaceVariantAttributesAsync(5, Tag(1), [V(21, 31, "Gri")], Ct)).Keys);
    }

    [Fact]
    public async Task A_non_option_value_must_not_carry_an_option_id()
    {
        var (handlers, store, _) = Make();
        store.Rules.Add(Rule(21, AttributeType.Text));

        Assert.Contains("values[0].optionId", Errors(await handlers.ReplaceVariantAttributesAsync(5, Tag(1), [V(21, 31, "x")], Ct)).Keys);
    }

    [Fact]
    public async Task A_definition_of_another_category_or_a_repeat_is_rejected_per_index()
    {
        var (handlers, store, _) = Make();
        store.Rules.Add(Rule(21, AttributeType.Text));

        var errors = Errors(await handlers.ReplaceVariantAttributesAsync(5, Tag(1), [V(21, null, "a"), V(21, null, "b"), V(77, null, "c")], Ct));

        Assert.Equal(["values[1].attributeDefinitionId", "values[2].attributeDefinitionId"], errors.Keys.Order());
        Assert.Null(store.Replaced);
    }

    [Fact]
    public async Task Required_attributes_missing_are_a_400_on_the_values_key_and_nothing_is_replaced_A1()
    {
        var (handlers, store, _) = Make();
        store.Rules.Add(Rule(21, AttributeType.Text, required: true));
        store.Rules.Add(Rule(22, AttributeType.Text));

        var result = await handlers.ReplaceVariantAttributesAsync(5, Tag(1), [V(22, null, "a")], Ct);

        Assert.Contains("values", Errors(result).Keys);
        Assert.DoesNotContain("ReplaceValues", store.Calls);
    }

    [Fact]
    public async Task An_empty_set_clears_the_values_when_nothing_is_required()
    {
        var (handlers, store, _) = Make();
        store.Rules.Add(Rule(21, AttributeType.Text));

        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.ReplaceVariantAttributesAsync(5, Tag(1), [], Ct));
        Assert.Empty(store.Replaced!);
    }

    [Fact]
    public async Task Replace_checks_404_428_stale_before_validation_and_locks_in_order()
    {
        var (handlers, store, _) = Make();
        store.Rules.Add(Rule(21, AttributeType.Text));

        Assert.IsType<CatalogFailure.PreconditionRequired>(FailureOf(await handlers.ReplaceVariantAttributesAsync(5, null, [V(99, null, "")], Ct)));
        Assert.IsType<CatalogFailure.Stale>(FailureOf(await handlers.ReplaceVariantAttributesAsync(5, Tag(9), [V(99, null, "")], Ct)));
        store.Calls.Clear();
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.ReplaceVariantAttributesAsync(5, Tag(1), [V(21, null, "a")], Ct));
        Assert.Equal(["Peek", "LockFamily", "LockVariant", "LockRules", "ReplaceValues"], store.Calls);
    }

    [Fact]
    public async Task Replace_returns_the_bumped_variant_tag()
    {
        var (handlers, _, _) = Make();

        var result = Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.ReplaceVariantAttributesAsync(5, Tag(1), [], Ct));

        Assert.True(result.ETag.Matches(Tag(2)));
    }

    [Fact]
    public async Task Update_without_attribute_values_enforces_required_attributes_against_the_stored_values_A1()
    {
        var (handlers, store, _) = Make();
        store.Rules.Add(Rule(21, AttributeType.Text, required: true));

        Assert.Contains("attributeValues", Errors(await handlers.UpdateVariantAsync(5, Tag(1), new VariantBody("SKU", 1, "11.00"), Ct)).Keys);

        store.ExistingValueDefinitions.Add(21);
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.UpdateVariantAsync(5, Tag(1), new VariantBody("SKU", 1, "11.00"), Ct));
        Assert.Null(store.Replaced); // omitted = keep
    }

    [Fact]
    public async Task Update_with_attribute_values_replaces_the_set_with_the_error_keys_of_the_body()
    {
        var (handlers, store, _) = Make();
        store.Rules.Add(Rule(21, AttributeType.Number));

        Assert.Contains("attributeValues[0].value", Errors(await handlers.UpdateVariantAsync(5, Tag(1), new VariantBody("SKU", 1, "11.00", [V(21, null, "x")]), Ct)).Keys);
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.UpdateVariantAsync(5, Tag(1), new VariantBody("SKU", 1, "11.00", [V(21, null, "4.5")]), Ct));
        Assert.Equal([V(21, null, "4.5")], store.Replaced);
    }

    [Fact]
    public async Task Update_reports_variant_and_attribute_errors_together()
    {
        var (handlers, store, _) = Make();
        store.Rules.Add(Rule(21, AttributeType.Number));

        var errors = Errors(await handlers.UpdateVariantAsync(5, Tag(1), new VariantBody("SKU", 1, "0.00", [V(21, null, "x")]), Ct));

        Assert.Contains("salesPrice", errors.Keys);
        Assert.Contains("attributeValues[0].value", errors.Keys);
    }

    [Fact]
    public async Task Create_variant_validates_values_and_required_attributes_and_writes_them_after_the_variant()
    {
        var (handlers, store, _) = Make();
        store.Rules.Add(Rule(21, AttributeType.Text, required: true));

        Assert.Contains("attributeValues", Errors(await handlers.CreateVariantAsync(1, new VariantBody("S", 1, "1.00"), Ct)).Keys);
        Assert.Equal(0, store.Added);

        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.CreateVariantAsync(1, new VariantBody("S", 1, "1.00", [V(21, null, "a")]), Ct));
        Assert.Equal([V(21, null, "a")], store.Replaced);
    }

    [Fact]
    public async Task Family_category_change_is_in_use_while_values_exist_A2()
    {
        var (handlers, store, _) = Make();
        store.FamilyHasValues = true;

        var changed = await handlers.UpdateFamilyAsync(1, Tag(1), new FamilyBody("F", 2, null), Ct);
        var same = await handlers.UpdateFamilyAsync(1, Tag(1), new FamilyBody("F2", 1, null), Ct);

        Assert.IsType<CatalogFailure.InUse>(FailureOf(changed));
        Assert.IsType<CatalogWriteResult<ProductFamilySummary>.Succeeded>(same); // rename without a category change stays allowed
        store.FamilyHasValues = false;
        Assert.IsType<CatalogWriteResult<ProductFamilySummary>.Succeeded>(await handlers.UpdateFamilyAsync(1, Tag(1), new FamilyBody("F", 2, null), Ct));
    }

    // ---------- shelf assignment (S4) ----------

    [Fact]
    public async Task Replace_assignment_checks_404_428_stale_before_the_shelf_and_locks_variant_then_shelf()
    {
        var (handlers, store, _) = Make();
        var shelf = store.Shelves.AddShelf("A-1");

        Assert.IsType<CatalogFailure.PreconditionRequired>(FailureOf(await handlers.ReplaceVariantShelfAssignmentAsync(7, null, 999, Ct)));
        Assert.IsType<CatalogFailure.Stale>(FailureOf(await handlers.ReplaceVariantShelfAssignmentAsync(7, Tag(9), 999, Ct))); // stale wins over the unknown shelf
        Assert.DoesNotContain("LockShelf", store.Calls);

        store.Calls.Clear();
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.ReplaceVariantShelfAssignmentAsync(7, Tag(1), shelf.Id, Ct));
        Assert.Equal(["LockVariant", "LockShelf", "ReplaceAssignment"], store.Calls);
        Assert.Equal(shelf.Id, store.Shelves.Replacements.Single().ShelfId);
    }

    [Fact]
    public async Task Replace_assignment_needs_an_existing_active_shelf_400_on_shelfId_and_null_clears()
    {
        var (handlers, store, _) = Make();
        var inactive = store.Shelves.AddShelf("A-1", active: false);

        Assert.Contains("shelfId", Errors(await handlers.ReplaceVariantShelfAssignmentAsync(7, Tag(1), 999, Ct)).Keys);
        Assert.Contains("shelfId", Errors(await handlers.ReplaceVariantShelfAssignmentAsync(7, Tag(1), 0, Ct)).Keys);
        Assert.Contains("shelfId", Errors(await handlers.ReplaceVariantShelfAssignmentAsync(7, Tag(1), inactive.Id, Ct)).Keys);
        Assert.Empty(store.Shelves.Replacements);

        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.ReplaceVariantShelfAssignmentAsync(7, Tag(1), null, Ct));
        Assert.Null(store.Shelves.Replacements.Single().ShelfId);
        Assert.DoesNotContain("LockShelf", store.Calls.Skip(store.Calls.LastIndexOf("LockVariant")));
    }

    [Fact]
    public async Task Replace_assignment_returns_the_bumped_variant_tag()
    {
        var (handlers, store, _) = Make();
        var shelf = store.Shelves.AddShelf("A-1");

        var ok = Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.ReplaceVariantShelfAssignmentAsync(7, Tag(1), shelf.Id, Ct));

        Assert.Equal(Tag(2), ok.ETag);
    }

    [Fact]
    public async Task Create_variant_with_a_shelf_locks_family_definitions_then_shelf_last_and_assigns_it()
    {
        var (handlers, store, _) = Make();
        var shelf = store.Shelves.AddShelf("A-1");

        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.CreateVariantAsync(1, new VariantBody("S", 1, "1.00", null, shelf.Id), Ct));

        Assert.Equal(["LockFamily", "LockRules", "LockShelf", "ReplaceAssignment"], store.Calls);
    }

    [Fact]
    public async Task Create_variant_rejects_an_unknown_or_inactive_shelf_with_the_other_errors_and_adds_nothing()
    {
        var (handlers, store, _) = Make();
        var inactive = store.Shelves.AddShelf("A-1", active: false);

        Assert.Contains("shelfId", Errors(await handlers.CreateVariantAsync(1, new VariantBody("S", 1, "1.00", null, inactive.Id), Ct)).Keys);
        Assert.Contains("shelfId", Errors(await handlers.CreateVariantAsync(1, new VariantBody("S", 1, "1.00", null, 999), Ct)).Keys);
        Assert.Equal(0, store.Added);

        // A4: no shelf at all is fine and takes no shelf lock.
        store.Calls.Clear();
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.CreateVariantAsync(1, new VariantBody("S", 1, "1.00"), Ct));
        Assert.DoesNotContain("LockShelf", store.Calls);
        Assert.Empty(store.Shelves.Replacements);
    }

    [Fact]
    public async Task Activating_a_variant_whose_shelf_is_inactive_is_in_use_and_locks_the_shelf_after_the_variant()
    {
        var (handlers, store, _) = Make();
        var inactive = store.Shelves.AddShelf("A-1", active: false);
        store.LockedActive = false;
        store.Shelves.CurrentShelfId = inactive.Id;

        var failure = FailureOf(await handlers.SetVariantActiveAsync(7, Tag(1), true, Ct));

        Assert.Contains("A-1", Assert.IsType<CatalogFailure.InUse>(failure).Detail);
        Assert.Equal(["LockWarehouse", "LockVariant", "LockShelf"], store.Calls); // rule G (ADR-049 amendment 1): W(v) before V(v) on activation
    }

    [Fact]
    public async Task Activation_without_a_shelf_or_with_an_active_shelf_works_and_deactivation_and_no_op_skip_the_shelf()
    {
        var (handlers, store, _) = Make();
        store.LockedActive = false;
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.SetVariantActiveAsync(7, Tag(1), true, Ct)); // A4: unassigned

        var active = store.Shelves.AddShelf("A-1");
        store.Shelves.CurrentShelfId = active.Id;
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.SetVariantActiveAsync(7, Tag(1), true, Ct));

        store.Calls.Clear();
        store.LockedActive = true;
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.SetVariantActiveAsync(7, Tag(1), false, Ct)); // deactivate
        store.LockedActive = false;
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.SetVariantActiveAsync(7, Tag(1), false, Ct)); // no-op
        Assert.DoesNotContain("LockShelf", store.Calls);
    }

    // ---------- stock policy (S5) ----------

    private static StockPolicyBody Policy(string? shelfMin = null, string? request = null, string? warehouseMin = null, string? target = null) =>
        new(shelfMin, request, warehouseMin, target);

    [Fact]
    public async Task Policy_checks_404_428_stale_before_validation_and_bumps_the_variant_tag()
    {
        var (handlers, store, _) = Make();

        Assert.IsType<CatalogFailure.PreconditionRequired>(FailureOf(await handlers.ReplaceVariantStockPolicyAsync(7, null, Policy("bad"), Ct)));
        Assert.IsType<CatalogFailure.Stale>(FailureOf(await handlers.ReplaceVariantStockPolicyAsync(7, Tag(9), Policy("bad"), Ct)));
        Assert.Equal(["LockWarehouse", "LockVariant"], store.Calls.Where(c => c.StartsWith("Lock")).Distinct()); // rule G: W(v) before V(v)

        var ok = Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.ReplaceVariantStockPolicyAsync(7, Tag(1), Policy(), Ct));
        Assert.Equal(Tag(2), ok.ETag); // all unset is valid (A5)
        Assert.Empty(store.Audit.Rows); // unset over unset: nothing changed, nothing audited
    }

    [Theory]
    [InlineData("10.000", true)]
    [InlineData("0.000", true)]
    [InlineData("10", false)]
    [InlineData("10.0", false)]
    [InlineData("-1.000", false)]
    [InlineData("1e3", false)]
    [InlineData("", false)]
    public async Task Policy_quantities_must_be_canonical_Quantity_strings(string value, bool valid)
    {
        var (handlers, _, _) = Make();

        var result = await handlers.ReplaceVariantStockPolicyAsync(7, Tag(1), Policy(shelfMin: value), Ct);

        Assert.Equal(valid, result is CatalogWriteResult<ProductVariantDetail>.Succeeded);
        if (!valid) Assert.Contains("shelfMinimum", Errors(result).Keys);
    }

    [Fact]
    public async Task Policy_quantities_must_be_whole_for_a_unit_without_fractions_with_one_key_per_member()
    {
        var (handlers, store, _) = Make();
        store.UnitAllowsFractions = false;

        var errors = Errors(await handlers.ReplaceVariantStockPolicyAsync(7, Tag(1), Policy("1.500", "2.000", "0.250", "9.001"), Ct));

        Assert.Equal(["shelfMinimum", "targetStock", "warehouseMinimum"], errors.Keys.Order());
        store.UnitAllowsFractions = true;
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.ReplaceVariantStockPolicyAsync(7, Tag(1), Policy("1.500", "2.000", "0.250", "9.001"), Ct));
    }

    [Fact]
    public async Task Request_quantity_must_be_positive_and_target_not_below_the_warehouse_minimum()
    {
        var (handlers, _, _) = Make();

        Assert.Contains("shelfRequestQuantity", Errors(await handlers.ReplaceVariantStockPolicyAsync(7, Tag(1), Policy(request: "0.000"), Ct)).Keys);
        Assert.Contains("targetStock", Errors(await handlers.ReplaceVariantStockPolicyAsync(7, Tag(1), Policy(warehouseMin: "100.000", target: "99.999"), Ct)).Keys);
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.ReplaceVariantStockPolicyAsync(7, Tag(1), Policy(warehouseMin: "100.000", target: "100.000"), Ct));
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.ReplaceVariantStockPolicyAsync(7, Tag(1), Policy(target: "5.000"), Ct)); // minimum unset: no comparison
    }

    [Fact]
    public void Variant_stock_policy_is_replaced_as_a_whole()
    {
        var variant = new ProductVariant(1, 1, "S", 1m);
        variant.SetStockPolicy(1m, 2m, 3m, 4m);
        variant.SetStockPolicy(null, 2m, null, null);

        Assert.Equal((null, 2m, null, null), (variant.ShelfMinimum, variant.ShelfRequestQuantity, variant.WarehouseMinimum, variant.TargetStock));
    }

    [Fact]
    public async Task A_unit_change_to_a_unit_without_fractions_is_in_use_while_the_policy_holds_fractions()
    {
        var (handlers, store, _) = Make();
        store.LockedShelfMinimum = 2.5m;
        store.UnitAllowsFractions = false;

        var blocked = FailureOf(await handlers.UpdateVariantAsync(7, Tag(1), new VariantBody("SKU", 2, "10.00"), Ct));
        Assert.Contains("stock policy", Assert.IsType<CatalogFailure.InUse>(blocked).Detail);

        store.UnitAllowsFractions = true; // the new unit allows fractions: fine
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.UpdateVariantAsync(7, Tag(1), new VariantBody("SKU", 2, "10.00"), Ct));
        store.UnitAllowsFractions = false;
        store.LockedShelfMinimum = 2m; // whole values: fine
        Assert.IsType<CatalogWriteResult<ProductVariantDetail>.Succeeded>(await handlers.UpdateVariantAsync(7, Tag(1), new VariantBody("SKU", 2, "10.00"), Ct));
    }
}

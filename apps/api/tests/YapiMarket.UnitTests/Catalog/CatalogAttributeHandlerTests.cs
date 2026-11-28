using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.UnitTests.Catalog;

/// <summary>Domain rules of <see cref="AttributeDefinition"/> and the validation / state checks of <see cref="CatalogAttributeHandlers"/> over fakes (S2, no database).</summary>
public class CatalogAttributeHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EntityTag Tag(int v) => EntityTag.TryParse($"\"v{v}\"", out var t) ? t : throw new InvalidOperationException();

    private static AttributeOptionInput New(string value, bool active = true) => new(null, value, active);

    private static CatalogFailure FailureOf<T>(CatalogWriteResult<T> r) => Assert.IsType<CatalogWriteResult<T>.Failed>(r).Failure;

    private static Dictionary<string, string[]> Errors<T>(CatalogWriteResult<T> r) =>
        Assert.IsType<CatalogFailure.Invalid>(FailureOf(r)).Errors.ToDictionary(e => e.Key, e => e.Value);

    private sealed class Runner : ITransactionRunner
    {
        public bool ThrowBusy { get; set; }

        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default)
        {
            if (ThrowBusy) throw new ServiceBusyException("busy");
            return (await work(cancellationToken)).Result;
        }
    }

    private sealed class Store : ICatalogAttributeStore
    {
        public AttributeDefinition Definition { get; set; } = Option();
        public bool HasValues { get; set; }
        public HashSet<int> UsedOptions { get; } = [];
        public bool KeyIsTaken { get; set; }
        public CatalogSave SaveResult { get; set; } = CatalogSave.Saved;
        public int Bumps { get; private set; }
        public EntityTag TagAfterSave { get; set; } = Tag(2);

        public Task<bool> CategoryExistsAsync(int categoryId, CancellationToken ct = default) => Task.FromResult(categoryId == 1);
        public Task<bool> DefinitionExistsAsync(int attributeDefinitionId, CancellationToken ct = default) => Task.FromResult(attributeDefinitionId == 1);
        public Task<bool> KeyTakenAsync(int categoryId, string key, CancellationToken ct = default) => Task.FromResult(KeyIsTaken);
        public Task<Versioned<Category>?> LockCategoryAsync(int categoryId, CancellationToken ct = default) =>
            Task.FromResult<Versioned<Category>?>(categoryId == 1 ? new(new Category("C"), Tag(1)) : null);

        public Task<Versioned<AttributeDefinition>?> LockDefinitionAsync(int attributeDefinitionId, CancellationToken ct = default) =>
            Task.FromResult<Versioned<AttributeDefinition>?>(attributeDefinitionId == 1 ? new(Definition, Tag(1)) : null);

        public Task<bool> DefinitionHasValuesAsync(int attributeDefinitionId, CancellationToken ct = default) => Task.FromResult(HasValues);
        public Task<IReadOnlySet<int>> UsedOptionIdsAsync(int attributeDefinitionId, CancellationToken ct = default) => Task.FromResult<IReadOnlySet<int>>(UsedOptions);
        public void Add(Category category) { }
        public void Add(AttributeDefinition definition) { }
        public Task<CatalogSave> SaveAsync(CancellationToken ct = default) => Task.FromResult(SaveResult);

        public Task<EntityTag> BumpDefinitionAsync(int attributeDefinitionId, CancellationToken ct = default)
        {
            Bumps++;
            return Task.FromResult(Tag(3));
        }

        public EntityTag TagOf(object entity) => TagAfterSave;

        public Task<CategoryView?> GetCategoryAsync(int categoryId, CancellationToken ct = default) =>
            Task.FromResult<CategoryView?>(new CategoryView(categoryId, "C", [], Tag(2)));

        public Task<AttributeDefinitionView?> GetDefinitionAsync(int attributeDefinitionId, CancellationToken ct = default) =>
            Task.FromResult<AttributeDefinitionView?>(new AttributeDefinitionView(1, 1, "k", "N", AttributeType.Option, false, [], Tag(3)));
    }

    /// <summary>Definition 1 of type OPTION with options ids 0.. (ids are 0 in memory, so tests that need ids use <see cref="WithIds"/>).</summary>
    private static AttributeDefinition Option()
    {
        var d = new AttributeDefinition(1, "weight", "Weight", AttributeType.Option, false);
        d.ReplaceOptions([New("25 kg"), New("50 kg")]);
        return d;
    }

    private static (CatalogAttributeHandlers H, Store S) Make(Store? store = null, Runner? runner = null)
    {
        store ??= new Store();
        return (new CatalogAttributeHandlers(runner ?? new Runner(), store), store);
    }

    // ---------- domain ----------

    [Theory]
    [InlineData("a", true)]
    [InlineData("bag_weight2", true)]
    [InlineData("A", false)]
    [InlineData("1a", false)]
    [InlineData("a-b", false)]
    [InlineData("", false)]
    [InlineData("color\n", false)]
    public void Key_pattern(string key, bool valid) => Assert.Equal(valid, AttributeDefinition.IsValidKey(key));

    [Fact]
    public void Key_length_boundary()
    {
        Assert.True(AttributeDefinition.IsValidKey("a" + new string('b', 49)));
        Assert.False(AttributeDefinition.IsValidKey("a" + new string('b', 50)));
    }

    [Fact]
    public void Leaving_OPTION_drops_the_options_and_replace_orders_by_list_position()
    {
        var d = Option();
        d.ReplaceOptions([New("b"), New("a", false)]);
        Assert.Equal(["b", "a"], d.Options.Select(o => o.Value));
        d.Update("N", AttributeType.Text, true);
        Assert.Empty(d.Options);
        Assert.Throws<InvalidOperationException>(() => d.ReplaceOptions([New("x")]));
    }

    // ---------- categories ----------

    [Fact]
    public async Task Category_name_must_not_be_blank_or_too_long()
    {
        var (h, _) = Make();
        Assert.True(Errors(await h.CreateCategoryAsync(new CategoryBody("  "), Ct)).ContainsKey("name"));
        Assert.True(Errors(await h.CreateCategoryAsync(new CategoryBody(new string('x', 101)), Ct)).ContainsKey("name"));
        Assert.IsType<CatalogWriteResult<CategoryView>.Succeeded>(await h.CreateCategoryAsync(new CategoryBody(new string('x', 100)), Ct));
    }

    [Fact]
    public async Task Category_duplicate_name_is_409_and_busy_is_503()
    {
        var (h, _) = Make(new Store { SaveResult = CatalogSave.Duplicate });
        Assert.IsType<CatalogFailure.Duplicate>(FailureOf(await h.CreateCategoryAsync(new CategoryBody("C"), Ct)));
        Assert.IsType<CatalogFailure.Duplicate>(FailureOf(await h.UpdateCategoryAsync(1, Tag(1), new CategoryBody("C"), Ct)));

        var (busy, _) = Make(runner: new Runner { ThrowBusy = true });
        Assert.IsType<CatalogFailure.Busy>(FailureOf(await busy.UpdateCategoryAsync(1, Tag(1), new CategoryBody("C"), Ct)));
    }

    [Fact]
    public async Task Category_update_check_order_404_428_stale()
    {
        var (h, _) = Make();
        Assert.IsType<CatalogFailure.NotFound>(FailureOf(await h.UpdateCategoryAsync(9, null, new CategoryBody("C"), Ct)));
        Assert.IsType<CatalogFailure.PreconditionRequired>(FailureOf(await h.UpdateCategoryAsync(1, null, new CategoryBody("C"), Ct)));
        Assert.IsType<CatalogFailure.Stale>(FailureOf(await h.UpdateCategoryAsync(1, Tag(5), new CategoryBody(""), Ct))); // stale before 400
        Assert.IsType<CatalogWriteResult<CategoryView>.Succeeded>(await h.UpdateCategoryAsync(1, Tag(1), new CategoryBody("New"), Ct));
    }

    // ---------- create definition ----------

    private static CreateAttributeBody Create(string key = "weight", string type = "OPTION", IReadOnlyList<AttributeOptionInput>? options = null) =>
        new(key, "Weight", type, true, options);

    [Fact]
    public async Task Create_definition_validates_key_type_and_options_before_404()
    {
        var (h, _) = Make();
        var errors = Errors(await h.CreateDefinitionAsync(99, Create("Bad Key", "COLOR"), Ct));
        Assert.True(errors.ContainsKey("key") && errors.ContainsKey("type"));
        Assert.True(Errors(await h.CreateDefinitionAsync(1, Create(type: "TEXT", options: [New("a")]), Ct)).ContainsKey("options"));
        Assert.IsType<CatalogFailure.NotFound>(FailureOf(await h.CreateDefinitionAsync(99, Create(), Ct)));
    }

    [Fact]
    public async Task Create_definition_option_list_rules()
    {
        var (h, _) = Make();
        var dup = Errors(await h.CreateDefinitionAsync(1, Create(options: [New("A"), New("a")]), Ct));
        Assert.True(dup.ContainsKey("options[1].value"));
        var withId = Errors(await h.CreateDefinitionAsync(1, Create(options: [new AttributeOptionInput(5, "A", true)]), Ct));
        Assert.True(withId.ContainsKey("options[0].optionId"));
        var tooMany = Enumerable.Range(0, 201).Select(i => New("v" + i)).ToList();
        Assert.True(Errors(await h.CreateDefinitionAsync(1, Create(options: tooMany), Ct)).ContainsKey("options"));
        var max = Enumerable.Range(0, 200).Select(i => New("v" + i)).ToList();
        Assert.IsType<CatalogWriteResult<AttributeDefinitionView>.Succeeded>(await h.CreateDefinitionAsync(1, Create(options: max), Ct));
    }

    [Fact]
    public async Task Create_definition_duplicate_key_is_409_from_precheck_and_from_the_index()
    {
        var (h, _) = Make(new Store { KeyIsTaken = true });
        Assert.IsType<CatalogFailure.Duplicate>(FailureOf(await h.CreateDefinitionAsync(1, Create(), Ct)));
        var (h2, _) = Make(new Store { SaveResult = CatalogSave.Duplicate });
        Assert.IsType<CatalogFailure.Duplicate>(FailureOf(await h2.CreateDefinitionAsync(1, Create(), Ct)));
    }

    // ---------- update definition ----------

    private static UpdateAttributeBody Update(string type = "OPTION") => new("Weight", type, true);

    [Fact]
    public async Task Type_change_is_IN_USE_only_while_values_exist()
    {
        var (h, s) = Make(new Store { HasValues = true });
        Assert.IsType<CatalogFailure.InUse>(FailureOf(await h.UpdateDefinitionAsync(1, Tag(1), Update("TEXT"), Ct)));
        Assert.IsType<CatalogWriteResult<AttributeDefinitionView>.Succeeded>(await h.UpdateDefinitionAsync(1, Tag(1), Update("OPTION"), Ct)); // same type is fine
        s.HasValues = false;
        Assert.IsType<CatalogWriteResult<AttributeDefinitionView>.Succeeded>(await h.UpdateDefinitionAsync(1, Tag(1), Update("TEXT"), Ct));
    }

    [Fact]
    public async Task Update_definition_check_order_and_etag_bump()
    {
        var (h, s) = Make();
        Assert.IsType<CatalogFailure.NotFound>(FailureOf(await h.UpdateDefinitionAsync(9, Tag(1), Update(), Ct)));
        Assert.IsType<CatalogFailure.PreconditionRequired>(FailureOf(await h.UpdateDefinitionAsync(1, null, Update(), Ct)));
        Assert.IsType<CatalogFailure.Stale>(FailureOf(await h.UpdateDefinitionAsync(1, Tag(7), Update("BAD"), Ct)));
        Assert.True(Errors(await h.UpdateDefinitionAsync(1, Tag(1), Update("BAD"), Ct)).ContainsKey("type"));

        s.TagAfterSave = Tag(1); // row unchanged by the save: the handler must bump
        var ok = Assert.IsType<CatalogWriteResult<AttributeDefinitionView>.Succeeded>(await h.UpdateDefinitionAsync(1, Tag(1), Update(), Ct));
        Assert.Equal(1, s.Bumps);
        Assert.Equal(Tag(3), ok.ETag);
    }

    // ---------- replace options ----------

    private static (CatalogAttributeHandlers H, Store S, int A, int B) WithIds()
    {
        var store = new Store();
        // ids are 0 in memory: give the fake definition distinct ids through reflection-free trick: use a definition whose options are reassigned below.
        typeof(AttributeOption).GetProperty(nameof(AttributeOption.Id))!.SetValue(store.Definition.Options[0], 10);
        typeof(AttributeOption).GetProperty(nameof(AttributeOption.Id))!.SetValue(store.Definition.Options[1], 11);
        return (new CatalogAttributeHandlers(new Runner(), store), store, 10, 11);
    }

    [Fact]
    public async Task Replace_options_validation()
    {
        var (h, _, a, _) = WithIds();
        Assert.True(Errors(await h.ReplaceOptionsAsync(1, Tag(1), [], Ct)).ContainsKey("options"));
        Assert.True(Errors(await h.ReplaceOptionsAsync(1, Tag(1), [new(a, "x", true), new(a, "y", true)], Ct)).ContainsKey("options[1].optionId"));
        Assert.True(Errors(await h.ReplaceOptionsAsync(1, Tag(1), [new(99, "x", true)], Ct)).ContainsKey("options[0].optionId"));
        Assert.True(Errors(await h.ReplaceOptionsAsync(1, Tag(1), [New("x"), New("X")], Ct)).ContainsKey("options[1].value"));
        Assert.True(Errors(await h.ReplaceOptionsAsync(1, Tag(1), [New(" ")], Ct)).ContainsKey("options[0].value"));
    }

    [Fact]
    public async Task Replace_options_on_a_non_OPTION_definition_is_400()
    {
        var store = new Store { Definition = new AttributeDefinition(1, "note", "Note", AttributeType.Text, false) };
        var h = new CatalogAttributeHandlers(new Runner(), store);
        Assert.True(Errors(await h.ReplaceOptionsAsync(1, Tag(1), [New("x")], Ct)).ContainsKey("options"));
    }

    [Fact]
    public async Task Used_option_cannot_be_removed_but_can_be_deactivated()
    {
        var (h, s, a, b) = WithIds();
        s.UsedOptions.Add(b);
        Assert.IsType<CatalogFailure.InUse>(FailureOf(await h.ReplaceOptionsAsync(1, Tag(1), [new(a, "25 kg", true)], Ct)));
        var ok = await h.ReplaceOptionsAsync(1, Tag(1), [new(a, "25 kg", true), new(b, "50 kg", false)], Ct);
        Assert.IsType<CatalogWriteResult<AttributeDefinitionView>.Succeeded>(ok);
        Assert.False(s.Definition.Options.Single(o => o.Id == b).IsActive);
    }

    [Fact]
    public async Task Unused_option_is_removed_new_option_added_and_etag_bumped()
    {
        var (h, s, a, _) = WithIds();
        s.TagAfterSave = Tag(1);
        await h.ReplaceOptionsAsync(1, Tag(1), [New("40 kg"), new(a, "25 kg", true)], Ct);
        Assert.Equal(["40 kg", "25 kg"], s.Definition.Options.Select(o => o.Value));
        Assert.Equal(1, s.Bumps);
    }
}

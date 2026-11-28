using System.Reflection;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.UnitTests.Catalog;

/// <summary>Supplier create/update/deactivate rules of <see cref="SupplierHandlers"/> and the supplier domain guards (ADR-050 S1), over an in-memory fake (no database). The variant mapping is covered by the LocalDB API tests.</summary>
public class SupplierHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EntityTag Tag(int v) => EntityTag.TryParse($"\"v{v}\"", out var t) ? t : throw new InvalidOperationException();

    private sealed class Runner : ITransactionRunner
    {
        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default) =>
            (await work(cancellationToken)).Result;
    }

    private sealed class FakeStore : ISupplierStore
    {
        private int _next = 10;
        public Dictionary<int, Supplier> Suppliers { get; } = [];
        public bool CodeExists { get; set; }
        public CatalogSave NextSave { get; set; } = CatalogSave.Saved;
        public int Saves { get; private set; }
        public RecordingAudit Audit { get; } = new();

        public Supplier AddSupplier(bool active = true)
        {
            var s = new Supplier("C" + _next, "n", null, null, null, null);
            if (!active) s.Deactivate();
            typeof(Supplier).GetProperty(nameof(Supplier.Id), BindingFlags.Public | BindingFlags.Instance)!.SetValue(s, _next++);
            Suppliers[s.Id] = s;
            return s;
        }

        public Task<bool> SupplierExistsAsync(int supplierId, CancellationToken ct = default) => Task.FromResult(Suppliers.ContainsKey(supplierId));

        public Task<bool> CodeTakenAsync(string code, int exceptSupplierId, CancellationToken ct = default) => Task.FromResult(CodeExists);

        public Task<Versioned<Supplier>?> LockSupplierAsync(int supplierId, CancellationToken ct = default) =>
            Task.FromResult(Suppliers.TryGetValue(supplierId, out var s) ? new Versioned<Supplier>(s, Tag(1)) : null);

        public List<string> Calls { get; } = [];
        public HashSet<int> Mapped { get; } = [];
        public IReadOnlyList<VariantSupplierInput>? Replaced { get; private set; }

        public Task<IReadOnlyDictionary<int, bool>> LockSuppliersAsync(IReadOnlyCollection<int> supplierIds, CancellationToken ct = default)
        {
            Calls.Add("LockSuppliers");
            return Task.FromResult<IReadOnlyDictionary<int, bool>>(supplierIds.Where(Suppliers.ContainsKey).ToDictionary(i => i, i => Suppliers[i].IsActive));
        }

        public Task<IReadOnlySet<int>> GetMappedSupplierIdsAsync(int variantId, CancellationToken ct = default) => Task.FromResult<IReadOnlySet<int>>(Mapped);

        public Task ReplaceMappingsAsync(int variantId, IReadOnlyList<VariantSupplierInput> suppliers, CancellationToken ct = default)
        {
            Replaced = suppliers;
            return Task.CompletedTask;
        }

        public void Add(Supplier supplier)
        {
            typeof(Supplier).GetProperty(nameof(Supplier.Id), BindingFlags.Public | BindingFlags.Instance)!.SetValue(supplier, _next++);
            Suppliers[supplier.Id] = supplier;
        }

        public Task<CatalogSave> SaveAsync(CancellationToken ct = default)
        {
            Saves++;
            return Task.FromResult(NextSave);
        }

        public EntityTag TagOf(Supplier supplier) => Tag(2);

        public Task<SupplierView?> GetAsync(int supplierId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<PagedResult<SupplierView>> ListAsync(SupplierListQuery query, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<VariantSuppliersView?> ListForVariantAsync(int variantId, CancellationToken ct = default) => Task.FromResult<VariantSuppliersView?>(new VariantSuppliersView([]));
    }

    /// <summary>Answers only the three catalog members the replacement uses; any other call throws (keeps this free of the 35-member interface).</summary>
    public class CatalogProxy : DispatchProxy
    {
        public bool VariantExists { get; set; } = true;
        public int Bumps { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case nameof(ICatalogWriteStore.VariantExistsAsync): return Task.FromResult(VariantExists);
                case nameof(ICatalogWriteStore.LockVariantAsync):
                    return Task.FromResult<Versioned<ProductVariant>?>(VariantExists ? new(new ProductVariant(7, 1, "SKU", 10m, true), Tag(1)) : null);
                case nameof(ICatalogWriteStore.BumpVariantAsync):
                    Bumps++;
                    return Task.FromResult(Tag(2));
                default: throw new NotSupportedException(targetMethod.Name);
            }
        }
    }

    private static (SupplierHandlers Handlers, FakeStore Store, CatalogProxy Catalog) MakeWithCatalog()
    {
        var store = new FakeStore();
        var catalog = DispatchProxy.Create<ICatalogWriteStore, CatalogProxy>();
        return (new SupplierHandlers(new Runner(), store, catalog, store.Audit, store.Audit), store, (CatalogProxy)(object)catalog);
    }

    private static CatalogFailure ReplaceFailure(CatalogWriteResult<VariantSuppliersView> r) => Assert.IsType<CatalogWriteResult<VariantSuppliersView>.Failed>(r).Failure;

    private static string[] ErrorKeys(CatalogWriteResult<VariantSuppliersView> r) => Assert.IsType<CatalogFailure.Invalid>(ReplaceFailure(r)).Errors.Keys.Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task Replace_variant_suppliers_checks_404_428_stale_then_the_50_cap_before_any_supplier_lock()
    {
        var (handlers, store, catalog) = MakeWithCatalog();

        catalog.VariantExists = false;
        Assert.IsType<CatalogFailure.NotFound>(ReplaceFailure(await handlers.ReplaceVariantSuppliersAsync(7, null, [], Ct)));
        Assert.IsType<CatalogFailure.NotFound>(ReplaceFailure(await handlers.ReplaceVariantSuppliersAsync(7, Tag(1), [], Ct)));
        catalog.VariantExists = true;
        Assert.IsType<CatalogFailure.PreconditionRequired>(ReplaceFailure(await handlers.ReplaceVariantSuppliersAsync(7, null, [], Ct)));
        Assert.IsType<CatalogFailure.Stale>(ReplaceFailure(await handlers.ReplaceVariantSuppliersAsync(7, Tag(9), [], Ct)));

        List<VariantSupplierInput> Many(int n) => Enumerable.Range(1, n).Select(i => new VariantSupplierInput(i, false)).ToList();
        Assert.Equal(["suppliers"], ErrorKeys(await handlers.ReplaceVariantSuppliersAsync(7, Tag(1), Many(CatalogLimits.MaxVariantSuppliers + 1), Ct)));
        Assert.Empty(store.Calls);
        Assert.Null(store.Replaced);
        Assert.Equal(0, catalog.Bumps);
    }

    [Fact]
    public async Task Replace_variant_suppliers_validation_keys_inactive_rule_and_commit()
    {
        var (handlers, store, catalog) = MakeWithCatalog();
        var a = store.AddSupplier();
        var b = store.AddSupplier();
        var inactiveMapped = store.AddSupplier(active: false);
        var inactiveNew = store.AddSupplier(active: false);
        store.Mapped.Add(inactiveMapped.Id);

        var shape = await handlers.ReplaceVariantSuppliersAsync(7, Tag(1), [new(0, false), new(a.Id, true), new(a.Id, false), new(b.Id, true)], Ct);
        Assert.Equal(["suppliers[0].supplierId", "suppliers[2].supplierId", "suppliers[3].isDefault"], ErrorKeys(shape));
        Assert.Empty(store.Calls); // shape errors stop before the supplier locks

        var semantic = await handlers.ReplaceVariantSuppliersAsync(7, Tag(1), [new(999, false), new(inactiveNew.Id, false), new(inactiveMapped.Id, false)], Ct);
        Assert.Equal(["suppliers[0].supplierId", "suppliers[1].supplierId"], ErrorKeys(semantic));
        Assert.Null(store.Replaced);

        var ok = Assert.IsType<CatalogWriteResult<VariantSuppliersView>.Succeeded>(await handlers.ReplaceVariantSuppliersAsync(7, Tag(1), [new(inactiveMapped.Id, true), new(a.Id, false)], Ct));
        Assert.Equal(Tag(2), ok.ETag);
        Assert.Equal(2, store.Replaced!.Count);
        Assert.Equal(1, catalog.Bumps);
    }

    private static (SupplierHandlers Handlers, FakeStore Store) Make()
    {
        var store = new FakeStore();
        return (new SupplierHandlers(new Runner(), store, null!, store.Audit, store.Audit), store); // the catalog store is only used by the variant mapping
    }

    private static SupplierBody Valid(string code = "TED-1") => new(code, "Firma", " Ayse ", "", null, "Ankara");

    private static CatalogFailure FailureOf(CatalogWriteResult<SupplierView> r) => Assert.IsType<CatalogWriteResult<SupplierView>.Failed>(r).Failure;

    [Fact]
    public async Task Create_trims_text_turns_blank_optionals_into_null_and_returns_the_tag()
    {
        var (handlers, store) = Make();

        var ok = Assert.IsType<CatalogWriteResult<SupplierView>.Succeeded>(await handlers.CreateSupplierAsync(Valid(), Ct));

        Assert.Equal("Ayse", ok.Value.ContactName);
        Assert.Null(ok.Value.Phone); // blank
        Assert.Null(ok.Value.Email);
        Assert.Equal("Ankara", ok.Value.Address);
        Assert.True(ok.Value.IsActive);
        Assert.Equal(Tag(2), ok.ETag);
        Assert.Single(store.Suppliers);
        var row = Assert.Single(store.Audit.Rows);
        Assert.Equal(YapiMarket.Application.Audit.AuditEventType.SupplierChanged, row.Type);
        Assert.Equal(store.Audit.UserId, row.Actor);
        Assert.DoesNotContain(row.Changes, c => c.Old == "Ayse" || c.New == "Ayse" || c.New == "Ankara"); // contact personal data is never recorded
        Assert.Equal("set", row.Changes.Single(c => c.Field == "contactName").New);
        Assert.DoesNotContain(row.Changes, c => c.Field == "phone"); // blank = absent
    }

    [Theory]
    [InlineData(32, true)]
    [InlineData(33, false)]
    public async Task Code_length_boundaries(int length, bool valid)
    {
        var (handlers, store) = Make();

        var result = await handlers.CreateSupplierAsync(Valid(new string('c', length)), Ct);

        Assert.Equal(valid, result is CatalogWriteResult<SupplierView>.Succeeded);
        Assert.Equal(valid ? 1 : 0, store.Suppliers.Count);
    }

    [Theory]
    [InlineData(nameof(SupplierBody.Name), 200, 201)]
    [InlineData(nameof(SupplierBody.ContactName), 100, 101)]
    [InlineData(nameof(SupplierBody.Phone), 50, 51)]
    [InlineData(nameof(SupplierBody.Email), 254, 255)]
    [InlineData(nameof(SupplierBody.Address), 500, 501)]
    public async Task Text_length_boundaries_are_the_contract_limits(string member, int max, int tooLong)
    {
        var (handlers, _) = Make();
        SupplierBody With(int length) => member switch
        {
            nameof(SupplierBody.Name) => Valid() with { Name = new string('x', length) },
            nameof(SupplierBody.ContactName) => Valid() with { ContactName = new string('x', length) },
            nameof(SupplierBody.Phone) => Valid() with { Phone = new string('x', length) },
            nameof(SupplierBody.Email) => Valid() with { Email = new string('x', length) },
            _ => Valid() with { Address = new string('x', length) },
        };

        Assert.IsType<CatalogWriteResult<SupplierView>.Succeeded>(await handlers.CreateSupplierAsync(With(max), Ct));
        var invalid = Assert.IsType<CatalogFailure.Invalid>(FailureOf(await handlers.CreateSupplierAsync(With(tooLong), Ct)));
        Assert.Contains(char.ToLowerInvariant(member[0]) + member[1..], invalid.Errors.Keys);
    }

    [Fact]
    public async Task Blank_code_or_name_is_400_and_a_taken_code_is_409_without_saving()
    {
        var (handlers, store) = Make();

        Assert.IsType<CatalogFailure.Invalid>(FailureOf(await handlers.CreateSupplierAsync(Valid(" "), Ct)));
        Assert.IsType<CatalogFailure.Invalid>(FailureOf(await handlers.CreateSupplierAsync(Valid() with { Name = "" }, Ct)));
        store.CodeExists = true;
        Assert.IsType<CatalogFailure.Duplicate>(FailureOf(await handlers.CreateSupplierAsync(Valid(), Ct)));
        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public async Task A_unique_index_violation_on_save_is_a_duplicate()
    {
        var (handlers, store) = Make();
        store.NextSave = CatalogSave.Duplicate;

        Assert.IsType<CatalogFailure.Duplicate>(FailureOf(await handlers.CreateSupplierAsync(Valid(), Ct)));
    }

    [Fact]
    public async Task Update_checks_404_then_428_then_stale_then_validation_then_duplicate()
    {
        var (handlers, store) = Make();
        var s = store.AddSupplier();

        Assert.IsType<CatalogFailure.NotFound>(FailureOf(await handlers.UpdateSupplierAsync(999, Tag(1), Valid(), Ct)));
        Assert.IsType<CatalogFailure.NotFound>(FailureOf(await handlers.UpdateSupplierAsync(999, null, Valid(), Ct))); // unknown beats missing If-Match
        Assert.IsType<CatalogFailure.PreconditionRequired>(FailureOf(await handlers.UpdateSupplierAsync(s.Id, null, Valid(), Ct)));
        Assert.IsType<CatalogFailure.Stale>(FailureOf(await handlers.UpdateSupplierAsync(s.Id, Tag(9), Valid(), Ct)));
        Assert.IsType<CatalogFailure.Invalid>(FailureOf(await handlers.UpdateSupplierAsync(s.Id, Tag(1), Valid(" "), Ct)));
        store.CodeExists = true;
        Assert.IsType<CatalogFailure.Duplicate>(FailureOf(await handlers.UpdateSupplierAsync(s.Id, Tag(1), Valid(), Ct)));
        store.CodeExists = false;

        var ok = Assert.IsType<CatalogWriteResult<SupplierView>.Succeeded>(await handlers.UpdateSupplierAsync(s.Id, Tag(1), Valid("NEW"), Ct));
        Assert.Equal("NEW", ok.Value.Code);
        Assert.Equal("Ayse", s.ContactName);
    }

    [Fact]
    public async Task Deactivate_is_idempotent_and_keeps_the_current_tag_when_already_inactive()
    {
        var (handlers, store) = Make();
        var active = store.AddSupplier();
        var inactive = store.AddSupplier(active: false);

        var first = Assert.IsType<CatalogWriteResult<SupplierView>.Succeeded>(await handlers.DeactivateSupplierAsync(active.Id, Tag(1), Ct));
        Assert.False(first.Value.IsActive);
        Assert.Equal(Tag(2), first.ETag);
        var noop = Assert.IsType<CatalogWriteResult<SupplierView>.Succeeded>(await handlers.DeactivateSupplierAsync(inactive.Id, Tag(1), Ct));
        Assert.Equal(Tag(1), noop.ETag); // nothing saved, the tag is the locked one
        Assert.Equal(1, store.Saves);
        Assert.IsType<CatalogFailure.PreconditionRequired>(FailureOf(await handlers.DeactivateSupplierAsync(active.Id, null, Ct)));
    }

    [Fact]
    public void The_domain_rejects_blank_and_overlong_values_and_normalises_optionals()
    {
        Assert.Throws<ArgumentException>(() => new Supplier(" ", "n", null, null, null, null));
        Assert.Throws<ArgumentException>(() => new Supplier("c", new string('n', 201), null, null, null, null));
        Assert.Throws<ArgumentException>(() => new Supplier("c", "n", null, new string('9', 51), null, null));
        var s = new Supplier(" c ", " n ", "  ", " 123 ", null, "");
        Assert.Equal(("c", "n", null, "123", null, null), (s.Code, s.Name, s.ContactName, s.Phone, s.Email, s.Address));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VariantSupplier(0, 1, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VariantSupplier(1, 0, false));
    }

    [Theory]
    [InlineData(AuthRoles.Manager, true)]
    [InlineData(AuthRoles.Purchasing, true)]
    [InlineData(AuthRoles.Warehouse, false)]
    [InlineData(AuthRoles.Shelf, false)]
    [InlineData(AuthRoles.Sales, false)]
    public void Supplier_Manage_is_held_by_Manager_and_Purchasing_only(string role, bool expected)
    {
        Assert.Equal(expected, RolePermissionMap.Grants(role, AuthPermissions.SupplierManage));
        Assert.Equal("Supplier.Manage", AuthPermissions.SupplierManage);
        Assert.Contains(AuthPermissions.SupplierManage, AuthPermissions.DeclaredInContract);
        Assert.Equal(expected, RolePermissionMap.PermissionsFor([role]).Contains("Supplier.Manage"));
    }
}

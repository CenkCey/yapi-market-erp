using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Read-side projections of the stock core against the demo catalog (ADR-039/041, permission Stock.Read).</summary>
[Trait("Category", "LocalDb")]
public sealed class StockReadQueriesLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record World(LocalDbTestDatabase Db, Guid UserId, int[] Variants, string UserName) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static async Task<World> CreateWorld()
    {
        var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, "reader.user", ct: Ct);
        var variants = await ctx.ProductVariants.OrderBy(v => v.Id).Select(v => v.Id).ToArrayAsync(Ct);
        return new World(db, user.Id, variants, "reader.user");
    }

    private static async Task<long> PostDocument(World w, params (int Variant, StockLocationCode Location, decimal Quantity)[] lines)
    {
        await using var ctx = w.Db.CreateContext();
        var s = new StockTestServices(ctx);
        var (doc, etag) = await StockTestData.CreateDraftAsync(s, w.UserId, lines, Ct);
        Assert.IsType<PostFlowResult.Posted>(await StockTestData.PostOpeningAsync(s, w.UserId, doc.Id, Guid.NewGuid().ToString("N"), etag, ct: Ct));
        return doc.Id;
    }

    private static StockReadQueries Reads(YapiMarketDbContextHolder h) => h.Reads;

    private sealed class YapiMarketDbContextHolder : IAsyncDisposable
    {
        private readonly Infrastructure.Persistence.YapiMarketDbContext _ctx;

        public YapiMarketDbContextHolder(LocalDbTestDatabase db)
        {
            _ctx = db.CreateContext();
            Services = new StockTestServices(_ctx);
        }

        public StockTestServices Services { get; }
        public StockReadQueries Reads => Services.Reads;

        public ValueTask DisposeAsync() => _ctx.DisposeAsync();
    }

    [Fact]
    public async Task Balances_list_every_variant_including_those_without_stock_and_inactive_ones_with_defaults_and_zero_stock()
    {
        await using var w = await CreateWorld();
        await using var h = new YapiMarketDbContextHolder(w.Db);

        var page = await Reads(h).GetBalancesAsync(new StockBalanceQuery(pageSize: 100), Ct);

        Assert.Equal(8, page.TotalCount);
        Assert.Equal(w.Variants, page.Items.Select(i => i.VariantId).ToArray()); // default: variantId ascending
        Assert.All(page.Items, i =>
        {
            Assert.Equal(Quantity.Zero, i.Stock.Total);
            Assert.Equal(Quantity.Zero, i.Stock.Shelf.Available);
        });
        Assert.Contains(page.Items, i => !i.IsActive);
        var kg = page.Items.First(i => i.Unit.Code == "KG");
        Assert.True(kg.Unit.AllowsFractionalQuantity);
        Assert.False(page.Items.First(i => i.Unit.Code == "PCS").Unit.AllowsFractionalQuantity);
        Assert.NotNull(page.Items.First().ProductFamily.Category.Name);
    }

    [Fact]
    public async Task Balances_show_posted_stock_per_location_with_available_and_the_D14_total()
    {
        await using var w = await CreateWorld();
        await PostDocument(w, (w.Variants[0], StockLocationCode.ShelfArea, 4m), (w.Variants[0], StockLocationCode.Warehouse, 10.000m), (w.Variants[5], StockLocationCode.Warehouse, 2.500m));
        await StockDbChecks.ExecuteAsync(w.Db.ConnectionString,
            $"UPDATE dbo.StockBalances SET OnHand = 3 WHERE VariantId = {w.Variants[0]} AND LocationId = 3; UPDATE dbo.StockBalances SET Reserved = 6 WHERE VariantId = {w.Variants[0]} AND LocationId = 2", Ct);
        await using var h = new YapiMarketDbContextHolder(w.Db);

        var item = (await Reads(h).GetBalancesAsync(new StockBalanceQuery(pageSize: 100), Ct)).Items.Single(i => i.VariantId == w.Variants[0]);
        Assert.Equal(4m, item.Stock.Shelf.OnHand.Value);
        Assert.Equal(10m, item.Stock.Warehouse.OnHand.Value);
        Assert.Equal(6m, item.Stock.Warehouse.Reserved.Value);
        Assert.Equal(4m, item.Stock.Warehouse.Available.Value);
        Assert.Equal(3m, item.Stock.InTransit.OnHand.Value);
        Assert.Equal(17m, item.Stock.Total.Value);

        var single = await Reads(h).GetVariantStockAsync(w.Variants[0], Ct);
        Assert.Equal(item.Stock, single);
        Assert.Equal(2.5m, (await Reads(h).GetVariantStockAsync(w.Variants[5], Ct))!.Warehouse.OnHand.Value);
        Assert.Null(await Reads(h).GetVariantStockAsync(999999, Ct));
    }

    [Fact]
    public async Task Balances_sort_in_the_database_with_variantId_as_tiebreaker_and_filter_by_category_and_active()
    {
        await using var w = await CreateWorld();
        await PostDocument(w, (w.Variants[1], StockLocationCode.Warehouse, 50m), (w.Variants[2], StockLocationCode.Warehouse, 20m), (w.Variants[3], StockLocationCode.ShelfArea, 30m), (w.Variants[2], StockLocationCode.ShelfArea, 40m));
        await using var h = new YapiMarketDbContextHolder(w.Db);
        var reads = Reads(h);

        async Task<int[]> Ids(StockBalanceSortField field, SortDirection dir) =>
            (await reads.GetBalancesAsync(new StockBalanceQuery(pageSize: 100, sort: new StockBalanceSort(field, dir)), Ct)).Items.Select(i => i.VariantId).ToArray();

        // Total: v2 = 60, v1 = 50, v3 = 30, rest 0 (ties by variantId ascending in BOTH directions).
        var zeros = w.Variants.Except([w.Variants[1], w.Variants[2], w.Variants[3]]).Order().ToArray();
        Assert.Equal(new[] { w.Variants[2], w.Variants[1], w.Variants[3] }.Concat(zeros).ToArray(), await Ids(StockBalanceSortField.TotalOnHand, SortDirection.Descending));
        Assert.Equal(zeros.Concat(new[] { w.Variants[3], w.Variants[1], w.Variants[2] }).ToArray(), await Ids(StockBalanceSortField.TotalOnHand, SortDirection.Ascending));
        // Warehouse: v1 50, v2 20, rest 0.
        Assert.Equal(w.Variants[1], (await Ids(StockBalanceSortField.WarehouseOnHand, SortDirection.Descending))[0]);
        Assert.Equal([w.Variants[1], w.Variants[2]], (await Ids(StockBalanceSortField.WarehouseOnHand, SortDirection.Descending)).Take(2).ToArray());
        // Shelf: v2 40, v3 30.
        Assert.Equal([w.Variants[2], w.Variants[3]], (await Ids(StockBalanceSortField.ShelfOnHand, SortDirection.Descending)).Take(2).ToArray());
        Assert.Equal(w.Variants.Reverse().ToArray(), await Ids(StockBalanceSortField.VariantId, SortDirection.Descending));

        var bySku = await reads.GetBalancesAsync(new StockBalanceQuery(pageSize: 100, sort: new StockBalanceSort(StockBalanceSortField.Sku, SortDirection.Ascending)), Ct);
        Assert.Equal(bySku.Items.Select(i => i.Sku).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(), bySku.Items.Select(i => i.Sku).ToArray());
        var byFamily = await reads.GetBalancesAsync(new StockBalanceQuery(pageSize: 100, sort: new StockBalanceSort(StockBalanceSortField.ProductFamilyName, SortDirection.Descending)), Ct);
        Assert.Equal(8, byFamily.TotalCount);

        var inactive = await reads.GetBalancesAsync(new StockBalanceQuery(isActive: false), Ct);
        Assert.Equal(1, inactive.TotalCount);
        var active = await reads.GetBalancesAsync(new StockBalanceQuery(pageSize: 100, isActive: true), Ct);
        Assert.Equal(7, active.TotalCount);
        var categoryId = (await reads.GetBalancesAsync(new StockBalanceQuery(pageSize: 100), Ct)).Items.First().ProductFamily.Category.CategoryId;
        var inCategory = await reads.GetBalancesAsync(new StockBalanceQuery(pageSize: 100, categoryId: categoryId), Ct);
        Assert.All(inCategory.Items, i => Assert.Equal(categoryId, i.ProductFamily.Category.CategoryId));
        Assert.InRange(inCategory.TotalCount, 1, 7);
    }

    [Fact]
    public async Task Balances_paging_returns_pages_and_an_empty_page_with_the_real_total_beyond_the_end()
    {
        await using var w = await CreateWorld();
        await using var h = new YapiMarketDbContextHolder(w.Db);
        var reads = Reads(h);

        var p1 = await reads.GetBalancesAsync(new StockBalanceQuery(page: 1, pageSize: 3), Ct);
        var p3 = await reads.GetBalancesAsync(new StockBalanceQuery(page: 3, pageSize: 3), Ct);
        var p4 = await reads.GetBalancesAsync(new StockBalanceQuery(page: 4, pageSize: 3), Ct);
        var huge = await reads.GetBalancesAsync(new StockBalanceQuery(page: int.MaxValue, pageSize: 100), Ct);
        Assert.Equal(3, p1.Items.Count);
        Assert.Equal(2, p3.Items.Count);
        Assert.Empty(p4.Items);
        Assert.Equal(8, p4.TotalCount);
        Assert.Empty(huge.Items);
        Assert.Equal(8, huge.TotalCount);
        Assert.Equal(w.Variants.Take(3).ToArray(), p1.Items.Select(i => i.VariantId).ToArray());
    }

    [Fact]
    public async Task Movements_are_newest_first_keyset_paged_and_stable_under_concurrent_inserts()
    {
        await using var w = await CreateWorld();
        await PostDocument(w, (w.Variants[0], StockLocationCode.Warehouse, 1m), (w.Variants[1], StockLocationCode.Warehouse, 2m), (w.Variants[2], StockLocationCode.ShelfArea, 3m));
        await PostDocument(w, (w.Variants[3], StockLocationCode.Warehouse, 4m), (w.Variants[4], StockLocationCode.ShelfArea, 5m));
        await using var h = new YapiMarketDbContextHolder(w.Db);
        var reads = Reads(h);

        var page1 = await reads.GetMovementsAsync(new StockMovementQuery(pageSize: 2), Ct);
        Assert.True(page1.HasMore);
        Assert.Equal(2, page1.Items.Count);
        Assert.True(page1.Items[0].MovementId > page1.Items[1].MovementId);
        var first = page1.Items[0];
        Assert.Equal(w.Variants[4], first.VariantId);
        Assert.Equal(MovementType.Opening, first.MovementType);
        Assert.Equal(StockLocationCode.ExternalOpening, first.From);
        Assert.Equal(StockLocationCode.ShelfArea, first.To);
        Assert.Equal(5m, first.Quantity.Value);
        Assert.Equal(MovementReferenceType.OpeningBalance, first.Reference.Type);
        Assert.Equal(w.UserId, first.CreatedBy.UserId);
        Assert.Equal("Test Kullanıcı", first.CreatedBy.DisplayName);
        Assert.False(string.IsNullOrEmpty(first.Sku));
        Assert.False(string.IsNullOrEmpty(first.ProductFamilyName));
        Assert.Equal(TimeSpan.Zero, first.OccurredAt.Offset);

        // A newer movement arrives between page 1 and page 2: keyset paging neither repeats nor skips older rows.
        await PostDocument(w, (w.Variants[6], StockLocationCode.Warehouse, 9m));

        var page2 = await reads.GetMovementsAsync(new StockMovementQuery(pageSize: 2, beforeMovementId: page1.Items[^1].MovementId), Ct);
        var page3 = await reads.GetMovementsAsync(new StockMovementQuery(pageSize: 2, beforeMovementId: page2.Items[^1].MovementId), Ct);
        Assert.True(page2.HasMore);
        Assert.False(page3.HasMore);
        var seen = page1.Items.Concat(page2.Items).Concat(page3.Items).Select(m => m.MovementId).ToArray();
        Assert.Equal(5, seen.Length);
        Assert.Equal(seen.OrderByDescending(x => x).ToArray(), seen);
        Assert.Equal(5, seen.Distinct().Count());

        var exactlyOnePage = await reads.GetMovementsAsync(new StockMovementQuery(pageSize: 6), Ct);
        Assert.Equal(6, exactlyOnePage.Items.Count);
        Assert.False(exactlyOnePage.HasMore); // fetched pageSize + 1: nothing older
    }

    [Fact]
    public async Task Movement_filters_combine_with_and_location_matches_either_side()
    {
        await using var w = await CreateWorld();
        await PostDocument(w, (w.Variants[0], StockLocationCode.Warehouse, 1m), (w.Variants[0], StockLocationCode.ShelfArea, 2m), (w.Variants[1], StockLocationCode.Warehouse, 3m));
        await using var h = new YapiMarketDbContextHolder(w.Db);
        var reads = Reads(h);

        async Task<int> Count(StockMovementFilter f) => (await reads.GetMovementsAsync(new StockMovementQuery(pageSize: 100, filter: f), Ct)).Items.Count;

        Assert.Equal(3, await Count(new StockMovementFilter()));
        Assert.Equal(2, await Count(new StockMovementFilter(VariantId: w.Variants[0])));
        Assert.Equal(2, await Count(new StockMovementFilter(Location: StockLocationCode.Warehouse)));
        Assert.Equal(3, await Count(new StockMovementFilter(Location: StockLocationCode.ExternalOpening))); // the from side
        Assert.Equal(0, await Count(new StockMovementFilter(Location: StockLocationCode.Transit)));
        Assert.Equal(1, await Count(new StockMovementFilter(VariantId: w.Variants[0], Location: StockLocationCode.ShelfArea)));
        Assert.Equal(3, await Count(new StockMovementFilter(MovementType: MovementType.Opening)));
        Assert.Equal(0, await Count(new StockMovementFilter(VariantId: 999999)));
    }

    [Fact]
    public async Task Opening_balance_detail_and_list_project_lines_names_status_and_the_current_ETag()
    {
        await using var w = await CreateWorld();
        await using var h = new YapiMarketDbContextHolder(w.Db);
        var s = h.Services;

        var (draft, draftTag) = await StockTestData.CreateDraftAsync(s, w.UserId,
            [(w.Variants[2], StockLocationCode.Warehouse, 4m), (w.Variants[0], StockLocationCode.ShelfArea, 1m)], Ct);
        var postedId = await PostDocument(w, (w.Variants[4], StockLocationCode.Warehouse, 8m));

        var detail = await s.Reads.GetOpeningBalanceAsync(draft.Id, Ct);
        Assert.NotNull(detail);
        Assert.Equal(OpeningBalanceStatus.Draft, detail.Status);
        Assert.Equal(draftTag.Value, detail.ETag.Value);
        Assert.Equal(draft.Lines.Select(l => l.Id).Order().ToArray(), detail.Lines.Select(l => l.LineId).ToArray()); // ordered by LineId
        Assert.Equal([w.Variants[2], w.Variants[0]], detail.Lines.Select(l => l.VariantId).ToArray());
        Assert.All(detail.Lines, l => Assert.False(string.IsNullOrEmpty(l.Sku) || string.IsNullOrEmpty(l.ProductFamilyName)));
        Assert.Equal(new UserSummary(w.UserId, "Test Kullanıcı"), detail.CreatedBy);
        Assert.Null(detail.PostedBy);
        Assert.Null(detail.PostedAt);
        Assert.Null(detail.CancelledBy);

        var posted = await s.Reads.GetOpeningBalanceAsync(postedId, Ct);
        Assert.Equal(OpeningBalanceStatus.Posted, posted!.Status);
        Assert.Equal(w.UserId, posted.PostedBy!.UserId);
        Assert.NotNull(posted.PostedAt);
        Assert.Null(await s.Reads.GetOpeningBalanceAsync(987654321, Ct));

        var list = await s.Reads.ListOpeningBalancesAsync(new OpeningBalanceListQuery(), Ct);
        Assert.Equal(2, list.TotalCount);
        Assert.Equal(2, list.Items.Single(i => i.OpeningBalanceId == draft.Id).LineCount);
        var onlyPosted = await s.Reads.ListOpeningBalancesAsync(new OpeningBalanceListQuery(status: OpeningBalanceStatus.Posted), Ct);
        Assert.Equal(postedId, Assert.Single(onlyPosted.Items).OpeningBalanceId);
        var byId = await s.Reads.ListOpeningBalancesAsync(new OpeningBalanceListQuery(sort: new OpeningBalanceSort(OpeningBalanceSortField.OpeningBalanceId, SortDirection.Ascending)), Ct);
        Assert.Equal(byId.Items.Select(i => i.OpeningBalanceId).Order().ToArray(), byId.Items.Select(i => i.OpeningBalanceId).ToArray());
        var byStatus = await s.Reads.ListOpeningBalancesAsync(new OpeningBalanceListQuery(sort: new OpeningBalanceSort(OpeningBalanceSortField.Status, SortDirection.Ascending)), Ct);
        Assert.Equal(OpeningBalanceStatus.Draft, byStatus.Items[0].Status); // DRAFT < POSTED by stored text
        Assert.Empty((await s.Reads.ListOpeningBalancesAsync(new OpeningBalanceListQuery(page: 5), Ct)).Items);
    }

    [Fact]
    public async Task Contract_051_movements_and_document_lines_carry_the_variant_unit_and_the_current_active_flag()
    {
        await using var w = await CreateWorld();
        int[] fractional, inactive, plain;
        await using (var ctx = w.Db.CreateContext())
        {
            fractional = await ctx.ProductVariants.Where(v => v.Unit.AllowsFractionalQuantity && v.IsActive).Select(v => v.Id).OrderBy(i => i).ToArrayAsync(Ct);
            inactive = await ctx.ProductVariants.Where(v => !v.IsActive).Select(v => v.Id).OrderBy(i => i).ToArrayAsync(Ct);
            plain = await ctx.ProductVariants.Where(v => !v.Unit.AllowsFractionalQuantity && v.IsActive).Select(v => v.Id).OrderBy(i => i).ToArrayAsync(Ct);
        }

        Assert.NotEmpty(fractional);
        Assert.NotEmpty(inactive);
        Assert.NotEmpty(plain); // the demo catalog covers all three kinds; the test depends on that
        var chosen = new[] { fractional[0], inactive[0], plain[0] }.Distinct().ToArray();
        var postedId = await PostDocument(w, chosen.Select(v => (v, StockLocationCode.Warehouse, 3m)).ToArray());
        await using var h = new YapiMarketDbContextHolder(w.Db);

        var detail = (await h.Reads.GetOpeningBalanceAsync(postedId, Ct))!;
        var movements = (await h.Reads.GetMovementsAsync(new StockMovementQuery(pageSize: 100), Ct)).Items;

        Assert.Equal(chosen.Length, detail.Lines.Count);
        Assert.Equal(chosen.Length, movements.Count);
        await using var check = w.Db.CreateContext();
        foreach (var id in chosen)
        {
            var expected = await check.ProductVariants.Where(v => v.Id == id)
                .Select(v => new { v.IsActive, Unit = new StockUnitSummary(v.Unit.Id, v.Unit.Code, v.Unit.Name, v.Unit.AllowsFractionalQuantity) })
                .SingleAsync(Ct);
            var line = detail.Lines.Single(l => l.VariantId == id);
            Assert.Equal(expected.Unit, line.Unit);
            Assert.Equal(expected.IsActive, line.IsActive);
            Assert.Equal(expected.Unit, movements.Single(m => m.VariantId == id).Unit);
        }

        Assert.Contains(detail.Lines, l => l.Unit.AllowsFractionalQuantity);
        Assert.Contains(detail.Lines, l => !l.IsActive);
    }

    [Fact]
    public async Task Detail_ETag_changes_when_only_the_lines_change()
    {
        await using var w = await CreateWorld();
        await using var h = new YapiMarketDbContextHolder(w.Db);
        var s = h.Services;
        var (draft, tag1) = await StockTestData.CreateDraftAsync(s, w.UserId, [(w.Variants[2], StockLocationCode.Warehouse, 4m)], Ct);

        var tag2 = await s.Runner.ExecuteAsync(async ct =>
        {
            var loaded = (await s.Repository.GetForUpdateAsync(draft.Id, ct))!;
            var rules = await s.Rules.GetAllowsFractionalAsync([w.Variants[2]], ct);
            Assert.True(loaded.Document.ReplaceLines([new OpeningLineInput(w.Variants[2], StockLocationCode.Warehouse, Quantity.From(5m))], rules).IsSuccess);
            return TransactionOutcome<EntityTag>.CommitWith(await s.Repository.SaveAsync(loaded.Document, ct));
        }, Ct);

        await using var h2 = new YapiMarketDbContextHolder(w.Db);
        var detail = (await h2.Reads.GetOpeningBalanceAsync(draft.Id, Ct))!;
        Assert.Equal(tag2.Value, detail.ETag.Value);
        Assert.NotEqual(tag1.Value, detail.ETag.Value);
        Assert.Equal(5m, Assert.Single(detail.Lines).Quantity.Value);
    }
}

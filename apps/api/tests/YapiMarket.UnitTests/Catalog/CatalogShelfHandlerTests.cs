using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.UnitTests.Catalog;

/// <summary>Shelf create/update/deactivate rules of <see cref="CatalogShelfHandlers"/> and the S4 domain guards, over in-memory fakes (no database).</summary>
public class CatalogShelfHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EntityTag Tag(int v) => FakeShelfStore.Tag(v);

    private sealed class Runner : ITransactionRunner
    {
        public bool ThrowBusy { get; set; }

        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default)
        {
            if (ThrowBusy) throw new ServiceBusyException("busy");
            return (await work(cancellationToken)).Result;
        }
    }

    private static (CatalogShelfHandlers Handlers, FakeShelfStore Store, Runner Runner) Make()
    {
        var store = new FakeShelfStore([]);
        var runner = new Runner();
        return (new CatalogShelfHandlers(runner, store), store, runner);
    }

    private static CatalogFailure FailureOf(CatalogWriteResult<ShelfView> r) => Assert.IsType<CatalogWriteResult<ShelfView>.Failed>(r).Failure;

    private static Dictionary<string, string[]> Errors(CatalogWriteResult<ShelfView> r) =>
        ((CatalogFailure.Invalid)FailureOf(r)).Errors.ToDictionary(e => e.Key, e => e.Value);

    [Theory]
    [InlineData(1, true)]
    [InlineData(32, true)]
    [InlineData(33, false)]
    public async Task Code_length_boundaries(int length, bool valid)
    {
        var (handlers, store, _) = Make();

        var result = await handlers.CreateShelfAsync(new ShelfBody(new string('c', length), "N"), Ct);

        Assert.Equal(valid, result is CatalogWriteResult<ShelfView>.Succeeded);
        if (!valid) Assert.Contains("code", Errors(result).Keys);
        Assert.Equal(valid ? 1 : 0, store.Added);
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public async Task Name_length_boundaries(int length, bool valid)
    {
        var (handlers, _, _) = Make();

        var result = await handlers.CreateShelfAsync(new ShelfBody("A-1", new string('n', length)), Ct);

        Assert.Equal(valid, result is CatalogWriteResult<ShelfView>.Succeeded);
        if (!valid) Assert.Contains("name", Errors(result).Keys);
    }

    [Fact]
    public async Task Blank_code_and_name_are_reported_together_and_nothing_is_added()
    {
        var (handlers, store, runner) = Make();

        var result = await handlers.CreateShelfAsync(new ShelfBody("  ", ""), Ct);

        Assert.Equal(["code", "name"], Errors(result).Keys.Order());
        Assert.Equal(0, store.Added);
    }

    [Fact]
    public async Task Create_trims_and_returns_an_active_shelf_with_the_saved_tag()
    {
        var (handlers, _, _) = Make();

        var ok = Assert.IsType<CatalogWriteResult<ShelfView>.Succeeded>(await handlers.CreateShelfAsync(new ShelfBody(" A-1 ", " Aisle "), Ct));

        Assert.Equal(("A-1", "Aisle", true), (ok.Value.Code, ok.Value.Name, ok.Value.IsActive));
        Assert.Equal(Tag(2), ok.ETag);
    }

    [Fact]
    public async Task Create_with_an_existing_code_is_duplicate_both_by_precheck_and_by_the_unique_index()
    {
        var (handlers, store, _) = Make();
        store.CodeExists = true;
        Assert.IsType<CatalogFailure.Duplicate>(FailureOf(await handlers.CreateShelfAsync(new ShelfBody("A", "N"), Ct)));

        store.CodeExists = false;
        store.NextSave = CatalogSave.Duplicate; // a concurrent create won the race
        Assert.IsType<CatalogFailure.Duplicate>(FailureOf(await handlers.CreateShelfAsync(new ShelfBody("A", "N"), Ct)));
    }

    [Fact]
    public async Task Update_checks_404_428_stale_before_validation_and_duplicate()
    {
        var (handlers, store, _) = Make();
        var shelf = store.AddShelf("A-1");
        store.CodeExists = true;

        Assert.IsType<CatalogFailure.NotFound>(FailureOf(await handlers.UpdateShelfAsync(999, null, new ShelfBody("", ""), Ct)));
        Assert.IsType<CatalogFailure.NotFound>(FailureOf(await handlers.UpdateShelfAsync(999, Tag(1), new ShelfBody("X", "Y"), Ct)));
        Assert.IsType<CatalogFailure.PreconditionRequired>(FailureOf(await handlers.UpdateShelfAsync(shelf.Id, null, new ShelfBody("", ""), Ct)));
        Assert.IsType<CatalogFailure.Stale>(FailureOf(await handlers.UpdateShelfAsync(shelf.Id, Tag(7), new ShelfBody("", ""), Ct)));
        Assert.Contains("code", Errors(await handlers.UpdateShelfAsync(shelf.Id, Tag(1), new ShelfBody("", "Y"), Ct)).Keys);
        Assert.IsType<CatalogFailure.Duplicate>(FailureOf(await handlers.UpdateShelfAsync(shelf.Id, Tag(1), new ShelfBody("B-2", "Y"), Ct)));
    }

    [Fact]
    public async Task Update_replaces_code_and_name_and_works_on_an_inactive_shelf()
    {
        var (handlers, store, _) = Make();
        var shelf = store.AddShelf("A-1", active: false);

        var ok = Assert.IsType<CatalogWriteResult<ShelfView>.Succeeded>(await handlers.UpdateShelfAsync(shelf.Id, Tag(1), new ShelfBody("B-2", "New"), Ct));

        Assert.Equal(("B-2", "New", false), (ok.Value.Code, ok.Value.Name, ok.Value.IsActive));
        Assert.Equal(Tag(2), ok.ETag);
    }

    [Fact]
    public async Task Deactivate_is_in_use_while_an_active_variant_is_assigned_else_it_deactivates()
    {
        var (handlers, store, _) = Make();
        var shelf = store.AddShelf("A-1");
        store.ShelvesWithActiveAssignments.Add(shelf.Id);

        Assert.IsType<CatalogFailure.InUse>(FailureOf(await handlers.DeactivateShelfAsync(shelf.Id, Tag(1), Ct)));
        Assert.True(shelf.IsActive);

        store.ShelvesWithActiveAssignments.Clear();
        var ok = Assert.IsType<CatalogWriteResult<ShelfView>.Succeeded>(await handlers.DeactivateShelfAsync(shelf.Id, Tag(1), Ct));
        Assert.False(ok.Value.IsActive);
        Assert.False(shelf.IsActive);
    }

    [Fact]
    public async Task Deactivating_an_inactive_shelf_is_a_no_op_with_the_current_tag_and_no_usage_check()
    {
        var (handlers, store, _) = Make();
        var shelf = store.AddShelf("A-1", active: false);
        store.ShelvesWithActiveAssignments.Add(shelf.Id);

        var ok = Assert.IsType<CatalogWriteResult<ShelfView>.Succeeded>(await handlers.DeactivateShelfAsync(shelf.Id, Tag(1), Ct));

        Assert.Equal(Tag(1), ok.ETag);
        Assert.DoesNotContain("HasActive", store.Calls);
    }

    [Fact]
    public async Task Deactivate_checks_404_428_stale_first()
    {
        var (handlers, store, _) = Make();
        var shelf = store.AddShelf("A-1");
        store.ShelvesWithActiveAssignments.Add(shelf.Id);

        Assert.IsType<CatalogFailure.NotFound>(FailureOf(await handlers.DeactivateShelfAsync(999, Tag(1), Ct)));
        Assert.IsType<CatalogFailure.PreconditionRequired>(FailureOf(await handlers.DeactivateShelfAsync(shelf.Id, null, Ct)));
        Assert.IsType<CatalogFailure.Stale>(FailureOf(await handlers.DeactivateShelfAsync(shelf.Id, Tag(9), Ct)));
    }

    [Fact]
    public async Task A_busy_runner_is_Busy_for_every_shelf_write()
    {
        var (handlers, store, runner) = Make();
        var shelf = store.AddShelf("A-1");
        runner.ThrowBusy = true;

        Assert.IsType<CatalogFailure.Busy>(FailureOf(await handlers.CreateShelfAsync(new ShelfBody("A", "N"), Ct)));
        Assert.IsType<CatalogFailure.Busy>(FailureOf(await handlers.UpdateShelfAsync(shelf.Id, Tag(1), new ShelfBody("A", "N"), Ct)));
        Assert.IsType<CatalogFailure.Busy>(FailureOf(await handlers.DeactivateShelfAsync(shelf.Id, Tag(1), Ct)));
    }

    [Fact]
    public void Shelf_guards_its_code_and_name()
    {
        Assert.Throws<ArgumentException>(() => new Shelf(" ", "N"));
        Assert.Throws<ArgumentException>(() => new Shelf(new string('c', 33), "N"));
        Assert.Throws<ArgumentException>(() => new Shelf("C", new string('n', 101)));
        var shelf = new Shelf(" A ", " B ");
        Assert.Equal(("A", "B", true), (shelf.Code, shelf.Name, shelf.IsActive));
        shelf.Deactivate();
        Assert.False(shelf.IsActive);
    }

    [Fact]
    public void An_assignment_closes_once_and_never_ends_before_it_started()
    {
        var start = new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero);
        var assignment = new VariantShelfAssignment(10001, 5, start);

        assignment.End(start.AddMinutes(-5)); // clock stepped back

        Assert.Equal(start, assignment.EndedAt);
        Assert.Throws<InvalidOperationException>(() => assignment.End(start.AddHours(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VariantShelfAssignment(0, 5, start));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VariantShelfAssignment(1, 0, start));
    }
}

using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using YapiMarket.Application.Catalog;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class RoutingAndOrderingTests(ApiFixture fx)
{
    private HttpClient Client() => fx.ClientWithBearer("Sales");

    // ---- F7: trailing slash, HEAD, OPTIONS ----

    [Fact]
    public async Task Trailing_slash_on_variants_is_served_by_the_list_endpoint()
    {
        var response = await Client().GetAsync("/api/v1/variants/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = (await ApiFixture.JsonAsync(response)).RootElement;
        Assert.Equal(8, root.GetProperty("totalCount").GetInt32());
        Assert.Equal(8, root.GetProperty("items").GetArrayLength());
        Assert.Equal(1, root.GetProperty("page").GetInt32());
    }

    [Fact]
    public async Task Trailing_slash_on_option_lists_is_served_too()
    {
        foreach (var path in new[] { "/api/v1/categories/", "/api/v1/brands/", "/api/v1/units/" })
        {
            Assert.Equal(HttpStatusCode.OK, (await Client().GetAsync(path)).StatusCode);
        }
    }

    // Observed behaviour (documented in the report): HEAD and OPTIONS are not mapped, so for an authenticated caller on a known route
    // they get 405 METHOD_NOT_ALLOWED with "Allow: GET"; unauthenticated callers get 401 first. There is no CORS policy (decision pending).
    [Theory]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    public async Task Head_and_options_on_known_routes_are_405_for_authenticated_and_401_for_anonymous(string method)
    {
        foreach (var path in new[] { "/api/v1/variants", "/api/v1/variants/1", "/api/v1/units" })
        {
            var auth = await Client().SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
            Assert.Equal(HttpStatusCode.MethodNotAllowed, auth.StatusCode);
            Assert.Contains("GET", auth.Content.Headers.Allow);
            if (method != "HEAD") // HEAD responses carry no body by definition
            {
                await ProblemAssert.ProblemAsync(auth, HttpStatusCode.MethodNotAllowed, "METHOD_NOT_ALLOWED");
            }

            var anon = await fx.Anonymous().SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
            Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
            Assert.Null(anon.Headers.Location);
        }
    }

    // ---- F8: ordering at API level, compared with the database collation itself ----

    private async Task<int[]> ApiIdsAsync(string sort)
    {
        var response = await Client().GetAsync("/api/v1/variants?pageSize=100&sort=" + Uri.EscapeDataString(sort));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await ApiFixture.JsonAsync(response)).RootElement.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("variantId").GetInt32()).ToArray();
    }

    [Fact]
    public async Task Sku_sort_matches_database_ordering_in_both_directions()
    {
        await using var db = fx.Db.CreateContext();
        var asc = await db.ProductVariants.AsNoTracking().OrderBy(v => v.Sku).ThenBy(v => v.Id).Select(v => v.Id).ToArrayAsync();
        var desc = await db.ProductVariants.AsNoTracking().OrderByDescending(v => v.Sku).ThenBy(v => v.Id).Select(v => v.Id).ToArrayAsync();
        Assert.Equal(asc, await ApiIdsAsync("sku"));
        Assert.Equal(desc, await ApiIdsAsync("-sku"));
        Assert.Equal(asc.Reverse().ToArray(), desc); // SKUs are unique
    }

    [Fact]
    public async Task Family_name_sort_matches_database_ordering_with_variant_id_tiebreaker()
    {
        await using var db = fx.Db.CreateContext();
        var asc = await db.ProductVariants.AsNoTracking().OrderBy(v => v.ProductFamily.Name).ThenBy(v => v.Id).Select(v => v.Id).ToArrayAsync();
        var desc = await db.ProductVariants.AsNoTracking().OrderByDescending(v => v.ProductFamily.Name).ThenBy(v => v.Id).Select(v => v.Id).ToArrayAsync();
        Assert.Equal(asc, await ApiIdsAsync("productFamilyName"));
        Assert.Equal(desc, await ApiIdsAsync("-productFamilyName"));
    }

    [Fact]
    public async Task Sales_price_sort_matches_database_ordering_with_variant_id_tiebreaker()
    {
        await using var db = fx.Db.CreateContext();
        var asc = await db.ProductVariants.AsNoTracking().OrderBy(v => v.SalesPrice).ThenBy(v => v.Id).Select(v => v.Id).ToArrayAsync();
        var desc = await db.ProductVariants.AsNoTracking().OrderByDescending(v => v.SalesPrice).ThenBy(v => v.Id).Select(v => v.Id).ToArrayAsync();
        Assert.Equal(asc, await ApiIdsAsync("salesPrice"));
        Assert.Equal(desc, await ApiIdsAsync("-salesPrice"));
    }

    [Fact]
    public async Task Paging_through_a_sorted_list_is_deterministic_and_complete()
    {
        var all = await ApiIdsAsync("productFamilyName");
        var paged = new List<int>();
        for (var page = 1; page <= 4; page++)
        {
            var response = await Client().GetAsync($"/api/v1/variants?pageSize=2&page={page}&sort=productFamilyName");
            paged.AddRange((await ApiFixture.JsonAsync(response)).RootElement.GetProperty("items").EnumerateArray()
                .Select(i => i.GetProperty("variantId").GetInt32()));
        }

        Assert.Equal(all, paged);
    }

    // ---- F10: client abort is not a server error ----

    private sealed class CapturingLogger : ILoggerProvider, ILogger
    {
        public List<(LogLevel Level, string Category, string Message)> Entries { get; init; } = [];
        private string _category = "";
        public ILogger CreateLogger(string categoryName) => new CapturingLogger { Entries = Entries, _category = categoryName };
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, _category, formatter(state, exception) + exception));
        }
    }

    private sealed class WaitingQueries(TaskCompletionSource started) : ICatalogQueries
    {
        public async Task<ProductVariantDetail?> GetVariantByIdAsync(int variantId, CancellationToken cancellationToken = default)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken); // throws OperationCanceledException once the client aborts
            return null;
        }

        public Task<PagedResult<ProductVariantListItem>> ListVariantsAsync(VariantListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PagedResult<CategoryListItem>> ListCategoriesAsync(CategoryListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PagedResult<BrandListItem>> ListBrandsAsync(BrandListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PagedResult<UnitListItem>> ListUnitsAsync(UnitListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Client_abort_is_not_logged_as_an_error_or_turned_into_a_500()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logs = new CapturingLogger();
        await using var factory = new ApiFactory(fx, "Production")
        {
            ExtraServices = s =>
            {
                s.AddScoped<ICatalogQueries>(_ => new WaitingQueries(started));
                s.AddLogging(b => b.AddProvider(logs));
            },
        };
        var client = ApiFixture.NewClient(factory);
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", fx.Token(["Shelf"]));

        using var cts = new CancellationTokenSource();
        var request = client.GetAsync($"/api/v1/variants/{fx.VariantIdsBySku.Values.First()}", cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        // Give the server pipeline a moment to unwind, then assert nothing was logged at Error or above.
        await Task.Delay(500);
        string[] errors;
        lock (logs.Entries)
        {
            errors = logs.Entries.Where(e => e.Level >= LogLevel.Error).Select(e => $"{e.Category}: {e.Message}").ToArray();
        }

        Assert.Empty(errors);
    }
}

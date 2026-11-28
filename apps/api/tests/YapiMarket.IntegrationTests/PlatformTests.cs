using System.Net;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Catalog;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class PlatformTests(ApiFixture fx)
{
    private sealed class ThrowingQueries : ICatalogQueries
    {
        private static Exception Boom() => new InvalidOperationException("SECRET-INTERNAL-DETAIL connection=xyz");
        public Task<ProductVariantDetail?> GetVariantByIdAsync(int variantId, CancellationToken cancellationToken = default) => throw Boom();
        public Task<PagedResult<ProductVariantListItem>> ListVariantsAsync(VariantListQuery query, CancellationToken cancellationToken = default) => throw Boom();
        public Task<PagedResult<CategoryListItem>> ListCategoriesAsync(CategoryListQuery query, CancellationToken cancellationToken = default) => throw Boom();
        public Task<PagedResult<BrandListItem>> ListBrandsAsync(BrandListQuery query, CancellationToken cancellationToken = default) => throw Boom();
        public Task<PagedResult<UnitListItem>> ListUnitsAsync(UnitListQuery query, CancellationToken cancellationToken = default) => throw Boom();
    }

    [Fact]
    public async Task Unexpected_failure_is_500_INTERNAL_ERROR_without_exception_detail_outside_development()
    {
        await using var factory = new ApiFactory(fx, "Production")
        {
            ExtraServices = s => s.AddScoped<ICatalogQueries, ThrowingQueries>(),
        };
        var client = ApiFixture.NewClient(factory);
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", fx.Token([AuthRoles.Shelf]));

        var response = await client.GetAsync($"/api/v1/variants/{fx.VariantIdsBySku.Values.First()}"); // must exist: the ETag is read before the faked query
        var root = await ProblemAssert.ProblemAsync(response, HttpStatusCode.InternalServerError, "INTERNAL_ERROR");
        Assert.DoesNotContain("SECRET-INTERNAL-DETAIL", root.ToString());
        Assert.DoesNotContain("InvalidOperationException", root.ToString());
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task Missing_jwt_configuration_fails_fast_at_startup()
    {
        await using var factory = new ApiFactory(fx, "Production", withAuthSettings: false);
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("Auth:Jwt", ex.ToString());
    }

    [Fact]
    public async Task Openapi_document_is_not_exposed_outside_development()
    {
        // Anonymous callers hit the fallback policy (401) and authenticated callers find no route (404): never the document.
        Assert.Equal(HttpStatusCode.Unauthorized, (await fx.Anonymous().GetAsync("/openapi/v1.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fx.ClientWithBearer(AuthRoles.Manager).GetAsync("/openapi/v1.json")).StatusCode);
    }

    [Fact]
    public async Task Success_and_error_responses_carry_no_store()
    {
        var client = fx.ClientWithBearer(AuthRoles.Shelf);
        foreach (var url in new[] { "/api/v1/units", "/api/v1/variants/abc", "/api/v1/nope" })
        {
            Assert.Contains("no-store", (await client.GetAsync(url)).Headers.CacheControl?.ToString());
        }

        Assert.Contains("no-store", (await fx.Anonymous().GetAsync("/api/v1/units")).Headers.CacheControl?.ToString());
    }
}

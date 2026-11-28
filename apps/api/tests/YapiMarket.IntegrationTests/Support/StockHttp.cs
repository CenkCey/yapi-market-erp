using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using YapiMarket.Application.Auth;
using YapiMarket.TestSupport;

namespace YapiMarket.IntegrationTests.Support;

/// <summary>Request builders and fixtures for the stock API tests. Each test class owns its ApiFixture (own throwaway database), so variants may be added freely.</summary>
public static class StockHttp
{
    public const string Documents = "/api/v1/opening-balances";

    public static HttpRequestMessage Request(
        HttpMethod method, string path, object? json = null, string? ifMatch = null, string? key = null, string? xsrf = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (json is not null) request.Content = JsonContent.Create(json);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (key is not null) request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        if (xsrf is not null) request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", xsrf);
        return request;
    }

    public static object Line(int variantId, string location = "WAREHOUSE", string quantity = "5.000") => new { variantId, location, quantity };

    public static object Lines(params object[] lines) => new { lines };

    public static string Path(long id, string? action = null) => action is null ? $"{Documents}/{id}" : $"{Documents}/{id}/{action}";

    public static async Task<int[]> NewVariantsAsync(this ApiFixture fx, int count, bool fractional = false)
    {
        await using var db = fx.Db.CreateContext();
        return await StockTestData.AddVariantsAsync(db, count, fractional);
    }

    public static HttpClient Manager(this ApiFixture fx) => fx.ClientWithBearer(AuthRoles.Manager);

    /// <summary>Creates a draft through the API and returns its id, the ETag header value (quoted) and the body text.</summary>
    public static async Task<Draft> CreateDraftAsync(this ApiFixture fx, HttpClient client, params object[] lines)
    {
        var response = await client.SendAsync(Request(HttpMethod.Post, Documents, Lines(lines)));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var id = JsonDocument.Parse(body).RootElement.GetProperty("openingBalanceId").GetInt64();
        Assert.Equal(Path(id), response.Headers.Location?.OriginalString);
        return new Draft(id, response.Headers.ETag!.Tag, body);
    }

    public sealed record Draft(long Id, string ETag, string Body);

    public static async Task<JsonElement> JsonOkAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        Assert.Equal(expected, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }
}

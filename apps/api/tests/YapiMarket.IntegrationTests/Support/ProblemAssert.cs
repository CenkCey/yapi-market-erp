using System.Net;
using System.Text.Json;

namespace YapiMarket.IntegrationTests.Support;

public static class ProblemAssert
{
    /// <summary>Asserts an RFC 9457 problem+json response with exactly one code and the contract's required members.</summary>
    public static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var root = (await ApiFixture.JsonAsync(response)).RootElement.Clone();
        Assert.Equal(code, root.GetProperty("code").GetString());
        Assert.Equal((int)status, root.GetProperty("status").GetInt32());
        Assert.Equal("urn:yapimarket:problem:" + code.ToLowerInvariant().Replace('_', '-'), root.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("detail").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("traceId").GetString()));
        return root;
    }

    public static async Task<JsonElement> ValidationAsync(HttpResponseMessage response, params string[] expectedKeys)
    {
        var root = await ProblemAsync(response, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        var keys = root.GetProperty("errors").EnumerateObject().Select(p => p.Name).Order().ToArray();
        Assert.Equal(expectedKeys.Order().ToArray(), keys);
        foreach (var p in root.GetProperty("errors").EnumerateObject())
        {
            Assert.True(p.Value.GetArrayLength() >= 1);
        }

        return root;
    }
}

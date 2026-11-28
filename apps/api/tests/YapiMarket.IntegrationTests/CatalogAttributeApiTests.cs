using System.Net;
using System.Text;
using System.Text.Json;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// Catalog slice S2 (contract 0.5.3, ADR-047) over real HTTP and LocalDB: createCategory, getCategoryById, updateCategory,
/// createAttributeDefinition, updateAttributeDefinition, replaceAttributeOptions; pipeline order, ETag / If-Match, DUPLICATE_VALUE mapping
/// of the unique indexes and the concurrency scenarios. Own fixture = own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class CatalogAttributeApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static JsonElement Root(Reply r) => JsonDocument.Parse(r.Body).RootElement;

    private static string Unique(string prefix) => prefix + " " + Guid.NewGuid().ToString("N")[..10];

    private async Task<(int Id, string ETag)> NewCategoryAsync(HttpClient manager)
    {
        var reply = await Send(manager, Request(HttpMethod.Post, "/api/v1/categories", new { name = Unique("Kat") }));
        Assert.Equal("201", reply.Summary);
        return (Root(reply).GetProperty("categoryId").GetInt32(), reply.ETag!);
    }

    private async Task<(int Id, string ETag, JsonElement Body)> NewDefinitionAsync(
        HttpClient manager, int categoryId, string type = "OPTION", string? key = null, object[]? options = null)
    {
        var body = options is null
            ? (object)new { key = key ?? "k" + Guid.NewGuid().ToString("N")[..10], name = "Ad", type, isRequired = false }
            : new { key = key ?? "k" + Guid.NewGuid().ToString("N")[..10], name = "Ad", type, isRequired = false, options };
        var reply = await Send(manager, Request(HttpMethod.Post, $"/api/v1/categories/{categoryId}/attributes", body));
        Assert.Equal("201", reply.Summary);
        var json = Root(reply);
        return (json.GetProperty("attributeDefinitionId").GetInt32(), reply.ETag!, json);
    }

    private static object Opt(int? id, string value, bool active = true) => new { optionId = id, value, isActive = active };

    // ---------- categories ----------

    [Fact]
    public async Task Category_create_get_rename_etag_stale_428_404_400_and_duplicate()
    {
        var manager = fx.Manager();
        var name = Unique("Kategori");
        var created = await Send(manager, Request(HttpMethod.Post, "/api/v1/categories", new { name = "  " + name + "  " }));
        Assert.Equal("201", created.Summary);
        var json = Root(created);
        var id = json.GetProperty("categoryId").GetInt32();
        Assert.Equal(name, json.GetProperty("name").GetString());
        Assert.Equal(0, json.GetProperty("attributes").GetArrayLength());
        Assert.Equal($"/api/v1/categories/{id}", created.Location);
        Assert.Equal(created.ETag, json.GetProperty("etag").GetString());

        var get = await Send(manager, Request(HttpMethod.Get, $"/api/v1/categories/{id}"));
        Assert.Equal("200", get.Summary);
        Assert.Equal(created.ETag, get.ETag);
        Assert.Equal(created.Body, get.Body);

        Assert.Equal("409 DUPLICATE_VALUE", (await Send(manager, Request(HttpMethod.Post, "/api/v1/categories", new { name = name.ToUpper(new System.Globalization.CultureInfo("tr-TR")) }))).Summary);

        var renamed = await Send(manager, Request(HttpMethod.Put, $"/api/v1/categories/{id}", new { name = name + " 2" }, ifMatch: created.ETag));
        Assert.Equal("200", renamed.Summary);
        Assert.NotEqual(created.ETag, renamed.ETag);

        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/categories/{id}", new { name = "x" }, ifMatch: created.ETag))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/categories/{id}", new { name = "x" }))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(HttpMethod.Put, "/api/v1/categories/2000000000", new { name = "x" }))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(HttpMethod.Get, "/api/v1/categories/2000000000"))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Get, "/api/v1/categories/abc"))).Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/categories/{id}", new { name = " " }, ifMatch: created.ETag))).Summary);
        var blank = await Send(manager, Request(HttpMethod.Put, $"/api/v1/categories/{id}", new { name = " " }, ifMatch: renamed.ETag));
        Assert.Equal("400 VALIDATION_FAILED", blank.Summary);
        Assert.True(Root(blank).GetProperty("errors").TryGetProperty("name", out _));
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, "/api/v1/categories", new { name = new string('x', 101) }))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, "/api/v1/categories", new { name = "x", extra = 1 }))).Summary);

        var other = await NewCategoryAsync(manager);
        Assert.Equal("409 DUPLICATE_VALUE", (await Send(manager, Request(HttpMethod.Put, $"/api/v1/categories/{other.Id}", new { name = name + " 2" }, ifMatch: other.ETag))).Summary);
    }

    // ---------- attribute definitions ----------

    [Fact]
    public async Task Definition_create_with_options_appears_in_the_category_and_key_is_unique_per_category()
    {
        var manager = fx.Manager();
        var cat = await NewCategoryAsync(manager);
        var def = await NewDefinitionAsync(manager, cat.Id, "OPTION", "bag_weight", [Opt(null, "25 kg"), Opt(null, "50 kg", false)]);
        Assert.Equal(cat.Id, def.Body.GetProperty("categoryId").GetInt32());
        Assert.Equal("OPTION", def.Body.GetProperty("type").GetString());
        Assert.Equal(def.ETag, def.Body.GetProperty("etag").GetString());
        var options = def.Body.GetProperty("options").EnumerateArray().ToArray();
        Assert.Equal(["25 kg", "50 kg"], options.Select(o => o.GetProperty("value").GetString()));
        Assert.False(options[1].GetProperty("isActive").GetBoolean());

        var category = Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/categories/{cat.Id}")));
        Assert.Equal(def.Id, category.GetProperty("attributes").EnumerateArray().Single().GetProperty("attributeDefinitionId").GetInt32());

        Assert.Equal("409 DUPLICATE_VALUE", (await Send(manager, Request(HttpMethod.Post, $"/api/v1/categories/{cat.Id}/attributes",
            new { key = "bag_weight", name = "X", type = "TEXT", isRequired = false }))).Summary);
        var otherCategory = await NewCategoryAsync(manager);
        await NewDefinitionAsync(manager, otherCategory.Id, "TEXT", "bag_weight"); // same key in another category is fine
    }

    [Fact]
    public async Task Definition_create_validation_and_404()
    {
        var manager = fx.Manager();
        var cat = await NewCategoryAsync(manager);
        string Path() => $"/api/v1/categories/{cat.Id}/attributes";

        var bad = await Send(manager, Request(HttpMethod.Post, Path(), new { key = "Bad Key", name = " ", type = "COLOR", isRequired = false }));
        Assert.Equal("400 VALIDATION_FAILED", bad.Summary);
        var errors = Root(bad).GetProperty("errors");
        Assert.True(errors.TryGetProperty("key", out _) && errors.TryGetProperty("name", out _) && errors.TryGetProperty("type", out _));

        var onText = await Send(manager, Request(HttpMethod.Post, Path(), new { key = "t1", name = "N", type = "TEXT", isRequired = false, options = new[] { Opt(null, "a") } }));
        Assert.True(Root(onText).GetProperty("errors").TryGetProperty("options", out _));
        var dup = await Send(manager, Request(HttpMethod.Post, Path(), new { key = "o1", name = "N", type = "OPTION", isRequired = false, options = new[] { Opt(null, "A"), Opt(null, "a") } }));
        Assert.True(Root(dup).GetProperty("errors").TryGetProperty("options[1].value", out _)); // 400, not 409
        var shape = await Send(manager, Request(HttpMethod.Post, Path(), new { key = "o2", name = "N", type = "OPTION", isRequired = false, options = new object[] { new { value = "a" } } }));
        Assert.Equal("400 VALIDATION_FAILED", shape.Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, Path(), new { key = "o3", name = "N", type = "OPTION", isRequired = "yes" }))).Summary);

        Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(HttpMethod.Post, "/api/v1/categories/2000000000/attributes",
            new { key = "k", name = "N", type = "TEXT", isRequired = false }))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, "/api/v1/categories/abc/attributes",
            new { key = "k", name = "N", type = "TEXT", isRequired = false }))).Summary);
    }

    [Fact]
    public async Task Definition_update_replaces_name_type_required_with_new_etag_and_key_is_not_accepted()
    {
        var manager = fx.Manager();
        var cat = await NewCategoryAsync(manager);
        var def = await NewDefinitionAsync(manager, cat.Id, "OPTION", options: [Opt(null, "a")]);
        var path = $"/api/v1/attribute-definitions/{def.Id}";

        var updated = await Send(manager, Request(HttpMethod.Put, path, new { name = "Yeni", type = "OPTION", isRequired = true }, ifMatch: def.ETag));
        Assert.Equal("200", updated.Summary);
        Assert.NotEqual(def.ETag, updated.ETag);
        Assert.True(Root(updated).GetProperty("isRequired").GetBoolean());
        Assert.Equal(1, Root(updated).GetProperty("options").GetArrayLength());

        // an unchanged body still returns a NEW etag
        var same = await Send(manager, Request(HttpMethod.Put, path, new { name = "Yeni", type = "OPTION", isRequired = true }, ifMatch: updated.ETag));
        Assert.Equal("200", same.Summary);
        Assert.NotEqual(updated.ETag, same.ETag);

        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { key = "k", name = "Yeni", type = "OPTION", isRequired = true }, ifMatch: same.ETag))).Summary);
        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, path, new { name = "x", type = "OPTION", isRequired = true }, ifMatch: def.ETag))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(HttpMethod.Put, path, new { name = "x", type = "OPTION", isRequired = true }))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(HttpMethod.Put, "/api/v1/attribute-definitions/2000000000", new { name = "x", type = "TEXT", isRequired = true }, ifMatch: def.ETag))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { name = "x", type = "NOPE", isRequired = true }, ifMatch: same.ETag))).Summary);

        // no values can exist yet (S3), so the type may change; leaving OPTION drops the options
        var asText = await Send(manager, Request(HttpMethod.Put, path, new { name = "Yeni", type = "TEXT", isRequired = false }, ifMatch: same.ETag));
        Assert.Equal("200", asText.Summary);
        Assert.Equal(0, Root(asText).GetProperty("options").GetArrayLength());
    }

    // ---------- options ----------

    [Fact]
    public async Task Options_replace_keeps_ids_adds_removes_reorders_and_changes_the_etag()
    {
        var manager = fx.Manager();
        var cat = await NewCategoryAsync(manager);
        var def = await NewDefinitionAsync(manager, cat.Id, "OPTION", options: [Opt(null, "25 kg"), Opt(null, "50 kg")]);
        var ids = def.Body.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("optionId").GetInt32()).ToArray();
        var path = $"/api/v1/attribute-definitions/{def.Id}/options";

        var replaced = await Send(manager, Request(HttpMethod.Put, path,
            new { options = new[] { Opt(null, "40 kg"), Opt(ids[1], "50 kg (yeni)", false) } }, ifMatch: def.ETag));
        Assert.Equal("200", replaced.Summary);
        Assert.NotEqual(def.ETag, replaced.ETag);
        var options = Root(replaced).GetProperty("options").EnumerateArray().ToArray();
        Assert.Equal(["40 kg", "50 kg (yeni)"], options.Select(o => o.GetProperty("value").GetString()));
        Assert.Equal(ids[1], options[1].GetProperty("optionId").GetInt32());
        Assert.False(options[1].GetProperty("isActive").GetBoolean());
        Assert.DoesNotContain(ids[0], options.Select(o => o.GetProperty("optionId").GetInt32())); // unused option removed

        // an identical list still yields a new etag
        var again = await Send(manager, Request(HttpMethod.Put, path, new { options = new[] { Opt(options[0].GetProperty("optionId").GetInt32(), "40 kg"), Opt(ids[1], "50 kg (yeni)", false) } }, ifMatch: replaced.ETag));
        Assert.Equal("200", again.Summary);
        Assert.NotEqual(replaced.ETag, again.ETag);

        var get = await Send(manager, Request(HttpMethod.Get, $"/api/v1/categories/{cat.Id}"));
        Assert.Equal(Root(again).GetProperty("options").ToString(), Root(get).GetProperty("attributes")[0].GetProperty("options").ToString());
        Assert.Equal(again.ETag, Root(get).GetProperty("attributes")[0].GetProperty("etag").GetString());
    }

    [Fact]
    public async Task Options_replace_errors()
    {
        var manager = fx.Manager();
        var cat = await NewCategoryAsync(manager);
        var def = await NewDefinitionAsync(manager, cat.Id, "OPTION", options: [Opt(null, "a")]);
        var optionId = def.Body.GetProperty("options")[0].GetProperty("optionId").GetInt32();
        var path = $"/api/v1/attribute-definitions/{def.Id}/options";

        Assert.Equal("409 STALE_VERSION", (await Send(manager, Request(HttpMethod.Put, path, new { options = new[] { Opt(null, "b") } }, ifMatch: "\"AAAA\""))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Request(HttpMethod.Put, path, new { options = new[] { Opt(null, "b") } }))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(manager, Request(HttpMethod.Put, "/api/v1/attribute-definitions/2000000000/options", new { options = new[] { Opt(null, "b") } }, ifMatch: def.ETag))).Summary);

        Assert.True(Root(await Send(manager, Request(HttpMethod.Put, path, new { options = Array.Empty<object>() }, ifMatch: def.ETag))).GetProperty("errors").TryGetProperty("options", out _));
        Assert.True(Root(await Send(manager, Request(HttpMethod.Put, path, new { options = new[] { Opt(null, "b"), Opt(null, "B") } }, ifMatch: def.ETag))).GetProperty("errors").TryGetProperty("options[1].value", out _));
        Assert.True(Root(await Send(manager, Request(HttpMethod.Put, path, new { options = new[] { Opt(optionId, "a"), Opt(optionId, "b") } }, ifMatch: def.ETag))).GetProperty("errors").TryGetProperty("options[1].optionId", out _));
        Assert.True(Root(await Send(manager, Request(HttpMethod.Put, path, new { options = new[] { Opt(2000000000, "a") } }, ifMatch: def.ETag))).GetProperty("errors").TryGetProperty("options[0].optionId", out _));
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Put, path, new { options = new[] { Opt(null, "a") }, extra = 1 }, ifMatch: def.ETag))).Summary);

        var text = await NewDefinitionAsync(manager, cat.Id, "TEXT");
        var onText = await Send(manager, Request(HttpMethod.Put, $"/api/v1/attribute-definitions/{text.Id}/options", new { options = new[] { Opt(null, "a") } }, ifMatch: text.ETag));
        Assert.Equal("400 VALIDATION_FAILED", onText.Summary);
        Assert.True(Root(onText).GetProperty("errors").TryGetProperty("options", out _));
    }

    // ---------- authorization and pipeline ----------

    public static TheoryData<string> Roles => new(AuthRoles.All);

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task Role_matrix_only_the_manager_writes_everybody_reads_the_category(string role)
    {
        var manager = fx.Manager();
        var cat = await NewCategoryAsync(manager);
        var def = await NewDefinitionAsync(manager, cat.Id, "OPTION", options: [Opt(null, "a")]);
        var client = fx.ClientWithBearer(role);
        var isManager = role == AuthRoles.Manager;

        Assert.Equal("200", (await Send(client, Request(HttpMethod.Get, $"/api/v1/categories/{cat.Id}"))).Summary);

        var replies = new[]
        {
            await Send(client, Request(HttpMethod.Post, "/api/v1/categories", new { name = Unique("R") })),
            await Send(client, Request(HttpMethod.Put, $"/api/v1/categories/{cat.Id}", new { name = Unique("R") }, ifMatch: cat.ETag)),
            await Send(client, Request(HttpMethod.Post, $"/api/v1/categories/{cat.Id}/attributes", new { key = "r" + Guid.NewGuid().ToString("N")[..8], name = "N", type = "TEXT", isRequired = false })),
            await Send(client, Request(HttpMethod.Put, $"/api/v1/attribute-definitions/{def.Id}", new { name = "N", type = "OPTION", isRequired = true }, ifMatch: def.ETag)),
            await Send(client, Request(HttpMethod.Put, $"/api/v1/attribute-definitions/{def.Id}/options", new { options = new[] { Opt(null, "z") } }, ifMatch: def.ETag)),
        };
        if (isManager) Assert.Equal(["201", "200", "201", "200", "409 STALE_VERSION"], replies.Select(r => r.Summary)); // last one: the tag moved on
        else Assert.All(replies, r => Assert.Equal("403 FORBIDDEN", r.Summary));
    }

    [Fact]
    public async Task Pipeline_order_401_csrf_403_415_400_404()
    {
        static HttpContent Text() => new StringContent("x", Encoding.UTF8, "text/plain");

        var anonymous = Request(HttpMethod.Post, "/api/v1/categories");
        anonymous.Content = Text();
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), anonymous)).Summary);
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Request(HttpMethod.Get, "/api/v1/categories/1"))).Summary);

        var shelf = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));
        var noToken = Request(HttpMethod.Put, "/api/v1/attribute-definitions/1/options");
        noToken.Content = Text();
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(shelf.Client, noToken)).Summary);
        var shelfToken = Request(HttpMethod.Put, "/api/v1/attribute-definitions/1/options", xsrf: shelf.Xsrf);
        shelfToken.Content = Text();
        Assert.Equal("403 FORBIDDEN", (await Send(shelf.Client, shelfToken)).Summary);

        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));
        var wrongType = Request(HttpMethod.Put, "/api/v1/categories/abc", xsrf: web.Xsrf, ifMatch: "bad");
        wrongType.Content = Text();
        Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(web.Client, wrongType)).Summary);
        Assert.Equal("201", (await Send(web.Client, Request(HttpMethod.Post, "/api/v1/categories", new { name = Unique("Web") }, xsrf: web.Xsrf))).Summary);

        var manager = fx.Manager();
        var bad = await Send(manager, Request(HttpMethod.Put, "/api/v1/attribute-definitions/abc", new { name = "a", type = "TEXT", isRequired = true, extra = 1 }, ifMatch: "bad"));
        Assert.Equal("400 VALIDATION_FAILED", bad.Summary);
        Assert.Equal(["If-Match", "attributeDefinitionId", "extra"], Root(bad).GetProperty("errors").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

        var huge = Request(HttpMethod.Post, "/api/v1/categories");
        huge.Content = new StringContent("{\"name\":\"" + new string('x', 70_000) + "\"}", Encoding.UTF8, "application/json");
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, huge)).Summary);
    }

    // ---------- concurrency and index mapping ----------

    [Fact]
    public async Task Concurrent_category_creates_with_the_same_name_exactly_one_201_the_rest_409_DUPLICATE_VALUE()
    {
        var manager = fx.Manager();
        var name = Unique("Race");

        var replies = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            Task.Run(() => Send(manager, Request(HttpMethod.Post, "/api/v1/categories", new { name })), Ct)));

        Assert.Equal(1, replies.Count(r => r.Summary == "201"));
        Assert.Equal(5, replies.Count(r => r.Summary == "409 DUPLICATE_VALUE"));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM Categories WHERE Name = '{name}'"));
    }

    [Fact]
    public async Task Concurrent_definition_creates_with_the_same_key_exactly_one_201_the_rest_409_DUPLICATE_VALUE()
    {
        var manager = fx.Manager();
        var cat = await NewCategoryAsync(manager);

        var replies = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            Task.Run(() => Send(manager, Request(HttpMethod.Post, $"/api/v1/categories/{cat.Id}/attributes",
                new { key = "race_key", name = "N", type = "TEXT", isRequired = false })), Ct)));

        Assert.Equal(1, replies.Count(r => r.Summary == "201"));
        Assert.Equal(5, replies.Count(r => r.Summary == "409 DUPLICATE_VALUE"));
    }

    [Fact]
    public async Task Concurrent_option_replaces_with_the_same_if_match_exactly_one_wins_the_rest_are_409_STALE_VERSION()
    {
        var manager = fx.Manager();
        var cat = await NewCategoryAsync(manager);
        var def = await NewDefinitionAsync(manager, cat.Id, "OPTION", options: [Opt(null, "a")]);
        var optionId = def.Body.GetProperty("options")[0].GetProperty("optionId").GetInt32();
        var path = $"/api/v1/attribute-definitions/{def.Id}/options";
        var values = Enumerable.Range(1, 6).Select(i => $"v{i}").ToArray();

        var replies = await Task.WhenAll(values.Select(v =>
            Task.Run(() => Send(manager, Request(HttpMethod.Put, path, new { options = new[] { Opt(optionId, v), Opt(null, v + "-new") } }, ifMatch: def.ETag)), Ct)));

        Assert.Equal(1, replies.Count(r => r.Summary == "200"));
        Assert.Equal(values.Length - 1, replies.Count(r => r.Summary == "409 STALE_VERSION"));
        var winner = values[Array.FindIndex(replies, r => r.Summary == "200")];
        var current = Root(await Send(manager, Request(HttpMethod.Get, $"/api/v1/categories/{cat.Id}"))).GetProperty("attributes")[0];
        Assert.Equal([winner, winner + "-new"], current.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("value").GetString()));
        Assert.Equal(replies.Single(r => r.Summary == "200").ETag, current.GetProperty("etag").GetString());
        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM AttributeOptions WHERE AttributeDefinitionId = {def.Id}"));
    }

    [Fact]
    public async Task Concurrent_updates_and_option_replaces_of_one_definition_do_not_deadlock()
    {
        var manager = fx.Manager();
        var cat = await NewCategoryAsync(manager);
        var def = await NewDefinitionAsync(manager, cat.Id, "OPTION", options: [Opt(null, "a")]);

        var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => i % 2 == 0
            ? Send(manager, Request(HttpMethod.Put, $"/api/v1/attribute-definitions/{def.Id}", new { name = "N" + i, type = "OPTION", isRequired = true }, ifMatch: def.ETag))
            : Send(manager, Request(HttpMethod.Put, $"/api/v1/attribute-definitions/{def.Id}/options", new { options = new[] { Opt(null, "x" + i) } }, ifMatch: def.ETag)), Ct)));

        Assert.Equal(1, replies.Count(r => r.Summary == "200"));
        Assert.All(replies.Where(r => r.Summary != "200"), r => Assert.Equal("409 STALE_VERSION", r.Summary));
    }
}

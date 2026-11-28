using System.Net;
using System.Text.Json;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// HTTP tests of the three list reads: <c>getStockBalances</c>, <c>getStockMovements</c>, <c>listOpeningBalances</c> (contract 0.5.0): offset
/// and keyset paging, limits, sort whitelist, filter parsing, the 400 error keys, cursor integrity, ordering and the movement fields written
/// by a real post. Own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class StockReadApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Balances = "/api/v1/stock/balances";
    private const string Movements = "/api/v1/stock/movements";
    private const int DefaultPageSize = 25;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient Reader => fx.ClientWithBearer(AuthRoles.Shelf);

    private Task<Reply> Get(string path) => Reply.SendAsync(Reader, Request(HttpMethod.Get, path), Ct);

    private static JsonElement Json(Reply reply) => JsonDocument.Parse(reply.Body).RootElement.Clone();

    private static string[] ErrorKeys(Reply reply) => Json(reply).GetProperty("errors").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Creates variants in their own category, posts one opening document (WAREHOUSE n+1 .. , SHELF 1 for the first) and returns what the reads must show.</summary>
    private async Task<(int[] Variants, int CategoryId, StockHttp.Draft Doc)> SeedPostedAsync(int count, bool post = true)
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(count);
        var lines = v.Select((id, i) => Line(id, "WAREHOUSE", $"{i + 2}.000")).Append(Line(v[0], "SHELF_AREA", "1.000")).ToArray();
        var doc = await fx.CreateDraftAsync(manager, lines);
        if (post)
        {
            Assert.Equal("200", (await Reply.SendAsync(manager, Request(HttpMethod.Post, Path(doc.Id, "post"), ifMatch: doc.ETag, key: "r-" + Guid.NewGuid()), Ct)).Summary);
        }

        var category = Json(await Get($"/api/v1/variants/{v[0]}")).GetProperty("productFamily").GetProperty("category").GetProperty("categoryId").GetInt32();
        return (v, category, doc);
    }

    // ---------- balances ----------

    [Fact]
    public async Task Balances_page_through_a_filtered_set_with_exact_counts_and_echoed_paging()
    {
        var (v, category, _) = await SeedPostedAsync(5);

        var seen = new List<int>();
        for (var page = 1; page <= 3; page++)
        {
            var reply = await Get($"{Balances}?categoryId={category}&pageSize=2&page={page}");
            Assert.Equal("200", reply.Summary);
            var body = Json(reply);
            Assert.Equal(5, body.GetProperty("totalCount").GetInt32());
            Assert.Equal(page, body.GetProperty("page").GetInt32());
            Assert.Equal(2, body.GetProperty("pageSize").GetInt32());
            seen.AddRange(body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("variantId").GetInt32()));
        }

        Assert.Equal(v, seen); // default sort: variantId ascending, no gaps, no duplicates

        var beyond = Json(await Get($"{Balances}?categoryId={category}&pageSize=2&page=4"));
        Assert.Empty(beyond.GetProperty("items").EnumerateArray());
        Assert.Equal(5, beyond.GetProperty("totalCount").GetInt32());
        Assert.Empty(Json(await Get($"{Balances}?categoryId={category}&page=2147483647")).GetProperty("items").EnumerateArray());

        var defaults = Json(await Get($"{Balances}?categoryId={category}"));
        Assert.Equal(DefaultPageSize, defaults.GetProperty("pageSize").GetInt32());
        Assert.Equal(1, defaults.GetProperty("page").GetInt32());
        Assert.Equal(5, Json(await Get($"{Balances}?categoryId={category}&pageSize=100")).GetProperty("items").GetArrayLength());
        Assert.Single(Json(await Get($"{Balances}?categoryId={category}&pageSize=1")).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Balance_items_carry_the_three_locations_and_the_total_after_a_post()
    {
        var (v, category, _) = await SeedPostedAsync(3);

        var items = Json(await Get($"{Balances}?categoryId={category}&sort=variantId")).GetProperty("items").EnumerateArray().ToArray();

        Assert.Equal(v, items.Select(i => i.GetProperty("variantId").GetInt32()));
        var first = items[0];
        Assert.Equal("1.000", first.GetProperty("stock").GetProperty("shelf").GetProperty("onHand").GetString());
        Assert.Equal("2.000", first.GetProperty("stock").GetProperty("warehouse").GetProperty("onHand").GetString());
        Assert.Equal("0.000", first.GetProperty("stock").GetProperty("inTransit").GetProperty("onHand").GetString());
        Assert.Equal("3.000", first.GetProperty("stock").GetProperty("total").GetString());
        Assert.Equal("4.000", items[2].GetProperty("stock").GetProperty("total").GetString()); // warehouse 4, no shelf line
        Assert.True(first.GetProperty("isActive").GetBoolean());
        Assert.False(string.IsNullOrEmpty(first.GetProperty("sku").GetString()));
        Assert.Equal(JsonValueKind.Object, first.GetProperty("unit").ValueKind);
        Assert.Equal(JsonValueKind.Object, first.GetProperty("productFamily").ValueKind);
    }

    [Theory]
    [InlineData("variantId")]
    [InlineData("sku")]
    [InlineData("productFamilyName")]
    [InlineData("shelfOnHand")]
    [InlineData("warehouseOnHand")]
    [InlineData("totalOnHand")]
    public async Task Balance_sort_whitelist_accepts_every_field_ascending_and_descending_and_orders_correctly(string field)
    {
        var (_, category, _) = await SeedPostedAsync(4);

        var asc = await Get($"{Balances}?categoryId={category}&sort={field}");
        var desc = await Get($"{Balances}?categoryId={category}&sort=-{field}");

        Assert.Equal("200", asc.Summary);
        Assert.Equal("200", desc.Summary);
        var ascItems = Json(asc).GetProperty("items").EnumerateArray().ToArray();
        var descItems = Json(desc).GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(4, ascItems.Length);
        Assert.Equal(ascItems.Select(i => i.GetProperty("variantId").GetInt32()).Order(), descItems.Select(i => i.GetProperty("variantId").GetInt32()).Order());

        Func<JsonElement, object> key = field switch
        {
            "variantId" => i => i.GetProperty("variantId").GetInt32(),
            "sku" => i => i.GetProperty("sku").GetString()!,
            "productFamilyName" => i => i.GetProperty("productFamily").GetProperty("name").GetString()!,
            "shelfOnHand" => i => decimal.Parse(i.GetProperty("stock").GetProperty("shelf").GetProperty("onHand").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
            "warehouseOnHand" => i => decimal.Parse(i.GetProperty("stock").GetProperty("warehouse").GetProperty("onHand").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
            _ => i => decimal.Parse(i.GetProperty("stock").GetProperty("total").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
        };
        var ascKeys = ascItems.Select(key).ToArray();
        var descKeys = descItems.Select(key).ToArray();
        Assert.Equal(ascKeys.Order(), ascKeys); // non-decreasing (ties break by variantId, so the value order is what is pinned)
        Assert.Equal(descKeys.OrderDescending(), descKeys);
        if (field is "shelfOnHand" or "warehouseOnHand" or "totalOnHand")
        {
            Assert.NotEqual(ascKeys.First(), ascKeys.Last()); // the quantities differ, so the direction is really observable
            Assert.Equal(ascKeys.Last(), descKeys.First());
        }
    }

    [Theory]
    [InlineData("foo")]
    [InlineData("VariantId")]
    [InlineData("variantid")]
    [InlineData("+variantId")]
    [InlineData("--variantId")]
    [InlineData("-")]
    [InlineData("")]
    [InlineData("variantId,sku")]
    [InlineData("variantId%20")]
    [InlineData("isActive")]
    public async Task Balance_sort_outside_the_whitelist_is_400_with_the_sort_key(string sort)
    {
        var reply = await Get($"{Balances}?sort={sort}");

        Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
        Assert.Equal(["sort"], ErrorKeys(reply));
    }

    [Theory]
    [InlineData("page=0", "page")]
    [InlineData("page=-1", "page")]
    [InlineData("page=abc", "page")]
    [InlineData("page=2147483648", "page")]
    [InlineData("page=", "page")]
    [InlineData("page=1&page=2", "page")]
    [InlineData("pageSize=0", "pageSize")]
    [InlineData("pageSize=101", "pageSize")]
    [InlineData("pageSize=-5", "pageSize")]
    [InlineData("pageSize=1.5", "pageSize")]
    [InlineData("pageSize=", "pageSize")]
    [InlineData("categoryId=0", "categoryId")]
    [InlineData("categoryId=-1", "categoryId")]
    [InlineData("categoryId=abc", "categoryId")]
    [InlineData("categoryId=2147483648", "categoryId")]
    [InlineData("categoryId=", "categoryId")]
    [InlineData("isActive=yes", "isActive")]
    [InlineData("isActive=1", "isActive")]
    [InlineData("isActive=", "isActive")]
    [InlineData("isActive=true&isActive=false", "isActive")]
    public async Task Balance_query_errors_use_the_parameter_name_as_key(string query, string key)
    {
        var reply = await Get($"{Balances}?{query}");

        Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
        Assert.Equal([key], ErrorKeys(reply));
    }

    [Fact]
    public async Task Balance_query_collects_every_error_and_accepts_the_boundaries_and_boolean_spellings()
    {
        var all = await Get($"{Balances}?page=0&pageSize=0&sort=x&categoryId=0&isActive=maybe");
        Assert.Equal("400 VALIDATION_FAILED", all.Summary);
        Assert.Equal(["categoryId", "isActive", "page", "pageSize", "sort"], ErrorKeys(all));

        foreach (var ok in new[] { "page=1", "page=+1", "page=001", "pageSize=1", "pageSize=100", "isActive=TRUE", "isActive=False", "unknown=1" })
        {
            Assert.Equal("200", (await Get($"{Balances}?{ok}")).Summary);
        }

        var inactive = Json(await Get($"{Balances}?isActive=false&pageSize=100")).GetProperty("items").EnumerateArray().ToArray();
        Assert.NotEmpty(inactive); // the demo catalog has inactive variants
        Assert.All(inactive, i => Assert.False(i.GetProperty("isActive").GetBoolean()));
        var active = Json(await Get($"{Balances}?isActive=true&pageSize=100")).GetProperty("items").EnumerateArray().ToArray();
        Assert.All(active, i => Assert.True(i.GetProperty("isActive").GetBoolean()));
    }

    // ---------- movements ----------

    [Fact]
    public async Task Movements_after_a_post_carry_every_field_and_the_actor_display_name()
    {
        var manager = await fx.SharedMobileAsync(AuthRoles.Manager);
        var (v, _, doc) = await SeedPostedAsync(2);
        var detail = Json(await Get(Path(doc.Id)));
        var lineIds = detail.GetProperty("lines").EnumerateArray().ToDictionary(l => (l.GetProperty("variantId").GetInt32(), l.GetProperty("location").GetString()!), l => l.GetProperty("lineId").GetInt64());

        var reply = await Get($"{Movements}?variantId={v[0]}");

        Assert.Equal("200", reply.Summary);
        var body = Json(reply);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("nextCursor").ValueKind);
        var items = body.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length); // v[0] WAREHOUSE and SHELF_AREA
        Assert.True(items[0].GetProperty("movementId").GetInt64() > items[1].GetProperty("movementId").GetInt64()); // newest first
        foreach (var item in items)
        {
            Assert.Equal("OPENING", item.GetProperty("movementType").GetString());
            Assert.Equal(v[0], item.GetProperty("variantId").GetInt32());
            Assert.False(string.IsNullOrEmpty(item.GetProperty("sku").GetString()));
            Assert.False(string.IsNullOrEmpty(item.GetProperty("productFamilyName").GetString()));
            Assert.Equal("EXTERNAL_OPENING", item.GetProperty("from").GetString());
            var to = item.GetProperty("to").GetString()!;
            Assert.Contains(to, new[] { "WAREHOUSE", "SHELF_AREA" });
            Assert.Equal(to == "WAREHOUSE" ? "2.000" : "1.000", item.GetProperty("quantity").GetString());
            var reference = item.GetProperty("reference");
            Assert.Equal("OPENING_BALANCE", reference.GetProperty("type").GetString());
            Assert.Equal(doc.Id, reference.GetProperty("id").GetInt64());
            Assert.Equal(lineIds[(v[0], to)], reference.GetProperty("lineId").GetInt64());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("reversalOfMovementId").ValueKind);
            var createdBy = item.GetProperty("createdBy");
            Assert.Equal(manager.User.Id, createdBy.GetProperty("userId").GetGuid());
            Assert.Equal("Test Kullanıcı", createdBy.GetProperty("displayName").GetString());
            var occurredAt = item.GetProperty("occurredAt").GetString()!;
            Assert.EndsWith("Z", occurredAt);
            Assert.True(DateTimeOffset.UtcNow - DateTimeOffset.Parse(occurredAt, System.Globalization.CultureInfo.InvariantCulture) < TimeSpan.FromMinutes(5));
        }
    }

    [Fact]
    public async Task Movement_filters_narrow_the_result_and_combine()
    {
        var (v, _, _) = await SeedPostedAsync(2);

        Assert.Equal(1, Json(await Get($"{Movements}?variantId={v[1]}")).GetProperty("items").GetArrayLength());
        var shelf = Json(await Get($"{Movements}?variantId={v[0]}&location=SHELF_AREA")).GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal("SHELF_AREA", Assert.Single(shelf).GetProperty("to").GetString());
        Assert.Single(Json(await Get($"{Movements}?variantId={v[0]}&location=SHELF_AREA&movementType=OPENING")).GetProperty("items").EnumerateArray());
        Assert.Empty(Json(await Get($"{Movements}?variantId={v[1]}&location=SHELF_AREA")).GetProperty("items").EnumerateArray());
        Assert.Empty(Json(await Get($"{Movements}?variantId=2147483647")).GetProperty("items").EnumerateArray()); // unknown variant: empty, not 404
        // EXTERNAL_OPENING is a valid location code (the source side of an opening)
        Assert.NotEmpty(Json(await Get($"{Movements}?variantId={v[0]}&location=EXTERNAL_OPENING")).GetProperty("items").EnumerateArray());
    }

    [Theory]
    [InlineData("pageSize=0", "pageSize")]
    [InlineData("pageSize=101", "pageSize")]
    [InlineData("pageSize=abc", "pageSize")]
    [InlineData("variantId=0", "variantId")]
    [InlineData("variantId=-3", "variantId")]
    [InlineData("variantId=abc", "variantId")]
    [InlineData("variantId=2147483648", "variantId")]
    [InlineData("variantId=", "variantId")]
    [InlineData("location=warehouse", "location")]
    [InlineData("location=Warehouse", "location")]
    [InlineData("location=NOWHERE", "location")]
    [InlineData("location=", "location")]
    [InlineData("location=WAREHOUSE&location=TRANSIT", "location")]
    [InlineData("movementType=opening", "movementType")]
    [InlineData("movementType=TRANSFER", "movementType")] // SALE and SALE_REVERSAL are declared since 0.5.6
    [InlineData("movementType=", "movementType")]
    [InlineData("cursor=", "cursor")]
    [InlineData("cursor=not-a-cursor", "cursor")]
    [InlineData("cursor=%20", "cursor")]
    public async Task Movement_query_errors_use_the_parameter_name_as_key(string query, string key)
    {
        var reply = await Get($"{Movements}?{query}");

        Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
        Assert.Equal([key], ErrorKeys(reply));
    }

    [Fact]
    public async Task Movement_query_collects_every_error_together()
    {
        var reply = await Get($"{Movements}?pageSize=0&variantId=0&location=x&movementType=y&cursor=z");

        Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
        Assert.Equal(["cursor", "location", "movementType", "pageSize", "variantId"], ErrorKeys(reply));
        Assert.Equal(["200", "200"], new[] { (await Get($"{Movements}?pageSize=1")).Summary, (await Get($"{Movements}?pageSize=100&page=9&sort=x")).Summary }); // page and sort are not movement parameters
    }

    [Fact]
    public async Task The_cursor_walk_visits_every_movement_once_newest_first_and_ends_with_a_null_cursor()
    {
        await SeedPostedAsync(4); // 4 + 1 movements
        await SeedPostedAsync(3); // 3 + 1 movements
        var total = await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, "SELECT COUNT(*) FROM StockMovements");
        Assert.True(total >= 9);

        foreach (var pageSize in new[] { 1, 3, 4, total, 100 })
        {
            var ids = new List<long>();
            string? cursor = null;
            var pages = 0;
            do
            {
                var reply = await Get($"{Movements}?pageSize={pageSize}" + (cursor is null ? "" : $"&cursor={cursor}"));
                Assert.Equal("200", reply.Summary);
                var body = Json(reply);
                var items = body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("movementId").GetInt64()).ToArray();
                Assert.InRange(items.Length, 1, pageSize);
                ids.AddRange(items);
                cursor = body.GetProperty("nextCursor").GetString();
                Assert.True(cursor is null || items.Length == pageSize); // a cursor only after a full page
                Assert.True(++pages <= total + 1, "the walk does not terminate");
            }
            while (cursor is not null);

            Assert.Equal(total, ids.Count);
            Assert.Equal(ids.Distinct().Count(), ids.Count);
            Assert.Equal(ids.OrderByDescending(x => x), ids); // newest first across pages
        }
    }

    [Fact]
    public async Task A_tampered_truncated_or_foreign_filter_cursor_is_400_and_a_different_page_size_is_fine()
    {
        var (v, _, _) = await SeedPostedAsync(3);
        var first = Json(await Get($"{Movements}?pageSize=1&movementType=OPENING"));
        var cursor = first.GetProperty("nextCursor").GetString()!;
        Assert.Equal("200", (await Get($"{Movements}?pageSize=1&movementType=OPENING&cursor={cursor}")).Summary);
        Assert.Equal("200", (await Get($"{Movements}?pageSize=5&movementType=OPENING&cursor={cursor}")).Summary); // page size is not part of the filter

        var middle = cursor.Length / 2;
        var flipped = cursor[..middle] + (cursor[middle] == 'A' ? 'B' : 'A') + cursor[(middle + 1)..];
        var variants = new Dictionary<string, string>
        {
            ["tampered"] = flipped,
            ["truncated"] = cursor[..^4],
            ["extended"] = cursor + "AAAA",
            ["too long"] = new string('A', 513),
            ["not base64url"] = "!!!!" + cursor[4..],
            ["padding"] = cursor + "==",
            ["lower variant"] = cursor.ToLowerInvariant(),
        };
        foreach (var (name, bad) in variants)
        {
            var reply = await Get($"{Movements}?pageSize=1&movementType=OPENING&cursor={Uri.EscapeDataString(bad)}");
            Assert.True(reply.Summary == "400 VALIDATION_FAILED", $"{name}: {reply.Summary}");
            Assert.Equal(["cursor"], ErrorKeys(reply));
        }

        // a cursor is bound to the filter it was issued for
        foreach (var foreign in new[] { "", $"&variantId={v[0]}", "&location=WAREHOUSE", "&movementType=OPENING&variantId=" + v[1] })
        {
            var reply = await Get($"{Movements}?pageSize=1{foreign}&cursor={cursor}");
            Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
            Assert.Equal(["cursor"], ErrorKeys(reply));
        }

        // a cursor of another filter is equally refused the other way round
        var filtered = Json(await Get($"{Movements}?pageSize=1&variantId={v[0]}")).GetProperty("nextCursor").GetString()!;
        Assert.Equal("400 VALIDATION_FAILED", (await Get($"{Movements}?pageSize=1&movementType=OPENING&cursor={filtered}")).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Get($"{Movements}?pageSize=1&cursor={cursor}&cursor={cursor}")).Summary); // repeated
    }

    // ---------- opening-balance list ----------

    [Fact]
    public async Task Opening_balance_list_pages_filters_by_status_and_sorts_by_the_whitelist()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(6);
        var drafts = new List<StockHttp.Draft>();
        for (var i = 0; i < 6; i++)
        {
            drafts.Add(await fx.CreateDraftAsync(manager, Line(v[i]), Line(v[i], "SHELF_AREA", "1.000")));
        }

        // 0,1 -> POSTED; 2 -> CANCELLED; 3,4,5 stay DRAFT
        foreach (var d in drafts.Take(2))
        {
            Assert.Equal("200", (await Reply.SendAsync(manager, Request(HttpMethod.Post, Path(d.Id, "post"), ifMatch: d.ETag, key: "l-" + Guid.NewGuid()), Ct)).Summary);
        }

        Assert.Equal("200", (await Reply.SendAsync(manager, Request(HttpMethod.Post, Path(drafts[2].Id, "cancel"), ifMatch: drafts[2].ETag), Ct)).Summary);
        var ids = drafts.Select(d => d.Id).ToArray();

        // status filter
        async Task<JsonElement[]> Items(string query) =>
            Json(await Get($"{Documents}?pageSize=100&{query}")).GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(ids[3..], (await Items("status=DRAFT&sort=openingBalanceId")).Select(i => i.GetProperty("openingBalanceId").GetInt64()).Where(ids.Contains));
        Assert.Equal(ids[..2], (await Items("status=POSTED&sort=openingBalanceId")).Select(i => i.GetProperty("openingBalanceId").GetInt64()).Where(ids.Contains));
        Assert.Equal(ids[2..3], (await Items("status=CANCELLED")).Select(i => i.GetProperty("openingBalanceId").GetInt64()).Where(ids.Contains));
        Assert.All(await Items("status=POSTED"), i => Assert.Equal("POSTED", i.GetProperty("status").GetString()));

        // item fields
        var posted = (await Items("status=POSTED")).Single(i => i.GetProperty("openingBalanceId").GetInt64() == ids[0]);
        Assert.Equal(2, posted.GetProperty("lineCount").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, posted.GetProperty("postedAt").ValueKind);
        Assert.Equal("Test Kullanıcı", posted.GetProperty("createdBy").GetProperty("displayName").GetString());
        var draft = (await Items("status=DRAFT")).First(i => i.GetProperty("openingBalanceId").GetInt64() == ids[3]);
        Assert.Equal(JsonValueKind.Null, draft.GetProperty("postedAt").ValueKind);

        // sort whitelist: ascending / descending
        var asc = (await Items("sort=openingBalanceId")).Select(i => i.GetProperty("openingBalanceId").GetInt64()).ToArray();
        var desc = (await Items("sort=-openingBalanceId")).Select(i => i.GetProperty("openingBalanceId").GetInt64()).ToArray();
        Assert.Equal(asc.Order(), asc);
        Assert.Equal(asc.Reverse(), desc);
        var byCreated = (await Items("sort=-createdAt")).Select(i => i.GetProperty("createdAt").GetDateTime()).ToArray();
        Assert.Equal(byCreated.OrderByDescending(x => x), byCreated);
        var byCreatedAsc = (await Items("sort=createdAt")).Select(i => i.GetProperty("createdAt").GetDateTime()).ToArray();
        Assert.Equal(byCreatedAsc.Order(), byCreatedAsc);
        foreach (var sort in new[] { "status", "-status" })
        {
            Assert.Equal("200", (await Get($"{Documents}?sort={sort}")).Summary);
        }

        // default sort: createdAt descending, i.e. the newest document first
        var defaults = (await Items("")).Select(i => i.GetProperty("openingBalanceId").GetInt64()).ToArray();
        Assert.Equal(ids[^1], defaults[0]);

        // paging
        var total = Json(await Get($"{Documents}?pageSize=2&page=1&sort=openingBalanceId")).GetProperty("totalCount").GetInt32();
        Assert.True(total >= 6);
        var walked = new List<long>();
        for (var page = 1; page <= (total + 1) / 2; page++)
        {
            var body = Json(await Get($"{Documents}?pageSize=2&page={page}&sort=openingBalanceId"));
            Assert.Equal(total, body.GetProperty("totalCount").GetInt32());
            walked.AddRange(body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("openingBalanceId").GetInt64()));
        }

        Assert.Equal(total, walked.Count);
        Assert.Equal(walked.Order(), walked);
        Assert.Empty(Json(await Get($"{Documents}?pageSize=2&page={(total + 1) / 2 + 1}")).GetProperty("items").EnumerateArray());
    }

    [Theory]
    [InlineData("status=draft", "status")]
    [InlineData("status=Posted", "status")]
    [InlineData("status=ALL", "status")]
    [InlineData("status=", "status")]
    [InlineData("status=DRAFT&status=POSTED", "status")]
    [InlineData("sort=lineCount", "sort")]
    [InlineData("sort=CreatedAt", "sort")]
    [InlineData("sort=postedAt", "sort")]
    [InlineData("sort=", "sort")]
    [InlineData("page=0", "page")]
    [InlineData("page=abc", "page")]
    [InlineData("pageSize=0", "pageSize")]
    [InlineData("pageSize=101", "pageSize")]
    public async Task Opening_balance_list_query_errors_use_the_parameter_name_as_key(string query, string key)
    {
        var reply = await Get($"{Documents}?{query}");

        Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
        Assert.Equal([key], ErrorKeys(reply));
    }

    [Fact]
    public async Task Opening_balance_list_collects_every_error_together()
    {
        var reply = await Get($"{Documents}?page=0&pageSize=101&sort=x&status=y");

        Assert.Equal("400 VALIDATION_FAILED", reply.Summary);
        Assert.Equal(["page", "pageSize", "sort", "status"], ErrorKeys(reply));
        Assert.Equal(HttpStatusCode.OK, (await Get($"{Documents}?categoryId=0&isActive=maybe")).Status); // other lists' parameters are ignored here
    }
}

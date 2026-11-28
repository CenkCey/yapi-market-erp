using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// Contract 0.5.1 (ADR-046, additive): <c>StockMovement.unit</c>, <c>OpeningBalanceLine.unit</c> / <c>isActive</c> on every document response, and the
/// optional <c>conflicts</c> member of the 409 OPENING_BALANCE_EXISTS body. Own throwaway database. Conformance against openapi.yaml 0.5.1 is
/// <see cref="ContractConformanceTests"/>.
/// </summary>
[Trait("Category", "LocalDb")]
public class StockContract051Tests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Roles => new(AuthRoles.All);

    private Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static JsonElement Json(Reply reply) => JsonDocument.Parse(reply.Body).RootElement.Clone();

    private async Task<int[]> InactiveVariantsAsync(int count)
    {
        await using var db = fx.Db.CreateContext();
        return await StockTestData.AddVariantsAsync(db, count, fractionalUnit: false, active: false, ct: Ct);
    }

    private static void AssertUnit(JsonElement unit, bool fractional)
    {
        Assert.Equal(
            ["allowsFractionalQuantity", "code", "name", "unitId"],
            unit.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(fractional, unit.GetProperty("allowsFractionalQuantity").GetBoolean());
        Assert.True(unit.GetProperty("unitId").GetInt32() >= 1);
        Assert.False(string.IsNullOrEmpty(unit.GetProperty("code").GetString()));
        Assert.False(string.IsNullOrEmpty(unit.GetProperty("name").GetString()));
    }

    private static void AssertLines(JsonElement document, (bool Fractional, bool Active)[] expectedByLine)
    {
        var lines = document.GetProperty("lines").EnumerateArray().ToArray();
        Assert.Equal(expectedByLine.Length, lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            AssertUnit(lines[i].GetProperty("unit"), expectedByLine[i].Fractional);
            Assert.Equal(expectedByLine[i].Active ? JsonValueKind.True : JsonValueKind.False, lines[i].GetProperty("isActive").ValueKind);
        }
    }

    /// <summary>Opens (variant, location) through the API as the manager and asserts the post succeeded.</summary>
    private async Task<Draft> PostedAsync(params object[] lines)
    {
        var manager = fx.Manager();
        var draft = await fx.CreateDraftAsync(manager, lines);
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: "p-" + Guid.NewGuid()))).Summary);
        return draft;
    }

    // ---------- R2: unit and isActive on every document response ----------

    [Fact]
    public async Task Every_document_response_carries_unit_and_isActive_on_each_line_and_all_five_agree_with_a_fresh_get()
    {
        var plain = (await fx.NewVariantsAsync(1))[0];
        var fractional = (await fx.NewVariantsAsync(1, fractional: true))[0];
        var inactive = (await InactiveVariantsAsync(1))[0];
        var manager = fx.Manager();

        // create (201): lines come back in LineId order = request order
        var created = await Send(manager, Request(HttpMethod.Post, Documents, Lines(Line(plain), Line(fractional, "SHELF_AREA", "1.500"), Line(inactive))));
        Assert.Equal("201", created.Summary);
        AssertLines(Json(created), [(false, true), (true, true), (false, false)]);

        // get (200)
        var id = Json(created).GetProperty("openingBalanceId").GetInt64();
        var get = await Send(manager, Request(HttpMethod.Get, Path(id)));
        Assert.Equal(created.Body, get.Body); // the create body is the stored document, byte for byte
        AssertLines(Json(get), [(false, true), (true, true), (false, false)]);

        // replace (200)
        var replaced = await Send(manager, Request(HttpMethod.Put, Path(id, "lines"), Lines(Line(inactive), Line(fractional, "WAREHOUSE", "2.250")), ifMatch: created.ETag));
        Assert.Equal("200", replaced.Summary);
        AssertLines(Json(replaced), [(false, false), (true, true)]);
        Assert.Equal(replaced.Body, (await Send(manager, Request(HttpMethod.Get, Path(id)))).Body);

        // post (200) and its replay: the stored bytes equal a fresh GET of the same document
        var key = "k-" + Guid.NewGuid();
        var posted = await Send(manager, Request(HttpMethod.Post, Path(id, "post"), ifMatch: replaced.ETag, key: key));
        Assert.Equal("200", posted.Summary);
        AssertLines(Json(posted), [(false, false), (true, true)]);
        var afterPost = await Send(manager, Request(HttpMethod.Get, Path(id)));
        Assert.Equal(posted.Body, afterPost.Body);
        Assert.Equal(posted.ETag, afterPost.ETag);
        var replay = await Send(manager, Request(HttpMethod.Post, Path(id, "post"), ifMatch: replaced.ETag, key: key));
        Assert.Equal("200", replay.Summary);
        Assert.Equal(posted.Body, replay.Body);
        Assert.Equal(posted.ETag, replay.ETag);
        Assert.Equal(posted.ContentType, replay.ContentType);

        // cancel (200): a different draft
        var other = await fx.CreateDraftAsync(manager, Line((await fx.NewVariantsAsync(1))[0]));
        var cancelled = await Send(manager, Request(HttpMethod.Post, Path(other.Id, "cancel"), ifMatch: other.ETag));
        Assert.Equal("200", cancelled.Summary);
        AssertLines(Json(cancelled), [(false, true)]);
        Assert.Equal(cancelled.Body, (await Send(manager, Request(HttpMethod.Get, Path(other.Id)))).Body);
    }

    [Fact]
    public async Task The_lines_member_order_and_fields_are_only_extended_never_changed()
    {
        var v = (await fx.NewVariantsAsync(1))[0];
        var created = Json(await Send(fx.Manager(), Request(HttpMethod.Post, Documents, Lines(Line(v)))));

        var line = created.GetProperty("lines")[0];

        Assert.Equal(
            ["isActive", "lineId", "location", "productFamilyName", "quantity", "sku", "unit", "variantId"],
            line.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("5.000", line.GetProperty("quantity").GetString());
        Assert.Equal("WAREHOUSE", line.GetProperty("location").GetString());
    }

    // ---------- R1 and R2 under the role matrix ----------

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task Role_matrix_every_role_reads_movement_unit_and_line_unit_and_isActive(string role)
    {
        var plain = (await fx.NewVariantsAsync(1))[0];
        var fractional = (await fx.NewVariantsAsync(1, fractional: true))[0];
        var inactive = (await InactiveVariantsAsync(1))[0];
        var doc = await PostedAsync(Line(plain), Line(fractional, "SHELF_AREA", "7.500"), Line(inactive));
        var client = fx.ClientWithBearer(role);

        var detail = await Send(client, Request(HttpMethod.Get, Path(doc.Id)));
        Assert.Equal("200", detail.Summary);
        AssertLines(Json(detail), [(false, true), (true, true), (false, false)]);

        var fractionalByVariant = new Dictionary<int, bool> { [plain] = false, [fractional] = true, [inactive] = false };
        foreach (var (variantId, isFractional) in fractionalByVariant)
        {
            var movements = await Send(client, Request(HttpMethod.Get, $"/api/v1/stock/movements?variantId={variantId}"));
            Assert.Equal("200", movements.Summary);
            var item = Assert.Single(Json(movements).GetProperty("items").EnumerateArray().ToArray());
            AssertUnit(item.GetProperty("unit"), isFractional);
            Assert.Equal(variantId, item.GetProperty("variantId").GetInt32());
        }
    }

    [Fact]
    public async Task Movement_unit_matches_the_variant_unit_in_the_catalog_and_the_balance_list()
    {
        var fractional = (await fx.NewVariantsAsync(1, fractional: true))[0];
        await PostedAsync(Line(fractional, "WAREHOUSE", "84.500"));
        var reader = fx.ClientWithBearer(AuthRoles.Shelf);

        var movement = Json(await Send(reader, Request(HttpMethod.Get, $"/api/v1/stock/movements?variantId={fractional}"))).GetProperty("items")[0];
        var variant = Json(await Send(reader, Request(HttpMethod.Get, $"/api/v1/variants/{fractional}")));

        Assert.Equal(variant.GetProperty("unit").GetRawText(), movement.GetProperty("unit").GetRawText());
        Assert.True(movement.GetProperty("unit").GetProperty("allowsFractionalQuantity").GetBoolean());
    }

    // ---------- R3: conflicts ----------

    [Fact]
    public async Task OPENING_BALANCE_EXISTS_lists_every_conflicting_target_and_nothing_else_is_written()
    {
        var v = await fx.NewVariantsAsync(5);
        await PostedAsync(Line(v[0], "WAREHOUSE"), Line(v[2], "SHELF_AREA"), Line(v[3], "WAREHOUSE"));
        var manager = fx.Manager();
        var draft = await fx.CreateDraftAsync(manager,
            Line(v[3], "WAREHOUSE", "1.000"),  // conflict
            Line(v[4], "WAREHOUSE", "1.000"),  // free
            Line(v[2], "WAREHOUSE", "1.000"),  // free: only SHELF_AREA of v[2] is opened
            Line(v[2], "SHELF_AREA", "1.000"), // conflict
            Line(v[0], "WAREHOUSE", "1.000")); // conflict
        var before = await StockScenario.MovementCountAsync(fx, v);

        var reply = await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: "x-" + Guid.NewGuid()));

        Assert.Equal("409 OPENING_BALANCE_EXISTS", reply.Summary);
        Assert.Equal("application/problem+json", reply.ContentType?.Split(';')[0]);
        var body = Json(reply);
        var conflicts = body.GetProperty("conflicts").EnumerateArray()
            .Select(c => (c.GetProperty("variantId").GetInt32(), c.GetProperty("location").GetString()!)).ToArray();
        Assert.Equal([(v[0], "WAREHOUSE"), (v[2], "SHELF_AREA"), (v[3], "WAREHOUSE")], conflicts); // ascending variant, a set for clients
        Assert.All(body.GetProperty("conflicts").EnumerateArray(), c =>
            Assert.Equal(["location", "variantId"], c.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray()));
        Assert.Contains($"Variant {v[0]} at location WAREHOUSE", body.GetProperty("detail").GetString()); // detail still names the first, as text
        Assert.Equal(before, await StockScenario.MovementCountAsync(fx, v));
        Assert.Equal("DRAFT", await StockScenario.StatusAsync(manager, draft.Id));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task OPENING_BALANCE_EXISTS_with_a_single_conflict_still_has_a_one_item_conflicts_array()
    {
        var v = await fx.NewVariantsAsync(2);
        await PostedAsync(Line(v[0], "SHELF_AREA"));
        var manager = fx.Manager();
        var draft = await fx.CreateDraftAsync(manager, Line(v[0], "SHELF_AREA"), Line(v[1], "SHELF_AREA"));

        var reply = await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: "x-" + Guid.NewGuid()));

        Assert.Equal("409 OPENING_BALANCE_EXISTS", reply.Summary);
        var conflict = Assert.Single(Json(reply).GetProperty("conflicts").EnumerateArray().ToArray());
        Assert.Equal(v[0], conflict.GetProperty("variantId").GetInt32());
        Assert.Equal("SHELF_AREA", conflict.GetProperty("location").GetString());
    }

    [Fact]
    public async Task Only_OPENING_BALANCE_EXISTS_carries_conflicts_other_problems_do_not()
    {
        var v = await fx.NewVariantsAsync(2);
        var manager = fx.Manager();
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));
        var other = await fx.CreateDraftAsync(manager, Line(v[1]));
        await Send(manager, Request(HttpMethod.Post, Path(other.Id, "cancel"), ifMatch: other.ETag));

        var replies = new[]
        {
            await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: "\"stale\"", key: "s-" + Guid.NewGuid())),         // STALE_VERSION
            await Send(manager, Request(HttpMethod.Post, Path(other.Id, "post"), ifMatch: other.ETag, key: "i-" + Guid.NewGuid())),          // stale or invalid state
            await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag)),                                         // 400 (no key)
            await Send(manager, Request(HttpMethod.Post, Path(draft.Id + 100000, "post"), ifMatch: draft.ETag, key: "n-" + Guid.NewGuid())),  // 404
            await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"))),                                                              // 400/428
        };

        Assert.All(replies, r =>
        {
            Assert.NotNull(r.Code);
            Assert.NotEqual("OPENING_BALANCE_EXISTS", r.Code);
            Assert.False(Json(r).TryGetProperty("conflicts", out _), r.Summary);
        });
        Assert.Contains(replies, r => r.Code == "STALE_VERSION");

        // L1: INVALID_STATE_TRANSITION (post of a cancelled document) and IDEMPOTENCY_KEY_REUSED carry no conflicts either
        var w = await fx.NewVariantsAsync(2);
        var cancelledDoc = await fx.CreateDraftAsync(manager, Line(w[0]));
        var cancelledReply = await Send(manager, Request(HttpMethod.Post, Path(cancelledDoc.Id, "cancel"), ifMatch: cancelledDoc.ETag));
        var invalid = await Send(manager, Request(HttpMethod.Post, Path(cancelledDoc.Id, "post"), ifMatch: cancelledReply.ETag, key: "t-" + Guid.NewGuid()));
        Assert.Equal("409 INVALID_STATE_TRANSITION", invalid.Summary);
        Assert.False(Json(invalid).TryGetProperty("conflicts", out _));

        var key = "r-" + Guid.NewGuid();
        var winner = await fx.CreateDraftAsync(manager, Line(w[1]));
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, Path(winner.Id, "post"), ifMatch: winner.ETag, key: key))).Summary);
        var loser = await fx.CreateDraftAsync(manager, Line((await fx.NewVariantsAsync(1))[0]));
        var reused = await Send(manager, Request(HttpMethod.Post, Path(loser.Id, "post"), ifMatch: loser.ETag, key: key));
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", reused.Summary);
        Assert.False(Json(reused).TryGetProperty("conflicts", out _));
    }

    // ---------- M1: replay returns the stored bytes ----------

    [Fact]
    public async Task Post_replay_returns_the_original_stored_bytes_after_the_variant_is_deactivated_while_GET_shows_the_change()
    {
        var v = (await fx.NewVariantsAsync(1))[0];
        var manager = fx.Manager();
        var draft = await fx.CreateDraftAsync(manager, Line(v));
        var key = "m1-" + Guid.NewGuid();
        var posted = await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));
        Assert.Equal("200", posted.Summary);
        AssertLines(Json(posted), [(false, true)]);

        await using (var db = fx.Db.CreateContext())
            await db.ProductVariants.Where(x => x.Id == v).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false), Ct);

        var replay = await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));
        Assert.Equal("200", replay.Summary);
        Assert.Equal(posted.Body, replay.Body);
        AssertLines(Json(replay), [(false, true)]);

        var get = await Send(manager, Request(HttpMethod.Get, Path(draft.Id)));
        AssertLines(Json(get), [(false, false)]);
    }

    // ---------- L2: conflicts order SHELF_AREA before WAREHOUSE per variant ----------

    [Fact]
    public async Task OPENING_BALANCE_EXISTS_orders_SHELF_AREA_before_WAREHOUSE_for_one_variant_whatever_the_line_order()
    {
        var v = await fx.NewVariantsAsync(2);
        await PostedAsync(Line(v[0], "WAREHOUSE"), Line(v[0], "SHELF_AREA"), Line(v[1], "WAREHOUSE"), Line(v[1], "SHELF_AREA"));
        var manager = fx.Manager();
        var draft = await fx.CreateDraftAsync(manager,
            Line(v[1], "WAREHOUSE", "1.000"), Line(v[1], "SHELF_AREA", "1.000"),
            Line(v[0], "WAREHOUSE", "1.000"), Line(v[0], "SHELF_AREA", "1.000"));

        var reply = await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: "o-" + Guid.NewGuid()));

        Assert.Equal("409 OPENING_BALANCE_EXISTS", reply.Summary);
        var conflicts = Json(reply).GetProperty("conflicts").EnumerateArray()
            .Select(c => (c.GetProperty("variantId").GetInt32(), c.GetProperty("location").GetString()!)).ToArray();
        Assert.Equal([(v[0], "SHELF_AREA"), (v[0], "WAREHOUSE"), (v[1], "SHELF_AREA"), (v[1], "WAREHOUSE")], conflicts);
    }

    [Fact]
    public async Task OPENING_BALANCE_EXISTS_with_many_conflicts_returns_the_full_set()
    {
        // The document limit (1000 lines) equals the contract cap (maxItems 1000), so the API never truncates.
        var v = await fx.NewVariantsAsync(50);
        await PostedAsync(v.Take(30).Select(id => Line(id, "WAREHOUSE")).ToArray());
        var manager = fx.Manager();
        var draft = await fx.CreateDraftAsync(manager, v.Select(id => Line(id, "WAREHOUSE")).ToArray());

        var reply = await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: "x-" + Guid.NewGuid()));

        Assert.Equal("409 OPENING_BALANCE_EXISTS", reply.Summary);
        var ids = Json(reply).GetProperty("conflicts").EnumerateArray().Select(c => c.GetProperty("variantId").GetInt32()).ToArray();
        Assert.Equal(v.Take(30).ToArray(), ids);
    }
}

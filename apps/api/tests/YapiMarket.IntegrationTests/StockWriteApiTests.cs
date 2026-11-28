using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// Real-HTTP tests of the four opening-balance writes (S3-C): pipeline order (401, CSRF, permission, 415, 400, 404, 428, 409), the header and
/// path parsers, body ignorance on post/cancel, the stored-response replay, and one LocalDB smoke (post + same-key replay, one movement set).
/// The full concurrency matrix is S3-D. Own fixture = own throwaway database, so these tests may create variants and post documents freely.
/// </summary>
[Trait("Category", "LocalDb")]
public class StockWriteApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    // ---------- smoke: post + replay ----------

    [Fact]
    public async Task Post_then_same_key_replay_is_byte_identical_and_writes_one_movement_set()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(2);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0], "WAREHOUSE", "5.000"), Line(v[0], "SHELF_AREA", "3.000"), Line(v[1], "WAREHOUSE", "2.000"));
        var key = "key-" + Guid.NewGuid();

        var first = await manager.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));
        var firstBody = await first.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var newETag = first.Headers.ETag!.Tag;
        Assert.NotEqual(draft.ETag, newETag);
        var doc = JsonDocument.Parse(firstBody).RootElement;
        Assert.Equal("POSTED", doc.GetProperty("status").GetString());
        Assert.NotEqual(JsonValueKind.Null, doc.GetProperty("postedBy").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.GetProperty("cancelledAt").ValueKind);

        // The same bytes a GET serves afterwards (one serialisation path, same JSON options).
        var get = await manager.GetAsync(Path(draft.Id));
        Assert.Equal(firstBody, await get.Content.ReadAsStringAsync());
        Assert.Equal(newETag, get.Headers.ETag!.Tag);

        // Retry with the SAME key and the now outdated If-Match: the stored response, unchanged, no second movement set.
        var replay = await manager.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(firstBody, await replay.Content.ReadAsStringAsync());
        Assert.Equal(newETag, replay.Headers.ETag!.Tag);
        Assert.Equal(first.Content.Headers.ContentType!.ToString(), replay.Content.Headers.ContentType!.ToString());

        var movements = await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString,
            $"SELECT COUNT(*) FROM StockMovements WHERE VariantId IN ({v[0]}, {v[1]})");
        Assert.Equal(3, movements);
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM IdempotencyRecords WHERE IdempotencyKey = '{key}'"));
        Assert.Empty(await StockDbChecks.ReconcileAsync(fx.Db.ConnectionString));
    }

    [Fact]
    public async Task Stored_response_factory_output_equals_the_get_serialisation()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));
        await manager.GetAsync(Path(draft.Id)); // warm up

        await using var scope = fx.Factory.Services.CreateAsyncScope();
        var reads = scope.ServiceProvider.GetRequiredService<YapiMarket.Application.Stock.IStockReadQueries>();
        var factory = scope.ServiceProvider.GetRequiredService<YapiMarket.Application.Stock.IStoredResponseFactory>();
        var detail = (await reads.GetOpeningBalanceAsync(draft.Id))!;
        var stored = factory.ForPostedOpeningBalance(detail);

        var get = await manager.GetAsync(Path(draft.Id));
        Assert.Equal(await get.Content.ReadAsStringAsync(), stored.Body);
        Assert.Equal(get.Headers.ETag!.Tag, stored.ETag);
        Assert.Equal(get.Content.Headers.ContentType!.ToString(), stored.ContentType);
        Assert.Equal(200, stored.StatusCode);
    }

    // ---------- post: 409 family ----------

    [Fact]
    public async Task Post_conflicts_key_reused_stale_invalid_state_and_opening_balance_exists()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(2);
        var a = await fx.CreateDraftAsync(manager, Line(v[0], "WAREHOUSE"));
        var overlap = await fx.CreateDraftAsync(manager, Line(v[0], "WAREHOUSE"), Line(v[1], "WAREHOUSE"));
        var other = await fx.CreateDraftAsync(manager, Line(v[1], "SHELF_AREA"));
        var key = "k-" + Guid.NewGuid();

        var ok = await manager.SendAsync(Request(HttpMethod.Post, Path(a.Id, "post"), ifMatch: a.ETag, key: key));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var postedTag = ok.Headers.ETag!.Tag;

        // same key, other document: 409 IDEMPOTENCY_KEY_REUSED
        await ProblemAssert.ProblemAsync(
            await manager.SendAsync(Request(HttpMethod.Post, Path(other.Id, "post"), ifMatch: other.ETag, key: key)), HttpStatusCode.Conflict, "IDEMPOTENCY_KEY_REUSED");
        // new key, outdated tag: STALE_VERSION beats INVALID_STATE_TRANSITION
        await ProblemAssert.ProblemAsync(
            await manager.SendAsync(Request(HttpMethod.Post, Path(a.Id, "post"), ifMatch: a.ETag, key: "k2-" + Guid.NewGuid())), HttpStatusCode.Conflict, "STALE_VERSION");
        // new key, current tag, already posted: INVALID_STATE_TRANSITION
        await ProblemAssert.ProblemAsync(
            await manager.SendAsync(Request(HttpMethod.Post, Path(a.Id, "post"), ifMatch: postedTag, key: "k3-" + Guid.NewGuid())), HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");
        // overlapping draft: OPENING_BALANCE_EXISTS naming variant and location, nothing written, key reusable
        var retryKey = "k4-" + Guid.NewGuid();
        var exists = await ProblemAssert.ProblemAsync(
            await manager.SendAsync(Request(HttpMethod.Post, Path(overlap.Id, "post"), ifMatch: overlap.ETag, key: retryKey)), HttpStatusCode.Conflict, "OPENING_BALANCE_EXISTS");
        Assert.Contains($"Variant {v[0]}", exists.GetProperty("detail").GetString());
        Assert.Contains("WAREHOUSE", exists.GetProperty("detail").GetString());
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM StockMovements WHERE VariantId = {v[1]} AND ToLocationId = (SELECT LocationId FROM StockLocations WHERE Code = 'WAREHOUSE')"));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM IdempotencyRecords WHERE IdempotencyKey = '{retryKey}'"));
        var still = await manager.GetAsync(Path(overlap.Id));
        Assert.Equal("DRAFT", (await JsonOkAsync(still)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_defect_in_the_ledger_is_500_rolls_back_stores_nothing_and_the_same_key_works_later()
    {
        var v = await fx.NewVariantsAsync(1);
        var token = fx.Token(AuthRoles.Manager);
        await using var failing = new ApiFactory(fx, "Production")
        {
            ExtraServices = s => s.AddScoped<YapiMarket.Application.Stock.IStockLedger, RefusingLedger>(),
        };
        var broken = AuthHttp.BearerClient(failing, token);
        var healthy = fx.Manager();
        var draft = await fx.CreateDraftAsync(healthy, Line(v[0]));
        var key = "defect-" + Guid.NewGuid();

        await ProblemAssert.ProblemAsync(
            await broken.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key)), HttpStatusCode.InternalServerError, "INTERNAL_ERROR");
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM IdempotencyRecords WHERE IdempotencyKey = '{key}'"));
        Assert.Equal("DRAFT", (await JsonOkAsync(await healthy.GetAsync(Path(draft.Id)))).GetProperty("status").GetString());

        var retry = await healthy.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
    }

    private sealed class RefusingLedger : YapiMarket.Application.Stock.IStockLedger
    {
        public Task<YapiMarket.Application.Stock.LedgerPostResult> PostAsync(
            IReadOnlyList<YapiMarket.Domain.Stock.StockMovement> movements, CancellationToken cancellationToken = default) =>
            Task.FromResult<YapiMarket.Application.Stock.LedgerPostResult>(new YapiMarket.Application.Stock.LedgerPostResult.Invalid(
                new YapiMarket.Domain.Stock.DomainError(YapiMarket.Domain.Stock.StockErrorCodes.QuantityOverflow, "injected")));

        public Task<bool> ReserveAsync(int variantId, YapiMarket.Domain.Stock.Quantity quantity, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<bool> ReleaseAsync(int variantId, YapiMarket.Domain.Stock.Quantity quantity, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    // ---------- header parsers ----------

    public static TheoryData<string> BadIdempotencyKeys => new()
    {
        "", "a b", new string('k', 129), "kéy", "tab\there",
    };

    [Theory]
    [MemberData(nameof(BadIdempotencyKeys))]
    public async Task Post_idempotency_key_empty_spaced_too_long_or_non_ascii_is_400_with_its_own_key(string key)
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));

        var response = await manager.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));

        await ProblemAssert.ValidationAsync(response, "Idempotency-Key");
    }

    [Fact]
    public async Task Post_idempotency_key_missing_or_repeated_is_400_never_428()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));

        await ProblemAssert.ValidationAsync(
            await manager.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag)), "Idempotency-Key");
        // missing key AND missing If-Match: still 400 (the format check precedes the 428 check)
        await ProblemAssert.ValidationAsync(await manager.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"))), "Idempotency-Key");

        var repeated = Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag);
        repeated.Headers.TryAddWithoutValidation("Idempotency-Key", ["one", "two"]);
        await ProblemAssert.ValidationAsync(await manager.SendAsync(repeated), "Idempotency-Key");
    }

    [Theory]
    [InlineData("W/\"abc\"")]
    [InlineData("\"a\", \"b\"")]
    [InlineData("*")]
    [InlineData("abc")]
    [InlineData("\"\"")] // quoted-empty only: a bare empty If-Match value cannot be sent by the in-process HttpClient (the header is dropped); accepted untested gap
    public async Task If_match_weak_list_star_unquoted_or_quoted_empty_is_400_on_all_three_guarded_writes(string ifMatch)
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));

        await ProblemAssert.ValidationAsync(
            await manager.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: ifMatch, key: "k-" + Guid.NewGuid())), "If-Match");
        await ProblemAssert.ValidationAsync(await manager.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: ifMatch)), "If-Match");
        await ProblemAssert.ValidationAsync(
            await manager.SendAsync(Request(HttpMethod.Put, Path(draft.Id, "lines"), Lines(Line(v[0])), ifMatch: ifMatch)), "If-Match");
    }

    [Fact]
    public async Task If_match_repeated_is_400_and_missing_is_428_only_after_the_404_check()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));

        var repeated = Request(HttpMethod.Post, Path(draft.Id, "cancel"));
        repeated.Headers.TryAddWithoutValidation("If-Match", [draft.ETag, draft.ETag]);
        await ProblemAssert.ValidationAsync(await manager.SendAsync(repeated), "If-Match");

        // missing: 404 for an unknown document, 428 for a known one (all three guarded writes)
        foreach (var (method, action, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Post, "cancel", null), (HttpMethod.Post, "post", null), (HttpMethod.Put, "lines", Lines(Line(v[0]))),
                 })
        {
            var key = action == "post" ? "k-" + Guid.NewGuid() : null;
            await ProblemAssert.ProblemAsync(
                await manager.SendAsync(Request(method, Path(9_000_000_000_000, action), body, key: key)), HttpStatusCode.NotFound, "NOT_FOUND");
            await ProblemAssert.ProblemAsync(
                await manager.SendAsync(Request(method, Path(draft.Id, action), body, key: key)), HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED");
        }
    }

    // ---------- path id ----------

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData("1e3")]
    [InlineData("1.0")]
    [InlineData("abc")]
    [InlineData("9007199254740992")]
    [InlineData("99999999999999999999999")]
    public async Task A_malformed_or_out_of_range_path_id_is_400_never_404_on_every_document_operation(string id)
    {
        var manager = fx.Manager();
        var tag = "\"AAAAAAAAB9E=\"";

        await ProblemAssert.ValidationAsync(await manager.GetAsync($"{Documents}/{id}"), "openingBalanceId");
        await ProblemAssert.ValidationAsync(
            await manager.SendAsync(Request(HttpMethod.Put, $"{Documents}/{id}/lines", Lines(Line(1)), ifMatch: tag)), "openingBalanceId");
        await ProblemAssert.ValidationAsync(
            await manager.SendAsync(Request(HttpMethod.Post, $"{Documents}/{id}/post", ifMatch: tag, key: "k")), "openingBalanceId");
        await ProblemAssert.ValidationAsync(await manager.SendAsync(Request(HttpMethod.Post, $"{Documents}/{id}/cancel", ifMatch: tag)), "openingBalanceId");
    }

    [Fact]
    public async Task Leading_zeros_in_the_path_id_are_accepted_and_the_largest_id_is_404_not_400()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));

        var padded = await manager.GetAsync($"{Documents}/000{draft.Id}");
        Assert.Equal(draft.Body, await padded.Content.ReadAsStringAsync());
        await ProblemAssert.ProblemAsync(await manager.GetAsync($"{Documents}/9007199254740991"), HttpStatusCode.NotFound, "NOT_FOUND");
    }

    // ---------- post/cancel ignore the body ----------

    [Fact]
    public async Task Post_and_cancel_ignore_the_body_and_the_content_type()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(2);
        var toPost = await fx.CreateDraftAsync(manager, Line(v[0]));
        var toCancel = await fx.CreateDraftAsync(manager, Line(v[1]));

        var post = Request(HttpMethod.Post, Path(toPost.Id, "post"), ifMatch: toPost.ETag, key: "k-" + Guid.NewGuid());
        post.Content = new StringContent("this is {{ not json", Encoding.UTF8, "text/plain");
        Assert.Equal(HttpStatusCode.OK, (await manager.SendAsync(post)).StatusCode);

        var cancel = Request(HttpMethod.Post, Path(toCancel.Id, "cancel"), ifMatch: toCancel.ETag);
        cancel.Content = new StringContent("<x/>", Encoding.UTF8, "application/xml");
        var cancelled = await manager.SendAsync(cancel);
        Assert.Equal("CANCELLED", (await JsonOkAsync(cancelled)).GetProperty("status").GetString());
    }

    // ---------- create / replace / cancel ----------

    [Fact]
    public async Task Replace_changes_the_etag_cancel_changes_it_again_and_stale_tags_are_409()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(2);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));

        var replaced = await manager.SendAsync(Request(HttpMethod.Put, Path(draft.Id, "lines"), Lines(Line(v[0], "SHELF_AREA", "9.000"), Line(v[1])), ifMatch: draft.ETag));
        var replacedTag = replaced.Headers.ETag!.Tag;
        var replacedBody = await JsonOkAsync(replaced);
        Assert.NotEqual(draft.ETag, replacedTag);
        Assert.Equal(2, replacedBody.GetProperty("lines").GetArrayLength());
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM StockMovements WHERE VariantId = {v[0]}")); // no stock effect

        await ProblemAssert.ProblemAsync(
            await manager.SendAsync(Request(HttpMethod.Put, Path(draft.Id, "lines"), Lines(Line(v[0])), ifMatch: draft.ETag)), HttpStatusCode.Conflict, "STALE_VERSION");

        var cancelled = await manager.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: replacedTag));
        var cancelledTag = cancelled.Headers.ETag!.Tag;
        Assert.NotEqual(replacedTag, cancelledTag);
        Assert.Equal("CANCELLED", (await JsonOkAsync(cancelled)).GetProperty("status").GetString());

        // repeated cancel: old tag = STALE_VERSION, current tag = INVALID_STATE_TRANSITION; replace on a cancelled document likewise
        await ProblemAssert.ProblemAsync(await manager.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: replacedTag)), HttpStatusCode.Conflict, "STALE_VERSION");
        await ProblemAssert.ProblemAsync(await manager.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: cancelledTag)), HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");
        await ProblemAssert.ProblemAsync(
            await manager.SendAsync(Request(HttpMethod.Put, Path(draft.Id, "lines"), Lines(Line(v[0])), ifMatch: cancelledTag)), HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");
    }

    [Fact]
    public async Task Create_and_replace_body_errors_use_the_contract_keys()
    {
        var manager = fx.Manager();
        var whole = await fx.NewVariantsAsync(1);
        var fractional = await fx.NewVariantsAsync(1, fractional: true);
        var draft = await fx.CreateDraftAsync(manager, Line(whole[0]));

        var lines = Lines(
            Line(whole[0], "WAREHOUSE", "1.500"),   // [0] fraction on an integral unit
            Line(999_999_999, "WAREHOUSE", "1.000"), // [1] unknown variant
            Line(fractional[0], "TRANSIT", "1.000"), // [2] not an opening target
            Line(fractional[0], "WAREHOUSE", "5"),   // [3] not canonical
            Line(fractional[0], "SHELF_AREA", "0.000")); // [4] not positive (another location: same variant x location would be a duplicate)
        var expected = new[] { "lines[0].quantity", "lines[1].variantId", "lines[2].location", "lines[3].quantity", "lines[4].quantity" };

        await ProblemAssert.ValidationAsync(await manager.SendAsync(Request(HttpMethod.Post, Documents, lines)), expected);
        await ProblemAssert.ValidationAsync(
            await manager.SendAsync(Request(HttpMethod.Put, Path(draft.Id, "lines"), lines, ifMatch: draft.ETag)), expected);
        // 400 precedes 404/428 on replace: invalid body on an unknown document without If-Match is still 400
        await ProblemAssert.ValidationAsync(await manager.SendAsync(Request(HttpMethod.Put, Path(9_000_000_000_000, "lines"), lines)), expected);

        await ProblemAssert.ValidationAsync(await manager.SendAsync(Request(HttpMethod.Post, Documents, new { lines = Array.Empty<object>() })), "lines");
        await ProblemAssert.ValidationAsync(await manager.SendAsync(Request(HttpMethod.Post, Documents, new { })), "lines");
    }

    [Theory]
    [InlineData("{\"lines\":[{\"variantId\":1,\"location\":\"WAREHOUSE\",\"quantity\":\"1.000\"}],\"extra\":1}", "extra")]
    [InlineData("{\"lines\":[{\"variantId\":1,\"location\":\"WAREHOUSE\",\"quantity\":\"1.000\",\"sku\":\"x\"}]}", "lines[0].sku")]
    [InlineData("{\"lines\":[{\"variantId\":\"1\",\"location\":\"WAREHOUSE\",\"quantity\":\"1.000\"}]}", "lines[0].variantId")]
    [InlineData("{\"lines\":[{\"variantId\":1,\"location\":\"WAREHOUSE\",\"quantity\":1}]}", "lines[0].quantity")]
    [InlineData("{\"lines\":[7]}", "lines[0]")]
    public async Task Structural_body_problems_are_400_with_the_member_key(string body, string key)
    {
        var variant = (await fx.NewVariantsAsync(1))[0]; // an existing variant, so only the structural problem is reported
        var response = await fx.Manager().SendAsync(new HttpRequestMessage(HttpMethod.Post, Documents)
        {
            Content = new StringContent(body.Replace("\"variantId\":1,", $"\"variantId\":{variant},"), Encoding.UTF8, "application/json"),
        });

        await ProblemAssert.ValidationAsync(response, key);
    }

    [Theory]
    [InlineData("{\"lines\":[}")]
    [InlineData("[]")]
    [InlineData("{\"lines\":[],\"lines\":[]}")]
    [InlineData("")]
    public async Task Malformed_duplicate_or_non_object_json_is_400_without_error_keys(string body)
    {
        var response = await fx.Manager().SendAsync(new HttpRequestMessage(HttpMethod.Post, Documents)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });

        var root = await ProblemAssert.ProblemAsync(response, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        Assert.False(root.TryGetProperty("errors", out _));
    }

    [Fact]
    public async Task A_body_over_256_kib_is_400_not_413()
    {
        var body = "{\"lines\":[]" + new string(' ', 262_144) + "}";
        var response = await fx.Manager().SendAsync(new HttpRequestMessage(HttpMethod.Post, Documents)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });

        await ProblemAssert.ProblemAsync(response, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
    }

    [Fact]
    public async Task Media_type_415_applies_to_create_and_replace_with_json_parameters_accepted()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));
        const string Json = "{\"lines\":[{\"variantId\":1,\"location\":\"WAREHOUSE\",\"quantity\":\"1.000\"}]}";

        foreach (var contentType in new[] { "text/plain", "application/xml", "application/vnd.api+json" })
        {
            var create = new HttpRequestMessage(HttpMethod.Post, Documents) { Content = new StringContent(Json, Encoding.UTF8, contentType) };
            await ProblemAssert.ProblemAsync(await manager.SendAsync(create), HttpStatusCode.UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE");
            var replace = Request(HttpMethod.Put, Path(draft.Id, "lines"), ifMatch: draft.ETag);
            replace.Content = new StringContent(Json, Encoding.UTF8, contentType);
            await ProblemAssert.ProblemAsync(await manager.SendAsync(replace), HttpStatusCode.UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE");
        }

        var ok = new HttpRequestMessage(HttpMethod.Post, Documents)
        {
            Content = new StringContent($"{{\"lines\":[{{\"variantId\":{v[0]},\"location\":\"SHELF_AREA\",\"quantity\":\"1.000\"}}]}}", Encoding.UTF8, "application/json"),
        };
        ok.Content.Headers.ContentType!.Parameters.Add(new("x-extra", "1")); // a media-type parameter other than charset is accepted too
        Assert.Equal(HttpStatusCode.Created, (await manager.SendAsync(ok)).StatusCode);
    }

    // ---------- pipeline order: 401, CSRF, permission ----------

    [Fact]
    public async Task Writes_need_authentication_then_csrf_then_the_manager_permission_then_the_media_type()
    {
        var v = await fx.NewVariantsAsync(1);
        var draft = await fx.CreateDraftAsync(fx.Manager(), Line(v[0]));

        // 401 first
        await ProblemAssert.ProblemAsync(await fx.Anonymous().SendAsync(Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: draft.ETag)), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");

        // every other role: 403 FORBIDDEN, also with a wrong media type (permission precedes 415) and a malformed id (precedes 400)
        foreach (var role in new[] { AuthRoles.Purchasing, AuthRoles.Warehouse, AuthRoles.Shelf, AuthRoles.Sales })
        {
            var client = fx.ClientWithBearer(role);
            await ProblemAssert.ProblemAsync(await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, Documents)
            {
                Content = new StringContent("x", Encoding.UTF8, "text/plain"),
            }), HttpStatusCode.Forbidden, "FORBIDDEN");
            await ProblemAssert.ProblemAsync(await client.SendAsync(Request(HttpMethod.Put, Path(draft.Id, "lines"), Lines(Line(v[0])), ifMatch: draft.ETag)), HttpStatusCode.Forbidden, "FORBIDDEN");
            await ProblemAssert.ProblemAsync(await client.SendAsync(Request(HttpMethod.Post, $"{Documents}/abc/post")), HttpStatusCode.Forbidden, "FORBIDDEN");
            await ProblemAssert.ProblemAsync(await client.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: draft.ETag)), HttpStatusCode.Forbidden, "FORBIDDEN");
        }

        // cookie channel: CSRF precedes permission
        var shelf = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));
        await ProblemAssert.ProblemAsync(await shelf.Client.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: draft.ETag)), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        await ProblemAssert.ProblemAsync(await shelf.Client.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: draft.ETag, xsrf: shelf.Xsrf)), HttpStatusCode.Forbidden, "FORBIDDEN");

        var manager = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));
        await ProblemAssert.ProblemAsync(await manager.Client.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: draft.ETag)), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        var viaCookie = await manager.Client.SendAsync(Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: draft.ETag, xsrf: manager.Xsrf));
        Assert.Equal(HttpStatusCode.OK, viaCookie.StatusCode);
    }

    // ---------- 503 ----------

    private sealed class BusyRunner : YapiMarket.Application.Stock.ITransactionRunner
    {
        public Task<T> ExecuteAsync<T>(
            Func<CancellationToken, Task<YapiMarket.Application.Stock.TransactionOutcome<T>>> work, CancellationToken cancellationToken = default) =>
            throw new YapiMarket.Application.Stock.ServiceBusyException("injected");
    }

    [Fact]
    public async Task A_busy_runner_is_503_service_busy_with_integer_retry_after_and_no_store_on_all_four_writes()
    {
        var v = await fx.NewVariantsAsync(1);
        await using var busy = new ApiFactory(fx, "Production") { ExtraServices = s => s.AddScoped<YapiMarket.Application.Stock.ITransactionRunner, BusyRunner>() };
        var client = AuthHttp.BearerClient(busy, fx.Token(AuthRoles.Manager));
        const string Tag = "\"AAAAAAAAB9E=\"";

        var responses = new[]
        {
            await client.SendAsync(Request(HttpMethod.Post, Documents, Lines(Line(v[0])))),
            await client.SendAsync(Request(HttpMethod.Put, Path(1, "lines"), Lines(Line(v[0])), ifMatch: Tag)),
            await client.SendAsync(Request(HttpMethod.Post, Path(1, "post"), ifMatch: Tag, key: "k-" + Guid.NewGuid())),
            await client.SendAsync(Request(HttpMethod.Post, Path(1, "cancel"), ifMatch: Tag)),
        };

        foreach (var response in responses)
        {
            var root = await ProblemAssert.ProblemAsync(response, HttpStatusCode.ServiceUnavailable, "SERVICE_BUSY");
            Assert.Equal("1", Assert.Single(response.Headers.GetValues("Retry-After")));
            Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
            Assert.False(root.TryGetProperty("errors", out _));
        }
    }

    // ---------- CORS ----------

    [Fact]
    public async Task Preflight_allows_the_stock_headers_and_get_post_put_only_and_actual_responses_expose_etag_and_location()
    {
        var request = new HttpRequestMessage(HttpMethod.Options, Path(1, "post"));
        request.Headers.TryAddWithoutValidation("Origin", "capacitor://localhost");
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", "authorization,content-type,idempotency-key,if-match,x-xsrf-token");
        var response = await fx.Anonymous().SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var headers = string.Join(",", response.Headers.GetValues("Access-Control-Allow-Headers")).ToLowerInvariant();
        foreach (var name in new[] { "authorization", "content-type", "idempotency-key", "if-match", "x-xsrf-token" })
        {
            Assert.Contains(name, headers);
        }

        var methods = string.Join(",", response.Headers.GetValues("Access-Control-Allow-Methods")).ToUpperInvariant();
        Assert.Contains("PUT", methods);
        Assert.DoesNotContain("PATCH", methods);
        Assert.DoesNotContain("DELETE", methods);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));

        foreach (var method in new[] { "PATCH", "DELETE" })
        {
            var denied = new HttpRequestMessage(HttpMethod.Options, Path(1, "post"));
            denied.Headers.TryAddWithoutValidation("Origin", "capacitor://localhost");
            denied.Headers.TryAddWithoutValidation("Access-Control-Request-Method", method);
            var deniedResponse = await fx.Anonymous().SendAsync(denied);
            Assert.False(deniedResponse.Headers.Contains("Access-Control-Allow-Methods")
                && string.Join(",", deniedResponse.Headers.GetValues("Access-Control-Allow-Methods")).Contains(method, StringComparison.OrdinalIgnoreCase));
        }

        var actual = new HttpRequestMessage(HttpMethod.Get, "/api/v1/units");
        actual.Headers.TryAddWithoutValidation("Origin", "capacitor://localhost");
        var exposed = string.Join(",", (await fx.Anonymous().SendAsync(actual)).Headers.GetValues("Access-Control-Expose-Headers"));
        foreach (var name in new[] { "WWW-Authenticate", "Retry-After", "ETag", "Location" })
        {
            Assert.Contains(name, exposed);
        }
    }
}

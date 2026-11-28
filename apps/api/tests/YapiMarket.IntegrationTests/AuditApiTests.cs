using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Audit;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

/// <summary>ADR-055 S1: the IAuditLog port (transaction behaviour) and <c>listAuditEvents</c> (authorization, keyset, filters). Own fixture = own throwaway database.</summary>
[Trait("Category", "LocalDb")]
public class AuditApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string List = "/api/v1/audit-events";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IReadOnlyList<AuditChange> Changes(string field = "displayName") => [new AuditChange(field, "old", "new")];

    /// <summary>Appends through the port inside one transaction (retry-safe) and commits or rolls back.</summary>
    private async Task AppendAsync(bool commit, string entityType, string entityId, Guid? actor, AuditEventType type = AuditEventType.UserDisplayNameChanged, IReadOnlyList<AuditChange>? changes = null)
    {
        await using var scope = fx.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<YapiMarketDbContext>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditLog>();
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(Ct);
            audit.Append(type, entityType, entityId, changes ?? Changes(), actor);
            await db.SaveChangesAsync(Ct);
            if (commit) await tx.CommitAsync(Ct); else await tx.RollbackAsync(Ct);
        });
    }

    private async Task<JsonElement> GetAsync(HttpClient client, string query = "")
    {
        var response = await client.GetAsync(List + query, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
    }

    private static long[] Ids(JsonElement page) => page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()).ToArray();

    private static string NewEntity() => "e" + Guid.NewGuid().ToString("N");

    // ---------- port ----------

    [Fact]
    public async Task Append_commits_with_the_callers_transaction_and_maps_every_column()
    {
        var actor = await fx.CreateUserAsync([AuthRoles.Manager]);
        var entity = NewEntity();
        using var activity = new Activity("audit-test").Start();

        await AppendAsync(true, "Variant", entity, actor.Id, AuditEventType.VariantPriceChanged, [new AuditChange("salesPrice", "10.00", "12.50"), new AuditChange("note", null, "çğ \"q\"")]);

        var page = await GetAsync(fx.ClientWithBearer(AuthRoles.Manager), $"?entityType=Variant&entityId={entity}");
        var row = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal("VariantPriceChanged", row.GetProperty("eventType").GetString());
        Assert.Equal("Variant", row.GetProperty("entityType").GetString());
        Assert.Equal(entity, row.GetProperty("entityId").GetString());
        var traceId = activity.Id!;
        Assert.Equal(traceId[..Math.Min(64, traceId.Length)], row.GetProperty("traceId").GetString());
        Assert.Equal(actor.Id, row.GetProperty("actor").GetProperty("userId").GetGuid());
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("actor").GetProperty("displayName").GetString()));
        Assert.True(row.GetProperty("occurredAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-5));
        var changes = row.GetProperty("changes").EnumerateArray().ToArray();
        Assert.Equal(2, changes.Length);
        Assert.Equal(("salesPrice", "10.00", "12.50"), (changes[0].GetProperty("field").GetString(), changes[0].GetProperty("old").GetString(), changes[0].GetProperty("new").GetString()));
        Assert.Equal(JsonValueKind.Null, changes[1].GetProperty("old").ValueKind);
        Assert.Equal("çğ \"q\"", changes[1].GetProperty("new").GetString());
    }

    [Fact]
    public async Task Append_by_the_system_has_a_null_actor()
    {
        var entity = NewEntity();
        await AppendAsync(true, "System", entity, null, AuditEventType.SupplierChanged, []);

        var row = Assert.Single((await GetAsync(fx.ClientWithBearer(AuthRoles.Manager), $"?entityType=System&entityId={entity}")).GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("actor").ValueKind);
        Assert.Empty(row.GetProperty("changes").EnumerateArray());
    }

    [Fact]
    public async Task Rollback_leaves_no_row_and_the_port_never_saves_on_its_own()
    {
        var entity = NewEntity();
        await AppendAsync(false, "Rolled", entity, null);
        Assert.Empty((await GetAsync(fx.ClientWithBearer(AuthRoles.Manager), $"?entityType=Rolled&entityId={entity}")).GetProperty("items").EnumerateArray());

        // Append alone adds to the tracked context; without the caller's SaveChanges nothing is written.
        var other = NewEntity();
        await using (var scope = fx.Factory.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IAuditLog>().Append(AuditEventType.UserCreated, "NoSave", other, [], null);
        }

        Assert.Empty((await GetAsync(fx.ClientWithBearer(AuthRoles.Manager), $"?entityType=NoSave&entityId={other}")).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task A_failing_unit_of_work_after_Append_removes_the_row()
    {
        var entity = NewEntity();
        await using (var scope = fx.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<YapiMarketDbContext>();
            var audit = scope.ServiceProvider.GetRequiredService<IAuditLog>();
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(Ct);
                audit.Append(AuditEventType.UserCreated, "Failing", entity, [], null);
                await db.SaveChangesAsync(Ct);
                // the command fails after the audit row was staged: the caller rolls back (disposal without commit)
            });
        }

        Assert.Empty((await GetAsync(fx.ClientWithBearer(AuthRoles.Manager), $"?entityType=Failing&entityId={entity}")).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Append_rejects_bad_arguments_and_secret_field_names_never_reach_the_database()
    {
        await using var scope = fx.Factory.Services.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditLog>();

        Assert.Throws<ArgumentException>(() => audit.Append(AuditEventType.UserCreated, "", "1", [], null));
        Assert.Throws<ArgumentException>(() => audit.Append(AuditEventType.UserCreated, "User", "", [], null));
        Assert.Throws<ArgumentException>(() => audit.Append(AuditEventType.UserCreated, new string('x', 33), "1", [], null));
        Assert.Throws<ArgumentException>(() => audit.Append(AuditEventType.UserCreated, "User", new string('x', 65), [], null));
        Assert.Throws<ArgumentOutOfRangeException>(() => audit.Append((AuditEventType)999, "User", "1", [], null));
        Assert.Throws<ArgumentNullException>(() => audit.Append(AuditEventType.UserCreated, "User", "1", null!, null));
        Assert.Throws<ArgumentException>(() => new AuditChange("passwordHash", null, "x"));
    }

    // ---------- authorization ----------

    public static TheoryData<string> NonManagerRoles => new(AuthRoles.All.Where(r => r != AuthRoles.Manager));

    [Theory]
    [MemberData(nameof(NonManagerRoles))]
    public async Task Every_non_manager_role_is_403_with_bearer_and_cookie_even_with_bad_parameters(string role)
    {
        var bearer = fx.ClientWithBearer(role);
        var cookie = await fx.ClientWithCookieAsync(role);

        foreach (var client in new[] { bearer, cookie })
        {
            await ProblemAssert.ProblemAsync(await client.GetAsync(List, Ct), HttpStatusCode.Forbidden, "FORBIDDEN");
            await ProblemAssert.ProblemAsync(await client.GetAsync(List + "?pageSize=0&eventType=Nope", Ct), HttpStatusCode.Forbidden, "FORBIDDEN"); // 403 before 400
        }
    }

    [Fact]
    public async Task Anonymous_is_401_and_the_manager_is_200_with_bearer_and_cookie()
    {
        await ProblemAssert.ProblemAsync(await fx.Anonymous().GetAsync(List + "?pageSize=0", Ct), HttpStatusCode.Unauthorized, "UNAUTHENTICATED"); // 401 before 400

        await GetAsync(fx.ClientWithBearer(AuthRoles.Manager));
        await GetAsync(await fx.ClientWithCookieAsync(AuthRoles.Manager));
    }

    // ---------- keyset ----------

    [Fact]
    public async Task Keyset_walk_has_no_duplicates_or_shifts_while_rows_are_inserted()
    {
        var manager = fx.ClientWithBearer(AuthRoles.Manager);
        var entity = NewEntity();
        for (var i = 0; i < 7; i++) await AppendAsync(true, "Walk", entity, null);
        var query = $"entityType=Walk&entityId={entity}";

        var all = Ids(await GetAsync(manager, $"?{query}&pageSize=100"));
        Assert.Equal(7, all.Length);
        Assert.Equal(all.OrderByDescending(x => x), all); // newest first

        var seen = new List<long>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await GetAsync(manager, $"?{query}&pageSize=3" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
            seen.AddRange(Ids(page));
            cursor = page.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : page.GetProperty("nextCursor").GetString();
            pages++;
            await AppendAsync(true, "Walk", entity, null); // newer rows arrive during the walk: they must not shift or duplicate what was walked
        }
        while (cursor is not null);

        Assert.Equal(3, pages);
        Assert.Equal(all, seen); // exactly the 7 rows that existed at the start, in order, none twice
        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.Equal(10, Ids(await GetAsync(manager, $"?{query}&pageSize=100")).Length); // a fresh walk shows every committed row
    }

    [Fact]
    public async Task A_tampered_or_filter_mismatched_or_foreign_cursor_is_400_on_cursor()
    {
        var manager = fx.ClientWithBearer(AuthRoles.Manager);
        var entity = NewEntity();
        for (var i = 0; i < 3; i++) await AppendAsync(true, "Cur", entity, null);
        var page = await GetAsync(manager, $"?entityType=Cur&entityId={entity}&pageSize=1");
        var cursor = page.GetProperty("nextCursor").GetString()!;

        Assert.Single(Ids(await GetAsync(manager, $"?entityType=Cur&entityId={entity}&pageSize=1&cursor={Uri.EscapeDataString(cursor)}")));

        var tampered = cursor[..^3] + (cursor[^3] == 'A' ? "B" : "A") + cursor[^2..];
        foreach (var bad in new[] { tampered, cursor + "x", "!!!", "AAAA", cursor[..10] })
        {
            await ProblemAssert.ValidationAsync(await manager.GetAsync($"{List}?entityType=Cur&entityId={entity}&cursor={Uri.EscapeDataString(bad)}", Ct), "cursor");
        }

        // another filter value, a dropped filter, an added filter
        await ProblemAssert.ValidationAsync(await manager.GetAsync($"{List}?entityType=Cur&entityId={entity}x&cursor={Uri.EscapeDataString(cursor)}", Ct), "cursor");
        await ProblemAssert.ValidationAsync(await manager.GetAsync($"{List}?cursor={Uri.EscapeDataString(cursor)}", Ct), "cursor");
        await ProblemAssert.ValidationAsync(await manager.GetAsync($"{List}?entityType=Cur&entityId={entity}&eventType=UserCreated&cursor={Uri.EscapeDataString(cursor)}", Ct), "cursor");

        // a cursor of the movement list is not valid here and the other way round
        var movement = await manager.GetAsync("/api/v1/stock/movements?pageSize=1", Ct);
        var movementCursor = JsonDocument.Parse(await movement.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("nextCursor");
        if (movementCursor.ValueKind == JsonValueKind.String)
        {
            await ProblemAssert.ValidationAsync(await manager.GetAsync($"{List}?cursor={Uri.EscapeDataString(movementCursor.GetString()!)}", Ct), "cursor");
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await manager.GetAsync("/api/v1/stock/movements?cursor=" + Uri.EscapeDataString(cursor), Ct)).StatusCode);
        await ProblemAssert.ValidationAsync(await manager.GetAsync(List + "?cursor=", Ct), "cursor");
    }

    // ---------- filters ----------

    [Fact]
    public async Task Filters_event_type_actor_entity_and_time_window_combine_with_AND()
    {
        var manager = fx.ClientWithBearer(AuthRoles.Manager);
        var a = await fx.CreateUserAsync([AuthRoles.Manager]);
        var b = await fx.CreateUserAsync([AuthRoles.Manager]);
        var entity = NewEntity();
        await AppendAsync(true, "Flt", entity, a.Id, AuditEventType.UserCreated);
        await Task.Delay(50, Ct); // the boundary asserts below need distinct timestamps (DB clock ties under load)
        await AppendAsync(true, "Flt", entity, b.Id, AuditEventType.UserRolesChanged);
        await Task.Delay(50, Ct);
        await AppendAsync(true, "Flt", entity, a.Id, AuditEventType.UserDeactivated);
        var q = $"entityType=Flt&entityId={entity}";

        string[] Types(JsonElement page) => page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("eventType").GetString()!).ToArray();

        Assert.Equal(["UserDeactivated", "UserRolesChanged", "UserCreated"], Types(await GetAsync(manager, $"?{q}")));
        Assert.Equal(["UserRolesChanged", "UserCreated"], Types(await GetAsync(manager, $"?{q}&eventType=UserCreated&eventType=UserRolesChanged"))); // repeatable, OR
        Assert.Equal(["UserCreated"], Types(await GetAsync(manager, $"?{q}&eventType=UserCreated")));
        Assert.Equal(["UserDeactivated", "UserCreated"], Types(await GetAsync(manager, $"?{q}&actorUserId={a.Id}")));
        Assert.Equal(["UserCreated"], Types(await GetAsync(manager, $"?{q}&actorUserId={a.Id}&eventType=UserCreated&eventType=UserRolesChanged")));
        Assert.Empty(Types(await GetAsync(manager, $"?{q}&actorUserId={Guid.NewGuid()}")));
        Assert.Empty(Types(await GetAsync(manager, $"?entityType=Flt&entityId={entity}x")));

        var rows = (await GetAsync(manager, $"?{q}")).GetProperty("items").EnumerateArray().ToArray(); // newest first
        Assert.Equal(rows.Length, rows.Select(r => r.GetProperty("occurredAt").GetDateTime()).Distinct().Count()); // the boundary asserts need distinct timestamps
        var middle = rows[1].GetProperty("occurredAt").GetDateTime().ToUniversalTime().ToString("O");
        Assert.Equal(["UserRolesChanged", "UserCreated"], Types(await GetAsync(manager, $"?{q}&to={Uri.EscapeDataString(rows[0].GetProperty("occurredAt").GetDateTime().ToUniversalTime().ToString("O"))}"))); // to is exclusive
        Assert.Equal(["UserDeactivated", "UserRolesChanged"], Types(await GetAsync(manager, $"?{q}&from={Uri.EscapeDataString(middle)}"))); // from is inclusive
        Assert.Equal(["UserRolesChanged"], Types(await GetAsync(manager, $"?{q}&from={Uri.EscapeDataString(middle)}&to={Uri.EscapeDataString(rows[0].GetProperty("occurredAt").GetDateTime().ToUniversalTime().ToString("O"))}")));
        Assert.Equal(["UserCreated"], Types(await GetAsync(manager, $"?{q}&from=2000-01-01T00:00:00Z&to={Uri.EscapeDataString(middle)}")));
    }

    [Theory]
    [InlineData("?eventType=Nope", "eventType")]
    [InlineData("?eventType=usercreated", "eventType")]
    [InlineData("?eventType=0", "eventType")]
    [InlineData("?eventType=", "eventType")]
    [InlineData("?eventType=UserCreated&eventType=Nope", "eventType")]
    [InlineData("?entityType=User", "entityId")]
    [InlineData("?entityId=1", "entityType")]
    [InlineData("?entityType=&entityId=1", "entityType")]
    [InlineData("?entityType=User&entityType=Variant&entityId=1", "entityType")]
    [InlineData("?actorUserId=not-a-guid", "actorUserId")]
    [InlineData("?actorUserId=", "actorUserId")]
    [InlineData("?from=2026-01-01", "from")]
    [InlineData("?from=2026-01-01T00:00:00", "from")]
    [InlineData("?from=2026-01-01T00:00:00%2B02:00", "from")]
    [InlineData("?to=garbage", "to")]
    [InlineData("?from=2026-02-01T00:00:00Z&to=2026-01-01T00:00:00Z", "to")]
    [InlineData("?pageSize=0", "pageSize")]
    [InlineData("?pageSize=101", "pageSize")]
    [InlineData("?pageSize=abc", "pageSize")]
    [InlineData("?pageSize=5&pageSize=6", "pageSize")]
    public async Task Invalid_filters_are_400_on_the_named_parameter(string query, string key)
    {
        await ProblemAssert.ValidationAsync(await fx.ClientWithBearer(AuthRoles.Manager).GetAsync(List + query, Ct), key);
    }

    [Fact]
    public async Task Item_shape_has_all_contract_members()
    {
        var entity = NewEntity();
        var actor = await fx.CreateUserAsync([AuthRoles.Manager]);
        await AppendAsync(true, "Shape", entity, actor.Id);

        var page = await GetAsync(fx.ClientWithBearer(AuthRoles.Manager), $"?entityType=Shape&entityId={entity}");
        Assert.Equal(["items", "nextCursor"], page.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
        Assert.Equal(["actor", "changes", "entityId", "entityType", "eventType", "id", "occurredAt", "traceId"],
            page.GetProperty("items")[0].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.EndsWith("Z", page.GetProperty("items")[0].GetProperty("occurredAt").GetString());
    }
}

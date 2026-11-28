using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using YapiMarket.Application.Stock;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.IntegrationTests.Support;

/// <summary>One HTTP answer, read completely (status, bytes, the headers the stock tests compare) together with how long it took.</summary>
public sealed record Reply(
    HttpStatusCode Status, string Body, string? ETag, string? ContentType, string? RetryAfter, TimeSpan Elapsed, string? Location = null)
{
    /// <summary>The problem <c>code</c> member, or null for a success body.</summary>
    public string? Code => Status >= HttpStatusCode.BadRequest && Body.Length > 0 && JsonDocument.Parse(Body).RootElement.TryGetProperty("code", out var c)
        ? c.GetString()
        : null;

    /// <summary>"200" or "409 STALE_VERSION": compact text for set assertions.</summary>
    public string Summary => Code is null ? ((int)Status).ToString() : $"{(int)Status} {Code}";

    public static async Task<Reply> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct = default)
    {
        var watch = Stopwatch.StartNew();
        using var response = await client.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        watch.Stop();
        return new Reply(
            response.StatusCode, body, response.Headers.ETag?.Tag, response.Content.Headers.ContentType?.ToString(),
            response.Headers.TryGetValues("Retry-After", out var retry) ? string.Join(",", retry) : null, watch.Elapsed, response.Headers.Location?.OriginalString);
    }
}

/// <summary>Raw-SQL helpers shared by the S3-D scenarios (independent of the code under test).</summary>
public static class StockScenario
{
    public static string InList(IEnumerable<int> ids) => string.Join(", ", ids);

    public static Task<int> MovementCountAsync(ApiFixture fx, IEnumerable<int> variantIds) =>
        StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM StockMovements WHERE VariantId IN ({InList(variantIds)})");

    public static Task<int> IdempotencyCountAsync(ApiFixture fx, string key) =>
        StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM IdempotencyRecords WHERE IdempotencyKey = '{key}'");

    public static Task<decimal> OnHandSumAsync(ApiFixture fx, IEnumerable<int> variantIds) =>
        StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT COALESCE(SUM(OnHand), 0) FROM StockBalances WHERE VariantId IN ({InList(variantIds)})");

    public static async Task<string> StatusAsync(HttpClient client, long id) =>
        JsonDocument.Parse((await Reply.SendAsync(client, StockHttp.Request(HttpMethod.Get, StockHttp.Path(id)))).Body).RootElement.GetProperty("status").GetString()!;

    /// <summary>Reconciliation (movements net = OnHand), no variant missing one of its three balance rows (own SQL and the production query), no negative OnHand.</summary>
    public static async Task AssertIntegrityAsync(ApiFixture fx)
    {
        Assert.Empty(await StockDbChecks.ReconcileAsync(fx.Db.ConnectionString));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString,
            "SELECT COUNT(*) FROM ProductVariants v WHERE (SELECT COUNT(DISTINCT b.LocationId) FROM StockBalances b WHERE b.VariantId = v.VariantId AND b.LocationId IN (1, 2, 3)) <> 3"));
        await using (var db = fx.Db.CreateContext())
        {
            Assert.Equal(0, await StockIntegrityChecks.CountVariantsMissingBalanceRowsAsync(db));
        }

        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, "SELECT COUNT(*) FROM StockBalances WHERE OnHand < 0"));
    }

    public static string IdempotencyResource(Guid userId, string key) =>
        "idem:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{userId:N}\n{StockOperations.PostOpeningBalance}\n{key}")));
}

/// <summary>
/// Holds a REAL lock from a separate connection until disposed: the document row (UPDLOCK, like the handlers) or the transaction-scoped
/// idempotency applock of a (user, key). Nothing is faked; the request under test really waits for it.
/// </summary>
public sealed class HeldLock : IAsyncDisposable
{
    private readonly SqlConnection _connection;
    private readonly SqlTransaction _transaction;

    private HeldLock(SqlConnection connection, SqlTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    public static Task<HeldLock> DocumentRowAsync(ApiFixture fx, long documentId, CancellationToken ct) =>
        HoldAsync(fx, $"SELECT OpeningBalanceId FROM dbo.OpeningBalances WITH (UPDLOCK, ROWLOCK) WHERE OpeningBalanceId = {documentId}", ct);

    public static Task<HeldLock> BrandRowAsync(ApiFixture fx, int brandId, CancellationToken ct) =>
        HoldAsync(fx, $"SELECT Id FROM dbo.Brands WITH (UPDLOCK, ROWLOCK) WHERE Id = {brandId}", ct);

    public static Task<HeldLock> FamilyRowAsync(ApiFixture fx, int familyId, CancellationToken ct) =>
        HoldAsync(fx, $"SELECT Id FROM dbo.ProductFamilies WITH (UPDLOCK, ROWLOCK) WHERE Id = {familyId}", ct);

    public static Task<HeldLock> WarehouseBalanceAsync(ApiFixture fx, int variantId, CancellationToken ct) =>
        HoldAsync(fx, $"SELECT VariantId FROM dbo.StockBalances WITH (UPDLOCK, ROWLOCK) WHERE VariantId = {variantId} AND LocationId = 2", ct);

    public static Task<HeldLock> ReplenishmentRowAsync(ApiFixture fx, long requestId, CancellationToken ct) =>
        HoldAsync(fx, $"SELECT ReplenishmentRequestId FROM dbo.ReplenishmentRequests WITH (UPDLOCK, ROWLOCK) WHERE ReplenishmentRequestId = {requestId}", ct);

    public static Task<HeldLock> PurchaseOrderRowAsync(ApiFixture fx, long orderId, CancellationToken ct) =>
        HoldAsync(fx, $"SELECT PurchaseOrderId FROM dbo.PurchaseOrders WITH (UPDLOCK, ROWLOCK) WHERE PurchaseOrderId = {orderId}", ct);

    public static Task<HeldLock> VariantRowAsync(ApiFixture fx, int variantId, CancellationToken ct) =>
        HoldAsync(fx, $"SELECT VariantId FROM dbo.ProductVariants WITH (UPDLOCK, ROWLOCK) WHERE VariantId = {variantId}", ct);

    public static Task<HeldLock> ApplockAsync(ApiFixture fx, Guid userId, string key, CancellationToken ct) =>
        HoldAsync(fx,
            $"DECLARE @r int; EXEC @r = sp_getapplock @Resource = N'{StockScenario.IdempotencyResource(userId, key)}', @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 1000; SELECT @r;",
            ct, expectedScalar: 0);

    private static async Task<HeldLock> HoldAsync(ApiFixture fx, string sql, CancellationToken ct, int? expectedScalar = null)
    {
        var connection = new SqlConnection(fx.Db.ConnectionString);
        await connection.OpenAsync(ct);
        var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        var scalar = await command.ExecuteScalarAsync(ct);
        if (expectedScalar is { } expected)
        {
            Assert.Equal(expected, Convert.ToInt32(scalar));
        }
        else
        {
            Assert.NotNull(scalar);
        }

        return new HeldLock(connection, transaction);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _transaction.RollbackAsync();
        }
        finally
        {
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}

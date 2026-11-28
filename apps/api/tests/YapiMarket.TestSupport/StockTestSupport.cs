using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.TestSupport;

/// <summary>
/// The Infrastructure stock services wired on ONE DbContext (like the scoped container does). No test-framework types. Create one per
/// logical request/connection; contexts are not thread-safe.
/// </summary>
public sealed class StockTestServices
{
    public StockTestServices(YapiMarketDbContext db, TimeSpan? idempotencyWait = null)
    {
        Db = db;
        Ledger = new StockLedger(db);
        Repository = new OpeningBalanceRepository(db);
        Rules = new VariantQuantityRules(db);
        Idempotency = new IdempotencyStore(db, idempotencyWait);
        Reads = new StockReadQueries(db);
        Runner = new EfTransactionRunner(db);
    }

    public YapiMarketDbContext Db { get; }
    public StockLedger Ledger { get; }
    public OpeningBalanceRepository Repository { get; }
    public VariantQuantityRules Rules { get; }
    public IdempotencyStore Idempotency { get; }
    public StockReadQueries Reads { get; }
    public EfTransactionRunner Runner { get; }
}

/// <summary>Result of <see cref="StockTestData.PostOpeningAsync"/> (a stand-in for the S3 post handler; the order of steps is the recommended one).</summary>
public abstract record PostFlowResult
{
    private PostFlowResult() { }

    public sealed record NotFound : PostFlowResult;
    public sealed record Posted(EntityTag ETag) : PostFlowResult;
    public sealed record Replayed(StoredResponse Response) : PostFlowResult;
    public sealed record KeyReused : PostFlowResult;
    public sealed record Stale : PostFlowResult;
    public sealed record InvalidState(string Code) : PostFlowResult;
    public sealed record OpeningExists(int VariantId, StockLocationCode Location) : PostFlowResult;
    public sealed record LedgerFailed(LedgerPostResult Result) : PostFlowResult;
    public sealed record WaitTimedOut : PostFlowResult;
}

/// <summary>Seed helpers for stock tests. Rows are created through EF; no passwords or credentials.</summary>
public static class StockTestData
{
    private static int _sequence;

    /// <summary>
    /// Creates a unit (unique code), category, family and <paramref name="count"/> active variants plus their three zero balance rows.
    /// Returns the variant ids ascending.
    /// </summary>
    public static async Task<int[]> AddVariantsAsync(
        YapiMarketDbContext db, int count, bool fractionalUnit = false, bool active = true, CancellationToken ct = default)
    {
        var n = Interlocked.Increment(ref _sequence);
        var suffix = n.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6];
        var unit = new Unit("U" + suffix, "Birim " + suffix, fractionalUnit);
        var category = new Category("Kategori " + suffix);
        db.Units.Add(unit);
        db.Categories.Add(category);
        await db.SaveChangesAsync(ct);
        var family = new ProductFamily("Aile " + suffix, category.Id);
        db.ProductFamilies.Add(family);
        await db.SaveChangesAsync(ct);

        var variants = Enumerable.Range(0, count)
            .Select(i => new ProductVariant(family.Id, unit.Id, $"SKU-{suffix}-{i}", 10m + i, active))
            .ToArray();
        db.ProductVariants.AddRange(variants);
        await db.SaveChangesAsync(ct);
        var ids = variants.Select(v => v.Id).Order().ToArray();
        await StockBalanceRows.EnsureAsync(db, ids, ct);
        await db.SaveChangesAsync(ct);
        return ids;
    }

    /// <summary>Creates and stores a DRAFT (validated through the domain) and returns it with its ETag.</summary>
    public static async Task<(OpeningBalance Document, EntityTag ETag)> CreateDraftAsync(
        StockTestServices services, Guid userId, IReadOnlyList<(int VariantId, StockLocationCode Location, decimal Quantity)> lines,
        CancellationToken ct = default)
    {
        var inputs = lines.Select(l => new OpeningLineInput(l.VariantId, l.Location, Quantity.From(l.Quantity))).ToArray();
        var rules = await services.Rules.GetAllowsFractionalAsync(inputs.Select(i => i.VariantId).Distinct().ToArray(), ct);
        var created = OpeningBalance.CreateDraft(inputs, rules, userId, DateTimeOffset.UtcNow);
        if (!created.IsSuccess)
        {
            throw new InvalidOperationException("Test draft is invalid: " + created.Error.Code);
        }

        var etag = await services.Repository.AddAsync(created.Value, ct);
        return (created.Value, etag);
    }

    /// <summary>
    /// The post flow in the recommended order (document lock, idempotency begin, ETag, domain post, ledger, save, idempotency complete),
    /// run in one transaction through <see cref="EfTransactionRunner"/>. <paramref name="ifMatch"/> null skips the ETag check.
    /// <paramref name="afterLedger"/> runs after the ledger posted and before save/commit (failure injection).
    /// </summary>
    public static Task<PostFlowResult> PostOpeningAsync(
        StockTestServices services, Guid userId, long openingBalanceId, string idempotencyKey, EntityTag? ifMatch = null,
        Func<CancellationToken, Task>? afterLedger = null, CancellationToken ct = default)
    {
        var scope = new IdempotencyScope(userId, StockOperations.PostOpeningBalance, idempotencyKey);
        var hash = RequestHash.ForOpeningBalanceAction(StockOperations.PostOpeningBalance, openingBalanceId);
        return services.Runner.ExecuteAsync<PostFlowResult>(async token =>
        {
            try
            {
                var versioned = await services.Repository.GetForUpdateAsync(openingBalanceId, token);
                if (versioned is null)
                {
                    return TransactionOutcome<PostFlowResult>.RollbackWith(new PostFlowResult.NotFound());
                }

                switch (await services.Idempotency.BeginAsync(scope, hash, token))
                {
                    case IdempotencyBeginResult.Replay replay:
                        return TransactionOutcome<PostFlowResult>.RollbackWith(new PostFlowResult.Replayed(replay.Response));
                    case IdempotencyBeginResult.Busy:
                        return TransactionOutcome<PostFlowResult>.RollbackWith(new PostFlowResult.WaitTimedOut());
                    case IdempotencyBeginResult.KeyReused:
                        return TransactionOutcome<PostFlowResult>.RollbackWith(new PostFlowResult.KeyReused());
                }

                if (ifMatch is { } tag && !tag.Matches(versioned.ETag))
                {
                    return TransactionOutcome<PostFlowResult>.RollbackWith(new PostFlowResult.Stale());
                }

                var now = DateTimeOffset.UtcNow;
                var post = versioned.Document.Post(userId, now);
                if (!post.IsSuccess)
                {
                    return TransactionOutcome<PostFlowResult>.RollbackWith(new PostFlowResult.InvalidState(post.Error.Code));
                }

                var ledger = await services.Ledger.PostAsync(post.Value, token);
                switch (ledger)
                {
                    case LedgerPostResult.Posted:
                        break;
                    case LedgerPostResult.OpeningAlreadyExists exists:
                        return TransactionOutcome<PostFlowResult>.RollbackWith(new PostFlowResult.OpeningExists(exists.VariantId, exists.Location));
                    default:
                        return TransactionOutcome<PostFlowResult>.RollbackWith(new PostFlowResult.LedgerFailed(ledger));
                }

                if (afterLedger is not null)
                {
                    await afterLedger(token);
                }

                var etag = await services.Repository.SaveAsync(versioned.Document, token);
                await services.Idempotency.CompleteAsync(
                    scope, hash, new StoredResponse(200, "application/json", "{\"openingBalanceId\":" + openingBalanceId.ToString(CultureInfo.InvariantCulture) + "}", etag.ToHeaderValue()), now, token);
                return TransactionOutcome<PostFlowResult>.CommitWith(new PostFlowResult.Posted(etag));
            }
            catch (ServiceBusyException)
            {
                return TransactionOutcome<PostFlowResult>.RollbackWith(new PostFlowResult.WaitTimedOut());
            }
        }, ct);
    }
}

/// <summary>Raw-SQL checks on a throwaway database (independent of the code under test).</summary>
public static class StockDbChecks
{
    /// <summary>
    /// Invariant I5: for every variant x balance-holding location, sum(movements in) - sum(movements out) must equal OnHand. Returns one
    /// text line per mismatch (empty = reconciled). Virtual locations without a balance are not checked.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ReconcileAsync(string connectionString, CancellationToken ct = default)
    {
        const string sql = """
            WITH Flow AS (
                SELECT [VariantId], [ToLocationId] AS [LocationId], SUM([Quantity]) AS [Net] FROM [dbo].[StockMovements] GROUP BY [VariantId], [ToLocationId]
                UNION ALL
                SELECT [VariantId], [FromLocationId], -SUM([Quantity]) FROM [dbo].[StockMovements] GROUP BY [VariantId], [FromLocationId]
            ), Net AS (
                SELECT [VariantId], [LocationId], SUM([Net]) AS [Net] FROM Flow GROUP BY [VariantId], [LocationId]
            )
            SELECT COALESCE(b.[VariantId], n.[VariantId]), COALESCE(b.[LocationId], n.[LocationId]), COALESCE(b.[OnHand], 0), COALESCE(n.[Net], 0)
            FROM [dbo].[StockBalances] AS b
            FULL OUTER JOIN Net AS n ON n.[VariantId] = b.[VariantId] AND n.[LocationId] = b.[LocationId]
            JOIN [dbo].[StockLocations] AS l ON l.[LocationId] = COALESCE(b.[LocationId], n.[LocationId])
            WHERE l.[HasBalance] = 1 AND COALESCE(b.[OnHand], 0) <> COALESCE(n.[Net], 0);
            """;
        var problems = new List<string>();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            problems.Add(string.Create(CultureInfo.InvariantCulture,
                $"variant {reader.GetInt32(0)} location {reader.GetByte(1)}: OnHand {reader.GetDecimal(2)} but movements net {reader.GetDecimal(3)}"));
        }

        return problems;
    }

    public static async Task<T> ScalarAsync<T>(string connectionString, string sql, CancellationToken ct = default)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync(ct);
        return (T)Convert.ChangeType(value!, typeof(T), CultureInfo.InvariantCulture);
    }

    public static async Task ExecuteAsync(string connectionString, string sql, CancellationToken ct = default)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }
}

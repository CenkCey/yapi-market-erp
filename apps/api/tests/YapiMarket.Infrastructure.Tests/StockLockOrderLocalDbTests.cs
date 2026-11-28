using System.Diagnostics;
using Microsoft.Data.SqlClient;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// Pins the lock order of the ledger (ADR-042 C1) by observing the statements the REAL ledger sends to LocalDB: the WAREHOUSE balance
/// rows are locked (UPDLOCK) in ascending VariantId, whatever the order of the document's lines. A deadlock-free run alone would not
/// prove it (EF retries deadlock victims); this test fails as soon as the sort is removed.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class StockLockOrderLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Records the text and parameters of every command of one database via SqlClient's diagnostic listener.</summary>
    private sealed class SqlCapture : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _database;
        private readonly List<IDisposable> _subscriptions = [];
        private readonly List<(string Text, int[] Variants)> _commands = [];
        private readonly IDisposable _all;

        public SqlCapture(string database)
        {
            _database = database;
            _all = DiagnosticListener.AllListeners.Subscribe(this);
        }

        public IReadOnlyList<(string Text, int[] Variants)> Commands
        {
            get
            {
                lock (_commands) return _commands.ToArray();
            }
        }

        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "SqlClientDiagnosticListener")
            {
                lock (_subscriptions) _subscriptions.Add(listener.Subscribe(this));
            }
        }

        public void OnNext(KeyValuePair<string, object?> evt)
        {
            if (evt.Key != "Microsoft.Data.SqlClient.WriteCommandBefore" || evt.Value is null)
            {
                return;
            }

            if (evt.Value.GetType().GetProperty("Command")?.GetValue(evt.Value) is SqlCommand command && command.Connection?.Database == _database)
            {
                var variants = command.Parameters.Cast<SqlParameter>().Where(p => p.ParameterName.StartsWith("@v", StringComparison.Ordinal))
                    .OrderBy(p => int.Parse(p.ParameterName[2..], System.Globalization.CultureInfo.InvariantCulture))
                    .Select(p => (int)p.Value!).ToArray();
                lock (_commands) _commands.Add((command.CommandText, variants));
            }
        }

        public void OnError(Exception error) { }

        public void OnCompleted() { }

        public void Dispose()
        {
            _all.Dispose();
            lock (_subscriptions) _subscriptions.ForEach(s => s.Dispose());
        }
    }

    [Fact]
    public async Task The_ledger_locks_the_warehouse_rows_in_ascending_variant_order_whatever_the_line_order()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var userId = (await AuthTestData.AddUserAsync(ctx, ct: Ct)).Id;
        var variants = await StockTestData.AddVariantsAsync(ctx, 6, ct: Ct); // ascending ids
        var services = new StockTestServices(ctx);
        // lines deliberately in a scrambled, mostly descending order, both locations
        var scrambled = new[] { 4, 5, 1, 3, 0, 2 }.Select(i => variants[i]).ToArray();
        var lines = scrambled.Select(id => (id, StockLocationCode.Warehouse, 5m))
            .Concat(scrambled.Reverse().Select(id => (id, StockLocationCode.ShelfArea, 1m))).ToList();
        var (doc, _) = await StockTestData.CreateDraftAsync(services, userId, lines, Ct);

        using var capture = new SqlCapture(new SqlConnectionStringBuilder(db.ConnectionString).InitialCatalog);
        // The domain may already hand the movements over sorted; the ledger must not rely on that, so they are fed to it REVERSED.
        var result = await services.Runner.ExecuteAsync(async token =>
        {
            var versioned = (await services.Repository.GetForUpdateAsync(doc.Id, token))!;
            var post = versioned.Document.Post(userId, DateTimeOffset.UtcNow);
            Assert.True(post.IsSuccess);
            var ledger = await services.Ledger.PostAsync(post.Value.Reverse().ToArray(), token);
            await services.Repository.SaveAsync(versioned.Document, token);
            return TransactionOutcome<LedgerPostResult>.CommitWith(ledger);
        }, Ct);

        Assert.IsType<LedgerPostResult.Posted>(result);
        var lockStatements = capture.Commands.Where(c => c.Text.Contains("WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = @v", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(lockStatements); // the observer really sees the ledger's commands
        var lockedInOrder = lockStatements.SelectMany(c => c.Variants).ToArray();
        Assert.Equal(variants, lockedInOrder); // each exactly once, ascending
        Assert.Empty(await StockDbChecks.ReconcileAsync(db.ConnectionString, Ct));
    }
}

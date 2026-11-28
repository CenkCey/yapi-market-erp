using YapiMarket.Application.Stock;

namespace YapiMarket.UnitTests.Stock;

/// <summary>S3-A interface contracts with fakes. Handler-level check-order tests (428 before replay) belong to the S3-C handler.</summary>
public class RunnerAndResultContractTests
{
    private sealed class FakeRunner : ITransactionRunner
    {
        public bool Committed { get; private set; }
        public bool RolledBack { get; private set; }

        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default)
        {
            var outcome = await work(cancellationToken);
            Committed = outcome.Commit;
            RolledBack = !outcome.Commit;
            return outcome.Result;
        }
    }

    [Fact]
    public void Outcome_factories_set_the_commit_flag()
    {
        Assert.True(TransactionOutcome<int>.CommitWith(1).Commit);
        Assert.False(TransactionOutcome<int>.RollbackWith(1).Commit);
        Assert.Equal(7, TransactionOutcome<int>.RollbackWith(7).Result);
    }

    [Fact]
    public async Task Runner_returns_the_result_and_commit_or_rollback_follows_the_outcome()
    {
        var runner = new FakeRunner();
        Assert.Equal("busy", await runner.ExecuteAsync(_ => Task.FromResult(TransactionOutcome<string>.RollbackWith("busy")), TestContext.Current.CancellationToken));
        Assert.True(runner.RolledBack);
        Assert.Equal("ok", await runner.ExecuteAsync(_ => Task.FromResult(TransactionOutcome<string>.CommitWith("ok")), TestContext.Current.CancellationToken));
        Assert.True(runner.Committed);
    }

    [Fact]
    public void Idempotency_begin_results_are_exactly_proceed_replay_key_reused_busy()
    {
        // A new variant must be mapped by the S3-C handler (Busy -> 503 SERVICE_BUSY); this test forces that review.
        var names = typeof(IdempotencyBeginResult).GetNestedTypes().Select(t => t.Name).Order().ToArray();
        Assert.Equal(["Busy", "KeyReused", "Proceed", "Replay"], names);
    }

    [Fact]
    public void Ledger_results_are_exactly_posted_opening_exists_insufficient_invalid()
    {
        var names = typeof(LedgerPostResult).GetNestedTypes().Select(t => t.Name).Order().ToArray();
        Assert.Equal(["InsufficientStock", "Invalid", "OpeningAlreadyExists", "Posted"], names);
    }

    [Fact]
    public async Task Bulk_threshold_port_is_a_no_op_in_006a()
    {
        IStockThresholdEvaluator evaluator = new NoOpStockThresholdEvaluator();
        await evaluator.EvaluateAsync([1, 2, 3], new ThresholdTrigger(YapiMarket.Domain.Stock.ReplenishmentTriggerType.Sale, 1), TestContext.Current.CancellationToken); // must complete without effect or exception
    }
}

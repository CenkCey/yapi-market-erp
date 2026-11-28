using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;
using YapiMarket.Application.Stock;

namespace YapiMarket.IntegrationTests.Support;

/// <summary>A SqlException with a given number (SqlClient has no public constructor). Same technique as the Infrastructure tests.</summary>
public static class SqlErrorFactory
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    public static SqlException Create(int number)
    {
        var error = (SqlError)RuntimeHelpers.GetUninitializedObject(typeof(SqlError));
        Set(error, "number", number);
        Set(error, "message", "simulated error " + number);
        Set(error, "server", "test");
        Set(error, "procedure", "");

        var errors = (SqlErrorCollection)RuntimeHelpers.GetUninitializedObject(typeof(SqlErrorCollection));
        typeof(SqlErrorCollection).GetFields(All).First(f => f.FieldType == typeof(List<object>)).SetValue(errors, new List<object> { error });

        var create = typeof(SqlException).GetMethods(All)
            .Where(m => m.Name == "CreateException" && m.GetParameters().Length >= 2 && m.GetParameters()[0].ParameterType == typeof(SqlErrorCollection))
            .OrderBy(m => m.GetParameters().Length).First();
        var args = create.GetParameters().Select(p =>
            p.ParameterType == typeof(SqlErrorCollection) ? errors
            : p.ParameterType == typeof(string) ? "16.0"
            : p.ParameterType == typeof(Guid) ? Guid.Empty
            : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
        return (SqlException)create.Invoke(null, args)!;
    }

    private static void Set(object target, string name, object value)
    {
        var field = target.GetType().GetFields(All).FirstOrDefault(f => string.Equals(f.Name.TrimStart('_'), name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("SqlError field not found: " + name);
        field.SetValue(target, value);
    }
}

/// <summary>
/// Throws SQL error 1205 (deadlock victim) from the first <paramref name="failures"/> executions of any EF command whose text contains
/// <paramref name="fragment"/>. The exception goes through the production execution strategy (retry budget) and runner (503 mapping).
/// </summary>
public sealed class DeadlockInjector(string fragment, int failures) : DbCommandInterceptor
{
    private int _hits;

    /// <summary>Number of matching commands that reached the interceptor (= attempts that got that far).</summary>
    public int Hits => Volatile.Read(ref _hits);

    private void Maybe(DbCommand command)
    {
        if (command.CommandText.Contains(fragment, StringComparison.Ordinal) && Interlocked.Increment(ref _hits) <= failures)
        {
            throw SqlErrorFactory.Create(1205);
        }
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Maybe(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Maybe(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Maybe(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Maybe(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Maybe(command);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Maybe(command);
        return ValueTask.FromResult(result);
    }
}

/// <summary>Counts runner calls and delegate executions. More executions than calls means the strategy re-ran a delegate (deadlock victim or other transient fault).</summary>
public sealed class RunnerCounter
{
    private int _calls;
    private int _attempts;

    public int Calls => Volatile.Read(ref _calls);

    public int Attempts => Volatile.Read(ref _attempts);

    public void Call() => Interlocked.Increment(ref _calls);

    public void Attempt() => Interlocked.Increment(ref _attempts);
}

/// <summary>Decorates the real runner; changes nothing but counting.</summary>
public sealed class CountingRunner(ITransactionRunner inner, RunnerCounter counter) : ITransactionRunner
{
    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default)
    {
        counter.Call();
        return inner.ExecuteAsync(token =>
        {
            counter.Attempt();
            return work(token);
        }, cancellationToken);
    }
}

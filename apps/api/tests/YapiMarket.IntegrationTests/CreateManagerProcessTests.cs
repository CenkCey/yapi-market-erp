using System.Diagnostics;
using Microsoft.Data.SqlClient;
using YapiMarket.Api;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// The real built Api started as a process (<c>dotnet YapiMarket.Api.dll --create-manager ...</c>) with a throwaway connection string
/// that points to a database that does NOT exist. Every refusal must happen before any database is touched, so the database must still
/// not exist afterwards. stdin/stdout/stderr are redirected (as in any script or pipe), which is exactly what must be refused.
/// NOT covered (cannot be automated without a pseudo-terminal): the interactive hidden-input happy path through a real TTY.
/// </summary>
[Trait("Category", "LocalDb")]
public class CreateManagerProcessTests : IAsyncLifetime
{
    private const string SecretValue = "SecretValue-7f3a9c1e";
    private readonly string _dbName = "YapiMarket_Test_cli_" + Guid.NewGuid().ToString("N");

    private string Connection => $@"Server=(localdb)\MSSQLLocalDB;Database={_dbName};Trusted_Connection=True;TrustServerCertificate=True";

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        // Only needed if a refusal ever failed to be a refusal; the name carries the leftover-check prefix.
        SqlConnection.ClearAllPools();
        await using var conn = new SqlConnection(@"Server=(localdb)\MSSQLLocalDB;Database=master;Trusted_Connection=True;TrustServerCertificate=True");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"IF DB_ID(N'{_dbName}') IS NOT NULL BEGIN ALTER DATABASE [{_dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_dbName}]; END";
        await cmd.ExecuteNonQueryAsync();
    }

    internal static string ApiDllPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "global.json"))) continue;

            // AppContext.BaseDirectory = <tests>/YapiMarket.IntegrationTests/bin/<Configuration>/<tfm>/
            var tfm = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Name;
            var configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent!.Name;
            var path = Path.Combine(dir.FullName, "apps", "api", "src", "YapiMarket.Api", "bin", configuration, tfm, "YapiMarket.Api.dll");
            return File.Exists(path) ? path : throw new FileNotFoundException("Built Api not found: " + path);
        }

        throw new FileNotFoundException("global.json not found above " + AppContext.BaseDirectory);
    }

    private sealed record Outcome(int ExitCode, string Output);

    private async Task<Outcome> RunAsync(string environment, params string[] args)
    {
        var dll = ApiDllPath();
        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetTempPath(), // no appsettings/user-secrets next to the process: only what the test sets is visible
        };
        psi.ArgumentList.Add(dll);
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
        psi.Environment.Remove("DOTNET_ENVIRONMENT");
        psi.Environment["ConnectionStrings__YapiMarket"] = Connection;

        using var process = Process.Start(psi)!;
        process.StandardInput.Close(); // redirected and already at end of input
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await process.WaitForExitAsync(cts.Token);
        return new Outcome(process.ExitCode, await stdout + "\n" + await stderr);
    }

    private static async Task<bool> ExistsAsync(string name) => await CreateManagerCommandTests.DatabaseExistsAsync(name);

    private static readonly string[] ValidArgs = ["--create-manager", "--user-name", "proc.boss", "--display-name", "Process Boss"];

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("")]
    public async Task Outside_development_the_process_refuses_and_touches_no_database(string environment)
    {
        var outcome = await RunAsync(environment, ValidArgs);

        Assert.Equal(CreateManagerCommand.RefusedWrongEnvironment, outcome.ExitCode);
        Assert.Contains("only runs when the environment is 'Development'", outcome.Output);
        Assert.False(await ExistsAsync(_dbName));
    }

    [Fact]
    public async Task Development_with_redirected_stdin_refuses_so_passwords_cannot_be_piped_in()
    {
        var outcome = await RunAsync("Development", ValidArgs);

        Assert.Equal(CreateManagerCommand.RefusedRedirectedInput, outcome.ExitCode);
        Assert.Contains("interactive terminal", outcome.Output);
        Assert.False(await ExistsAsync(_dbName)); // not even connected
    }

    [Fact]
    public async Task A_password_option_is_rejected_and_its_value_is_never_printed()
    {
        foreach (var args in new[]
                 {
                     ValidArgs.Concat(["--password", SecretValue]).ToArray(),
                     ValidArgs.Concat([$"--password={SecretValue}"]).ToArray(),
                 })
        {
            var outcome = await RunAsync("Development", args);

            Assert.Equal(CreateManagerCommand.BadArguments, outcome.ExitCode);
            Assert.Contains("never accepted as arguments", outcome.Output);
            Assert.DoesNotContain(SecretValue, outcome.Output);
            Assert.False(await ExistsAsync(_dbName));
        }
    }

    [Fact]
    public async Task Missing_user_name_or_display_name_is_a_usage_error()
    {
        var noUser = await RunAsync("Development", "--create-manager", "--display-name", "X");
        var noDisplay = await RunAsync("Development", "--create-manager", "--user-name", "proc.boss");
        var nothing = await RunAsync("Development", "--create-manager");

        foreach (var outcome in new[] { noUser, noDisplay, nothing })
        {
            Assert.Equal(CreateManagerCommand.BadArguments, outcome.ExitCode);
            Assert.Contains("Usage:", outcome.Output);
        }

        Assert.False(await ExistsAsync(_dbName));
    }

    [Fact]
    public async Task Unknown_option_and_positional_values_are_rejected_without_echoing_them()
    {
        var outcome = await RunAsync("Development", [.. ValidArgs, SecretValue]);

        Assert.Equal(CreateManagerCommand.BadArguments, outcome.ExitCode);
        Assert.DoesNotContain(SecretValue, outcome.Output);
    }

    [Fact]
    public async Task Without_the_flag_the_normal_host_is_not_affected_by_the_command_and_seed_demo_still_refuses_outside_development()
    {
        // --create-manager is matched only as the FIRST argument; --seed-demo keeps its own contract.
        var outcome = await RunAsync("Production", "--seed-demo");
        Assert.Equal(DemoSeedCommand.RefusedWrongEnvironment, outcome.ExitCode);
        Assert.False(await ExistsAsync(_dbName));
    }
}

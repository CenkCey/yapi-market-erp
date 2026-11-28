using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using YapiMarket.Api;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// The --seed-demo command against a throwaway database name that does not exist yet (so it is truly empty), never YapiMarket_Dev.
/// The name keeps the YapiMarket_Test_ prefix so the leftover check covers it; the database is dropped in DisposeAsync.
/// </summary>
[Trait("Category", "LocalDb")]
public class DemoSeedCommandTests : IAsyncLifetime
{
    private const string Server = @"(localdb)\MSSQLLocalDB";
    private readonly string _name = "YapiMarket_Test_seed_" + Guid.NewGuid().ToString("N");

    private string Master => $"Server={Server};Database=master;Trusted_Connection=True;TrustServerCertificate=True";
    private string Conn => $"Server={Server};Database={_name};Trusted_Connection=True;TrustServerCertificate=True";

    private IConfiguration Config(bool withConnection = true) => new ConfigurationBuilder()
        .AddInMemoryCollection(withConnection
            ? new Dictionary<string, string?> { ["ConnectionStrings:YapiMarket"] = Conn }
            : new Dictionary<string, string?>())
        .Build();

    private async Task<bool> DatabaseExistsAsync()
    {
        await using var c = new SqlConnection(Master);
        await c.OpenAsync();
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM sys.databases WHERE name = @n", c);
        cmd.Parameters.AddWithValue("@n", _name);
        return (int)(await cmd.ExecuteScalarAsync())! == 1;
    }

    private async Task<int> VariantCountAsync()
    {
        await using var c = new SqlConnection(Conn);
        await c.OpenAsync();
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM ProductVariants", c);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await using var c = new SqlConnection(Master);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText =
            $"IF DB_ID(N'{_name}') IS NOT NULL BEGIN ALTER DATABASE [{_name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_name}]; END";
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Development_migrates_and_seeds_an_empty_database_then_is_idempotent()
    {
        Assert.False(await DatabaseExistsAsync());

        var first = new StringWriter();
        Assert.Equal(DemoSeedCommand.Ok, await DemoSeedCommand.RunAsync("Development", Config(), first));
        Assert.True(await DatabaseExistsAsync());
        Assert.Equal(8, await VariantCountAsync());
        Assert.Contains("Migrations applied", first.ToString());
        Assert.Contains("Demo catalog seeded", first.ToString());

        var second = new StringWriter();
        Assert.Equal(DemoSeedCommand.Ok, await DemoSeedCommand.RunAsync("Development", Config(), second));
        Assert.Equal(8, await VariantCountAsync());
        Assert.Contains("none pending", second.ToString());
        Assert.Contains("skipped", second.ToString());
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Testing")]
    [InlineData("")]
    public async Task Other_environments_refuse_and_touch_no_database(string environment)
    {
        var log = new StringWriter();
        Assert.Equal(DemoSeedCommand.RefusedWrongEnvironment, await DemoSeedCommand.RunAsync(environment, Config(), log));
        Assert.Contains("refused", log.ToString());
        Assert.False(await DatabaseExistsAsync());
    }

    [Fact]
    public async Task Missing_connection_string_fails_clearly()
    {
        var log = new StringWriter();
        Assert.Equal(DemoSeedCommand.MissingConnectionString, await DemoSeedCommand.RunAsync("Development", Config(withConnection: false), log));
        Assert.Contains("not configured", log.ToString());
    }
}

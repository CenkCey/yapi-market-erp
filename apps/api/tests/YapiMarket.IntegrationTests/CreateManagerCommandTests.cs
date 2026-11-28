using System.Net;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using YapiMarket.Api;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;

namespace YapiMarket.IntegrationTests;

/// <summary>Scripted terminal: hands out the queued passwords in order (null = user aborted) and records everything written.</summary>
internal sealed class FakeConsole(params string?[] passwords) : IInteractiveConsole
{
    private readonly Queue<string?> _passwords = new(passwords);

    public bool IsInputRedirected { get; init; }

    public bool IsOutputRedirected { get; init; }

    public int PromptCount { get; private set; }

    public List<string> Output { get; } = [];

    public string AllOutput => string.Join("\n", Output);

    public string? ReadHidden(string prompt)
    {
        PromptCount++;
        return _passwords.Count > 0 ? _passwords.Dequeue() : null;
    }

    public void WriteLine(string text) => Output.Add(text);

    public void WriteError(string text) => Output.Add(text);
}

// The command logic against throwaway migrated databases (ADR-016), with a scripted terminal. Not a test of the real TTY (see the process tests).
[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class CreateManagerCommandTests(ApiFixture fx)
{
    private static string NewPassword() => "Mgr-" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', 'x').Replace('/', 'y');

    private static IConfiguration Config(string connectionString) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ConnectionStrings:YapiMarket"] = connectionString,
        ["Auth:PasswordHashing:IterationCount"] = ApiFixture.TestIterationCount.ToString(),
    }).Build();

    private static string[] Args(string user = "first.manager", string display = "Ilk Yonetici") =>
        ["--create-manager", "--user-name", user, "--display-name", display];

    private static Task<int> RunAsync(
        LocalDbTestDatabase db, FakeConsole console, string[]? args = null, string environment = "Development", CapturingLoggerProvider? logs = null) =>
        CreateManagerCommand.RunAsync(
            args ?? Args(), environment, () => Config(db.ConnectionString), console, TimeProvider.System,
            logs is null ? null : s => s.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs)));

    private static async Task<int> UserCountAsync(LocalDbTestDatabase db)
    {
        await using var ctx = db.CreateContext();
        return await ctx.Users.CountAsync();
    }

    // ---------- success ----------

    [Fact]
    public async Task Success_creates_an_active_manager_who_can_log_in_and_nothing_secret_is_printed_or_logged()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync();
        var password = NewPassword();
        var console = new FakeConsole(password, password);
        var logs = new CapturingLoggerProvider();

        var code = await RunAsync(db, console, Args("Boss.One", "  Baş Yönetici  "), logs: logs);

        Assert.Equal(CreateManagerCommand.Created, code);
        Assert.Equal(2, console.PromptCount);
        await using var ctx = db.CreateContext();
        var user = await ctx.Users.AsNoTracking().SingleAsync();
        Assert.Equal("boss.one", user.UserName);
        Assert.Equal("Baş Yönetici", user.DisplayName);
        Assert.True(user.IsActive);
        Assert.Equal([AppRoles.ManagerId], await ctx.UserRoles.Where(r => r.UserId == user.Id).Select(r => r.RoleId).ToListAsync());
        Assert.Contains($"Manager created. User id: {user.Id}", console.AllOutput);

        // Neither the console output nor any log entry contains the password or its hash.
        foreach (var text in console.Output.Concat(logs.Entries))
        {
            Assert.DoesNotContain(password, text);
            Assert.DoesNotContain(user.PasswordHash!, text);
        }

        Assert.NotEmpty(logs.Entries);

        // The account works through the real HTTP endpoints (mobile and web channel), roles come out as Manager.
        await using var factory = new ApiFactory(fx, "Production") { ConnectionString = db.ConnectionString };
        var response = await ApiFixture.NewClient(factory).PostJsonAsync(AuthHttp.Tokens, new { userName = "boss.one", password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await ApiFixture.JsonAsync(response)).RootElement;
        Assert.Equal(["Manager"], body.GetProperty("user").GetProperty("roles").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(HttpStatusCode.OK, (await AuthHttp.BearerClient(factory, body.GetProperty("accessToken").GetString()!).GetAsync("/api/v1/units")).StatusCode);

        var web = ApiFixture.NewClient(factory);
        var xsrf = await ApiFixture.FetchXsrfAsync(web);
        Assert.Equal(HttpStatusCode.OK, (await web.PostJsonAsync(AuthHttp.Login, new { userName = "BOSS.ONE", password }, xsrf)).StatusCode);
    }

    [Fact]
    public async Task Environment_check_is_case_insensitive_development_proceeds_to_the_database_check()
    {
        await using var db = await LocalDbTestDatabase.CreateEmptyAsync(); // not migrated: proves we got past the environment check
        var console = new FakeConsole();
        Assert.Equal(CreateManagerCommand.DatabaseNotReady, await RunAsync(db, console, environment: "DEVELOPMENT"));
    }

    // ---------- password handling ----------

    [Fact]
    public async Task Mismatching_confirmation_creates_nothing()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync();
        var console = new FakeConsole(NewPassword(), NewPassword());

        Assert.Equal(CreateManagerCommand.PasswordMismatch, await RunAsync(db, console));
        Assert.Equal(2, console.PromptCount);
        Assert.Equal(0, await UserCountAsync(db));
    }

    [Theory]
    [InlineData("short", "TooShort")]
    [InlineData("Password1234!", "TooCommon")]
    [InlineData("qwertyuiop", "TooCommon")]
    [InlineData("xx-first.manager-yy", "ContainsUserName")]
    [InlineData("        ", "TooShort")]
    public async Task Policy_violations_are_reported_by_rule_name_before_the_confirmation_prompt(string password, string expectedReason)
    {
        await using var db = await LocalDbTestDatabase.CreateAsync();
        var console = new FakeConsole(password, password);

        var code = await RunAsync(db, console);

        Assert.Equal(CreateManagerCommand.PasswordPolicyRejected, code);
        Assert.Contains(expectedReason, console.AllOutput);
        Assert.Equal(1, console.PromptCount); // rejected before asking for the repeat
        if (password.Trim().Length > 0) Assert.DoesNotContain(password.Trim(), console.AllOutput.Replace(expectedReason, ""), StringComparison.Ordinal);
        Assert.Equal(0, await UserCountAsync(db));
    }

    [Fact]
    public async Task Too_long_password_is_rejected_by_name()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync();
        var console = new FakeConsole(new string('z', 129) + "Q9");

        Assert.Equal(CreateManagerCommand.PasswordPolicyRejected, await RunAsync(db, console));
        Assert.Contains("TooLong", console.AllOutput);
        Assert.Equal(0, await UserCountAsync(db));
    }

    [Fact]
    public async Task Abort_at_either_prompt_creates_nothing()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync();
        Assert.Equal(CreateManagerCommand.Aborted, await RunAsync(db, new FakeConsole((string?)null)));
        Assert.Equal(CreateManagerCommand.Aborted, await RunAsync(db, new FakeConsole(NewPassword(), null)));
        Assert.Equal(0, await UserCountAsync(db));
    }

    // ---------- names ----------

    [Theory]
    [InlineData("bad name")]
    [InlineData("ayşe")]
    [InlineData("a@b.c")]
    public async Task Invalid_user_name_is_refused_before_any_password_is_asked(string userName)
    {
        await using var db = await LocalDbTestDatabase.CreateAsync();
        var console = new FakeConsole(NewPassword(), NewPassword());

        Assert.Equal(CreateManagerCommand.InvalidUserName, await RunAsync(db, console, Args(userName)));
        Assert.Equal(0, console.PromptCount);
        Assert.Equal(0, await UserCountAsync(db));
    }

    [Fact]
    public async Task Invalid_display_names_are_refused_before_any_password_is_asked()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync();
        foreach (var display in new[] { "tab\there", new string('d', 101) })
        {
            var console = new FakeConsole(NewPassword(), NewPassword());
            Assert.Equal(CreateManagerCommand.InvalidDisplayName, await RunAsync(db, console, Args(display: display)));
            Assert.Equal(0, console.PromptCount);
        }

        Assert.Equal(0, await UserCountAsync(db));
    }

    // ---------- refusals that protect privilege ----------

    [Fact]
    public async Task Existing_user_name_is_refused_and_the_account_is_never_elevated()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync();
        Guid existing;
        await using (var ctx = db.CreateContext())
        {
            var user = await AuthTestData.AddUserAsync(ctx, "taken.name");
            existing = user.Id;
            await AuthTestData.AddUserRoleAsync(ctx, user.Id, AppRoles.ShelfId);
        }

        var password = NewPassword();
        var console = new FakeConsole(password, password);
        var code = await RunAsync(db, console, Args("TAKEN.name"));

        Assert.Equal(CreateManagerCommand.UserNameTaken, code);
        Assert.Contains("cannot be used", console.AllOutput);
        await using var verify = db.CreateContext();
        Assert.Equal(1, await verify.Users.CountAsync());
        Assert.Equal([AppRoles.ShelfId], await verify.UserRoles.Where(r => r.UserId == existing).Select(r => r.RoleId).ToListAsync());
        Assert.Null((await verify.Users.AsNoTracking().SingleAsync()).PasswordHash); // password untouched
        Assert.DoesNotContain(password, console.AllOutput);
    }

    [Fact]
    public async Task While_an_active_manager_exists_every_further_run_is_refused()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync();
        var first = NewPassword();
        Assert.Equal(CreateManagerCommand.Created, await RunAsync(db, new FakeConsole(first, first)));

        foreach (var user in new[] { "second.manager", "first.manager" })
        {
            var password = NewPassword();
            var console = new FakeConsole(password, password);
            Assert.Equal(CreateManagerCommand.ActiveManagerExists, await RunAsync(db, console, Args(user)));
            Assert.Contains("active Manager already exists", console.AllOutput);
            Assert.DoesNotContain(password, console.AllOutput);
        }

        await using var ctx = db.CreateContext();
        Assert.Equal(1, await ctx.Users.CountAsync());
        Assert.Equal(1, await ctx.UserRoles.CountAsync(r => r.RoleId == AppRoles.ManagerId));
    }

    [Fact]
    public async Task Two_simultaneous_runs_create_exactly_one_manager()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
        {
            var password = NewPassword();
            return await RunAsync(db, new FakeConsole(password, password), Args("racer." + i));
        }));

        Assert.Equal(1, results.Count(r => r == CreateManagerCommand.Created));
        Assert.All(results.Where(r => r != CreateManagerCommand.Created), r => Assert.Equal(CreateManagerCommand.ActiveManagerExists, r));
        await using var ctx = db.CreateContext();
        Assert.Equal(1, await ctx.UserRoles.CountAsync(r => r.RoleId == AppRoles.ManagerId));
    }

    // ---------- database state ----------

    [Fact]
    public async Task Unmigrated_database_is_reported_and_nothing_is_created_or_migrated()
    {
        await using var db = await LocalDbTestDatabase.CreateEmptyAsync();
        var console = new FakeConsole(NewPassword(), NewPassword());

        var code = await RunAsync(db, console);

        Assert.Equal(CreateManagerCommand.DatabaseNotReady, code);
        Assert.Contains("not migrated", console.AllOutput);
        Assert.Equal(0, console.PromptCount);
        await using var conn = new SqlConnection(db.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM sys.tables", conn);
        Assert.Equal(0, (int)(await cmd.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Nonexistent_database_is_reported_and_not_created()
    {
        var name = "YapiMarket_Test_cmd_" + Guid.NewGuid().ToString("N");
        var connection = $@"Server=(localdb)\MSSQLLocalDB;Database={name};Trusted_Connection=True;TrustServerCertificate=True";
        var console = new FakeConsole(NewPassword(), NewPassword());

        var code = await CreateManagerCommand.RunAsync(Args(), "Development", () => Config(connection), console, TimeProvider.System);

        Assert.Equal(CreateManagerCommand.DatabaseNotReady, code);
        Assert.False(await DatabaseExistsAsync(name));
    }

    internal static async Task<bool> DatabaseExistsAsync(string name)
    {
        await using var conn = new SqlConnection(@"Server=(localdb)\MSSQLLocalDB;Database=master;Trusted_Connection=True;TrustServerCertificate=True");
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT COUNT(*) FROM sys.databases WHERE name = @n", conn);
        cmd.Parameters.AddWithValue("@n", name);
        return (int)(await cmd.ExecuteScalarAsync())! == 1;
    }

    // ---------- refusals before configuration / database ----------

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("")]
    [InlineData("Developments")]
    public async Task Outside_development_the_command_refuses_before_reading_configuration(string environment)
    {
        var console = new FakeConsole(NewPassword(), NewPassword());
        var configRead = false;

        var code = await CreateManagerCommand.RunAsync(Args(), environment, () => { configRead = true; return Config("irrelevant"); }, console, TimeProvider.System);

        Assert.Equal(CreateManagerCommand.RefusedWrongEnvironment, code);
        Assert.False(configRead);
        Assert.Equal(0, console.PromptCount);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Redirected_input_or_output_refuses_before_reading_configuration(bool inputRedirected, bool outputRedirected)
    {
        var console = new FakeConsole(NewPassword(), NewPassword()) { IsInputRedirected = inputRedirected, IsOutputRedirected = outputRedirected };
        var configRead = false;

        var code = await CreateManagerCommand.RunAsync(Args(), "Development", () => { configRead = true; return Config("irrelevant"); }, console, TimeProvider.System);

        Assert.Equal(CreateManagerCommand.RefusedRedirectedInput, code);
        Assert.False(configRead);
        Assert.Equal(0, console.PromptCount);
    }

    public static TheoryData<string[]> BadArguments => new()
    {
        { ["--create-manager"] },
        { ["--create-manager", "--display-name", "X"] },
        { ["--create-manager", "--user-name", "boss"] },
        { ["--create-manager", "--user-name"] },
        { ["--create-manager", "--user-name", "boss", "--display-name", "X", "--password", "SecretValue123"] },
        { ["--create-manager", "--user-name", "boss", "--display-name", "X", "--password=SecretValue123"] },
        { ["--create-manager", "--user-name", "boss", "--display-name", "X", "--Password", "SecretValue123"] },
        { ["--create-manager", "--user-name", "boss", "--display-name", "X", "--pwd", "SecretValue123"] },
        { ["--create-manager", "--user-name", "boss", "--display-name", "X", "--foo", "bar"] },
        { ["--create-manager", "--user-name", "boss", "--user-name", "other", "--display-name", "X"] },
        { ["--create-manager", "--user-name", "boss", "--display-name", "X", "SecretValue123"] },
        { ["--create-manager", "--user-name=", "--display-name", "X"] },
    };

    [Theory]
    [MemberData(nameof(BadArguments))]
    public async Task Bad_or_missing_arguments_are_a_usage_error_that_never_echoes_values(string[] args)
    {
        var console = new FakeConsole(NewPassword(), NewPassword());
        var configRead = false;

        var code = await CreateManagerCommand.RunAsync(args, "Development", () => { configRead = true; return Config("irrelevant"); }, console, TimeProvider.System);

        Assert.Equal(CreateManagerCommand.BadArguments, code);
        Assert.False(configRead);
        Assert.Equal(0, console.PromptCount);
        Assert.Contains("Usage:", console.AllOutput);
        Assert.DoesNotContain("SecretValue123", console.AllOutput);
    }

    [Fact]
    public void Usage_text_documents_the_hidden_prompt_and_has_no_password_option()
    {
        Assert.Contains("hidden", CreateManagerCommand.Usage);
        Assert.DoesNotContain("--password <", CreateManagerCommand.Usage);
    }
}

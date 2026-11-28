using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Platform.Api;
using YapiMarket.Platform.Infrastructure;
using YapiMarket.TestSupport;

namespace YapiMarket.Platform.Tests;

/// <summary>ADR-057 P3 S1: the Development-only <c>--create-platform-admin</c> command.</summary>
[Trait("Category", "LocalDb")]
public sealed class CreatePlatformAdminCommandTests
{
    private const string Strong = "Very-Strong-Pw-2026!";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeConsole(params string?[] inputs) : IInteractiveConsole
    {
        private readonly Queue<string?> _inputs = new(inputs);
        public bool Redirected { get; init; }
        public List<string> Prompts { get; } = [];
        public List<string> Out { get; } = [];
        public List<string> Err { get; } = [];

        public bool IsInputRedirected => Redirected;
        public bool IsOutputRedirected => Redirected;

        public string? ReadHidden(string prompt)
        {
            Prompts.Add(prompt);
            return _inputs.Count > 0 ? _inputs.Dequeue() : null;
        }

        public void WriteLine(string text) => Out.Add(text);

        public void WriteError(string text) => Err.Add(text);

        public string All => string.Join("\n", Prompts.Concat(Out).Concat(Err));
    }

    private static string[] Args(string user = "agent.one", string display = "Destek Ajanı") =>
        [CreatePlatformAdminCommand.Argument, "--user-name", user, "--display-name", display];

    private static Func<IConfiguration> Config(string? cs) => () =>
        new ConfigurationBuilder().AddInMemoryCollection(cs is null ? [] : new Dictionary<string, string?> { ["ConnectionStrings:YapiMarketPlatform"] = cs }).Build();

    private static Func<IConfiguration> NoConfig => () => throw new InvalidOperationException("configuration must not be read");

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("")]
    public async Task It_refuses_outside_Development_before_reading_configuration_or_asking_for_a_password(string environment)
    {
        var console = new FakeConsole(Strong, Strong);
        Assert.Equal(CreatePlatformAdminCommand.RefusedWrongEnvironment, await CreatePlatformAdminCommand.RunAsync(Args(), environment, NoConfig, console, TimeProvider.System, Ct));
        Assert.Empty(console.Prompts);
    }

    [Theory]
    [InlineData("--create-platform-admin")]
    [InlineData("--create-platform-admin", "--user-name", "a")]
    [InlineData("--create-platform-admin", "--user-name", "a", "--display-name", "b", "--password", "x")]
    [InlineData("--create-platform-admin", "--user-name", "a", "--display-name", "b", "--pwd=x")]
    [InlineData("--create-platform-admin", "--user-name", "a", "--display-name", "b", "--bogus", "x")]
    [InlineData("--create-platform-admin", "--user-name", "a", "--user-name", "b", "--display-name", "b")]
    public async Task Bad_arguments_and_password_options_are_refused_without_any_prompt(params string[] args)
    {
        var console = new FakeConsole(Strong, Strong);
        Assert.Equal(CreatePlatformAdminCommand.BadArguments, await CreatePlatformAdminCommand.RunAsync(args, "Development", NoConfig, console, TimeProvider.System, Ct));
        Assert.Empty(console.Prompts);
    }

    [Fact]
    public async Task A_redirected_terminal_is_refused_and_no_password_is_ever_read()
    {
        var console = new FakeConsole(Strong, Strong) { Redirected = true };
        Assert.Equal(CreatePlatformAdminCommand.RefusedRedirectedInput, await CreatePlatformAdminCommand.RunAsync(Args(), "Development", NoConfig, console, TimeProvider.System, Ct));
        Assert.Empty(console.Prompts);
    }

    [Fact]
    public async Task A_missing_connection_string_or_unreachable_database_is_reported_without_a_password_prompt()
    {
        var none = new FakeConsole(Strong, Strong);
        Assert.Equal(CreatePlatformAdminCommand.DatabaseNotReady, await CreatePlatformAdminCommand.RunAsync(Args(), "Development", Config(null), none, TimeProvider.System, Ct));
        Assert.Empty(none.Prompts);

        var unreachable = new FakeConsole(Strong, Strong);
        var cs = "Server=(localdb)\\MSSQLLocalDB;Database=YapiMarket_Test_does_not_exist;Trusted_Connection=True;TrustServerCertificate=True;Connect Timeout=3";
        Assert.Equal(CreatePlatformAdminCommand.DatabaseNotReady, await CreatePlatformAdminCommand.RunAsync(Args(), "Development", Config(cs), unreachable, TimeProvider.System, Ct));
        Assert.Empty(unreachable.Prompts);
        Assert.DoesNotContain("Trusted_Connection", unreachable.All);
    }

    [Fact]
    public async Task The_weak_admin_admin_password_is_rejected_with_three_reasons_and_nothing_is_created()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var console = new FakeConsole("admin", "admin");
        var code = await CreatePlatformAdminCommand.RunAsync(Args("admin", "Yönetici"), "Development", Config(db.ConnectionString), console, TimeProvider.System, Ct);

        Assert.Equal(CreatePlatformAdminCommand.PasswordPolicyRejected, code);
        Assert.Contains("TooShort, TooCommon, ContainsUserName", string.Join("\n", console.Err));
        Assert.Single(console.Prompts); // rejected before the confirmation prompt
        Assert.DoesNotContain(console.All.Split('\n'), line => line.Trim() == "admin"); // the typed password is never echoed back
        await using var check = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(db.ConnectionString).Options);
        Assert.Equal(0, await check.PlatformUsers.CountAsync(Ct));
    }

    [Fact]
    public async Task A_weak_password_that_differs_from_the_user_name_is_never_echoed_anywhere_in_the_output()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var console = new FakeConsole("Qx7-w", "Qx7-w");
        Assert.Equal(CreatePlatformAdminCommand.PasswordPolicyRejected, await CreatePlatformAdminCommand.RunAsync(Args(), "Development", Config(db.ConnectionString), console, TimeProvider.System, Ct));
        Assert.Contains("TooShort", console.All);
        Assert.DoesNotContain("Qx7-w", console.All);
    }

    [Fact]
    public void The_hash_format_and_cost_equal_the_company_hasher_so_both_hosts_verify_each_other()
    {
        Assert.Equal(YapiMarket.Infrastructure.Identity.PasswordHashing.DefaultIterationCount, PlatformPasswordHashing.DefaultIterationCount); // the platform cannot reference the company assembly: equality is pinned here
        var company = YapiMarket.Infrastructure.Identity.PasswordHashing.CreateHasher(PlatformPasswordHashing.DefaultIterationCount);
        var platform = PlatformPasswordHashing.CreateHasher();
        var hash = platform.HashPassword(new PlatformUser(), Strong);
        Assert.Equal(210_000, Iterations(hash));
        Assert.Equal(Iterations(company.HashPassword(new YapiMarket.Infrastructure.Identity.AppUser(), Strong)), Iterations(hash));
        Assert.Equal(PasswordVerificationResult.Success, company.VerifyHashedPassword(new YapiMarket.Infrastructure.Identity.AppUser(), hash, Strong));
    }

    /// <summary>Identity V3 header: marker 0x01, prf (4 bytes), iteration count (4 bytes big-endian), salt length (4 bytes).</summary>
    private static int Iterations(string hash)
    {
        var bytes = Convert.FromBase64String(hash);
        Assert.Equal(1, bytes[0]);
        return (bytes[5] << 24) | (bytes[6] << 16) | (bytes[7] << 8) | bytes[8];
    }

    [Fact]
    public async Task A_mismatching_confirmation_and_an_abort_create_nothing()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var mismatch = new FakeConsole(Strong, Strong + "x");
        Assert.Equal(CreatePlatformAdminCommand.PasswordMismatch, await CreatePlatformAdminCommand.RunAsync(Args(), "Development", Config(db.ConnectionString), mismatch, TimeProvider.System, Ct));
        Assert.DoesNotContain(Strong, mismatch.All);

        var abort = new FakeConsole((string?)null);
        Assert.Equal(CreatePlatformAdminCommand.Aborted, await CreatePlatformAdminCommand.RunAsync(Args(), "Development", Config(db.ConnectionString), abort, TimeProvider.System, Ct));
        var abortSecond = new FakeConsole(Strong, null);
        Assert.Equal(CreatePlatformAdminCommand.Aborted, await CreatePlatformAdminCommand.RunAsync(Args(), "Development", Config(db.ConnectionString), abortSecond, TimeProvider.System, Ct));

        await using var check = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(db.ConnectionString).Options);
        Assert.Equal(0, await check.PlatformUsers.CountAsync(Ct));
    }

    [Theory]
    [InlineData("bad name", "Destek")]
    [InlineData("agent.one", "bad\u0007name")]
    public async Task Invalid_names_are_refused_before_the_database_or_a_password(string user, string display)
    {
        var console = new FakeConsole(Strong, Strong);
        var code = await CreatePlatformAdminCommand.RunAsync(Args(user, display), "Development", NoConfig, console, TimeProvider.System, Ct);
        Assert.Contains(code, new[] { CreatePlatformAdminCommand.InvalidUserName, CreatePlatformAdminCommand.InvalidDisplayName });
        Assert.Empty(console.Prompts);
    }

    [Fact]
    public async Task A_strong_password_creates_a_SupportAgent_with_MustChangePassword_a_verifiable_hash_and_a_second_run_with_the_same_name_is_refused()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var now = new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);
        var console = new FakeConsole(Strong, Strong);
        var code = await CreatePlatformAdminCommand.RunAsync(Args("Agent.One"), "development", Config(db.ConnectionString), console, new FixedTime(now), Ct);
        Assert.Equal(CreatePlatformAdminCommand.Created, code);
        Assert.Equal(["Password: ", "Repeat password: "], console.Prompts);

        await using var check = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(db.ConnectionString).Options);
        var user = await check.PlatformUsers.AsNoTracking().SingleAsync(Ct);
        Assert.Equal("agent.one", user.UserName);
        Assert.Equal("AGENT.ONE", user.NormalizedUserName);
        Assert.Equal("Destek Ajanı", user.DisplayName);
        Assert.Equal("SupportAgent", user.Role);
        Assert.True(user.MustChangePassword);
        Assert.True(user.IsActive);
        Assert.Equal(0, user.AccessFailedCount);
        Assert.Null(user.LockoutEnd);
        Assert.Equal(now, user.CreatedAt);
        Assert.False(string.IsNullOrWhiteSpace(user.SecurityStamp));
        Assert.Equal(PasswordVerificationResult.Success, PlatformPasswordHashing.CreateHasher().VerifyHashedPassword(user, user.PasswordHash, Strong));
        Assert.Equal(PasswordVerificationResult.Failed, PlatformPasswordHashing.CreateHasher().VerifyHashedPassword(user, user.PasswordHash, Strong + "x"));
        Assert.StartsWith("AQAAAAIAA", user.PasswordHash); // Identity V3
        Assert.Equal(210_000, Iterations(user.PasswordHash));

        Assert.DoesNotContain(Strong, console.All);
        Assert.DoesNotContain(user.PasswordHash, console.All);
        Assert.Contains(user.Id.ToString(), console.All);

        var again = new FakeConsole(Strong, Strong);
        Assert.Equal(CreatePlatformAdminCommand.UserNameTaken, await CreatePlatformAdminCommand.RunAsync(Args("AGENT.ONE"), "Development", Config(db.ConnectionString), again, TimeProvider.System, Ct));
        Assert.DoesNotContain(Strong, again.All);
        Assert.Equal(1, await check.PlatformUsers.CountAsync(Ct));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

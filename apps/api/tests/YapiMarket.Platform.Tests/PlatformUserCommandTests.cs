using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using YapiMarket.Platform.Api;
using YapiMarket.Platform.Infrastructure;
using YapiMarket.TestSupport;

namespace YapiMarket.Platform.Tests;

/// <summary>ADR-057 P3 S3: <c>--disable-platform-user</c> and <c>--reset-platform-password</c> (Development only, interactive, hidden password twice).</summary>
[Trait("Category", "LocalDb")]
public sealed class PlatformUserCommandTests
{
    private const string Strong = "Very-Strong-Pw-2026!";
    private const string NewStrong = "Another-Strong-Pw-9!";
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

    private static Func<IConfiguration> Config(string cs) => () =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:YapiMarketPlatform"] = cs }).Build();

    private static Func<IConfiguration> NoConfig => () => throw new InvalidOperationException("configuration must not be read");

    private static string[] Args(string command, string user = "agent.one") => [command, "--user-name", user];

    private static PlatformDbContext Open(LocalDbTestDatabase db) => new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(db.ConnectionString).Options);

    private static async Task<PlatformUser> CreateAsync(LocalDbTestDatabase db, string name = "agent.one", bool withSessions = true)
    {
        await using var ctx = Open(db);
        Assert.IsType<PlatformAdminResult.Created>(await PlatformAdminProvisioner.CreateAsync(ctx, name, "Destek Ajanı", Strong, DateTimeOffset.UtcNow, 100_000, Ct));
        var user = await ctx.PlatformUsers.AsNoTracking().SingleAsync(u => u.UserName == name, Ct);
        await ctx.PlatformUsers.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.MustChangePassword, false).SetProperty(x => x.AccessFailedCount, 3), Ct);
        if (withSessions)
        {
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < 2; i++)
            {
                ctx.Sessions.Add(new PlatformSession { Id = Guid.NewGuid(), PlatformUserId = user.Id, CreatedAt = now, LastSeenAt = now, IdleExpiresAt = now.AddHours(8), AbsoluteExpiresAt = now.AddHours(12), UserSecurityStamp = user.SecurityStamp });
            }

            await ctx.SaveChangesAsync(Ct);
        }

        return user;
    }

    [Theory]
    [InlineData(PlatformUserCommands.DisableArgument)]
    [InlineData(PlatformUserCommands.ResetArgument)]
    public async Task Both_commands_refuse_outside_Development_before_reading_configuration_or_asking_for_a_password(string command)
    {
        foreach (var environment in new[] { "Production", "Staging", "" })
        {
            var console = new FakeConsole(Strong, Strong);
            var code = command == PlatformUserCommands.DisableArgument
                ? await PlatformUserCommands.DisableAsync(Args(command), environment, NoConfig, console, TimeProvider.System, Ct)
                : await PlatformUserCommands.ResetPasswordAsync(Args(command), environment, NoConfig, console, TimeProvider.System, Ct);
            Assert.Equal(CreatePlatformAdminCommand.RefusedWrongEnvironment, code);
            Assert.Empty(console.Prompts);
        }
    }

    [Theory]
    [InlineData(PlatformUserCommands.ResetArgument, new[] { "--user-name", "a", "--password", "x" })]
    [InlineData(PlatformUserCommands.ResetArgument, new[] { "--user-name", "a", "--pwd=x" })]
    [InlineData(PlatformUserCommands.ResetArgument, new[] { "--user-name", "a", "--display-name", "b" })]
    [InlineData(PlatformUserCommands.ResetArgument, new string[0])]
    [InlineData(PlatformUserCommands.DisableArgument, new[] { "--user-name", "a", "--user-name", "b" })]
    [InlineData(PlatformUserCommands.DisableArgument, new[] { "a" })]
    public async Task Bad_arguments_and_password_options_are_refused_without_any_prompt(string command, string[] rest)
    {
        var console = new FakeConsole(Strong, Strong);
        string[] args = [command, .. rest];
        var code = command == PlatformUserCommands.DisableArgument
            ? await PlatformUserCommands.DisableAsync(args, "Development", NoConfig, console, TimeProvider.System, Ct)
            : await PlatformUserCommands.ResetPasswordAsync(args, "Development", NoConfig, console, TimeProvider.System, Ct);
        Assert.Equal(CreatePlatformAdminCommand.BadArguments, code);
        Assert.Empty(console.Prompts);
    }

    [Fact]
    public async Task A_redirected_terminal_is_refused_and_no_password_is_read()
    {
        var console = new FakeConsole(NewStrong, NewStrong) { Redirected = true };
        Assert.Equal(CreatePlatformAdminCommand.RefusedRedirectedInput, await PlatformUserCommands.ResetPasswordAsync(Args(PlatformUserCommands.ResetArgument), "Development", NoConfig, console, TimeProvider.System, Ct));
        Assert.Empty(console.Prompts);
        Assert.Equal(CreatePlatformAdminCommand.RefusedRedirectedInput, await PlatformUserCommands.DisableAsync(Args(PlatformUserCommands.DisableArgument), "Development", NoConfig, new FakeConsole { Redirected = true }, TimeProvider.System, Ct));
    }

    [Fact]
    public void The_entry_point_finds_each_command_anywhere_in_the_arguments_and_puts_it_first()
    {
        Assert.Equal([PlatformUserCommands.DisableArgument, "--user-name", "a"], PlatformEntry.NormalizeCliArguments(["--user-name", "a", PlatformUserCommands.DisableArgument])!);
        Assert.Equal([PlatformUserCommands.ResetArgument, "--user-name", "a"], PlatformEntry.NormalizeCliArguments(["--user-name", "a", PlatformUserCommands.ResetArgument])!);
        Assert.Equal([CreatePlatformAdminCommand.Argument, "--x"], PlatformEntry.NormalizeCliArguments(["--x", CreatePlatformAdminCommand.Argument])!);
        Assert.Null(PlatformEntry.NormalizeCliArguments(["--urls", "https://localhost:5101"])!);
    }

    [Fact]
    public async Task Disable_marks_the_user_inactive_rotates_the_stamp_revokes_every_session_and_a_second_run_changes_nothing()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var before = await CreateAsync(db);
        var other = await CreateAsync(db, "agent.two");

        var console = new FakeConsole();
        Assert.Equal(CreatePlatformAdminCommand.Created, await PlatformUserCommands.DisableAsync(Args(PlatformUserCommands.DisableArgument, "Agent.One"), "Development", Config(db.ConnectionString), console, TimeProvider.System, Ct));
        Assert.Empty(console.Prompts); // nothing to type

        await using var check = Open(db);
        var after = await check.PlatformUsers.AsNoTracking().SingleAsync(u => u.Id == before.Id, Ct);
        Assert.False(after.IsActive);
        Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
        Assert.Equal(before.PasswordHash, after.PasswordHash);
        var sessions = await check.Sessions.AsNoTracking().Where(s => s.PlatformUserId == before.Id).ToListAsync(Ct);
        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, s => { Assert.NotNull(s.RevokedAt); Assert.Equal("Disabled", s.RevokedReason); });

        // the other agent is untouched
        Assert.True((await check.PlatformUsers.AsNoTracking().SingleAsync(u => u.Id == other.Id, Ct)).IsActive);
        Assert.All(await check.Sessions.AsNoTracking().Where(s => s.PlatformUserId == other.Id).ToListAsync(Ct), s => Assert.Null(s.RevokedAt));

        var again = new FakeConsole();
        Assert.Equal(PlatformUserCommands.AlreadyDisabled, await PlatformUserCommands.DisableAsync(Args(PlatformUserCommands.DisableArgument), "Development", Config(db.ConnectionString), again, TimeProvider.System, Ct));
        Assert.Equal(after.SecurityStamp, (await check.PlatformUsers.AsNoTracking().SingleAsync(u => u.Id == before.Id, Ct)).SecurityStamp);

        Assert.Equal(PlatformUserCommands.UserNotFound, await PlatformUserCommands.DisableAsync(Args(PlatformUserCommands.DisableArgument, "nobody"), "Development", Config(db.ConnectionString), new FakeConsole(), TimeProvider.System, Ct));
    }

    [Fact]
    public async Task Reset_sets_a_new_hashed_password_stamp_MustChangePassword_clears_lockout_revokes_sessions_and_never_echoes_the_password()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var before = await CreateAsync(db);
        await using (var ctx = Open(db))
        {
            await ctx.PlatformUsers.Where(u => u.Id == before.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.LockoutEnd, DateTimeOffset.UtcNow.AddMinutes(10)), Ct);
        }

        var console = new FakeConsole(NewStrong, NewStrong);
        Assert.Equal(CreatePlatformAdminCommand.Created, await PlatformUserCommands.ResetPasswordAsync(Args(PlatformUserCommands.ResetArgument), "Development", Config(db.ConnectionString), console, TimeProvider.System, Ct));
        Assert.Equal(["New password: ", "Repeat password: "], console.Prompts);

        await using var check = Open(db);
        var after = await check.PlatformUsers.AsNoTracking().SingleAsync(u => u.Id == before.Id, Ct);
        Assert.True(after.MustChangePassword);
        Assert.True(after.IsActive);
        Assert.Equal(0, after.AccessFailedCount);
        Assert.Null(after.LockoutEnd);
        Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
        var hasher = PlatformPasswordHashing.CreateHasher();
        Assert.Equal(PasswordVerificationResult.Success, hasher.VerifyHashedPassword(after, after.PasswordHash, NewStrong));
        Assert.Equal(PasswordVerificationResult.Failed, hasher.VerifyHashedPassword(after, after.PasswordHash, Strong));
        Assert.All(await check.Sessions.AsNoTracking().Where(s => s.PlatformUserId == before.Id).ToListAsync(Ct), s => { Assert.NotNull(s.RevokedAt); Assert.Equal("PasswordReset", s.RevokedReason); });
        Assert.DoesNotContain(NewStrong, console.All);
        Assert.DoesNotContain(after.PasswordHash, console.All);
    }

    [Fact]
    public async Task Reset_works_for_a_disabled_user_and_keeps_it_disabled()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var before = await CreateAsync(db);
        var cs = Config(db.ConnectionString);
        Assert.Equal(CreatePlatformAdminCommand.Created, await PlatformUserCommands.DisableAsync(Args(PlatformUserCommands.DisableArgument), "Development", cs, new FakeConsole(), TimeProvider.System, Ct));
        Assert.Equal(CreatePlatformAdminCommand.Created, await PlatformUserCommands.ResetPasswordAsync(Args(PlatformUserCommands.ResetArgument), "Development", cs, new FakeConsole(NewStrong, NewStrong), TimeProvider.System, Ct));
        await using var check = Open(db);
        var after = await check.PlatformUsers.AsNoTracking().SingleAsync(u => u.Id == before.Id, Ct);
        Assert.False(after.IsActive); // a reset never re-enables
        Assert.True(after.MustChangePassword);
        Assert.Equal(PasswordVerificationResult.Success, PlatformPasswordHashing.CreateHasher().VerifyHashedPassword(after, after.PasswordHash, NewStrong));
    }

    [Fact]
    public async Task Reset_refuses_a_weak_or_mismatching_password_an_abort_and_an_unknown_user_and_changes_nothing()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var before = await CreateAsync(db);
        var cs = Config(db.ConnectionString);

        var weakKnown = new FakeConsole("agent.one", "agent.one");
        Assert.Equal(CreatePlatformAdminCommand.PasswordPolicyRejected, await PlatformUserCommands.ResetPasswordAsync(Args(PlatformUserCommands.ResetArgument), "Development", cs, weakKnown, TimeProvider.System, Ct));
        Assert.Single(weakKnown.Prompts);
        Assert.Contains("ContainsUserName", string.Join("\n", weakKnown.Err));

        var mismatch = new FakeConsole(NewStrong, NewStrong + "x");
        Assert.Equal(CreatePlatformAdminCommand.PasswordMismatch, await PlatformUserCommands.ResetPasswordAsync(Args(PlatformUserCommands.ResetArgument), "Development", cs, mismatch, TimeProvider.System, Ct));
        Assert.DoesNotContain(NewStrong, mismatch.All);
        Assert.Equal(CreatePlatformAdminCommand.Aborted, await PlatformUserCommands.ResetPasswordAsync(Args(PlatformUserCommands.ResetArgument), "Development", cs, new FakeConsole((string?)null), TimeProvider.System, Ct));
        Assert.Equal(CreatePlatformAdminCommand.Aborted, await PlatformUserCommands.ResetPasswordAsync(Args(PlatformUserCommands.ResetArgument), "Development", cs, new FakeConsole(NewStrong, null), TimeProvider.System, Ct));

        var unknown = new FakeConsole(NewStrong, NewStrong);
        Assert.Equal(PlatformUserCommands.UserNotFound, await PlatformUserCommands.ResetPasswordAsync(Args(PlatformUserCommands.ResetArgument, "nobody"), "Development", cs, unknown, TimeProvider.System, Ct));
        Assert.Empty(unknown.Prompts); // no password is asked for a user that does not exist

        await using var check = Open(db);
        var after = await check.PlatformUsers.AsNoTracking().SingleAsync(u => u.Id == before.Id, Ct);
        Assert.Equal((before.PasswordHash, before.SecurityStamp, false), (after.PasswordHash, after.SecurityStamp, after.MustChangePassword));
        Assert.All(await check.Sessions.AsNoTracking().Where(s => s.PlatformUserId == before.Id).ToListAsync(Ct), s => Assert.Null(s.RevokedAt));
    }

    [Fact]
    public async Task Reset_mfa_refuses_outside_Development_and_a_redirected_terminal_and_clears_every_MFA_field_new_stamp_revoked_sessions_password_kept()
    {
        foreach (var environment in new[] { "Production", "Staging", "" })
        {
            var refused = new FakeConsole();
            Assert.Equal(CreatePlatformAdminCommand.RefusedWrongEnvironment, await PlatformUserCommands.ResetMfaAsync(Args(PlatformUserCommands.ResetMfaArgument), environment, NoConfig, refused, TimeProvider.System, Ct));
        }

        Assert.Equal(CreatePlatformAdminCommand.RefusedRedirectedInput, await PlatformUserCommands.ResetMfaAsync(Args(PlatformUserCommands.ResetMfaArgument), "Development", NoConfig, new FakeConsole { Redirected = true }, TimeProvider.System, Ct));
        Assert.Equal([PlatformUserCommands.ResetMfaArgument, "--user-name", "a"], PlatformEntry.NormalizeCliArguments(["--user-name", "a", PlatformUserCommands.ResetMfaArgument])!);

        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var before = await CreateAsync(db);
        await StockDbChecks.ExecuteAsync(db.ConnectionString,
            $"UPDATE platform.PlatformUsers SET TotpSecretProtected = 0x01, PendingTotpSecretProtected = 0x02, PendingTotpExpiresAt = SYSDATETIMEOFFSET(), MfaEnabledAt = SYSDATETIMEOFFSET(), LastTotpTimeStep = 5, RecoveryBatchId = NEWID() WHERE Id = '{before.Id}'", Ct);

        var console = new FakeConsole("agent.one");
        Assert.Equal(PlatformUserCommands.UserNotFound, await PlatformUserCommands.ResetMfaAsync(Args(PlatformUserCommands.ResetMfaArgument, "nobody"), "Development", Config(db.ConnectionString), console, TimeProvider.System, Ct));
        Assert.Empty(console.Prompts); // no confirmation for an unknown user
        foreach (var answer in new string?[] { null, "someone.else", "" })
        {
            var declined = new FakeConsole([answer]);
            Assert.Equal(CreatePlatformAdminCommand.Aborted, await PlatformUserCommands.ResetMfaAsync(Args(PlatformUserCommands.ResetMfaArgument), "Development", Config(db.ConnectionString), declined, TimeProvider.System, Ct));
            Assert.NotNull((await Open(db).PlatformUsers.AsNoTracking().SingleAsync(u => u.Id == before.Id, Ct)).MfaEnabledAt); // nothing changed
        }

        Assert.Equal(CreatePlatformAdminCommand.Created, await PlatformUserCommands.ResetMfaAsync(Args(PlatformUserCommands.ResetMfaArgument), "Development", Config(db.ConnectionString), console, TimeProvider.System, Ct));
        Assert.Contains("Type the user name", Assert.Single(console.Prompts));

        await using var check = Open(db);
        var after = await check.PlatformUsers.AsNoTracking().SingleAsync(u => u.Id == before.Id, Ct);
        Assert.Null(after.TotpSecretProtected);
        Assert.Null(after.PendingTotpSecretProtected);
        Assert.Null(after.PendingTotpExpiresAt);
        Assert.Null(after.MfaEnabledAt);
        Assert.Null(after.LastTotpTimeStep);
        Assert.Null(after.RecoveryBatchId);
        Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
        Assert.Equal(before.PasswordHash, after.PasswordHash); // the password stays
        Assert.False(after.MustChangePassword);
        var sessions = await check.Sessions.AsNoTracking().Where(s => s.PlatformUserId == before.Id).ToListAsync(Ct);
        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, s => Assert.Equal("MfaReset", s.RevokedReason));
    }

    [Fact]
    public async Task A_missing_connection_string_or_unreachable_database_is_reported_without_a_prompt()
    {
        var none = new FakeConsole(NewStrong, NewStrong);
        Func<IConfiguration> empty = () => new ConfigurationBuilder().Build();
        Assert.Equal(CreatePlatformAdminCommand.DatabaseNotReady, await PlatformUserCommands.ResetPasswordAsync(Args(PlatformUserCommands.ResetArgument), "Development", empty, none, TimeProvider.System, Ct));
        Assert.Empty(none.Prompts);
        var cs = "Server=(localdb)\\MSSQLLocalDB;Database=YapiMarket_Test_does_not_exist;Trusted_Connection=True;TrustServerCertificate=True;Connect Timeout=3";
        var unreachable = new FakeConsole();
        Assert.Equal(CreatePlatformAdminCommand.DatabaseNotReady, await PlatformUserCommands.DisableAsync(Args(PlatformUserCommands.DisableArgument), "Development", Config(cs), unreachable, TimeProvider.System, Ct));
        Assert.DoesNotContain("Trusted_Connection", unreachable.All);
    }
}

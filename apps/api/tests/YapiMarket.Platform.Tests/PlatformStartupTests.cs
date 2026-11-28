using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using YapiMarket.Platform.Api;
using YapiMarket.Platform.Infrastructure;

namespace YapiMarket.Platform.Tests;

/// <summary>ADR-057 P3 S2: the startup refusals of the vendor host (environment, loopback only, key ring separation, DB principal).</summary>
[Trait("Category", "LocalDb")]
public sealed class PlatformStartupTests : IClassFixture<PlatformDbFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly PlatformDbFixture _fx;

    public PlatformStartupTests(PlatformDbFixture fx) => _fx = fx;

    private static readonly string OwnKeys = Path.Combine(Path.GetTempPath(), "ym-own-keys");

    /// <summary>The platform key path is always present unless a test overrides it (a null value unsets it).</summary>
    private static IConfiguration Config(params (string Key, string? Value)[] values)
    {
        var map = new Dictionary<string, string?> { [PlatformConstants.KeysPathKey] = OwnKeys };
        foreach (var (key, value) in values) map[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(map).Build();
    }

    private const string Https = "Kestrel:Endpoints:Https:Url";

    [Theory]
    [InlineData("https://localhost:5101")]
    [InlineData("https://127.0.0.1:5101")]
    [InlineData("https://[::1]:5101")]
    public void Loopback_https_endpoints_are_accepted_in_development(string url) =>
        Assert.Null(PlatformStartupGuard.Validate(Config((Https, url)), "Development"));

    [Theory]
    [InlineData("https://0.0.0.0:5101")]
    [InlineData("https://*:5101")]
    [InlineData("https://+:5101")]
    [InlineData("https://[::]:5101")]
    [InlineData("https://example.com:5101")]
    [InlineData("https://192.168.1.20:5101")]
    [InlineData("https://localhost.evil.test:5101")]
    [InlineData("http://localhost:5101")]
    [InlineData("http://127.0.0.1:5101")]
    public void Any_non_loopback_or_non_https_endpoint_is_refused(string url)
    {
        Assert.NotNull(PlatformStartupGuard.Validate(Config((Https, url)), "Development"));
        Assert.NotNull(PlatformStartupGuard.Validate(Config((Https, "https://localhost:5101"), ("urls", url)), "Development"));
        Assert.NotNull(PlatformStartupGuard.Validate(Config((Https, "https://localhost:5101"), ("Kestrel:Endpoints:Other:Url", url)), "Development"));
    }

    [Fact]
    public void A_missing_endpoint_and_the_all_interface_port_settings_are_refused()
    {
        Assert.NotNull(PlatformStartupGuard.Validate(Config(), "Development")); // Kestrel would fall back to plain http://localhost:5000
        Assert.NotNull(PlatformStartupGuard.Validate(Config((Https, "")), "Development"));
        Assert.NotNull(PlatformStartupGuard.Validate(Config((Https, "https://localhost:5101"), ("HTTPS_PORTS", "5101")), "Development"));
        Assert.NotNull(PlatformStartupGuard.Validate(Config((Https, "https://localhost:5101"), ("HTTP_PORTS", "5100")), "Development"));
        Assert.Null(PlatformStartupGuard.Validate(Config(("urls", "https://localhost:5101;https://127.0.0.1:5102")), "Development"));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("")]
    public void Outside_Development_the_host_refuses_to_start_until_MFA_exists(string environment) =>
        Assert.Contains("MFA", PlatformStartupGuard.Validate(Config((Https, "https://localhost:5101")), environment));

    [Theory]
    [InlineData("Production", null, null, false)]
    [InlineData("Production", "true", null, false)]
    [InlineData("Production", "true", "false", false)]
    [InlineData("Production", "false", "true", false)] // MFA off outside Development is a failure even with the allow flag
    [InlineData("Production", null, "true", true)]
    [InlineData("Production", "true", "true", true)]
    [InlineData("Staging", "true", "true", true)]
    [InlineData("Development", null, null, true)]
    [InlineData("Development", "false", null, true)] // the Development escape hatch
    public void Outside_Development_the_host_needs_RequireMfa_true_and_the_explicit_allow_flag(string environment, string? requireMfa, string? allow, bool starts)
    {
        var result = PlatformStartupGuard.Validate(Config((Https, "https://localhost:5101"), ("PlatformAuth:RequireMfa", requireMfa), ("PlatformHost:AllowOutsideDevelopment", allow)), environment);
        Assert.Equal(starts, result is null);
        if (!starts) Assert.Contains("MFA", result);
    }

    [Fact]
    public void RequireMfa_defaults_to_true() => Assert.True(new PlatformAuthOptions().RequireMfa);

    [Fact]
    public void The_platform_key_path_is_required_and_the_default_per_user_ring_is_refused()
    {
        Assert.Contains(PlatformConstants.KeysPathKey, PlatformStartupGuard.Validate(Config((Https, "https://localhost:5101"), (PlatformConstants.KeysPathKey, null)), "Development"));
        Assert.Contains(PlatformConstants.KeysPathKey, PlatformStartupGuard.Validate(Config((Https, "https://localhost:5101"), (PlatformConstants.KeysPathKey, "  ")), "Development"));
        foreach (var folder in PlatformStartupGuard.DefaultRingFolders())
        {
            Assert.Contains("default", PlatformStartupGuard.Validate(Config((Https, "https://localhost:5101"), (PlatformConstants.KeysPathKey, folder)), "Development"));
            Assert.Contains("default", PlatformStartupGuard.Validate(Config((Https, "https://localhost:5101"), (PlatformConstants.KeysPathKey, folder + Path.DirectorySeparatorChar)), "Development"));
        }
    }

    [Fact]
    public void The_platform_key_ring_path_must_differ_from_the_company_one_however_it_is_spelled()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ym-keys");
        string?[] same = [dir, dir + Path.DirectorySeparatorChar, dir.ToUpperInvariant(), Path.Combine(dir, "..", "ym-keys")];
        foreach (var spelling in same)
        {
            Assert.NotNull(PlatformStartupGuard.Validate(Config((Https, "https://localhost:5101"), (PlatformConstants.KeysPathKey, spelling), (PlatformConstants.CompanyKeysPathKey, dir)), "Development"));
        }

        Assert.Null(PlatformStartupGuard.Validate(Config((Https, "https://localhost:5101"), (PlatformConstants.KeysPathKey, dir + "-platform"), (PlatformConstants.CompanyKeysPathKey, dir)), "Development"));
        Assert.Null(PlatformStartupGuard.Validate(Config((Https, "https://localhost:5101"), (PlatformConstants.KeysPathKey, dir)), "Development")); // no company path configured
    }

    [Theory]
    [InlineData("Production", null, null)]
    [InlineData("Development", "https://0.0.0.0:5101", null)]
    [InlineData("Development", "https://localhost:5101", "same")]
    [InlineData("Development", "https://localhost:5101", "unset")]
    public async Task The_real_host_does_not_start_when_a_refusal_applies(string environment, string? url, string? keys)
    {
        var settings = new Dictionary<string, string?>();
        if (url is not null) settings[Https] = url;
        if (keys == "unset") settings[PlatformConstants.KeysPathKey] = null;
        if (keys == "same")
        {
            var dir = Path.Combine(Path.GetTempPath(), "ym-keys-" + Guid.NewGuid().ToString("N"));
            settings[PlatformConstants.KeysPathKey] = dir;
            settings[PlatformConstants.CompanyKeysPathKey] = dir;
        }

        await using var factory = new PlatformFactory(_fx.Db.ConnectionString, _fx.Time, environment, settings: settings);
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("Platform startup guard failed", ex.ToString());
        Assert.DoesNotContain(_fx.Db.ConnectionString, ex.ToString());
    }

    [Fact]
    public void The_cli_flag_works_anywhere_in_the_argument_list()
    {
        var flag = CreatePlatformAdminCommand.Argument;
        Assert.True(((string[])[flag, "--user-name", "a", "--display-name", "b"]).SequenceEqual(PlatformEntry.NormalizeCliArguments(["--user-name", "a", flag, "--display-name", "b"])!));
        Assert.True(((string[])[flag, "--user-name", "a"]).SequenceEqual(PlatformEntry.NormalizeCliArguments([flag, "--user-name", "a"])!));
        Assert.Equal(flag, PlatformEntry.NormalizeCliArguments(["x", flag])![0]);
        Assert.Null(PlatformEntry.NormalizeCliArguments(["--user-name", "a"]));
    }

    [Fact]
    public async Task The_real_host_starts_in_development_on_loopback_with_its_own_key_ring()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ym-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var factory = new PlatformFactory(_fx.Db.ConnectionString, _fx.Time, settings: new()
            {
                [PlatformConstants.KeysPathKey] = dir + "-platform", [PlatformConstants.CompanyKeysPathKey] = dir,
            });
            Assert.Equal(System.Net.HttpStatusCode.NoContent, (await factory.NewClient().CsrfAsync()).StatusCode);
        }
        finally
        {
            if (Directory.Exists(dir + "-platform")) Directory.Delete(dir + "-platform", recursive: true);
        }
    }

    // ---------- DB principal guard ----------

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "t";
        public string ContentRootPath { get; set; } = ".";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    [Fact]
    public async Task A_dbo_principal_is_a_warning_in_Development_and_a_startup_failure_everywhere_else()
    {
        // The LocalDB Windows login is dbo (db_owner, usually sysadmin) and not a member of YapiMarketPlatform.
        var services = new ServiceCollection();
        services.AddDbContext<PlatformDbContext>(o => o.UseSqlServer(_fx.Db.ConnectionString));
        await using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();

        await new PlatformPrincipalGuard(scopes, new Env("Development"), NullLogger<PlatformPrincipalGuard>.Instance).StartAsync(Ct); // warning only
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new PlatformPrincipalGuard(scopes, new Env("Production"), NullLogger<PlatformPrincipalGuard>.Instance).StartAsync(Ct));
        Assert.Contains("not a member of role YapiMarketPlatform", ex.Message);
        Assert.Contains("db_owner", ex.Message);

        await using var db = _fx.NewContext();
        var problems = await PlatformPrincipalCheck.EvaluateAsync(db, Ct);
        Assert.Contains(problems, p => p.Contains("YapiMarketPlatform", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("dbo tables", StringComparison.Ordinal));
    }
}

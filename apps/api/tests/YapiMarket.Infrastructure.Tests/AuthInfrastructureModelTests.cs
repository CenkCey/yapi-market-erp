using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using App = YapiMarket.Application.Auth;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Auth wiring checks that need no database: enum mapping, password-hashing configuration, DI registrations.</summary>
public sealed class AuthInfrastructureModelTests
{
    [Fact]
    public void Every_AuthChannel_member_maps_both_ways_with_the_same_name_and_value()
    {
        var app = Enum.GetValues<App.AuthChannel>();
        var ent = Enum.GetValues<Identity.AuthChannel>();
        Assert.Equal(app.Length, ent.Length); // a new member on either side must be mapped on purpose
        foreach (var a in app)
        {
            var e = AuthEnumMapping.ToEntity(a);
            Assert.Equal(a.ToString(), e.ToString());
            Assert.Equal((byte)a, (byte)e);
            Assert.Equal(a, AuthEnumMapping.ToApplication(e));
        }
    }

    [Fact]
    public void Every_SessionRevocationReason_member_maps_both_ways_with_the_same_name()
    {
        var app = Enum.GetValues<App.SessionRevocationReason>();
        var ent = Enum.GetValues<Identity.SessionRevocationReason>();
        Assert.Equal(app.Length, ent.Length);
        foreach (var a in app)
        {
            var e = AuthEnumMapping.ToEntity(a);
            Assert.Equal(a.ToString(), e.ToString());
            Assert.Equal(a, AuthEnumMapping.ToApplication(e));
        }
    }

    [Fact]
    public void Undefined_enum_values_are_rejected_instead_of_mapped()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => AuthEnumMapping.ToEntity((App.AuthChannel)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => AuthEnumMapping.ToApplication((Identity.AuthChannel)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => AuthEnumMapping.ToEntity((App.SessionRevocationReason)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => AuthEnumMapping.ToApplication((Identity.SessionRevocationReason)99));
    }

    [Theory]
    [InlineData(null, 210_000)]
    [InlineData("", 210_000)]
    [InlineData("  ", 210_000)]
    [InlineData("210000", 210_000)]
    [InlineData("100000", 100_000)]
    [InlineData("600000", 600_000)]
    public void Iteration_count_defaults_to_210000_and_reads_valid_values(string? configured, int expected) =>
        Assert.Equal(expected, PasswordHashing.ReadIterationCount(configured));

    [Theory]
    [InlineData("abc")]
    [InlineData("99999")]
    [InlineData("0")]
    [InlineData("-210000")]
    [InlineData("2.1e5")]
    [InlineData("210000.5")]
    [InlineData("99999999999")]
    public void Iteration_count_rejects_malformed_or_too_low_values(string configured) =>
        Assert.Throws<InvalidOperationException>(() => PasswordHashing.ReadIterationCount(configured));

    [Theory]
    [InlineData(null, 210_000)]
    [InlineData("150000", 150_000)]
    public void AddInfrastructure_registers_the_auth_ports_and_a_V3_hasher_with_the_configured_iteration_count(string? configured, int expected)
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:YapiMarket"] = @"Server=(localdb)\MSSQLLocalDB;Database=YapiMarket_Test_NeverConnected;Trusted_Connection=True;TrustServerCertificate=True",
        };
        if (configured is not null)
        {
            values[PasswordHashing.IterationCountKey] = configured;
        }

        var services = new ServiceCollection();
        services.AddSingleton(new AuthLockoutOptions());
        services.AddSingleton<ISecurityEventLog, CapturingSecurityEventLog>();
        services.AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = provider.CreateScope();
        Assert.IsType<UserAuthenticator>(scope.ServiceProvider.GetRequiredService<IUserAuthenticator>());
        Assert.IsType<AuthSessionStore>(scope.ServiceProvider.GetRequiredService<IAuthSessionStore>());
        Assert.Same(provider.GetRequiredService<TimeProvider>(), TimeProvider.System);
        Assert.Same(provider.GetRequiredService<IPasswordHasher<AppUser>>(), provider.GetRequiredService<IPasswordHasher<AppUser>>()); // singleton

        var hash = provider.GetRequiredService<IPasswordHasher<AppUser>>().HashPassword(new AppUser(), "irrelevant");
        var bytes = Convert.FromBase64String(hash);
        Assert.Equal(0x01, bytes[0]); // Identity V3
        Assert.Equal(2u, ReadUInt32BigEndian(bytes, 1)); // prf = HMACSHA512
        Assert.Equal((uint)expected, ReadUInt32BigEndian(bytes, 5));
    }

    [Fact]
    public void AddInfrastructure_fails_fast_on_a_bad_iteration_count()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:YapiMarket"] = "Server=x",
            [PasswordHashing.IterationCountKey] = "1000",
        }).Build();
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddInfrastructure(config));
    }

    [Fact]
    public void Resolving_the_authenticator_without_a_security_event_sink_fails_loudly()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new AuthLockoutOptions());
        services.AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:YapiMarket"] = "Server=x",
        }).Build());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<IUserAuthenticator>());
    }

    [Fact]
    public void Dummy_hash_is_computed_once_from_the_configured_hasher_and_burns_one_verification_per_call()
    {
        var hasher = new CountingPasswordHasher(1000);
        var dummy = new DummyPasswordHash(hasher);
        Assert.Equal(1, hasher.Hashes);
        Assert.Equal(0, hasher.Verifies);
        dummy.BurnVerification("a");
        dummy.BurnVerification("b");
        Assert.Equal(1, hasher.Hashes);
        Assert.Equal(2, hasher.Verifies);
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("A.b_c-9", true)]
    [InlineData("", false)]
    [InlineData("a b", false)]
    [InlineData("ü", false)]
    [InlineData("K", false)]
    [InlineData("a%", false)]
    [InlineData("a'--", false)]
    public void Plausible_user_names_follow_the_D8_alphabet(string name, bool expected) =>
        Assert.Equal(expected, UserAuthenticator.IsPlausibleUserName(name));

    private static uint ReadUInt32BigEndian(byte[] b, int offset) =>
        ((uint)b[offset] << 24) | ((uint)b[offset + 1] << 16) | ((uint)b[offset + 2] << 8) | b[offset + 3];
}

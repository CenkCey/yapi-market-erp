using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.TestSupport;
using App = YapiMarket.Application.Auth;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// T13 (infrastructure part): runs the whole auth flow through the real DI registrations with all logging captured at Trace level
/// (including EF Core command logging) and asserts that neither the log output nor the emitted security events contain a
/// password, a refresh token (plaintext or hash) or a password hash.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class AuthLoggingHygieneLocalDbTests
{
    private const string SecretPassword = "Zq9-hygiene-S3cret-Passw0rd!";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Lines);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lines.Enqueue($"{category}|{logLevel}|{formatter(state, exception)}|{exception}");
                if (state is IEnumerable<KeyValuePair<string, object?>> structured)
                {
                    foreach (var kv in structured)
                    {
                        lines.Enqueue($"{category}|{kv.Key}={kv.Value}");
                    }
                }
            }
        }
    }

    [Fact]
    public async Task Auth_flow_output_contains_no_password_token_or_hash()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var logs = new CapturingLoggerProvider();
        var events = new CapturingSecurityEventLog();

        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        services.AddSingleton(new AuthLockoutOptions { MaxFailedAttempts = 3 });
        services.AddSingleton<ISecurityEventLog>(events);
        services.AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:YapiMarket"] = db.ConnectionString,
            [PasswordHashing.IterationCountKey] = "100000",
        }).Build());
        await using var provider = services.BuildServiceProvider();

        string storedHash;
        Guid userId;
        string userStamp;
        await using (var scope = provider.CreateAsyncScope())
        {
            var ctx = scope.ServiceProvider.GetRequiredService<YapiMarket.Infrastructure.Persistence.YapiMarketDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.IPasswordHasher<AppUser>>();
            storedHash = hasher.HashPassword(new AppUser(), SecretPassword);
            var added = await AuthTestData.AddUserAsync(ctx, "hygiene.user", true, Ct, storedHash);
            userId = added.Id;
            userStamp = added.SecurityStamp!;
        }

        var secrets = new List<string> { SecretPassword, storedHash };
        var now = AuthTestData.Now;

        // login: wrong x3 (-> lockout event), then (after the lock) a locked attempt with the correct password
        await using (var scope = provider.CreateAsyncScope())
        {
            var auth = scope.ServiceProvider.GetRequiredService<IUserAuthenticator>();
            for (var i = 0; i < 3; i++)
            {
                Assert.IsType<CredentialVerification.InvalidCredentials>(await auth.VerifyCredentialsAsync("hygiene.user", SecretPassword + "x", Ct));
            }

            Assert.IsType<CredentialVerification.InvalidCredentials>(await auth.VerifyCredentialsAsync("hygiene.user", SecretPassword, Ct));
            secrets.Add(SecretPassword + "x");
        }

        // sessions and tokens
        await using (var scope = provider.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IAuthSessionStore>();
            var sid = await store.CreateSessionAsync(new NewAuthSession(userId, App.AuthChannel.Mobile, "dev", "203.0.113.9", now, now.AddDays(7), now.AddDays(30), userStamp), Ct);
            var first = await store.IssueRefreshTokenAsync(sid, now, now.AddDays(7), Ct);
            var rotated = Assert.IsType<RefreshRotationResult.Rotated>(
                await store.RotateRefreshTokenAsync(new RotateRefreshTokenRequest(first.Token, now.AddMinutes(1), TimeSpan.FromDays(7)), Ct));
            Assert.IsType<RefreshRotationResult.Reused>(
                await store.RotateRefreshTokenAsync(new RotateRefreshTokenRequest(first.Token, now.AddMinutes(2), TimeSpan.FromDays(7)), Ct));
            await store.RevokeSessionByRefreshTokenAsync(rotated.NewToken.Token, App.SessionRevocationReason.Logout, now.AddMinutes(3), Ct);
            await store.ValidateSessionAsync(sid, now.AddMinutes(4), Ct);
            await store.TouchSessionAsync(sid, now.AddMinutes(5), null, Ct);

            foreach (var token in new[] { first.Token, rotated.NewToken.Token })
            {
                secrets.Add(token);
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
                secrets.Add(Convert.ToHexString(hash));
                secrets.Add(Convert.ToHexString(hash).ToLowerInvariant());
                secrets.Add(Convert.ToBase64String(hash));
            }
        }

        var output = string.Join('\n', logs.Lines) + "\n" + string.Join('\n', events.Events.Select(e => e.ToString()));
        Assert.NotEmpty(logs.Lines); // the capture really saw EF/command logging
        Assert.Equal(1, events.Count(SecurityEventType.AccountLockedOut));
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, output, StringComparison.OrdinalIgnoreCase);
        }

        // user name is not part of any event either (events have no name member)
        Assert.DoesNotContain("hygiene.user", string.Join('\n', events.Events.Select(e => e.ToString())), StringComparison.OrdinalIgnoreCase);
    }
}

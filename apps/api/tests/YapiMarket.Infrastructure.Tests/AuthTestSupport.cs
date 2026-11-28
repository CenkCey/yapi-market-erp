using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Controllable clock for the authenticator (it has no explicit "now" parameter).</summary>
internal sealed class TestTimeProvider(DateTimeOffset start) : TimeProvider
{
    private long _ticks = start.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

/// <summary>Capturing <see cref="ISecurityEventLog"/> (the Api implements the real one in P3b).</summary>
internal sealed class CapturingSecurityEventLog : ISecurityEventLog
{
    private readonly ConcurrentQueue<SecurityEvent> _events = new();

    public IReadOnlyList<SecurityEvent> Events => _events.ToArray();

    public void Write(SecurityEvent securityEvent) => _events.Enqueue(securityEvent);

    public int Count(SecurityEventType type) => _events.Count(e => e.Type == type);
}

/// <summary>Spy around the real Identity hasher: counts verifications and hashes (T2/N1 timing-branch assertions).</summary>
internal sealed class CountingPasswordHasher : IPasswordHasher<AppUser>
{
    private readonly PasswordHasher<AppUser> _inner;
    private int _verifies;
    private int _hashes;

    public CountingPasswordHasher(int iterationCount) => _inner = PasswordHashing.CreateHasher(iterationCount);

    public int Verifies => Volatile.Read(ref _verifies);

    public int Hashes => Volatile.Read(ref _hashes);

    /// <summary>Artificial time spent inside each verification (default none); widens the race window of the old read-then-verify design.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>Verifications against exactly this stored hash string, i.e. REAL checks of that account (dummy checks use another hash).</summary>
    public int VerifiesAgainst(string storedHash) => _verifiesByHash.TryGetValue(storedHash, out var n) ? n : 0;

    private readonly ConcurrentDictionary<string, int> _verifiesByHash = new();

    public string HashPassword(AppUser user, string password)
    {
        Interlocked.Increment(ref _hashes);
        return _inner.HashPassword(user, password);
    }

    public PasswordVerificationResult VerifyHashedPassword(AppUser user, string hashedPassword, string providedPassword)
    {
        Interlocked.Increment(ref _verifies);
        _verifiesByHash.AddOrUpdate(hashedPassword, 1, (_, n) => n + 1);
        if (Delay > TimeSpan.Zero)
        {
            Thread.Sleep(Delay);
        }

        return _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
    }
}

/// <summary>Counts executed reader commands (proves "one query" claims).</summary>
internal sealed class CommandCounter : DbCommandInterceptor
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Interlocked.Increment(ref _count);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _count);
        return ValueTask.FromResult(result);
    }
}

/// <summary>Everything a UserAuthenticator test needs, sharing one hasher/clock/event sink across parallel instances.</summary>
internal sealed class AuthHarness
{
    public const int TestIterations = 1000; // fast; the default (210000) is covered by the DI tests

    private readonly int _iterations;

    public AuthHarness(LocalDbTestDatabase db, AuthLockoutOptions? lockout = null, int iterations = TestIterations)
    {
        Db = db;
        _iterations = iterations;
        Lockout = lockout ?? new AuthLockoutOptions();
        Hasher = new CountingPasswordHasher(iterations);
        Dummy = new DummyPasswordHash(Hasher);
        Time = new TestTimeProvider(AuthTestData.Now);
        Events = new CapturingSecurityEventLog();
    }

    public LocalDbTestDatabase Db { get; }
    public AuthLockoutOptions Lockout { get; }
    public CountingPasswordHasher Hasher { get; }
    public DummyPasswordHash Dummy { get; }
    public TestTimeProvider Time { get; }
    public CapturingSecurityEventLog Events { get; }

    /// <summary>New authenticator on its own context (own connection), as one request scope would have.</summary>
    public (UserAuthenticator Authenticator, YapiMarketDbContext Context) Create()
    {
        var ctx = Db.CreateContext();
        return (new UserAuthenticator(ctx, Hasher, Dummy, Lockout, Events, Time), ctx);
    }

    /// <summary>Hash a seeded user's password with the same iteration count as the harness hasher (no counter side effects).</summary>
    public string HashOf(string password) => PasswordHashing.CreateHasher(_iterations).HashPassword(new AppUser(), password);
}

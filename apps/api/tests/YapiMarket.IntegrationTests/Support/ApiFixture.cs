using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.TestSupport;

namespace YapiMarket.IntegrationTests.Support;

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>
{
    public const string Name = "Api";
}

public sealed record TestUser(Guid Id, string UserName, string Password, string[] Roles);

/// <summary>Tokens as returned by the real <c>issueToken</c>/<c>refreshToken</c> endpoints.</summary>
public sealed record MobileSession(TestUser User, Guid SessionId, string AccessToken, string RefreshToken, JsonElement Body);

/// <summary>A cookie-authenticated browser: the client (cookie jar), the raw session cookie value and the current antiforgery request token.</summary>
public sealed record WebSession(TestUser User, HttpClient Client, string SessionCookie, string Xsrf, JsonElement Body);

/// <summary>Controllable clock for session lifetime tests (replaces the production TimeProvider).</summary>
public sealed class OffsetTimeProvider : TimeProvider
{
    public TimeSpan Offset { get; set; }

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
}

/// <summary>
/// One migrated, seeded throwaway LocalDB database (ADR-016, RCSI ON) plus runtime-generated JWT keys shared by the API tests. Nothing is
/// hard-coded: keys, user passwords and the key-ring directory are random per run. Users, sessions and tokens are created through the
/// real hasher, the real endpoints and the real issuer (G13); there is no production bypass and no test-only sign-in endpoint.
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    public const string Issuer = "yapimarket-tests";
    public const string Audience = "yapimarket-api-tests";
    public const string ActiveKid = "k-active";
    public const string OldKid = "k-old";
    public const int TestIterationCount = 100_000; // the configured floor; keeps ~200 logins fast

    public string ActiveKey { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
    public string OldKey { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    /// <summary>A key that was never configured (the "retired/unknown key" case).</summary>
    public string RetiredKey { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    public string KeyRingDirectory { get; } = Path.Combine(Path.GetTempPath(), "ym-dp-" + Guid.NewGuid().ToString("N"));

    public LocalDbTestDatabase Db { get; private set; } = null!;
    public ApiFactory Factory { get; private set; } = null!;
    public ApiFactory DevFactory { get; private set; } = null!;

    public IReadOnlyDictionary<string, int> VariantIdsBySku { get; private set; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, int> BrandIdsByName { get; private set; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, int> CategoryIdsByName { get; private set; } = new Dictionary<string, int>();

    private readonly ConcurrentDictionary<string, Lazy<Task<MobileSession>>> _sharedMobile = new();

    public async ValueTask InitializeAsync()
    {
        Db = await LocalDbTestDatabase.CreateAsync(seed: true);
        await using (var ctx = Db.CreateContext())
        {
            VariantIdsBySku = await ctx.ProductVariants.AsNoTracking().ToDictionaryAsync(v => v.Sku, v => v.Id);
            BrandIdsByName = await ctx.Brands.AsNoTracking().ToDictionaryAsync(b => b.Name, b => b.Id);
            CategoryIdsByName = await ctx.Categories.AsNoTracking().ToDictionaryAsync(c => c.Name, c => c.Id);
        }

        Factory = new ApiFactory(this, "Production");
        DevFactory = new ApiFactory(this, "Development");
    }

    public async ValueTask DisposeAsync()
    {
        if (Factory is not null) await Factory.DisposeAsync();
        if (DevFactory is not null) await DevFactory.DisposeAsync();
        if (Db is not null) await Db.DisposeAsync();
        try
        {
            if (Directory.Exists(KeyRingDirectory)) Directory.Delete(KeyRingDirectory, recursive: true);
        }
        catch (IOException)
        {
            // best effort: the directory lives in the temp folder
        }
    }

    // ---------- users ----------

    public static string NewPassword() => "Pw-" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', 'x').Replace('/', 'y');

    /// <summary>Creates a user with a random password hashed by the real hasher (same format and iteration count as production code uses).</summary>
    public async Task<TestUser> CreateUserAsync(string[] roles, bool isActive = true, string? userName = null, string? password = null)
    {
        userName ??= "u" + Guid.NewGuid().ToString("N")[..16];
        password ??= NewPassword();
        var hash = PasswordHashing.CreateHasher(TestIterationCount).HashPassword(new AppUser(), password);

        await using var db = Db.CreateContext();
        var user = await AuthTestData.AddUserAsync(db, userName, isActive, default, hash);
        foreach (var role in roles)
        {
            var id = AppRoles.All.Where(r => r.Name == role).Select(r => (Guid?)r.Id).FirstOrDefault();
            if (id is null)
            {
                // A role name that is not one of the five seeded roles (the "unknown role grants nothing" case).
                var extra = new AppRole { Id = Guid.NewGuid(), Name = role, NormalizedName = AppRoles.Normalize(role), ConcurrencyStamp = Guid.NewGuid().ToString("N") };
                var existing = await db.Roles.FirstOrDefaultAsync(r => r.NormalizedName == extra.NormalizedName);
                if (existing is null) { db.Roles.Add(extra); await db.SaveChangesAsync(); existing = extra; }
                id = existing.Id;
            }

            await AuthTestData.AddUserRoleAsync(db, user.Id, id.Value);
        }

        return new TestUser(user.Id, userName, password, roles);
    }

    // ---------- clients / sessions through the real endpoints ----------

    public static HttpClient NewClient(ApiFactory factory, bool handleCookies = true) => factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = handleCookies,
    });

    public HttpClient Anonymous() => NewClient(Factory);

    /// <summary>Real <c>POST /api/v1/auth/token</c>.</summary>
    public async Task<MobileSession> SignInMobileAsync(TestUser user, ApiFactory? factory = null, string? deviceLabel = null)
    {
        using var client = NewClient(factory ?? Factory);
        var payload = new Dictionary<string, string> { ["userName"] = user.UserName, ["password"] = user.Password };
        if (deviceLabel is not null) payload["deviceLabel"] = deviceLabel;
        var response = await client.PostAsJsonAsync("/api/v1/auth/token", payload);
        Assert.True(response.StatusCode == HttpStatusCode.OK, "issueToken failed: " + response.StatusCode);
        return await ParseMobileAsync(user, response);
    }

    public static async Task<MobileSession> ParseMobileAsync(TestUser user, HttpResponseMessage response)
    {
        var body = (await JsonAsync(response)).RootElement.Clone();
        var access = body.GetProperty("accessToken").GetString()!;
        var sid = Guid.Parse(new JsonWebTokenHandler().ReadJsonWebToken(access).GetClaim("sid").Value);
        return new MobileSession(user, sid, access, body.GetProperty("refreshToken").GetString()!, body);
    }

    /// <summary>Real <c>GET /csrf</c> + <c>POST /login</c> on a cookie-keeping client.</summary>
    public async Task<WebSession> SignInWebAsync(TestUser user, ApiFactory? factory = null)
    {
        var client = NewClient(factory ?? Factory);
        var xsrf = await FetchXsrfAsync(client);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(new { userName = user.UserName, password = user.Password }),
        };
        request.Headers.Add("X-XSRF-TOKEN", xsrf);
        var response = await client.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.OK, "login failed: " + response.StatusCode);
        var cookie = SetCookieValue(response, AuthConstants.CookieName)!;
        var newXsrf = SetCookieValue(response, AuthConstants.XsrfCookieName) ?? xsrf;
        return new WebSession(user, client, cookie, newXsrf, (await JsonAsync(response)).RootElement.Clone());
    }

    public static async Task<string> FetchXsrfAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/v1/auth/csrf");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        return SetCookieValue(response, AuthConstants.XsrfCookieName)!;
    }

    /// <summary>Value of the named cookie in the response's Set-Cookie lines, or null.</summary>
    public static string? SetCookieValue(HttpResponseMessage response, string name)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var lines)) return null;
        foreach (var line in lines)
        {
            if (line.StartsWith(name + "=", StringComparison.Ordinal))
            {
                return line.Split(';')[0][(name.Length + 1)..];
            }
        }

        return null;
    }

    public static string? SetCookieLine(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var lines)
            ? lines.FirstOrDefault(l => l.StartsWith(name + "=", StringComparison.Ordinal))
            : null;

    private static string Key(string[] roles) => string.Join(",", roles.Order(StringComparer.Ordinal));

    /// <summary>One shared user + mobile session per role set (cached); never revoke or modify these users in tests, create your own instead.</summary>
    public Task<MobileSession> SharedMobileAsync(params string[] roles) =>
        _sharedMobile.GetOrAdd(Key(roles), _ => new Lazy<Task<MobileSession>>(async () =>
            await SignInMobileAsync(await CreateUserAsync(roles)))).Value;

    public string Token(params string[] roles) => SharedMobileAsync(roles).GetAwaiter().GetResult().AccessToken;

    public HttpClient ClientWithBearer(params string[] roles)
    {
        var client = NewClient(Factory);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(roles));
        return client;
    }

    /// <summary>Cookie client with a real session of a fresh user (login through the real endpoints).</summary>
    public async Task<HttpClient> ClientWithCookieAsync(params string[] roles) =>
        (await SignInWebAsync(await CreateUserAsync(roles))).Client;

    public static async Task<JsonDocument> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    // ---------- forged tokens for negative cases (signed with configured, old or unknown keys) ----------

    /// <summary>A structurally valid access token for the given session/user; <paramref name="tweak"/> adjusts it to build negative cases.</summary>
    public string ForgedToken(Guid userId, Guid sessionId, Action<SecurityTokenDescriptor>? tweak = null, string? key = null, string? kid = ActiveKid)
    {
        var now = DateTime.UtcNow;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            TokenType = AuthConstants.AccessTokenType,
            NotBefore = now.AddMinutes(-1),
            IssuedAt = now,
            Expires = now.AddMinutes(15),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = userId.ToString("D"),
                ["sid"] = sessionId.ToString("D"),
                ["jti"] = Guid.NewGuid().ToString("D"),
            },
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Convert.FromBase64String(key ?? ActiveKey)) { KeyId = kid }, SecurityAlgorithms.HmacSha256),
        };
        tweak?.Invoke(descriptor);
        // Without this the handler would add a default exp and hide the "missing exp" case.
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(descriptor);
    }

    /// <summary>Unsigned token with alg=none and an empty signature.</summary>
    public static string UnsignedToken(Guid userId, Guid sessionId)
    {
        static string B64(string json) => Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(json));
        var exp = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds();
        return B64("{\"alg\":\"none\",\"typ\":\"at+jwt\",\"kid\":\"" + ActiveKid + "\"}") + "."
            + B64($"{{\"iss\":\"{Issuer}\",\"aud\":\"{Audience}\",\"sub\":\"{userId}\",\"sid\":\"{sessionId}\",\"jti\":\"{Guid.NewGuid()}\",\"exp\":{exp}}}") + ".";
    }
}

/// <summary>Test host: real application pipeline over TestServer with generated settings. Optional clock, log capture, extra services and settings.</summary>
public sealed class ApiFactory(ApiFixture fixture, string environment, bool withAuthSettings = true) : WebApplicationFactory<Program>
{
    public Action<IServiceCollection>? ExtraServices { get; init; }

    /// <summary>Additional configuration (key/value) applied after the defaults.</summary>
    public Dictionary<string, string?> Settings { get; init; } = [];

    public TimeProvider? Clock { get; init; }

    /// <summary>true = keep the production startup policy (tolerate nothing); default false tolerates exactly the two permission findings of the db_owner LocalDB login.</summary>
    public bool StrictStartupPolicy { get; init; }

    public CapturingLoggerProvider? Logs { get; init; }

    /// <summary>Overrides the connection string (default: the fixture database).</summary>
    public string? ConnectionString { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        builder.UseSetting("ConnectionStrings:YapiMarket", ConnectionString ?? fixture.Db.ConnectionString);
        builder.UseSetting("Auth:PasswordHashing:IterationCount", ApiFixture.TestIterationCount.ToString());
        builder.UseSetting("DataProtection:KeysPath", fixture.KeyRingDirectory);
        // Production limits are tight (10/min); functional tests use many logins from one fake address.
        builder.UseSetting("RateLimiting:Auth:PermitLimit", "100000");
        builder.UseSetting("RateLimiting:Auth:CsrfPermitLimit", "100000");
        // Independent of the machine: an ASPNETCORE_URLS environment variable must not leak into the test host (the HTTPS-only guard reads it).
        builder.UseSetting("urls", "");
        if (withAuthSettings)
        {
            builder.UseSetting("Auth:Jwt:Issuer", ApiFixture.Issuer);
            builder.UseSetting("Auth:Jwt:Audience", ApiFixture.Audience);
            builder.UseSetting("Auth:Jwt:Keys:0:Kid", ApiFixture.ActiveKid);
            builder.UseSetting("Auth:Jwt:Keys:0:Key", fixture.ActiveKey);
            builder.UseSetting("Auth:Jwt:Keys:0:Active", "true");
            builder.UseSetting("Auth:Jwt:Keys:1:Kid", ApiFixture.OldKid);
            builder.UseSetting("Auth:Jwt:Keys:1:Key", fixture.OldKey);
            builder.UseSetting("Auth:Jwt:Keys:1:Active", "false");
        }

        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }

        if (Logs is not null)
        {
            builder.ConfigureLogging(l =>
            {
                l.ClearProviders();
                l.SetMinimumLevel(LogLevel.Trace);
                l.AddProvider(Logs);
            });
        }

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter, TestRemoteAddressStartupFilter>();
            if (!StrictStartupPolicy)
            {
                services.AddSingleton<IStartupIntegrityPolicy>(ToleratingStartupPolicy.LocalDbLogin);
            }

            if (Clock is not null)
            {
                services.AddSingleton(Clock);
            }

            ExtraServices?.Invoke(services);
        });
    }
}

/// <summary>TestServer has no remote address; tests that need one (rate limiting, CreatedIp) send <c>X-Test-Remote-Ip</c>.</summary>
public sealed class TestRemoteAddressStartupFilter : IStartupFilter
{
    public const string Header = "X-Test-Remote-Ip";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, nxt) =>
        {
            if (context.Request.Headers.TryGetValue(Header, out var value) && IPAddress.TryParse(value.ToString(), out var ip))
            {
                context.Connection.RemoteIpAddress = ip;
            }

            return nxt();
        });
        next(app);
    };
}

/// <summary>Collects every log entry (formatted message, exception text, scope-free) so tests can assert that no secret was ever logged.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _entries = new();

    public IReadOnlyCollection<string> Entries => _entries.ToArray();

    public ILogger CreateLogger(string categoryName) => new Capture(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class Capture(string category, ConcurrentQueue<string> sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var sb = new StringBuilder();
            sb.Append(logLevel).Append(' ').Append(category).Append(": ").Append(formatter(state, exception));
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var (k, v) in pairs)
                {
                    sb.Append(" | ").Append(k).Append('=').Append(v);
                }
            }

            if (exception is not null)
            {
                sb.Append(' ').Append(exception);
            }

            sink.Enqueue(sb.ToString());
        }
    }
}

/// <summary>
/// Test-only tolerance of startup-integrity findings (code-level seam, never configuration). <see cref="LocalDbLogin"/> tolerates exactly the two
/// permission findings that the db_owner LocalDB login must produce; pending migrations, the append-only trigger and missing balance rows stay fatal.
/// </summary>
public sealed class ToleratingStartupPolicy(params string[] codes) : IStartupIntegrityPolicy
{
    public static ToleratingStartupPolicy LocalDbLogin { get; } = new(
        YapiMarket.Infrastructure.Persistence.StartupIntegrityCheck.RuntimePrincipalIsOwner,
        YapiMarket.Infrastructure.Persistence.StartupIntegrityCheck.LedgerWritable);

    public bool Tolerates(string findingCode) => codes.Contains(findingCode, StringComparer.Ordinal);
}

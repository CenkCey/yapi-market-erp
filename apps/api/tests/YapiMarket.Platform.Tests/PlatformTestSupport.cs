using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using YapiMarket.Platform.Api;
using YapiMarket.Platform.Infrastructure;
using YapiMarket.TestSupport;

namespace YapiMarket.Platform.Tests;

/// <summary>A clock the tests move forward. Monotonic: shared fixtures only ever advance it.</summary>
public sealed class FakeTime(DateTimeOffset start) : TimeProvider
{
    private long _ticks = start.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}

public sealed class CaptureLogs : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _entries = new();

    public string All => string.Join("\n", _entries);

    public ILogger CreateLogger(string categoryName) => new L(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class L(string category, ConcurrentQueue<string> sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var sb = new StringBuilder().Append(logLevel).Append(' ').Append(category).Append(": ").Append(formatter(state, exception));
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var (k, v) in pairs) sb.Append(" | ").Append(k).Append('=').Append(v);
            }

            if (exception is not null) sb.Append(' ').Append(exception);
            sink.Enqueue(sb.ToString());
        }
    }
}

public sealed class PlatformFactory(string connectionString, FakeTime time, string environment = "Development", CaptureLogs? logs = null, Dictionary<string, string?>? settings = null)
    : WebApplicationFactory<PlatformApiMarker>
{
    private readonly string _keys = Path.Combine(Path.GetTempPath(), "ym-platform-keys-" + Guid.NewGuid().ToString("N"));

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(_keys)) Directory.Delete(_keys, recursive: true);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        builder.UseSetting("ConnectionStrings:YapiMarketPlatform", connectionString);
        builder.UseSetting("urls", ""); // independent of an ASPNETCORE_URLS variable on the machine
        builder.UseSetting(PlatformConstants.KeysPathKey, _keys); // required by the startup guard; a test may override or unset it
        builder.UseSetting("PlatformRateLimiting:PermitLimit", "100000");
        builder.UseSetting("PlatformRateLimiting:CsrfPermitLimit", "100000");
        builder.UseSetting("PlatformAuth:RequireMfa", "false"); // legacy session tests; the MFA tests set it back to true through settings
        foreach (var (key, value) in settings ?? [])
        {
            builder.UseSetting(key, value);
        }

        if (logs is not null)
        {
            builder.ConfigureLogging(l =>
            {
                l.ClearProviders();
                l.SetMinimumLevel(LogLevel.Trace);
                l.AddProvider(logs);
            });
        }

        builder.ConfigureTestServices(s =>
        {
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(time);
        });
    }

    public PClient NewClient() => new(CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        HandleCookies = true,
        AllowAutoRedirect = false,
    }));
}

/// <summary>A browser-like client of the platform host: cookie jar, remembers the readable antiforgery token and echoes it in <c>X-XSRF-PLATFORM</c>.</summary>
public sealed class PClient(HttpClient http)
{
    public const string Base = "/api/platform/v1/auth";
    public HttpClient Http { get; } = http;
    public string? Xsrf { get; set; }
    public string? SessionCookieValue { get; private set; }

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.Clone();

    private void Capture(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var cookies)) return;
        foreach (var cookie in cookies)
        {
            var pair = cookie.Split(';', 2)[0];
            var eq = pair.IndexOf('=');
            var name = pair[..eq];
            var value = pair[(eq + 1)..];
            if (name == PlatformConstants.XsrfCookieName) Xsrf = value;
            if (name == PlatformConstants.CookieName) SessionCookieValue = value.Length == 0 ? null : value;
        }
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, bool xsrf = true, string? header = PlatformConstants.XsrfHeaderName, string? raw = null, Action<HttpRequestMessage>? tweak = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (raw is not null) request.Content = new StringContent(raw, Encoding.UTF8, "application/json");
        else if (body is not null) request.Content = JsonContent.Create(body);
        if (xsrf && Xsrf is not null && header is not null) request.Headers.TryAddWithoutValidation(header, Xsrf);
        tweak?.Invoke(request);
        var response = await Http.SendAsync(request, TestContext.Current.CancellationToken);
        Capture(response);
        return response;
    }

    public Task<HttpResponseMessage> CsrfAsync() => SendAsync(HttpMethod.Get, Base + "/csrf");

    public Task<HttpResponseMessage> LoginAsync(string user, string password) => SendAsync(HttpMethod.Post, Base + "/login", new { userName = user, password });

    public Task<HttpResponseMessage> MeAsync() => SendAsync(HttpMethod.Get, Base + "/me");

    /// <summary>csrf, then login; asserts 200.</summary>
    public async Task SignInAsync(string user, string password)
    {
        await CsrfAsync();
        var response = await LoginAsync(user, password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}

public sealed class PlatformDbFixture : IAsyncLifetime
{
    public const string Strong = "Very-Strong-Pw-2026!";
    public LocalDbTestDatabase Db { get; private set; } = null!;
    public FakeTime Time { get; } = new(DateTimeOffset.UtcNow);

    public async ValueTask InitializeAsync() => Db = await LocalDbTestDatabase.CreateAsync(ct: TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await Db.DisposeAsync();

    public PlatformDbContext NewContext() => new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(Db.ConnectionString).Options);

    /// <summary>A unique agent through the real provisioner (default cost). <c>MustChangePassword</c> is true unless <paramref name="mustChange"/> says otherwise.</summary>
    public async Task<string> NewAgentAsync(bool mustChange = false, string password = Strong)
    {
        var name = "agent" + Guid.NewGuid().ToString("N")[..12];
        await using var db = NewContext();
        Assert.IsType<PlatformAdminResult.Created>(await PlatformAdminProvisioner.CreateAsync(db, name, "Destek " + name, password, Time.GetUtcNow(), ct: TestContext.Current.CancellationToken));
        if (!mustChange)
        {
            await db.PlatformUsers.Where(u => u.UserName == name).ExecuteUpdateAsync(u => u.SetProperty(x => x.MustChangePassword, false), TestContext.Current.CancellationToken);
        }

        return name;
    }

    public async Task<PlatformUser> UserAsync(string name)
    {
        await using var db = NewContext();
        return await db.PlatformUsers.AsNoTracking().SingleAsync(u => u.UserName == name, TestContext.Current.CancellationToken);
    }

    public async Task SqlAsync(string sql) => await StockDbChecks.ExecuteAsync(Db.ConnectionString, sql, TestContext.Current.CancellationToken);
}

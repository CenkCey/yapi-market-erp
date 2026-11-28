using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Api.Auth;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Api.Http;

/// <summary>Per-IP rate limiting on exactly the five anonymous auth operations (ADR-038 amendment). 429 RATE_LIMITED + Retry-After. No ForwardedHeaders.</summary>
public static class RateLimitingSetup
{
    public const string PermitLimitKey = "RateLimiting:Auth:PermitLimit";
    public const string CsrfPermitLimitKey = "RateLimiting:Auth:CsrfPermitLimit";
    public const string WindowSecondsKey = "RateLimiting:Auth:WindowSeconds";

    public static IServiceCollection AddAuthRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var permitLimit = ReadPositive(configuration, PermitLimitKey, 10);
        var csrfPermitLimit = ReadPositive(configuration, CsrfPermitLimitKey, 30);
        var window = TimeSpan.FromSeconds(ReadPositive(configuration, WindowSecondsKey, 60));

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = async (context, _) =>
            {
                var seconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                    ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
                    : (int)window.TotalSeconds;
                ApiSecurityEvents.Rejected(context.HttpContext, SecurityEventType.RateLimitRejected, null);
                await Problems.RateLimited(context.HttpContext, seconds);
            };
            o.AddPolicy(AuthEndpoints.RateLimitPolicy, http => Partition(http, permitLimit, window));
            o.AddPolicy(AuthEndpoints.CsrfRateLimitPolicy, http => Partition(http, csrfPermitLimit, window));
        });
        return services;
    }

    // One window per (remote IP, endpoint NAME): path spelling (case, trailing slash) cannot create extra buckets. `login` and `issueToken`
    // share ONE per-IP credential bucket with the configured limit (combined budget: PermitLimit credential attempts per window across both,
    // not per operation), so password guessing cannot be doubled by alternating channels. refreshToken, revokeToken and getCsrfToken keep their own buckets.
    internal const string CredentialBucket = "credentials";

    internal static string BucketFor(HttpContext http)
    {
        var name = http.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IEndpointNameMetadata>()?.EndpointName ?? "unnamed";
        return name is AuthEndpoints.Login or AuthEndpoints.IssueToken ? CredentialBucket : name;
    }

    private static RateLimitPartition<string> Partition(HttpContext http, int permitLimit, TimeSpan window) =>
        RateLimitPartition.GetFixedWindowLimiter(
            (http.Connection.RemoteIpAddress?.ToString() ?? "unknown") + "|" + BucketFor(http),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = window,
                QueueLimit = 0,
                AutoReplenishment = true,
            });

    private static int ReadPositive(IConfiguration configuration, string key, int fallback)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 1)
        {
            throw new InvalidOperationException($"Invalid configuration '{key}': expected a positive integer.");
        }

        return value;
    }
}

/// <summary>CORS for the mobile (Capacitor) origins only: exact allowlist from configuration, no wildcard, never credentialed (ADR-038). The web client is same-origin.</summary>
public static class CorsSetup
{
    public const string PolicyName = "mobile";
    public const string MobileOriginsKey = "Cors:MobileOrigins";
    public const string DevelopmentOriginsKey = "Cors:DevelopmentOrigins";

    public static IServiceCollection AddMobileCors(this IServiceCollection services, IConfiguration configuration, bool isDevelopment)
    {
        var origins = configuration.GetSection(MobileOriginsKey).Get<string[]>() ?? [];
        if (isDevelopment)
        {
            origins = [.. origins, .. configuration.GetSection(DevelopmentOriginsKey).Get<string[]>() ?? []];
        }

        foreach (var origin in origins)
        {
            if (origin.Contains('*') || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
                || origin.EndsWith('/'))
            {
                throw new InvalidOperationException(
                    $"Invalid CORS origin in '{MobileOriginsKey}': origins must be exact scheme://host[:port] values without wildcard, path or trailing slash.");
            }
        }

        services.AddCors(o => o.AddPolicy(PolicyName, policy =>
        {
            // AllowCredentials is deliberately never called: bearer tokens are sent explicitly, cookies never cross origins.
            policy.WithOrigins(origins)
                .WithMethods("GET", "POST", "PUT") // exactly the methods of the contract (no PATCH/DELETE)
                .WithHeaders("Authorization", "Content-Type", "Idempotency-Key", "If-Match", "X-XSRF-TOKEN")
                .WithExposedHeaders("WWW-Authenticate", "Retry-After", "ETag", "Location")
                .SetPreflightMaxAge(TimeSpan.FromMinutes(10));
        }));
        return services;
    }
}

/// <summary>
/// Data Protection (cookie tickets and antiforgery tokens): application name fixed, key ring persisted by path outside Development
/// and ENCRYPTED AT REST there (ADR-038 P3R F2). Outside Development the setup fails at startup unless a protection is available:
/// <list type="bullet">
/// <item>a certificate (<c>DataProtection:Certificate:Path</c> + <c>:Password</c>, or <c>:Thumbprint</c> with optional <c>:StoreLocation</c>
/// CurrentUser|LocalMachine, store My) wins on every OS (<c>ProtectKeysWithCertificate</c>; the certificate needs its private key);</item>
/// <item>otherwise on Windows DPAPI for the service account (<c>ProtectKeysWithDpapi(protectToLocalMachine: false)</c>);</item>
/// <item>otherwise (non-Windows without a certificate) startup fails.</item>
/// </list>
/// Development may use the default (per-user) key ring; a configured certificate is still honoured there. Certificate passwords belong in
/// user-secrets or environment variables, never in committed files. The key directory should additionally be ACL-restricted to the service account.
/// </summary>
public static class DataProtectionSetup
{
    public const string ApplicationName = "YapiMarket";
    public const string KeysPathKey = "DataProtection:KeysPath";
    public const string CertificatePathKey = "DataProtection:Certificate:Path";
    public const string CertificatePasswordKey = "DataProtection:Certificate:Password";
    public const string CertificateThumbprintKey = "DataProtection:Certificate:Thumbprint";
    public const string CertificateStoreLocationKey = "DataProtection:Certificate:StoreLocation";

    public static IServiceCollection AddApiDataProtection(this IServiceCollection services, IConfiguration configuration, bool isDevelopment) =>
        services.AddApiDataProtection(configuration, isDevelopment, OperatingSystem.IsWindows());

    /// <param name="isWindows">Seam for tests: the behaviour of a non-Windows host can be exercised on Windows.</param>
    public static IServiceCollection AddApiDataProtection(this IServiceCollection services, IConfiguration configuration, bool isDevelopment, bool isWindows)
    {
        var builder = services.AddDataProtection().SetApplicationName(ApplicationName);
        var path = configuration[KeysPathKey];
        var hasPath = !string.IsNullOrWhiteSpace(path);
        if (hasPath)
        {
            builder.PersistKeysToFileSystem(new DirectoryInfo(path!));
        }
        else if (!isDevelopment)
        {
            // Without a persisted ring every restart would invalidate all web sessions and antiforgery tokens (and a scale-out would break them).
            throw new InvalidOperationException(
                $"Configuration '{KeysPathKey}' is required outside Development (a directory outside the repository; restrict it to the service account).");
        }

        var certificate = LoadCertificate(configuration);
        if (certificate is not null)
        {
            builder.ProtectKeysWithCertificate(certificate);
        }
        else if (!isDevelopment)
        {
            if (!isWindows)
            {
                throw new InvalidOperationException(
                    "Outside Development on a non-Windows host the Data Protection key ring must be encrypted with a certificate: configure "
                    + $"'{CertificatePathKey}' (+ '{CertificatePasswordKey}' from user-secrets or environment) or '{CertificateThumbprintKey}'.");
            }

            if (OperatingSystem.IsWindows())
            {
                builder.ProtectKeysWithDpapi(protectToLocalMachine: false); // service account scope
            }
            else
            {
                throw new InvalidOperationException("DPAPI is only available on Windows; configure a Data Protection certificate instead.");
            }
        }

        return services;
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2? LoadCertificate(IConfiguration configuration)
    {
        var file = configuration[CertificatePathKey];
        var thumbprint = configuration[CertificateThumbprintKey];
        if (!string.IsNullOrWhiteSpace(file) && !string.IsNullOrWhiteSpace(thumbprint))
        {
            throw new InvalidOperationException($"Configure either '{CertificatePathKey}' or '{CertificateThumbprintKey}', not both.");
        }

        if (!string.IsNullOrWhiteSpace(file))
        {
            if (!File.Exists(file))
            {
                throw new InvalidOperationException($"Data Protection certificate file configured in '{CertificatePathKey}' was not found.");
            }

            try
            {
                var certificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12FromFile(
                    file, configuration[CertificatePasswordKey]);
                return certificate.HasPrivateKey
                    ? certificate
                    : throw new InvalidOperationException("The Data Protection certificate has no private key.");
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                throw new InvalidOperationException(
                    $"The Data Protection certificate could not be opened; check '{CertificatePathKey}' and '{CertificatePasswordKey}'.");
            }
        }

        if (!string.IsNullOrWhiteSpace(thumbprint))
        {
            var location = Enum.TryParse<System.Security.Cryptography.X509Certificates.StoreLocation>(
                configuration[CertificateStoreLocationKey], ignoreCase: true, out var parsed)
                ? parsed
                : System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser;
            using var store = new System.Security.Cryptography.X509Certificates.X509Store(
                System.Security.Cryptography.X509Certificates.StoreName.My, location);
            store.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadOnly);
            var found = store.Certificates.Find(
                System.Security.Cryptography.X509Certificates.X509FindType.FindByThumbprint, thumbprint, validOnly: false);
            return found.Count == 1 && found[0].HasPrivateKey
                ? found[0]
                : throw new InvalidOperationException($"No certificate with a private key matches '{CertificateThumbprintKey}' in the {location} store.");
        }

        return null;
    }
}


/// <summary>
/// Which startup-integrity findings (<see cref="StartupIntegrityCheck"/> codes) the host tolerates. A code-level seam on purpose: it is NEVER a
/// configuration key or environment variable, so an operator cannot switch the ADR-042 D-4 checks off. Production registers
/// <see cref="StrictStartupIntegrityPolicy"/> (nothing tolerated); the LocalDB test host, whose login is db_owner, replaces it to tolerate exactly
/// the two permission findings.
/// </summary>
public interface IStartupIntegrityPolicy
{
    bool Tolerates(string findingCode);
}

/// <summary>The production default: every finding counts.</summary>
public sealed class StrictStartupIntegrityPolicy : IStartupIntegrityPolicy
{
    public bool Tolerates(string findingCode) => false;
}

/// <summary>
/// Startup checks that run before the server starts listening (<see cref="IHostedLifecycleService.StartingAsync"/>): the auth ports must
/// resolve (the Infrastructure registration is a factory, which ValidateOnBuild does not inspect), READ_COMMITTED_SNAPSHOT must be ON
/// (ADR-011) and the stock integrity checks of ADR-042 D-4/D-3 must pass (no pending migration, append-only trigger enabled, runtime login
/// without owner rights and without UPDATE/DELETE/ALTER on the ledger, every variant has its balance rows). Failure aborts startup outside
/// Development; in Development findings are warnings. Findings the <see cref="IStartupIntegrityPolicy"/> tolerates are logged as warnings.
/// Not part of the <c>--seed-demo</c> path, which never builds the host.
/// </summary>
public sealed class StartupChecks(IServiceProvider services, ILogger<StartupChecks> logger, IHostEnvironment environment, IStartupIntegrityPolicy policy)
    : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        foreach (var service in new[]
                 {
                     typeof(IUserAuthenticator), typeof(IAuthSessionStore), typeof(LoginWithCookie), typeof(IssueTokens),
                     typeof(RefreshTokens), typeof(RevokeToken), typeof(Logout), typeof(SessionValidator), typeof(IAccessTokenIssuer),
                 })
        {
            _ = sp.GetRequiredService(service); // throws "Unable to resolve service ..." naming the missing registration
        }

        var db = sp.GetRequiredService<YapiMarketDbContext>();
        bool rcsi;
        try
        {
            rcsi = await DatabaseSettingsCheck.IsReadCommittedSnapshotOnAsync(db, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogCritical(ex, "Startup check failed: the database could not be queried for READ_COMMITTED_SNAPSHOT (ADR-011).");
            throw;
        }

        if (!rcsi)
        {
            logger.LogCritical(
                "READ_COMMITTED_SNAPSHOT is OFF for the connected database (ADR-011). Refusing to start: stop the API, close other connections and run "
                + "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE (see apps/api/README.md).");
            throw new InvalidOperationException("READ_COMMITTED_SNAPSHOT is OFF for the connected database (ADR-011); startup aborted.");
        }

        // Same rule as StartupIntegrityCheck.EnforceAsync (Development warns, everything else throws), applied after the tolerance policy,
        // which EnforceAsync has no hook for.
        var findings = await StartupIntegrityCheck.RunAsync(db, cancellationToken);
        var blocking = new List<IntegrityFinding>();
        foreach (var finding in findings)
        {
            if (policy.Tolerates(finding.Code))
            {
                logger.LogWarning("Startup integrity check tolerated by policy {Code}: {Message}", finding.Code, finding.Message);
            }
            else if (environment.IsDevelopment())
            {
                logger.LogWarning("Startup integrity check (Development, not fatal) {Code}: {Message}", finding.Code, finding.Message);
            }
            else
            {
                blocking.Add(finding);
            }
        }

        if (blocking.Count > 0)
        {
            var text = string.Join("; ", blocking.Select(f => $"{f.Code}: {f.Message}"));
            logger.LogCritical("Startup integrity check failed, refusing to start: {Findings}", text);
            throw new InvalidOperationException("Startup integrity check failed: " + text);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

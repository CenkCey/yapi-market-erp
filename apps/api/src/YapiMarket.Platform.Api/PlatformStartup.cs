using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Platform.Infrastructure;

namespace YapiMarket.Platform.Api;

/// <summary>
/// Startup refusals of the vendor host (ADR-057 P3 brief "DB principal", "Auth"), active in every environment:
/// 1 outside Development the host refuses to start unless <c>PlatformAuth:RequireMfa</c> is true (false is a failure) AND <c>PlatformHost:AllowOutsideDevelopment</c> is true; 2 at least one endpoint, all of them <c>https://</c> on a LOOPBACK host
/// (localhost, 127.0.0.1, [::1]); no <c>HTTP_PORTS</c>/<c>HTTPS_PORTS</c> (those bind every interface); 3 the platform Data Protection key path <c>PlatformDataProtection:KeysPath</c> is REQUIRED and must differ from the company
/// <c>DataProtection:KeysPath</c> and from the default per-user ring folder (an unset path would silently share the company Development ring). Messages name configuration keys only.
/// </summary>
public sealed class PlatformStartupGuard(IConfiguration configuration, IHostEnvironment environment, IServer server, ILogger<PlatformStartupGuard> logger) : IHostedLifecycleService
{
    public static string? Validate(IConfiguration configuration, string environmentName)
    {
        var requireMfa = !bool.TryParse(configuration["PlatformAuth:RequireMfa"], out var configured) || configured; // default true
        if (!string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase))
        {
            if (!requireMfa)
            {
                return "PlatformAuth:RequireMfa must be true outside Development (TOTP MFA is mandatory, ADR-057).";
            }

            if (!bool.TryParse(configuration["PlatformHost:AllowOutsideDevelopment"], out var allowed) || !allowed)
            {
                return "The platform host only starts outside Development when PlatformHost:AllowOutsideDevelopment is true (TOTP MFA is enforced; deployment is still an open decision, ADR-057).";
            }
        }

        var any = false;
        foreach (var endpoint in configuration.GetSection("Kestrel:Endpoints").GetChildren())
        {
            if (endpoint["Url"] is { Length: > 0 } url)
            {
                if (!IsLoopbackHttps(url)) return "Kestrel:Endpoints:*:Url must be an https:// loopback address (localhost, 127.0.0.1 or [::1]).";
                any = true;
            }
        }

        if (configuration["urls"] is { Length: > 0 } urls)
        {
            foreach (var entry in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!IsLoopbackHttps(entry)) return "The 'urls' setting must contain https:// loopback addresses only.";
                any = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(configuration["http_ports"]) || !string.IsNullOrWhiteSpace(configuration["https_ports"]))
        {
            return "HTTP_PORTS/HTTPS_PORTS are set; they bind every interface. The platform host listens on loopback only.";
        }

        if (!any)
        {
            return "No endpoint is configured: set Kestrel:Endpoints:Https:Url to https://localhost:5101 (Kestrel would otherwise fall back to plain HTTP).";
        }

        var own = configuration[PlatformConstants.KeysPathKey];
        var company = configuration[PlatformConstants.CompanyKeysPathKey];
        if (string.IsNullOrWhiteSpace(own))
        {
            return $"{PlatformConstants.KeysPathKey} is required: without it the host would use the default per-user key ring, which the company host shares in Development.";
        }

        if (!string.IsNullOrWhiteSpace(company) && SamePath(own, company))
        {
            return $"{PlatformConstants.KeysPathKey} must differ from {PlatformConstants.CompanyKeysPathKey}: the two hosts must not share a key ring.";
        }

        if (DefaultRingFolders().Any(d => SamePath(own, d)))
        {
            return $"{PlatformConstants.KeysPathKey} must not be the default per-user Data Protection folder (the company host uses it in Development).";
        }

        return null;
    }

    /// <summary>Where ASP.NET Core keeps the default key ring (Windows: %LOCALAPPDATA%ASP.NETDataProtection-Keys; Linux and macOS: ~/.aspnet/DataProtection-Keys).</summary>
    internal static IEnumerable<string> DefaultRingFolders()
    {
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ASP.NET", "DataProtection-Keys");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aspnet", "DataProtection-Keys");
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    internal static bool IsLoopbackHttps(string address) =>
        Uri.TryCreate(address.Trim().Replace("*", "x", StringComparison.Ordinal), UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host is "localhost" or "127.0.0.1" or "[::1]" or "::1";

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        if (Validate(configuration, environment.EnvironmentName) is { } error)
        {
            logger.LogCritical("Platform startup guard failed: {Reason}", error);
            throw new InvalidOperationException("Platform startup guard failed: " + error);
        }

        return Task.CompletedTask;
    }

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses is not null && addresses.Any(a => !IsLoopbackHttps(a)))
        {
            logger.LogCritical("Platform startup guard failed: the server is listening on a non-loopback or non-HTTPS address. Stopping.");
            throw new InvalidOperationException("Platform startup guard failed: the server is listening on a non-loopback or non-HTTPS address.");
        }

        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// DB principal check (every environment): the principal must not be sysadmin or db_owner, must be a member of role YapiMarketPlatform and must not SELECT any dbo
/// table. Outside Development a problem stops startup; in Development (LocalDB Windows authentication is dbo) it is a warning only, the EXECUTE AS tests prove the grants.
/// </summary>
public sealed class PlatformPrincipalGuard(IServiceScopeFactory scopes, IHostEnvironment environment, ILogger<PlatformPrincipalGuard> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var problems = await PlatformPrincipalCheck.EvaluateAsync(db, cancellationToken);
        if (problems.Count == 0)
        {
            return;
        }

        if (!environment.IsDevelopment())
        {
            logger.LogCritical("Platform DB principal check failed: {Problems}", string.Join(" ", problems));
            throw new InvalidOperationException("Platform DB principal check failed: " + string.Join(" ", problems));
        }

        logger.LogWarning("Platform DB principal check (warning in Development only): {Problems}", string.Join(" ", problems));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace YapiMarket.Api.Http;

/// <summary>
/// HTTPS-only guard (ADR-038, P4 finding L1), active in EVERY environment including Development. Kestrel silently falls back to
/// <c>http://localhost:5000</c> when no endpoint is configured (for example when the process was started with a wrong content root so
/// that <c>appsettings.json</c> was not found), which would serve tokens and cookies over plain HTTP.
/// <list type="number">
/// <item><see cref="StartingAsync"/> (before the server listens): the configuration must contain at least one HTTPS endpoint
/// (<c>Kestrel:Endpoints:*:Url</c>, or <c>urls</c>/<c>ASPNETCORE_URLS</c>) and no HTTP one: every Kestrel endpoint URL and every entry of
/// <c>urls</c> must be <c>https://</c>, and <c>HTTP_PORTS</c> must be empty. Failure aborts startup; messages name configuration keys only.</item>
/// <item><see cref="StartedAsync"/> (defence in depth): every address the server actually bound must be HTTPS, otherwise a critical
/// log entry is written and startup fails.</item>
/// </list>
/// Registered by the normal host only; the <c>--seed-demo</c> and <c>--create-manager</c> commands never build the host.
/// </summary>
public sealed class HttpsOnlyGuard(IConfiguration configuration, IServer server, ILogger<HttpsOnlyGuard> logger) : IHostedLifecycleService
{
    /// <summary>Returns null when the configuration binds HTTPS only, otherwise a message that names only configuration keys.</summary>
    public static string? Validate(IConfiguration configuration)
    {
        var httpsConfigured = false;

        foreach (var endpoint in configuration.GetSection("Kestrel:Endpoints").GetChildren())
        {
            var url = endpoint["Url"];
            if (string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            if (!IsHttps(url))
            {
                return "Kestrel:Endpoints:*:Url contains a non-HTTPS address; only HTTPS endpoints are allowed.";
            }

            httpsConfigured = true;
        }

        var urls = configuration["urls"];
        if (!string.IsNullOrWhiteSpace(urls))
        {
            foreach (var entry in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!IsHttps(entry))
                {
                    return "The 'urls' setting (ASPNETCORE_URLS / --urls) contains a non-HTTPS address; only HTTPS addresses are allowed.";
                }

                httpsConfigured = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(configuration["http_ports"]))
        {
            return "The 'HTTP_PORTS' setting (ASPNETCORE_HTTP_PORTS) is set; plain HTTP listeners are not allowed.";
        }

        return httpsConfigured
            ? null
            : "No HTTPS endpoint is configured: set Kestrel:Endpoints:Https:Url (appsettings.json is read from the content root; check the working directory) or 'urls' to an https:// address. "
              + "Without it Kestrel would fall back to plain HTTP.";
    }

    private static bool IsHttps(string address) => address.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        if (Validate(configuration) is { } error)
        {
            logger.LogCritical("HTTPS-only startup guard failed: {Reason}", error);
            throw new InvalidOperationException("HTTPS-only startup guard failed: " + error);
        }

        return Task.CompletedTask;
    }

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses is not null && addresses.Any(a => !IsHttps(a)))
        {
            logger.LogCritical("HTTPS-only startup guard failed: the server is listening on a non-HTTPS address. Stopping.");
            throw new InvalidOperationException("HTTPS-only startup guard failed: the server is listening on a non-HTTPS address.");
        }

        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

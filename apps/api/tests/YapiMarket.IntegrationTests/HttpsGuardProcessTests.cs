using System.Diagnostics;
using System.Security.Cryptography;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// The real built Api started as a process, reproducing a live finding (L1): a wrong content root means no appsettings.json, and
/// Kestrel would fall back to http://localhost:5000. The guard must stop the process before it listens. No database is touched
/// (the guard runs first), and nothing binds a port because the host never starts.
/// </summary>
[Trait("Category", "LocalDb")]
public class HttpsGuardProcessTests
{
    private readonly string _dbName = "YapiMarket_Test_guard_" + Guid.NewGuid().ToString("N");

    private async Task<(int ExitCode, string Output)> RunAsync(string environment, Dictionary<string, string> extraEnvironment)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetTempPath(), // wrong content root: appsettings.json is NOT found
        };
        psi.ArgumentList.Add(CreateManagerProcessTests.ApiDllPath());
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = environment;
        psi.Environment.Remove("DOTNET_ENVIRONMENT");
        psi.Environment.Remove("ASPNETCORE_URLS");
        psi.Environment.Remove("DOTNET_URLS");
        psi.Environment["APPDATA"] = Path.Combine(Path.GetTempPath(), "ym-no-secrets"); // hide the developer user-secrets (Development loads them, e.g. a LAN HTTPS endpoint)
        psi.Environment["ConnectionStrings__YapiMarket"] =
            $@"Server=(localdb)\MSSQLLocalDB;Database={_dbName};Trusted_Connection=True;TrustServerCertificate=True";
        psi.Environment["Auth__Jwt__Issuer"] = "guard-test";
        psi.Environment["Auth__Jwt__Audience"] = "guard-test";
        psi.Environment["Auth__Jwt__Keys__0__Kid"] = "k1";
        psi.Environment["Auth__Jwt__Keys__0__Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        psi.Environment["Auth__Jwt__Keys__0__Active"] = "true";
        foreach (var (key, value) in extraEnvironment) psi.Environment[key] = value;

        using var process = Process.Start(psi)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true); // the guard did not stop the host: fail instead of hanging
            throw;
        }

        return (process.ExitCode, await stdout + "\n" + await stderr);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task Missing_appsettings_does_not_fall_back_to_plain_http_the_process_refuses_to_start(string environment)
    {
        var (code, output) = await RunAsync(environment, new()
        {
            ["DataProtection__KeysPath"] = Path.Combine(Path.GetTempPath(), "ym-dp-guard-" + Guid.NewGuid().ToString("N")),
            ["DataProtection__Certificate__Path"] = "", // irrelevant: the guard fails first
        });

        Assert.NotEqual(0, code);
        Assert.Contains("HTTPS-only startup guard failed", output);
        Assert.Contains("Kestrel:Endpoints:Https:Url", output);
        Assert.DoesNotContain("Now listening on: http://", output);
        Assert.False(await CreateManagerCommandTests.DatabaseExistsAsync(_dbName));
    }

    [Fact]
    public async Task Aspnetcore_urls_with_http_is_refused_even_with_a_valid_https_endpoint_configured()
    {
        var (code, output) = await RunAsync("Development", new()
        {
            ["ASPNETCORE_URLS"] = "http://127.0.0.1:5999",
            ["Kestrel__Endpoints__Https__Url"] = "https://127.0.0.1:5998",
        });

        Assert.NotEqual(0, code);
        Assert.Contains("HTTPS-only startup guard failed", output);
        Assert.Contains("urls", output);
        Assert.DoesNotContain("Now listening on", output);
        Assert.False(await CreateManagerCommandTests.DatabaseExistsAsync(_dbName));
    }
}

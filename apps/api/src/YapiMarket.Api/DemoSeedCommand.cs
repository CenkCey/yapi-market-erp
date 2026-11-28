using Microsoft.EntityFrameworkCore;
using YapiMarket.Infrastructure;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Persistence.Seed;

namespace YapiMarket.Api;

/// <summary>
/// Development-only maintenance command: <c>dotnet run --project src/YapiMarket.Api -- --seed-demo</c> (ASPNETCORE_ENVIRONMENT=Development).
/// Applies pending migrations to ConnectionStrings:YapiMarket, runs the idempotent demo catalog seeder, then exits without starting
/// the web server. It does not register authentication, so Auth:Jwt settings are NOT required. Any other environment refuses with a
/// non-zero exit code before any configuration or database is touched. Normal runs never migrate or seed.
/// </summary>
public static class DemoSeedCommand
{
    public const string Argument = "--seed-demo";

    public const int Ok = 0;
    public const int RefusedWrongEnvironment = 2;
    public const int MissingConnectionString = 3;
    public const int Failed = 4;

    public static async Task<int> RunAsync(string environmentName, IConfiguration configuration, TextWriter log, CancellationToken ct = default)
    {
        if (!string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase))
        {
            await log.WriteLineAsync(
                $"{Argument} refused: it only runs when the environment is '{Environments.Development}' (current: '{environmentName}'). No database was touched.");
            return RefusedWrongEnvironment;
        }

        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString(DependencyInjection.ConnectionStringName)))
        {
            await log.WriteLineAsync($"{Argument} failed: connection string '{DependencyInjection.ConnectionStringName}' is not configured.");
            return MissingConnectionString;
        }

        try
        {
            await using var provider = new ServiceCollection().AddInfrastructure(configuration).BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<YapiMarketDbContext>();

            // Retrying execution strategy (ADR-011): run the whole unit so it can be retried together.
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
                if (pending.Count == 0)
                {
                    await log.WriteLineAsync("Migrations: none pending.");
                }
                else
                {
                    await db.Database.MigrateAsync(ct);
                    await log.WriteLineAsync($"Migrations applied ({pending.Count}): {string.Join(", ", pending)}");
                }

                var seeded = await DemoCatalogSeeder.SeedAsync(db, ct);
                await log.WriteLineAsync(seeded
                    ? "Demo catalog seeded."
                    : "Demo catalog seed skipped: catalog data already exists.");
            });

            return Ok;
        }
        catch (Exception ex)
        {
            await log.WriteLineAsync($"{Argument} failed: {ex.Message}");
            return Failed;
        }
    }
}

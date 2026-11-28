using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace YapiMarket.Infrastructure.Persistence;

/// <summary>Used by dotnet-ef, model tests and test support only. LocalDB, Windows authentication, no secrets.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<YapiMarketDbContext>
{
    public const string DesignTimeConnectionString =
        @"Server=(localdb)\MSSQLLocalDB;Database=YapiMarket_Dev;Trusted_Connection=True;TrustServerCertificate=True";

    public YapiMarketDbContext CreateDbContext(string[] args) => CreateDbContext(DesignTimeConnectionString);

    public static YapiMarketDbContext CreateDbContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<YapiMarketDbContext>()
            .UseSqlServer(connectionString)
            .Options;
        return new YapiMarketDbContext(options);
    }
}

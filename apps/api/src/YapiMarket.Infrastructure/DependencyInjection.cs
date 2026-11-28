using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure;

public static class DependencyInjection
{
    public const string ConnectionStringName = "YapiMarket";

    /// <summary>Retries after the first attempt of the EF execution strategy (ADR-045 M2).</summary>
    public const int MaxRetryCount = 3;

    /// <summary>Upper bound of one backoff delay of the EF execution strategy (ADR-045 M2).</summary>
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Registers the DbContext, the catalog queries and the auth ports (ADR-038).
    /// <para>The host must additionally register (Infrastructure does not bind or create them): validated singletons
    /// <see cref="AuthLockoutOptions"/> (and <see cref="AuthSessionOptions"/> for the use cases) and an
    /// <see cref="ISecurityEventLog"/>. <see cref="TimeProvider"/> defaults to <see cref="TimeProvider.System"/> when absent.</para>
    /// </summary>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString(ConnectionStringName)
            ?? throw new InvalidOperationException(
                $"Connection string '{ConnectionStringName}' is not configured.");

        // Fails fast at startup on a malformed or too-low value (ADR-038 D16).
        var iterationCount = PasswordHashing.ReadIterationCount(configuration[PasswordHashing.IterationCountKey]);

        services.AddDbContext<YapiMarketDbContext>(options => options.UseSqlServer(
            connectionString,
            // ADR-011: transient-failure retry is enabled. IMPORTANT for later slices: with a retrying
            // execution strategy, a user-initiated transaction (BeginTransaction, UPDLOCK stock locking,
            // movement + balance writes) MUST run inside
            //   db.Database.CreateExecutionStrategy().ExecuteAsync(async () => { await using var tx = ...; ... });
            // so the whole unit is retried together; otherwise EF throws InvalidOperationException.
            // ADR-045 M2: small budget so a contended write answers 503 SERVICE_BUSY within seconds (worst case ~3 x 2 s of backoff
            // plus per-attempt lock waits), not the default 6 retries / 30 s. Default transient error list is kept (1205 deadlock included).
            sql => sql.EnableRetryOnFailure(MaxRetryCount, MaxRetryDelay, errorNumbersToAdd: null)));

        services.AddScoped<YapiMarket.Application.Catalog.ICatalogQueries, Catalog.CatalogQueries>();

        services.AddScoped<YapiMarket.Application.Catalog.ICatalogWriteStore, Catalog.EfCatalogWriteStore>();
        services.AddScoped<YapiMarket.Application.Catalog.ICatalogAttributeStore, Catalog.EfCatalogAttributeStore>();
        services.AddScoped<YapiMarket.Application.Catalog.ICatalogShelfStore, Catalog.EfCatalogShelfStore>();
        services.AddScoped<YapiMarket.Application.Catalog.ISupplierStore, Catalog.EfSupplierStore>();

        // Stock core (ERP-006a, ADR-039/040/041). All scoped on the request's DbContext so ledger, repository and idempotency store
        // share the caller's transaction.
        services.AddScoped<YapiMarket.Application.Stock.IStockLedger, Stock.StockLedger>();
        services.AddScoped<YapiMarket.Application.Stock.IOpeningBalanceRepository, Stock.OpeningBalanceRepository>();
        services.AddScoped<YapiMarket.Application.Stock.IVariantQuantityRules, Stock.VariantQuantityRules>();
        services.AddScoped<YapiMarket.Application.Stock.IStockReadQueries, Stock.StockReadQueries>();
        services.AddScoped<YapiMarket.Application.Stock.IIdempotencyStore>(sp => new Stock.IdempotencyStore(sp.GetRequiredService<YapiMarketDbContext>()));
        services.AddScoped<YapiMarket.Application.Stock.ITransactionRunner, Stock.EfTransactionRunner>();
        // Sales (ERP-006b, ADR-048). The EF mapping of Sale/SaleLine is added by the persistence layer; until then these ports cannot run against a database.
        services.AddScoped<YapiMarket.Application.Stock.ISaleRepository, Stock.SaleRepository>();
        services.AddScoped<YapiMarket.Application.Stock.ISaleVariantReader, Stock.SaleVariantReader>();
        services.AddScoped<YapiMarket.Application.Stock.ISaleReadQueries, Stock.SaleReadQueries>();
        services.AddScoped<YapiMarket.Application.Stock.IDashboardReadQueries, Stock.DashboardReadQueries>();
        services.AddScoped<YapiMarket.Application.Stock.IReportReadQueries, Stock.ReportReadQueries>();
        // Stock counts (ERP-006b slice 2, ADR-024, ADR-048). The EF mapping of StockCount/StockCountLine is added by the persistence layer; until then these ports cannot run against a database.
        services.AddScoped<YapiMarket.Application.Stock.IStockCountRepository, Stock.StockCountRepository>();
        services.AddScoped<YapiMarket.Application.Stock.IStockCountVariantReader, Stock.StockCountVariantReader>();
        services.AddScoped<YapiMarket.Application.Stock.IStockCountReadQueries, Stock.StockCountReadQueries>();

        // Automatic shelf replenishment (ERP-007 S1, ADR-049 amendment 1): the evaluator store, the edit/cancel repository and the read port.
        services.AddScoped<YapiMarket.Application.Stock.IReplenishmentEvaluatorStore, Stock.ReplenishmentEvaluatorStore>();
        services.AddScoped<YapiMarket.Application.Stock.IReplenishmentRepository, Stock.ReplenishmentRepository>();
        services.AddScoped<YapiMarket.Application.Stock.IReplenishmentReadQueries, Stock.ReplenishmentReadQueries>();

        // Procurement requests (ERP-008 S2, ADR-050): the warehouse rule store, the edit repository and the read port.
        services.AddScoped<YapiMarket.Application.Stock.IProcurementEvaluatorStore, Stock.ProcurementEvaluatorStore>();
        services.AddScoped<YapiMarket.Application.Stock.IProcurementRepository, Stock.ProcurementRepository>();
        services.AddScoped<YapiMarket.Application.Stock.IProcurementReadQueries, Stock.ProcurementReadQueries>();

        // Purchase orders (ERP-008 S3, ADR-050): the approve/close repository and the read port.
        services.AddScoped<YapiMarket.Application.Stock.IPurchaseOrderRepository, Stock.PurchaseOrderRepository>();
        services.AddScoped<YapiMarket.Application.Stock.IGoodsReceiptRepository, Stock.PurchaseOrderRepository>();
        services.AddScoped<YapiMarket.Application.Stock.IPurchaseOrderReadQueries, Stock.PurchaseOrderReadQueries>();

        // Audit log (ADR-055): scoped on the request's DbContext so the row shares the caller's transaction.
        services.AddScoped<YapiMarket.Application.Audit.IAuditLog, Audit.AuditLog>();
        services.AddScoped<YapiMarket.Application.Audit.IAuditReadQueries, Audit.AuditReadQueries>();

        services.AddScoped<YapiMarket.Application.Support.ISupportRequests, Support.EfSupportRequests>(); // ADR-057 P2

        // Auth ports (ADR-038). The hasher is stateless/thread-safe; the dummy hash is computed once on first resolution.
        // Not TryAdd: this explicit iteration count must win even if the host also called AddIdentityCore before us.
        services.AddSingleton<IPasswordHasher<AppUser>>(_ => PasswordHashing.CreateHasher(iterationCount));
        services.AddSingleton<DummyPasswordHash>();
        services.TryAddSingleton(TimeProvider.System);
        // Factory registration on purpose: until the host registers AuthLockoutOptions and ISecurityEventLog (Api, P3b) the container
        // must still build (ValidateOnBuild inspects constructors, not factories); a missing registration then fails loudly on first
        // resolution with the usual "Unable to resolve service" error instead of breaking unrelated endpoints at startup.
        services.AddScoped<IUserAuthenticator>(sp => new UserAuthenticator(
            sp.GetRequiredService<YapiMarketDbContext>(),
            sp.GetRequiredService<IPasswordHasher<AppUser>>(),
            sp.GetRequiredService<DummyPasswordHash>(),
            sp.GetRequiredService<AuthLockoutOptions>(),
            sp.GetRequiredService<ISecurityEventLog>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddScoped<IAuthSessionStore, AuthSessionStore>();
        services.AddScoped<ManagerAccountProvisioner>(); // ADR-038 D11 (amended): used by the Development-only --create-manager command
        services.AddScoped<IUserAdministration, UserAdministration>(); // ADR-055 S2

        return services;
    }
}

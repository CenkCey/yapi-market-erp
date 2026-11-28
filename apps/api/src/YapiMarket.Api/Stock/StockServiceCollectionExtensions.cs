using Microsoft.Extensions.DependencyInjection.Extensions;
using YapiMarket.Api.Http;
using YapiMarket.Application.Stock;

namespace YapiMarket.Api.Stock;

public static class StockServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Application handlers and the Api-side ports of the stock slice. The Infrastructure ports (ledger, repository, idempotency store,
    /// transaction runner, read queries) come from <c>AddInfrastructure</c>; <see cref="TimeProvider"/> from <c>AddApiAuth</c>.
    /// </summary>
    public static IServiceCollection AddStockApi(this IServiceCollection services)
    {
        services.AddScoped<OpeningBalanceHandlers>();
        services.AddScoped<SaleHandlers>();
        services.AddScoped<StockCountHandlers>();
        services.AddSingleton<StoredResponseFactory>();
        services.AddSingleton<IStoredResponseFactory>(sp => sp.GetRequiredService<StoredResponseFactory>());
        services.AddScoped<ReplenishmentHandlers>();
        services.AddScoped<ProcurementHandlers>();
        services.AddScoped<PurchaseOrderHandlers>(); // ADR-050 (ERP-008 S3)
        services.AddScoped<GoodsReceiptHandlers>(); // ADR-050 (ERP-008 S4)
        services.AddScoped<ShelfReplenishmentEvaluator>(); // ADR-041 D11, ADR-048 D8, ADR-049 (ERP-007 S1)
        services.AddScoped<ProcurementEvaluator>(); // ADR-050 (ERP-008 S2)
        services.AddScoped<IStockThresholdEvaluator, StockThresholdEvaluator>(); // shelf rule first, then the warehouse rule
        services.AddSingleton<ICursorProtector, DataProtectionCursorProtector>();
        services.AddSingleton<StockMovementCursorCodec>();
        services.TryAddSingleton<IStartupIntegrityPolicy, StrictStartupIntegrityPolicy>(); // production default: tolerate nothing
        return services;
    }
}

using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Audit;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.Infrastructure.Support;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Persistence.Configurations;

namespace YapiMarket.Infrastructure.Persistence;

/// <summary>
/// One context, one migration stream (ADR-038 layering): catalog tables plus ASP.NET Core Identity
/// (Users, Roles, UserRoles) plus the custom session tables, so identity and domain writes can share a transaction.
/// </summary>
public class YapiMarketDbContext : IdentityDbContext<AppUser, AppRole, Guid>
{
    public YapiMarketDbContext(DbContextOptions<YapiMarketDbContext> options) : base(options) { }

    public DbSet<Unit> Units => Set<Unit>();
    public DbSet<Brand> Brands => Set<Brand>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<ProductFamily> ProductFamilies => Set<ProductFamily>();
    public DbSet<ProductVariant> ProductVariants => Set<ProductVariant>();
    public DbSet<AuthSession> AuthSessions => Set<AuthSession>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    // Stock core (ERP-006a). Balances change only through StockLedger; movements are append-only (trigger).
    public DbSet<StockLocation> Locations => Set<StockLocation>();
    public DbSet<StockBalance> StockBalances => Set<StockBalance>();
    public DbSet<StockMovement> StockMovements => Set<StockMovement>();
    public DbSet<OpeningBalance> OpeningBalances => Set<OpeningBalance>();
    public DbSet<OpeningBalanceLine> OpeningBalanceLines => Set<OpeningBalanceLine>();
    public DbSet<Sale> Sales => Set<Sale>();
    public DbSet<SaleLine> SaleLines => Set<SaleLine>();
    public DbSet<StockCount> StockCounts => Set<StockCount>();
    public DbSet<StockCountLine> StockCountLines => Set<StockCountLine>();
    public DbSet<ReplenishmentRequest> ReplenishmentRequests => Set<ReplenishmentRequest>();
    public DbSet<ReplenishmentEvent> ReplenishmentEvents => Set<ReplenishmentEvent>();
    public DbSet<ReplenishmentShipment> ReplenishmentShipments => Set<ReplenishmentShipment>();
    public DbSet<ProcurementRequestRow> ProcurementRequests => Set<ProcurementRequestRow>();
    public DbSet<ProcurementEventRow> ProcurementEvents => Set<ProcurementEventRow>();
    public DbSet<PurchaseOrderRow> PurchaseOrders => Set<PurchaseOrderRow>();
    public DbSet<PurchaseOrderLineRow> PurchaseOrderLines => Set<PurchaseOrderLineRow>();
    public DbSet<GoodsReceiptRow> GoodsReceipts => Set<GoodsReceiptRow>();
    public DbSet<GoodsReceiptLineRow> GoodsReceiptLines => Set<GoodsReceiptLineRow>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<SupportRequestRow> SupportRequests => Set<SupportRequestRow>();
    public DbSet<SupportMessageRow> SupportMessages => Set<SupportMessageRow>();
    public DbSet<SupportEventRow> SupportEvents => Set<SupportEventRow>();
    public DbSet<PlatformUserRow> PlatformUsers => Set<PlatformUserRow>();
    public DbSet<PlatformSessionRow> PlatformSessions => Set<PlatformSessionRow>();
    public DbSet<PlatformMfaChallengeRow> PlatformMfaChallenges => Set<PlatformMfaChallengeRow>();
    public DbSet<PlatformRecoveryCodeRow> PlatformRecoveryCodes => Set<PlatformRecoveryCodeRow>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    /// <summary>
    /// Set by <see cref="StockLedger"/> when a post returned anything but Posted: such a transaction must roll back (IStockLedger contract),
    /// so <see cref="EfTransactionRunner"/> refuses to commit it. Reset by the runner at the start of every attempt.
    /// </summary>
    internal bool LedgerRequiresRollback { get; set; }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.AddInterceptors(StockWriteGuardInterceptor.Instance); // ADR-042 D-1: on every context, no opt-out

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Identity first (Users, Roles, UserRoles + unused tables); our configurations below refine and rename it.
        base.OnModelCreating(modelBuilder);

        // Unused Identity tables are removed from the model (ADR-038: no claims, external logins, 2FA tokens or passkeys).
        // Ignoring them here, rather than relying on IdentityOptions.Stores.SchemaVersion, keeps the model identical for
        // every schema version the host may configure (version 3 would otherwise add a passkeys table).
        modelBuilder.Ignore<IdentityUserClaim<Guid>>();
        modelBuilder.Ignore<IdentityRoleClaim<Guid>>();
        modelBuilder.Ignore<IdentityUserLogin<Guid>>();
        modelBuilder.Ignore<IdentityUserToken<Guid>>();
        modelBuilder.Ignore<IdentityUserPasskey<Guid>>();

        // ADR-014/037: int sequence, MINVALUE 1. EF Core 10 has no fluent NO CACHE: the migration creates the sequence with raw SQL (NO CACHE).
        // START value is an assumption pending user confirmation.
        modelBuilder.HasSequence<int>(ProductVariantConfiguration.VariantIdSequence, "dbo")
            .StartsAt(ProductVariantConfiguration.VariantIdSequenceStart)
            .IncrementsBy(1)
            .HasMin(1)
            .HasMax(int.MaxValue)
            .IsCyclic(false);

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(YapiMarketDbContext).Assembly);
    }
}

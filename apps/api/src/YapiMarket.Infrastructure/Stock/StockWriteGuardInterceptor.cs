using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Audit;
using YapiMarket.Infrastructure.Support;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>Thrown by <see cref="StockWriteGuardInterceptor"/> when code tries to change stock tables through EF outside the ledger (ADR-042 D-1).</summary>
public sealed class StockWritePathViolationException : InvalidOperationException
{
    public StockWritePathViolationException(string message) : base(message) { }
}

/// <summary>
/// SaveChanges guard of the single stock write path (ADR-042 D-1, layer 2 of 3; the others are the internal <c>StockBalance.Apply</c> and the
/// source-scan architecture tests). Rejects, before any SQL is sent: Modified/Deleted <see cref="StockBalance"/>, Modified/Deleted/Added
/// <see cref="StockMovement"/> and Added <see cref="StockBalance"/> with a non-zero OnHand or Reserved. Allowed: Added zero balance rows
/// (<see cref="StockBalanceRows"/>, variant creation).
/// <para>Why no "permit" for the ledger: <see cref="StockLedger"/> writes with its own parameterised SQL on the caller's connection and
/// transaction and never goes through SaveChanges, so the guard cannot get in its way and has no bypass switch that could be abused.
/// Not covered by design: <c>ExecuteUpdate/ExecuteDelete</c> and raw SQL (source-scan tests) and anyone with direct SQL access (grants, D-4).</para>
/// Registered in <see cref="Persistence.YapiMarketDbContext"/>.OnConfiguring so every context, including test and design-time contexts, has it.
/// </summary>
public sealed class StockWriteGuardInterceptor : SaveChangesInterceptor
{
    public static readonly StockWriteGuardInterceptor Instance = new();

    private StockWriteGuardInterceptor() { }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Check(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Check(eventData.Context);
        return ValueTask.FromResult(result);
    }

    internal static void Check(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        context.ChangeTracker.DetectChanges();
        foreach (var entry in context.ChangeTracker.Entries<StockMovement>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            {
                throw new StockWritePathViolationException(
                    $"StockMovement {entry.State} through SaveChanges is not allowed: movements are written only by IStockLedger (ADR-010, ADR-042 D-1).");
            }
        }

        // ADR-055: audit events are append-only (Added is fine; trigger and grants v12 are the layers below).
        foreach (var entry in context.ChangeTracker.Entries<AuditEvent>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
            {
                throw new StockWritePathViolationException($"AuditEvent {entry.State} is not allowed: audit events are append-only (ADR-055).");
            }
        }

        // ADR-049: replenishment events are append-only (Added is fine; the DB trigger and grants are the layers below).
        foreach (var entry in context.ChangeTracker.Entries<ReplenishmentEvent>())
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
            {
                throw new StockWritePathViolationException($"ReplenishmentEvent {entry.State} is not allowed: events are append-only (ADR-049 D3).");
            }
        }

        // ADR-050: procurement events and goods receipts (+ lines) are append-only; requests, orders and order lines are never deleted (grants and triggers are the layers below).
        foreach (var entry in context.ChangeTracker.Entries().Where(e => e.Entity is ProcurementEventRow or GoodsReceiptRow or GoodsReceiptLineRow))
        {
            if (entry.State is EntityState.Modified or EntityState.Deleted)
            {
                throw new StockWritePathViolationException($"{entry.Entity.GetType().Name} {entry.State} is not allowed: procurement events and goods receipts are append-only (ADR-050).");
            }
        }

        foreach (var entry in context.ChangeTracker.Entries().Where(e => e.Entity is ProcurementRequestRow or PurchaseOrderRow or PurchaseOrderLineRow))
        {
            if (entry.State == EntityState.Deleted)
            {
                throw new StockWritePathViolationException($"{entry.Entity.GetType().Name} Deleted is not allowed: procurement records are never deleted (ADR-050).");
            }
        }

        // ADR-057: support messages and events are append-only, support requests are never deleted (triggers and grants v14 are the layers below).
        foreach (var entry in context.ChangeTracker.Entries().Where(e => e.Entity is SupportMessageRow or SupportEventRow or SupportRequestRow))
        {
            if (entry.State == EntityState.Deleted || (entry.State == EntityState.Modified && entry.Entity is not SupportRequestRow))
            {
                throw new StockWritePathViolationException($"{entry.Entity.GetType().Name} {entry.State} is not allowed: support messages and events are append-only, requests are never deleted (ADR-057).");
            }
        }

        // ADR-049 amendment 3: shipments are never deleted and their immutable columns never change; status and the receipt/resolution columns move forward (the DB trigger checks the transition).
        foreach (var entry in context.ChangeTracker.Entries<ReplenishmentShipment>())
        {
            if (entry.State == EntityState.Deleted)
            {
                throw new StockWritePathViolationException("ReplenishmentShipment Deleted is not allowed: shipments are never deleted (ADR-049 amendment 3).");
            }

            if (entry.State == EntityState.Modified
                && entry.Properties.Any(p => p.IsModified && p.Metadata.Name is nameof(ReplenishmentShipment.Id) or nameof(ReplenishmentShipment.ReplenishmentRequestId)
                    or nameof(ReplenishmentShipment.VariantId) or nameof(ReplenishmentShipment.Quantity) or nameof(ReplenishmentShipment.ShippedAt) or nameof(ReplenishmentShipment.ShippedByUserId)))
            {
                throw new StockWritePathViolationException("ReplenishmentShipment Modified is not allowed for its identity, quantity and shipping columns (ADR-049 amendment 3).");
            }
        }

        foreach (var entry in context.ChangeTracker.Entries<StockBalance>())
        {
            switch (entry.State)
            {
                case EntityState.Modified or EntityState.Deleted:
                    throw new StockWritePathViolationException(
                        $"StockBalance {entry.State} through SaveChanges is not allowed: balances change only through IStockLedger (ADR-010, ADR-042 D-1).");
                case EntityState.Added when !entry.Entity.OnHand.IsZero || !entry.Entity.Reserved.IsZero:
                    throw new StockWritePathViolationException(
                        "A StockBalance can be added through SaveChanges only with zero OnHand and Reserved (ADR-042 D-1).");
            }
        }
    }
}

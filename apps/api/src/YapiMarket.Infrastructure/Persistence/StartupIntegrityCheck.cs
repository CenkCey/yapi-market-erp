using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using YapiMarket.Infrastructure.Persistence.Configurations;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.Infrastructure.Persistence;

/// <summary>One failed startup/health check. <see cref="Code"/> is stable (for logs and tests), <see cref="Message"/> is for operators.</summary>
public sealed record IntegrityFinding(string Code, string Message);

/// <summary>What the connected SQL principal can do to the append-only ledger, as the database reports it (effective permissions).</summary>
public sealed record LedgerHardeningProbe(bool TriggerEnabled, bool IsDbOwner, bool IsSysAdmin, bool CanUpdate, bool CanDelete, bool CanAlter);

/// <summary>
/// Startup/health checks of ADR-042 D-4 and D-3, read-only. Outside Development a finding is fatal (<see cref="EnforceAsync"/> throws, the host
/// must not start); in Development it is logged as a warning, because the dev login is db_owner and the dev database may be behind.
/// Checks: no pending migration; the append-only trigger exists and is enabled; the runtime principal is not db_owner/sysadmin and has no
/// UPDATE, DELETE or ALTER on <c>StockMovements</c> (ALTER also covers TRUNCATE, DROP and DISABLE TRIGGER); every variant has its three
/// balance rows. The grant script that makes the permission checks pass is <c>ops/db/001_runtime_grants.sql</c>.
/// </summary>
public static class StartupIntegrityCheck
{
    public const string PendingMigrations = "PENDING_MIGRATIONS";
    public const string TriggerMissingOrDisabled = "LEDGER_TRIGGER_MISSING_OR_DISABLED";
    public const string RuntimePrincipalIsOwner = "RUNTIME_PRINCIPAL_PRIVILEGED";
    public const string LedgerWritable = "LEDGER_UPDATE_DELETE_ALTER_GRANTED";
    public const string MissingBalanceRows = "VARIANTS_MISSING_BALANCE_ROWS";
    public const string ReplenishmentReservationMismatch = "REPLENISHMENT_RESERVATION_MISMATCH";
    public const string TransitMismatch = "TRANSIT_BALANCE_MISMATCH";
    public const string ShippedQuantityMismatch = "REPLENISHMENT_SHIPPED_MISMATCH";
    public const string PurchaseReceivedMismatch = "PURCHASE_RECEIVED_MISMATCH";
    public const string ClosedOrderOpenQuantity = "PURCHASE_CLOSED_ORDER_OPEN_QUANTITY";
    public const string OrphanPurchaseReceipt = "PURCHASE_RECEIPT_ORPHAN";

    private const string ProbeSql = $"""
        SELECT
            CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.triggers WHERE [name] = N'{StockMovementConfiguration.AppendOnlyTrigger}'
                                   AND [parent_id] = OBJECT_ID(N'[dbo].[StockMovements]') AND [is_disabled] = 0) THEN 1 ELSE 0 END AS bit) AS [TriggerEnabled],
            CAST(ISNULL(IS_MEMBER(N'db_owner'), 0) AS bit) AS [IsDbOwner],
            CAST(ISNULL(IS_SRVROLEMEMBER(N'sysadmin'), 0) AS bit) AS [IsSysAdmin],
            CAST(ISNULL(HAS_PERMS_BY_NAME(N'dbo.StockMovements', N'OBJECT', N'UPDATE'), 0) AS bit) AS [CanUpdate],
            CAST(ISNULL(HAS_PERMS_BY_NAME(N'dbo.StockMovements', N'OBJECT', N'DELETE'), 0) AS bit) AS [CanDelete],
            CAST(ISNULL(HAS_PERMS_BY_NAME(N'dbo.StockMovements', N'OBJECT', N'ALTER'), 0) AS bit) AS [CanAlter]
        """;

    public static async Task<LedgerHardeningProbe> ProbeAsync(DbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return (await db.Database.SqlQueryRaw<LedgerHardeningProbe>(ProbeSql).ToListAsync(ct)).Single(); // ToList: EF must not wrap the batch
    }

    /// <summary>Pure evaluation of a probe result (unit-testable without a database).</summary>
    public static IReadOnlyList<IntegrityFinding> Evaluate(LedgerHardeningProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var findings = new List<IntegrityFinding>();
        if (!probe.TriggerEnabled)
        {
            findings.Add(new(TriggerMissingOrDisabled, "The append-only trigger on StockMovements is missing or disabled (ADR-039 D5)."));
        }

        if (probe.IsDbOwner || probe.IsSysAdmin)
        {
            findings.Add(new(RuntimePrincipalIsOwner, "The runtime principal is db_owner or sysadmin; run the application with the least-privilege role of ops/db/001_runtime_grants.sql (ADR-042 D-4)."));
        }

        if (probe.CanUpdate || probe.CanDelete || probe.CanAlter)
        {
            findings.Add(new(LedgerWritable, "The runtime principal can UPDATE, DELETE or ALTER StockMovements (TRUNCATE, DROP and DISABLE TRIGGER need ALTER); apply the DENY of ops/db/001_runtime_grants.sql."));
        }

        return findings;
    }

    /// <summary>Runs all checks. Stops after the pending-migration finding because the stock tables may not exist yet.</summary>
    public static async Task<IReadOnlyList<IntegrityFinding>> RunAsync(DbContext db, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToArray();
        if (pending.Length > 0)
        {
            return [new(PendingMigrations, $"{pending.Length} migration(s) are not applied (first: {pending[0]}); apply them before starting this build.")];
        }

        var findings = Evaluate(await ProbeAsync(db, ct)).ToList();
        var missing = await StockIntegrityChecks.CountVariantsMissingBalanceRowsAsync(db, ct);
        if (missing > 0)
        {
            findings.Add(new(MissingBalanceRows, $"{missing} variant(s) lack a SHELF_AREA, WAREHOUSE or TRANSIT balance row (ADR-039 D4)."));
        }

        // ADR-049 D5: a mismatch means a reservation leaked or was lost; stock would be committed twice or not at all.
        var mismatches = await StockIntegrityChecks.FindReservationMismatchesAsync(db, ct);
        if (mismatches.Count > 0)
        {
            findings.Add(new(ReplenishmentReservationMismatch, $"{mismatches.Count} variant(s) have open replenishment reservations that differ from WAREHOUSE.Reserved (first: variant {mismatches[0].VariantId}, ADR-049 D5)."));
        }

        // ADR-049 amendment 3: goods in transit (or short and unresolved) must match TRANSIT, and request totals must match their shipments.
        var transit = await StockIntegrityChecks.FindTransitMismatchesAsync(db, ct);
        if (transit.Count > 0)
        {
            findings.Add(new(TransitMismatch, $"{transit.Count} variant(s) have a TRANSIT balance that differs from their in-transit and open-discrepancy shipments (first: variant {transit[0].VariantId}, ADR-049 amendment 3)."));
        }

        var shipped = await StockIntegrityChecks.FindShippedMismatchesAsync(db, ct);
        if (shipped.Count > 0)
        {
            findings.Add(new(ShippedQuantityMismatch, $"{shipped.Count} replenishment request(s) have a ShippedQuantity that differs from the sum of their shipments (first: request {shipped[0].RequestId}, ADR-049 amendment 3)."));
        }

        // ADR-050: received quantities of purchase-order lines must equal receipts and movements; a finished order holds no Incoming.
        var received = await StockIntegrityChecks.FindPurchaseReceivedMismatchesAsync(db, ct);
        if (received.Count > 0)
        {
            findings.Add(new(PurchaseReceivedMismatch, $"{received.Count} purchase order line(s) have a ReceivedQuantity that differs from their receipt lines or movements (first: line {received[0].LineId}, ADR-050)."));
        }

        var orphans = await StockIntegrityChecks.FindOrphanPurchaseReceiptsAsync(db, ct);
        if (orphans.Count > 0)
        {
            findings.Add(new(OrphanPurchaseReceipt, $"{orphans.Count} PURCHASE_RECEIPT movement(s) have no goods receipt line (first: movement {orphans[0].MovementId}, ADR-050)."));
        }

        var closedOpen = await StockIntegrityChecks.FindClosedOrdersWithOpenQuantityAsync(db, ct);
        if (closedOpen.Count > 0)
        {
            findings.Add(new(ClosedOrderOpenQuantity, $"{closedOpen.Count} finished purchase order(s) still have open quantity (first: order {closedOpen[0].OrderId}, ADR-050)."));
        }

        return findings;
    }

    /// <summary>Development: warnings. Everything else: throws <see cref="InvalidOperationException"/> when any check failed.</summary>
    public static async Task<IReadOnlyList<IntegrityFinding>> EnforceAsync(DbContext db, bool isDevelopment, ILogger logger, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(logger);
        var findings = await RunAsync(db, ct);
        if (findings.Count == 0)
        {
            return findings;
        }

        if (!isDevelopment)
        {
            throw new InvalidOperationException(
                "Startup integrity check failed: " + string.Join("; ", findings.Select(f => $"{f.Code}: {f.Message}")));
        }

        foreach (var finding in findings)
        {
            logger.LogWarning("Startup integrity check (Development, not fatal) {Code}: {Message}", finding.Code, finding.Message);
        }

        return findings;
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Inspects the EF model of the stock core (ERP-006a); no database connection is opened.</summary>
public sealed class StockModelTests : IDisposable
{
    private readonly YapiMarketDbContext _context = new DesignTimeDbContextFactory().CreateDbContext([]);
    private IModel Model => _context.GetService<IDesignTimeModel>().Model;

    public void Dispose() => _context.Dispose();

    private IEntityType Entity<T>() => Model.FindEntityType(typeof(T))!;

    private static string[] CheckNames(IEntityType e) => e.GetCheckConstraints().Select(c => c.Name!).Order(StringComparer.Ordinal).ToArray();

    [Theory]
    [InlineData(typeof(StockLocation), "StockLocations")]
    [InlineData(typeof(StockBalance), "StockBalances")]
    [InlineData(typeof(StockMovement), "StockMovements")]
    [InlineData(typeof(OpeningBalance), "OpeningBalances")]
    [InlineData(typeof(OpeningBalanceLine), "OpeningBalanceLines")]
    [InlineData(typeof(IdempotencyRecord), "IdempotencyRecords")]
    public void Stock_tables_are_plural_in_default_schema(Type type, string table)
    {
        var e = Model.FindEntityType(type)!;
        Assert.Equal(table, e.GetTableName());
        Assert.Null(e.GetSchema());
    }

    [Fact]
    public void Unit_AllowsFractionalQuantity_is_required_bit_with_default_false()
    {
        var p = Entity<Unit>().FindProperty(nameof(Unit.AllowsFractionalQuantity))!;
        Assert.False(p.IsNullable);
        Assert.Equal(false, p.GetDefaultValue());
    }

    [Fact]
    public void Location_ids_are_decoupled_from_enum_numerics_and_unique()
    {
        var ids = Enum.GetValues<StockLocationCode>().Select(StockLocationIds.ToId).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        foreach (var code in Enum.GetValues<StockLocationCode>())
        {
            Assert.Equal(code, StockLocationIds.FromId(StockLocationIds.ToId(code)));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => StockLocationIds.FromId(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => StockLocationIds.FromId(99));
        Assert.Throws<ArgumentOutOfRangeException>(() => StockLocationIds.ToId((StockLocationCode)0));
    }

    [Fact]
    public void Location_seed_has_one_row_per_domain_location_keyed_by_stored_id_and_wire_code()
    {
        var e = Entity<StockLocation>();
        var seed = e.GetSeedData().ToList();
        Assert.Equal(StockLocations.All.Count, seed.Count);
        Assert.Equal(8, seed.Count);
        Assert.Equal("LocationId", e.FindProperty(nameof(StockLocation.Code))!.GetColumnName());
        Assert.Equal("Code", e.FindProperty(nameof(StockLocation.WireCode))!.GetColumnName());
        Assert.Contains(e.GetIndexes(), i => i.IsUnique && i.Properties.Single().Name == nameof(StockLocation.WireCode));
        Assert.Equal(typeof(byte), e.FindProperty(nameof(StockLocation.Code))!.GetValueConverter()!.ProviderClrType);
    }

    [Fact]
    public void StockBalance_key_columns_types_rowversion_and_checks()
    {
        var e = Entity<StockBalance>();
        Assert.Equal(new[] { "VariantId", "Location" }, e.FindPrimaryKey()!.Properties.Select(p => p.Name).ToArray());
        Assert.Equal("LocationId", e.FindProperty(nameof(StockBalance.Location))!.GetColumnName());
        Assert.Equal("decimal(18,3)", e.FindProperty(nameof(StockBalance.OnHand))!.GetColumnType());
        Assert.Equal("decimal(18,3)", e.FindProperty(nameof(StockBalance.Reserved))!.GetColumnType());
        Assert.True(e.FindProperty(nameof(StockBalance.RowVersion))!.IsConcurrencyToken);
        Assert.Equal(
            new[]
            {
                "CK_StockBalances_Location_HoldsBalance", "CK_StockBalances_OnHand_NonNegative", "CK_StockBalances_Reserved_LessOrEqualOnHand",
                "CK_StockBalances_Reserved_NonNegative", "CK_StockBalances_Reserved_ZeroWhereNotAllowed",
            },
            CheckNames(e));
        Assert.Equal("[LocationId] NOT IN (1, 3) OR [Reserved] = 0", e.GetCheckConstraints().Single(c => c.Name!.EndsWith("ZeroWhereNotAllowed", StringComparison.Ordinal)).Sql);
        Assert.Equal("[LocationId] IN (1, 2, 3)", e.GetCheckConstraints().Single(c => c.Name!.EndsWith("HoldsBalance", StringComparison.Ordinal)).Sql);
    }

    [Fact]
    public void StockMovement_is_append_only_shaped_with_trigger_checks_and_filtered_unique_opening_index()
    {
        var e = Entity<StockMovement>();
        Assert.Equal("MovementId", e.FindProperty(nameof(StockMovement.Id))!.GetColumnName());
        Assert.Equal("FromLocationId", e.FindProperty(nameof(StockMovement.From))!.GetColumnName());
        Assert.Equal("ToLocationId", e.FindProperty(nameof(StockMovement.To))!.GetColumnName());
        Assert.Equal("decimal(18,3)", e.FindProperty(nameof(StockMovement.Quantity))!.GetColumnType());
        Assert.Equal(typeof(string), e.FindProperty(nameof(StockMovement.Type))!.GetValueConverter()!.ProviderClrType);

        var trigger = Assert.Single(e.GetDeclaredTriggers());
        Assert.Equal("TR_StockMovements_AppendOnly", trigger.ModelName);

        Assert.Contains("CK_StockMovements_Quantity_Positive", CheckNames(e));
        Assert.Contains("CK_StockMovements_From_To_Differ", CheckNames(e));
        Assert.Contains("CK_StockMovements_Opening_Shape", CheckNames(e));
        Assert.Contains("CK_StockMovements_OccurredAt_Utc", CheckNames(e));

        var opening = Assert.Single(e.GetIndexes(), i => i.GetDatabaseName() == "UX_StockMovements_Opening");
        Assert.True(opening.IsUnique);
        Assert.Equal("[MovementType] = 'OPENING'", opening.GetFilter());
        Assert.Equal(new[] { "VariantId", "To" }, opening.Properties.Select(p => p.Name).ToArray());

        // Reference value object columns.
        var reference = e.FindComplexProperty(nameof(StockMovement.Reference))!.ComplexType;
        Assert.Equal("ReferenceType", reference.FindProperty(nameof(MovementReference.Type))!.GetColumnName());
        Assert.Equal("ReferenceId", reference.FindProperty(nameof(MovementReference.Id))!.GetColumnName());
        Assert.Equal("ReferenceLineId", reference.FindProperty(nameof(MovementReference.LineId))!.GetColumnName());
        Assert.True(reference.FindProperty(nameof(MovementReference.LineId))!.IsNullable);
    }

    [Fact]
    public void Movement_foreign_keys_are_restrict_and_reversal_is_a_nullable_self_reference()
    {
        var e = Entity<StockMovement>();
        Assert.All(e.GetForeignKeys(), fk => Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior));
        var reversal = Assert.Single(e.GetForeignKeys(), fk => fk.Properties.Single().Name == nameof(StockMovement.ReversalOfMovementId));
        Assert.Equal(e, reversal.PrincipalEntityType);
        Assert.False(reversal.IsRequired);
    }

    [Fact]
    public void OpeningBalance_has_rowversion_revision_cascading_lines_and_audit_checks()
    {
        var e = Entity<OpeningBalance>();
        Assert.True(e.FindProperty(nameof(OpeningBalance.RowVersion))!.IsConcurrencyToken);
        Assert.False(e.FindProperty(nameof(OpeningBalance.Revision))!.IsNullable);
        Assert.Equal(typeof(string), e.FindProperty(nameof(OpeningBalance.Status))!.GetValueConverter()!.ProviderClrType);
        Assert.Contains("CK_OpeningBalances_Status_Audit_Consistent", CheckNames(e));

        var lines = Assert.Single(e.GetNavigations(), n => n.Name == nameof(OpeningBalance.Lines));
        Assert.True(lines.IsCollection);
        Assert.Equal(DeleteBehavior.Cascade, lines.ForeignKey.DeleteBehavior);
        Assert.True(lines.ForeignKey.IsRequired);

        var line = Entity<OpeningBalanceLine>();
        Assert.Equal("LineId", line.FindProperty(nameof(OpeningBalanceLine.Id))!.GetColumnName());
        Assert.Contains(line.GetIndexes(), i => i.IsUnique && i.Properties.Count == 3);
    }

    [Fact]
    public void Replenishment_tables_have_the_open_variant_filtered_unique_index_rowversion_and_the_events_trigger()
    {
        var request = Entity<ReplenishmentRequest>();
        Assert.Equal("ReplenishmentRequests", request.GetTableName());
        Assert.Equal("ReplenishmentRequestId", request.FindProperty(nameof(ReplenishmentRequest.Id))!.GetColumnName());
        Assert.True(request.FindProperty(nameof(ReplenishmentRequest.RowVersion))!.IsConcurrencyToken);
        Assert.Equal("decimal(18,3)", request.FindProperty(nameof(ReplenishmentRequest.Quantity))!.GetColumnType());
        Assert.Equal("decimal(18,3)", request.FindProperty(nameof(ReplenishmentRequest.InitialQuantity))!.GetColumnType());
        var open = Assert.Single(request.GetIndexes(), i => i.GetDatabaseName() == "UX_ReplenishmentRequests_Open_Variant");
        Assert.True(open.IsUnique);
        Assert.Equal("[IsOpen] = 1", open.GetFilter());
        Assert.Equal(new[] { "VariantId" }, open.Properties.Select(p => p.Name).ToArray());
        Assert.Contains("CK_ReplenishmentRequests_IsOpen_Matches_Status", CheckNames(request));
        Assert.All(request.GetForeignKeys(), fk => Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior));

        var events = Entity<ReplenishmentEvent>();
        Assert.Equal("ReplenishmentEvents", events.GetTableName());
        Assert.Equal("TR_ReplenishmentEvents_AppendOnly", Assert.Single(events.GetDeclaredTriggers()).ModelName);
        Assert.True(events.FindProperty(nameof(ReplenishmentEvent.ActorUserId))!.IsNullable);
        Assert.True(events.FindProperty(nameof(ReplenishmentEvent.OldQuantity))!.IsNullable);
        Assert.All(events.GetForeignKeys(), fk => Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior));
    }

    [Fact]
    public void Replenishment_s2_columns_shipments_and_checks_are_mapped_append_only_and_restrict_deletes()
    {
        var request = Entity<ReplenishmentRequest>();
        foreach (var name in new[] { "ReservedQuantity", "ShippedQuantity" })
        {
            var p = request.FindProperty(name)!;
            Assert.False(p.IsShadowProperty()); // real Domain properties since S2 backend (same names and column types)
            Assert.False(p.IsNullable);
            Assert.Equal("decimal(18,3)", p.GetColumnType());
        }

        Assert.True(request.FindProperty("PreparedAt")!.IsNullable);
        Assert.True(request.FindProperty("PreparedByUserId")!.IsNullable);
        Assert.Contains("CK_ReplenishmentRequests_Status_Quantities", CheckNames(request));
        Assert.Contains("CK_ReplenishmentRequests_Reserved_Shipped_Range", CheckNames(request));
        Assert.Contains("CK_ReplenishmentRequests_Prepared_Consistent", CheckNames(request));

        var events = Entity<ReplenishmentEvent>();
        Assert.True(events.FindProperty("Reason")!.IsNullable);
        Assert.Equal(500, events.FindProperty("Reason")!.GetMaxLength());
        Assert.True(events.FindProperty("ShipmentId")!.IsNullable);
        Assert.Contains("CK_ReplenishmentEvents_Reason", CheckNames(events));
        Assert.Contains("CK_ReplenishmentEvents_ShipmentId", CheckNames(events));

        var shipment = Entity<ReplenishmentShipment>();
        Assert.Equal("ReplenishmentShipments", shipment.GetTableName());
        Assert.Equal("ReplenishmentShipmentId", shipment.FindProperty(nameof(ReplenishmentShipment.Id))!.GetColumnName());
        Assert.True(shipment.FindProperty(nameof(ReplenishmentShipment.RowVersion))!.IsConcurrencyToken);
        Assert.Equal("decimal(18,3)", shipment.FindProperty(nameof(ReplenishmentShipment.Quantity))!.GetColumnType());
        Assert.Equal("TR_ReplenishmentShipments_AppendOnly", Assert.Single(shipment.GetDeclaredTriggers()).ModelName);
        Assert.Equal(["CK_ReplenishmentShipments_Quantity_Range", "CK_ReplenishmentShipments_Receipt_Shape", "CK_ReplenishmentShipments_ReceivedAt_Utc", "CK_ReplenishmentShipments_Resolution_Shape", "CK_ReplenishmentShipments_ResolvedAt_Utc", "CK_ReplenishmentShipments_ShippedAt_Utc", "CK_ReplenishmentShipments_Status"], CheckNames(shipment));
        Assert.Equal(5, shipment.GetForeignKeys().Count());
        Assert.All(shipment.GetForeignKeys(), fk => Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior));
        Assert.All(events.GetForeignKeys(), fk => Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior));
        Assert.All(request.GetForeignKeys(), fk => Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior));

        Assert.Contains("CK_StockMovements_TransferDispatch_Shape", CheckNames(Entity<StockMovement>()));
        Assert.Contains("CK_StockMovements_TransferLeg_Shape", CheckNames(Entity<StockMovement>()));
        var cancelled = request.FindProperty("CancelledQuantity")!; // ADR-049 amendment 3: shadow until the Domain gets the property (same name and type)
        Assert.False(cancelled.IsNullable);
        Assert.Equal("decimal(18,3)", cancelled.GetColumnType());
        Assert.True(shipment.FindProperty(nameof(ReplenishmentShipment.ReceivedQuantity))!.IsNullable);
        Assert.True(shipment.FindProperty(nameof(ReplenishmentShipment.ResolvedByUserId))!.IsNullable);
    }

    [Fact]
    public void IdempotencyRecord_key_is_case_sensitive_and_scoped_by_user_operation_key()
    {
        var e = Entity<IdempotencyRecord>();
        var key = e.FindProperty(nameof(IdempotencyRecord.Key))!;
        Assert.Equal("IdempotencyKey", key.GetColumnName());
        Assert.Equal("Latin1_General_100_BIN2", key.GetCollation());
        Assert.Equal(128, key.GetMaxLength());
        var unique = Assert.Single(e.GetIndexes(), i => i.IsUnique);
        Assert.Equal(new[] { "UserId", "Operation", "Key" }, unique.Properties.Select(p => p.Name).ToArray());
        Assert.Equal(64, e.FindProperty(nameof(IdempotencyRecord.RequestHash))!.GetMaxLength());
    }
}

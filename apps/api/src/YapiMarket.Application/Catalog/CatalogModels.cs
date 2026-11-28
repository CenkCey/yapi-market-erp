namespace YapiMarket.Application.Catalog;

// Response models mirror docs/contracts/openapi.yaml 0.3.0 schemas.
// Prices stay decimal here. The JSON MoneyAmount string format (invariant culture, exactly 2 fraction digits, e.g. "245.50")
// is an API serialization concern handled by a converter in the API step.

public sealed record UnitSummary(int UnitId, string Code, string Name, bool AllowsFractionalQuantity);

public sealed record BrandSummary(int BrandId, string Name);

/// <summary>Contract 0.5.5 <c>ShelfSummary</c>.</summary>
public sealed record ShelfSummary(int ShelfId, string Code, string Name, bool IsActive);

public sealed record CategorySummary(int CategoryId, string Name);

/// <summary>Brand is null when the family has no brand (the JSON key is still emitted as null).</summary>
public sealed record ProductFamilySummary(int ProductFamilyId, string Name, BrandSummary? Brand, CategorySummary Category);

public sealed record ProductVariantDetail(
    int VariantId,
    string Sku,
    decimal SalesPrice,
    bool IsActive,
    UnitSummary Unit,
    ProductFamilySummary ProductFamily)
{
    /// <summary>Attribute values in the definition order of the family's category (contract 0.5.4); empty when none.</summary>
    public IReadOnlyList<AttributeValue> AttributeValues { get; init; } = [];

    /// <summary>The variant's current shelf (contract 0.5.5); null = unassigned (A4).</summary>
    public ShelfSummary? ShelfAssignment { get; init; }

    /// <summary>The variant's thresholds (contract 0.5.5); all null when none are set.</summary>
    public StockPolicyView StockPolicy { get; init; } = new(null, null, null, null);
}

/// <summary>Contract 0.5.5 <c>StockPolicy</c>: canonical <c>Quantity</c> strings (<c>"10.000"</c>) or null = unset (A5).</summary>
public sealed record StockPolicyView(string? ShelfMinimum, string? ShelfRequestQuantity, string? WarehouseMinimum, string? TargetStock);

/// <summary>Contract 0.5.4 <c>AttributeValue</c>: <c>Type</c> is the wire name; for OPTION <c>Value</c> is the option text.</summary>
public sealed record AttributeValue(int AttributeDefinitionId, string Key, string Name, string Type, int? OptionId, string? Value);

public sealed record ProductVariantListItem(
    int VariantId,
    string Sku,
    decimal SalesPrice,
    bool IsActive,
    UnitSummary Unit,
    ProductFamilySummary ProductFamily);

public sealed record CategoryListItem(int CategoryId, string Name, int FamilyCount);

public sealed record BrandListItem(int BrandId, string Name);

public sealed record UnitListItem(int UnitId, string Code, string Name);

/// <summary>
/// Offset page. TotalCount is the real total of matching rows even when Page is beyond the last page (Items then empty).
/// Page and PageSize echo the request.
/// </summary>
public sealed record PagedResult<T>(IReadOnlyList<T> Items, int TotalCount, int Page, int PageSize);

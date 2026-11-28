using YapiMarket.Application.Stock;

namespace YapiMarket.Application.Catalog;

/// <summary>Why a catalog write did not happen. The API maps each case to exactly one HTTP answer; nothing was written.</summary>
public abstract record CatalogFailure
{
    private CatalogFailure()
    {
    }

    /// <summary>404 (VARIANT_NOT_FOUND for variants, NOT_FOUND otherwise; the API decides by operation).</summary>
    public sealed record NotFound : CatalogFailure;

    /// <summary>428 PRECONDITION_REQUIRED (If-Match missing).</summary>
    public sealed record PreconditionRequired : CatalogFailure;

    /// <summary>409 STALE_VERSION (If-Match is not the ETag of the locked row).</summary>
    public sealed record Stale : CatalogFailure;

    /// <summary>400 VALIDATION_FAILED with the contract error keys.</summary>
    public sealed record Invalid(IReadOnlyDictionary<string, string[]> Errors) : CatalogFailure;

    /// <summary>409 DUPLICATE_VALUE.</summary>
    public sealed record Duplicate(string Detail) : CatalogFailure;

    /// <summary>409 IN_USE.</summary>
    public sealed record InUse(string Detail) : CatalogFailure;

    /// <summary>503 SERVICE_BUSY + Retry-After (lock timeout or exhausted deadlock retries).</summary>
    public sealed record Busy : CatalogFailure;

    /// <summary>Internal: the lock plan was wrong (a unit change appeared after planning); the handler restarts. Never reaches the API.</summary>
    internal sealed record Replan : CatalogFailure;
}

public abstract record CatalogWriteResult<T>
{
    private CatalogWriteResult()
    {
    }

    public sealed record Succeeded(T Value, EntityTag ETag) : CatalogWriteResult<T>;

    public sealed record Failed(CatalogFailure Failure) : CatalogWriteResult<T>;
}

/// <summary>Raw request values of the catalog writes (the API only checked their JSON shape); the handlers validate them.</summary>
public sealed record BrandBody(string Name);

public sealed record FamilyBody(string Name, int CategoryId, int? BrandId);

/// <summary><see cref="AttributeValues"/> null = member absent (create: no values; update: keep the stored values). <see cref="ShelfId"/> is read by create only (0.5.5).</summary>
public sealed record VariantBody(string Sku, int UnitId, string SalesPrice, IReadOnlyList<YapiMarket.Domain.Catalog.AttributeValueInput>? AttributeValues = null, int? ShelfId = null);

/// <summary>Raw <c>replaceVariantStockPolicy</c> body: canonical Quantity strings or null.</summary>
public sealed record StockPolicyBody(string? ShelfMinimum, string? ShelfRequestQuantity, string? WarehouseMinimum, string? TargetStock);

public sealed record CategoryBody(string Name);

/// <summary><see cref="Options"/> null = member absent (create only).</summary>
public sealed record CreateAttributeBody(string Key, string Name, string Type, bool IsRequired, IReadOnlyList<YapiMarket.Domain.Catalog.AttributeOptionInput>? Options);

public sealed record UpdateAttributeBody(string Name, string Type, bool IsRequired);

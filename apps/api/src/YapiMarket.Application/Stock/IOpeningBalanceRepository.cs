using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

/// <summary>A tracked document together with the ETag of the version that was loaded (and locked).</summary>
public sealed record VersionedOpeningBalance(OpeningBalance Document, EntityTag ETag);

/// <summary>
/// Write-side store of opening-balance documents. All methods run inside the caller's transaction (execution strategy, ADR-011).
/// Implemented in Infrastructure.
/// </summary>
public interface IOpeningBalanceRepository
{
    /// <summary>
    /// Inserts the document and its lines and flushes, so database-generated ids (document, lines) are assigned before it returns.
    /// Returns the new ETag.
    /// </summary>
    Task<EntityTag> AddAsync(OpeningBalance document, CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads the document with all lines under an update lock on the document ROW (<c>UPDLOCK</c>), never from a snapshot: the If-Match
    /// comparison of the guarded writes depends on it (ADR-041 architect note; lock order: document row first, then WAREHOUSE balance rows).
    /// Null when no such document exists.
    /// </summary>
    Task<VersionedOpeningBalance?> GetForUpdateAsync(long openingBalanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lock-free existence check (ADR-045 M1): no update lock, so a request without If-Match answers 404 or 428 without queueing behind a
    /// writer. Documents are never deleted.
    /// </summary>
    Task<bool> ExistsAsync(long openingBalanceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists the changes of a document loaded by <see cref="GetForUpdateAsync"/> (replaced lines, new status, audit fields,
    /// <see cref="OpeningBalance.Revision"/>) and flushes. Returns the new ETag.
    /// </summary>
    Task<EntityTag> SaveAsync(OpeningBalance document, CancellationToken cancellationToken = default);
}

/// <summary>Variant facts the opening-balance rules need.</summary>
public interface IVariantQuantityRules
{
    /// <summary>
    /// For each id that exists (active OR inactive, ADR-041 D10) the unit's <c>AllowsFractionalQuantity</c>; unknown ids are absent from the result.
    /// </summary>
    Task<IReadOnlyDictionary<int, bool>> GetAllowsFractionalAsync(IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Post-time re-check (ADR-047 amendment, closes L5): inside the caller's transaction, locks the WAREHOUSE balance rows (the stock order, so a
    /// unit change that holds them first cannot deadlock with the post) and then the variant rows (<c>UPDLOCK, ROWLOCK</c>, ids ascending), and returns
    /// the COMMITTED <c>AllowsFractionalQuantity</c> of each existing variant read after the locks were granted.
    /// </summary>
    Task<IReadOnlyDictionary<int, bool>> LockAndGetAllowsFractionalAsync(IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default);
}

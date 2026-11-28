using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Application.Catalog;

/// <summary>
/// The shelf writes of slice S4 (ADR-047): create, update, deactivate. Same pipeline as <see cref="CatalogAttributeHandlers"/>: create-body
/// validation, 404, 428 (lock-free), row lock + STALE_VERSION under it, semantic 400, then DUPLICATE_VALUE / IN_USE. Only the Shelf row is locked.
/// </summary>
public sealed class CatalogShelfHandlers(ITransactionRunner runner, ICatalogShelfStore store)
{
    private static TransactionOutcome<CatalogWriteResult<ShelfView>> Rollback(CatalogFailure failure) =>
        TransactionOutcome<CatalogWriteResult<ShelfView>>.RollbackWith(new CatalogWriteResult<ShelfView>.Failed(failure));

    private static TransactionOutcome<CatalogWriteResult<ShelfView>> Commit(Shelf shelf, EntityTag tag) =>
        TransactionOutcome<CatalogWriteResult<ShelfView>>.CommitWith(
            new CatalogWriteResult<ShelfView>.Succeeded(new ShelfView(shelf.Id, shelf.Code, shelf.Name, shelf.IsActive, tag), tag));

    private async Task<CatalogWriteResult<ShelfView>> RunAsync(
        Func<CancellationToken, Task<TransactionOutcome<CatalogWriteResult<ShelfView>>>> work, CancellationToken ct)
    {
        try
        {
            return await runner.ExecuteAsync(work, ct);
        }
        catch (ServiceBusyException)
        {
            return new CatalogWriteResult<ShelfView>.Failed(new CatalogFailure.Busy());
        }
    }

    private static CatalogFailure DuplicateCode(string code) => new CatalogFailure.Duplicate($"A shelf with code '{code}' already exists.");

    private static (string? Code, string? Name, CatalogIssues Issues) Validate(ShelfBody body)
    {
        var issues = new CatalogIssues();
        var code = issues.Text(body.Code, "code", CatalogLimits.ShelfCodeMaxLength);
        var name = issues.Text(body.Name, "name", CatalogLimits.ShelfNameMaxLength);
        return (code, name, issues);
    }

    public Task<CatalogWriteResult<ShelfView>> CreateShelfAsync(ShelfBody body, CancellationToken ct = default)
    {
        var (code, name, issues) = Validate(body);
        if (issues.Any) return Task.FromResult<CatalogWriteResult<ShelfView>>(new CatalogWriteResult<ShelfView>.Failed(issues.Failure));

        return RunAsync(async token =>
        {
            if (await store.CodeTakenAsync(code!, 0, token)) return Rollback(DuplicateCode(code!));
            var shelf = new Shelf(code!, name!);
            store.Add(shelf);
            if (await store.SaveAsync(token) == CatalogSave.Duplicate) return Rollback(DuplicateCode(code!));
            return Commit(shelf, store.TagOf(shelf));
        }, ct);
    }

    public Task<CatalogWriteResult<ShelfView>> UpdateShelfAsync(int shelfId, EntityTag? ifMatch, ShelfBody body, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            var (row, failure) = await GuardAsync(shelfId, ifMatch, token);
            if (failure is not null) return Rollback(failure);

            var (code, name, issues) = Validate(body);
            if (issues.Any) return Rollback(issues.Failure);
            if (await store.CodeTakenAsync(code!, shelfId, token)) return Rollback(DuplicateCode(code!));

            var shelf = row!.Entity;
            shelf.Update(code!, name!);
            if (await store.SaveAsync(token) == CatalogSave.Duplicate) return Rollback(DuplicateCode(code!));
            return Commit(shelf, store.TagOf(shelf));
        }, ct);

    /// <summary>Already inactive: no-op, current representation. Otherwise 409 IN_USE while an ACTIVE variant is assigned (OQ-8).</summary>
    public Task<CatalogWriteResult<ShelfView>> DeactivateShelfAsync(int shelfId, EntityTag? ifMatch, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            var (row, failure) = await GuardAsync(shelfId, ifMatch, token);
            if (failure is not null) return Rollback(failure);

            var shelf = row!.Entity;
            if (!shelf.IsActive) return Commit(shelf, row.ETag);
            if (await store.HasActiveAssignmentsAsync(shelfId, token))
            {
                return Rollback(new CatalogFailure.InUse("The shelf cannot be deactivated: active variants are assigned to it. Reassign them first."));
            }

            shelf.Deactivate();
            await store.SaveAsync(token);
            return Commit(shelf, store.TagOf(shelf));
        }, ct);

    /// <summary>404 / 428 without If-Match (lock-free), else lock + load (404), then the ETag under the lock (STALE_VERSION).</summary>
    private async Task<(Versioned<Shelf>? Row, CatalogFailure? Failure)> GuardAsync(int shelfId, EntityTag? ifMatch, CancellationToken token)
    {
        if (ifMatch is not { } tag)
        {
            return (null, await store.ShelfExistsAsync(shelfId, token) ? new CatalogFailure.PreconditionRequired() : new CatalogFailure.NotFound());
        }

        var row = await store.LockShelfAsync(shelfId, token);
        if (row is null) return (null, new CatalogFailure.NotFound());
        return tag.Matches(row.ETag) ? (row, null) : (null, new CatalogFailure.Stale());
    }
}

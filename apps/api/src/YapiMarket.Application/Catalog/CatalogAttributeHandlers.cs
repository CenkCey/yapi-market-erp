using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Application.Catalog;

/// <summary>
/// The catalog writes of slice S2 (ADR-047): category create/edit, attribute definition create/edit, option list replace. Same pipeline as
/// <see cref="CatalogWriteHandlers"/>: validation of a create body, 404, 428 (lock-free), row lock + STALE_VERSION under it, semantic 400, then
/// DUPLICATE_VALUE / IN_USE. Each command is ONE <see cref="ITransactionRunner"/> call (the delegate may re-run, so it captures only immutable values).
/// A2 (family category change blocked while attribute values exist) belongs to <c>UpdateFamilyAsync</c> and arrives with S3, when values exist.
/// </summary>
public sealed class CatalogAttributeHandlers(ITransactionRunner runner, ICatalogAttributeStore store)
{
    private static TransactionOutcome<CatalogWriteResult<T>> Rollback<T>(CatalogFailure failure) =>
        TransactionOutcome<CatalogWriteResult<T>>.RollbackWith(new CatalogWriteResult<T>.Failed(failure));

    private static TransactionOutcome<CatalogWriteResult<T>> Commit<T>(T value, EntityTag tag) =>
        TransactionOutcome<CatalogWriteResult<T>>.CommitWith(new CatalogWriteResult<T>.Succeeded(value, tag));

    private static CatalogWriteResult<T> Fail<T>(CatalogFailure failure) => new CatalogWriteResult<T>.Failed(failure);

    private async Task<CatalogWriteResult<T>> RunAsync<T>(
        Func<CancellationToken, Task<TransactionOutcome<CatalogWriteResult<T>>>> work, CancellationToken ct)
    {
        try
        {
            return await runner.ExecuteAsync(work, ct);
        }
        catch (ServiceBusyException)
        {
            return Fail<T>(new CatalogFailure.Busy());
        }
    }

    private static async Task<(Versioned<T>? Row, CatalogFailure? Failure)> GuardAsync<T>(
        EntityTag? ifMatch, Func<Task<bool>> exists, Func<Task<Versioned<T>?>> lockRow)
    {
        if (ifMatch is not { } tag)
        {
            return (null, await exists() ? new CatalogFailure.PreconditionRequired() : new CatalogFailure.NotFound());
        }

        var row = await lockRow();
        if (row is null) return (null, new CatalogFailure.NotFound());
        return tag.Matches(row.ETag) ? (row, null) : (null, new CatalogFailure.Stale());
    }

    // ---------- categories ----------

    public Task<CatalogWriteResult<CategoryView>> CreateCategoryAsync(CategoryBody body, CancellationToken ct = default)
    {
        var issues = new CatalogIssues();
        var name = issues.Text(body.Name, "name", CatalogLimits.CategoryNameMaxLength);
        if (issues.Any) return Task.FromResult(Fail<CategoryView>(issues.Failure));

        return RunAsync<CategoryView>(async token =>
        {
            var category = new Category(name!);
            store.Add(category);
            if (await store.SaveAsync(token) == CatalogSave.Duplicate) return Rollback<CategoryView>(DuplicateCategory(name!));
            return await ReadCategoryAsync(category.Id, token);
        }, ct);
    }

    public Task<CatalogWriteResult<CategoryView>> UpdateCategoryAsync(int categoryId, EntityTag? ifMatch, CategoryBody body, CancellationToken ct = default) =>
        RunAsync<CategoryView>(async token =>
        {
            var (row, failure) = await GuardAsync(ifMatch, () => store.CategoryExistsAsync(categoryId, token), () => store.LockCategoryAsync(categoryId, token));
            if (failure is not null) return Rollback<CategoryView>(failure);

            var issues = new CatalogIssues();
            var name = issues.Text(body.Name, "name", CatalogLimits.CategoryNameMaxLength);
            if (issues.Any) return Rollback<CategoryView>(issues.Failure);

            row!.Entity.Rename(name!);
            if (await store.SaveAsync(token) == CatalogSave.Duplicate) return Rollback<CategoryView>(DuplicateCategory(name!));
            return await ReadCategoryAsync(categoryId, token);
        }, ct);

    private async Task<TransactionOutcome<CatalogWriteResult<CategoryView>>> ReadCategoryAsync(int categoryId, CancellationToken token) =>
        await store.GetCategoryAsync(categoryId, token) is { } view
            ? Commit(view, view.ETag)
            : throw new InvalidOperationException("The category saved in this transaction cannot be read back.");

    private static CatalogFailure DuplicateCategory(string name) => new CatalogFailure.Duplicate($"A category named '{name}' already exists.");

    // ---------- attribute definitions ----------

    public Task<CatalogWriteResult<AttributeDefinitionView>> CreateDefinitionAsync(int categoryId, CreateAttributeBody body, CancellationToken ct = default)
    {
        var issues = new CatalogIssues();
        if (!AttributeDefinition.IsValidKey(body.Key)) issues.Add("key", "key must match ^[a-z][a-z0-9_]{0,49}$.");
        var name = issues.Text(body.Name, "name", CatalogLimits.AttributeNameMaxLength);
        var typeKnown = AttributeTypes.TryParse(body.Type, out var type);
        if (!typeKnown) issues.Add("type", "type must be one of TEXT, NUMBER, BOOLEAN, OPTION.");
        IReadOnlyList<AttributeOptionInput>? options = null;
        if (body.Options is not null)
        {
            if (typeKnown && type != AttributeType.Option) issues.Add("options", "options are only allowed for type OPTION.");
            else options = ValidateOptions(body.Options, existingIds: null, issues);
        }

        if (issues.Any) return Task.FromResult(Fail<AttributeDefinitionView>(issues.Failure));

        return RunAsync<AttributeDefinitionView>(async token =>
        {
            if (!await store.CategoryExistsAsync(categoryId, token)) return Rollback<AttributeDefinitionView>(new CatalogFailure.NotFound());
            if (await store.KeyTakenAsync(categoryId, body.Key, token)) return Rollback<AttributeDefinitionView>(DuplicateKey(body.Key));

            var definition = new AttributeDefinition(categoryId, body.Key, name!, type, body.IsRequired);
            if (options is { Count: > 0 }) definition.ReplaceOptions(options);
            store.Add(definition);
            if (await store.SaveAsync(token) == CatalogSave.Duplicate) return Rollback<AttributeDefinitionView>(DuplicateKey(body.Key));
            return await ReadDefinitionAsync(definition.Id, token);
        }, ct);
    }

    public Task<CatalogWriteResult<AttributeDefinitionView>> UpdateDefinitionAsync(
        int attributeDefinitionId, EntityTag? ifMatch, UpdateAttributeBody body, CancellationToken ct = default) =>
        RunAsync<AttributeDefinitionView>(async token =>
        {
            var (row, failure) = await GuardAsync(ifMatch, () => store.DefinitionExistsAsync(attributeDefinitionId, token),
                () => store.LockDefinitionAsync(attributeDefinitionId, token));
            if (failure is not null) return Rollback<AttributeDefinitionView>(failure);

            var issues = new CatalogIssues();
            var name = issues.Text(body.Name, "name", CatalogLimits.AttributeNameMaxLength);
            if (!AttributeTypes.TryParse(body.Type, out var type)) issues.Add("type", "type must be one of TEXT, NUMBER, BOOLEAN, OPTION.");
            if (issues.Any) return Rollback<AttributeDefinitionView>(issues.Failure);

            var definition = row!.Entity;
            if (type != definition.Type && await store.DefinitionHasValuesAsync(attributeDefinitionId, token))
            {
                return Rollback<AttributeDefinitionView>(new CatalogFailure.InUse("The type cannot be changed: variants already have values for this attribute."));
            }

            definition.Update(name!, type, body.IsRequired);
            return await SaveAndReadAsync(definition, row.ETag, token);
        }, ct);

    public Task<CatalogWriteResult<AttributeDefinitionView>> ReplaceOptionsAsync(
        int attributeDefinitionId, EntityTag? ifMatch, IReadOnlyList<AttributeOptionInput> options, CancellationToken ct = default) =>
        RunAsync<AttributeDefinitionView>(async token =>
        {
            var (row, failure) = await GuardAsync(ifMatch, () => store.DefinitionExistsAsync(attributeDefinitionId, token),
                () => store.LockDefinitionAsync(attributeDefinitionId, token));
            if (failure is not null) return Rollback<AttributeDefinitionView>(failure);

            var definition = row!.Entity;
            var issues = new CatalogIssues();
            IReadOnlyList<AttributeOptionInput>? valid = null;
            if (definition.Type != AttributeType.Option) issues.Add("options", "Only attributes of type OPTION have options.");
            else if (options.Count == 0) issues.Add("options", "options must contain at least one option.");
            else valid = ValidateOptions(options, definition.Options.Select(o => o.Id).ToHashSet(), issues);
            if (issues.Any || valid is null) return Rollback<AttributeDefinitionView>(issues.Failure);

            var removed = definition.OptionIdsRemovedBy(valid);
            if (removed.Count > 0)
            {
                var used = await store.UsedOptionIdsAsync(attributeDefinitionId, token);
                if (removed.Any(used.Contains))
                {
                    return Rollback<AttributeDefinitionView>(new CatalogFailure.InUse("An option that variants use cannot be removed; deactivate it (isActive false) instead."));
                }
            }

            definition.ReplaceOptions(valid);
            return await SaveAndReadAsync(definition, row.ETag, token);
        }, ct);

    /// <summary>Saves, makes sure the definition ETag changed (child option rows do not touch the row), and reads the view back.</summary>
    private async Task<TransactionOutcome<CatalogWriteResult<AttributeDefinitionView>>> SaveAndReadAsync(AttributeDefinition definition, EntityTag oldTag, CancellationToken token)
    {
        await store.SaveAsync(token); // no unique index is touched: option values are unique per list and serialised by the definition lock
        if (store.TagOf(definition).Matches(oldTag)) await store.BumpDefinitionAsync(definition.Id, token);
        return await ReadDefinitionAsync(definition.Id, token);
    }

    private async Task<TransactionOutcome<CatalogWriteResult<AttributeDefinitionView>>> ReadDefinitionAsync(int id, CancellationToken token) =>
        await store.GetDefinitionAsync(id, token) is { } view
            ? Commit(view, view.ETag)
            : throw new InvalidOperationException("The definition saved in this transaction cannot be read back.");

    /// <summary>Trimmed values 1..100, 1..200 items, no repeated value (case-insensitive); ids: null on create, else known and used once.</summary>
    private static IReadOnlyList<AttributeOptionInput>? ValidateOptions(IReadOnlyList<AttributeOptionInput> items, IReadOnlySet<int>? existingIds, CatalogIssues issues)
    {
        if (items.Count > CatalogLimits.MaxAttributeOptions)
        {
            issues.Add("options", $"options must contain at most {CatalogLimits.MaxAttributeOptions} items.");
            return null;
        }

        var result = new List<AttributeOptionInput>(items.Count);
        var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<int>();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var value = item.Value?.Trim() ?? string.Empty;
            if (value.Length == 0 || value.Length > CatalogLimits.AttributeOptionValueMaxLength)
            {
                issues.Add($"options[{i}].value", $"value must be 1 to {CatalogLimits.AttributeOptionValueMaxLength} characters.");
            }
            else if (!values.Add(value))
            {
                issues.Add($"options[{i}].value", "value is repeated in the list (case-insensitive).");
            }

            if (item.OptionId is { } id && (existingIds is null || !existingIds.Contains(id) || !ids.Add(id)))
            {
                issues.Add($"options[{i}].optionId", existingIds is null
                    ? "optionId must be null when creating a definition."
                    : "optionId must be an existing option of this attribute, used once.");
            }

            result.Add(item with { Value = value });
        }

        return issues.Any ? null : result;
    }

    private static CatalogFailure DuplicateKey(string key) => new CatalogFailure.Duplicate($"An attribute with key '{key}' already exists in this category.");
}

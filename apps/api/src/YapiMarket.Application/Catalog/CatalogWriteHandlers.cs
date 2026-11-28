using System.Globalization;
using System.Text.RegularExpressions;
using YapiMarket.Application.Audit;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Catalog;

/// <summary>Semantic body validation of the catalog writes (contract 0.5.2): trimmed text, MoneyAmount greater than zero, ids that exist.</summary>
internal sealed partial class CatalogIssues
{
    private readonly Dictionary<string, string[]> _errors = new(StringComparer.Ordinal);

    public bool Any => _errors.Count > 0;

    public CatalogFailure Failure => new CatalogFailure.Invalid(_errors);

    public void Add(string key, string message) => _errors[key] = [message];

    /// <summary>Trimmed, 1..max characters; null (and an error) otherwise.</summary>
    public string? Text(string? raw, string key, int max)
    {
        var text = raw?.Trim() ?? string.Empty;
        if (text.Length == 0) Add(key, $"{key} must not be blank.");
        else if (text.Length > max) Add(key, $"{key} must be at most {max} characters.");
        else return text;
        return null;
    }

    /// <summary>Null or blank gives null (no error); otherwise the trimmed text, at most <paramref name="max"/> characters (error and null otherwise).</summary>
    public string? OptionalText(string? raw, string key, int max)
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length <= max) return text;
        Add(key, $"{key} must be at most {max} characters.");
        return null;
    }

    /// <summary>MoneyAmount (invariant, exactly 2 decimals, no sign/exponent) strictly greater than zero (SalesPrice is decimal(18,2)).</summary>
    public decimal? Price(string? raw, string key)
    {
        if (raw is not null && MoneyPattern().IsMatch(raw)
            && decimal.TryParse(raw, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) && value > 0m)
        {
            return value;
        }

        Add(key, $"{key} must be a MoneyAmount string like \"245.50\" greater than \"0.00\".");
        return null;
    }

    [GeneratedRegex(@"^(0|[1-9][0-9]{0,15})\.[0-9]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex MoneyPattern();
}

/// <summary>
/// The catalog writes of slice S1 (ADR-047 and amendment): brand create/edit, family create/edit, variant create/edit/activate/deactivate.
/// Each command runs in ONE <see cref="ITransactionRunner"/> call (the delegate may re-run after a deadlock, so it captures only immutable
/// values). Check order: validation of the create body, 404, 428 (without If-Match from a lock-free existence check), then the row lock and
/// STALE_VERSION under it, then semantic validation (400), then DUPLICATE_VALUE / IN_USE. Locks: only UPDLOCK row locks after the stock order
/// (variant balance rows), then family, then variant. No applock, no Idempotency-Key (writes move no stock).
/// </summary>
public sealed class CatalogWriteHandlers(
    ITransactionRunner runner, ICatalogWriteStore store, ICatalogQueries queries, ICatalogShelfStore shelves, IStockThresholdEvaluator thresholds, TimeProvider clock,
    IAuditLog audit, IAuditActor actor)
{
    private const int MaxReplans = 3;
    private const string AttributesKey = "attributeValues";
    private const string ValuesKey = "values";
    private const string ShelfKey = "shelfId";

    private static string? Q(decimal? v) => v?.ToString("0.000", CultureInfo.InvariantCulture);

    /// <summary>One audit row (ADR-055 S4) added to the open unit of work; the caller's next SaveAsync flushes it with the write. Empty list = nothing changed, nothing appended.</summary>
    private void AppendVariantAudit(AuditEventType type, int variantId, List<AuditChange> changes)
    {
        if (changes.Count > 0) audit.Append(type, "Variant", variantId.ToString(CultureInfo.InvariantCulture), changes, actor.UserId);
    }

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

    /// <summary>404 / 428 without If-Match (lock-free), else lock + load (404), then the ETag under the lock (STALE_VERSION).</summary>
    internal static async Task<(Versioned<T>? Row, CatalogFailure? Failure)> GuardAsync<T>(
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

    // ---------- brands ----------

    public Task<CatalogWriteResult<BrandListItem>> CreateBrandAsync(BrandBody body, CancellationToken ct = default)
    {
        var issues = new CatalogIssues();
        var name = issues.Text(body.Name, "name", CatalogLimits.BrandNameMaxLength);
        if (issues.Any) return Task.FromResult(Fail<BrandListItem>(issues.Failure));

        return RunAsync<BrandListItem>(async token =>
        {
            var brand = new Brand(name!);
            store.Add(brand);
            if (await store.SaveAsync(token) == CatalogSave.Duplicate) return Rollback<BrandListItem>(DuplicateBrand(name!));
            return Commit(new BrandListItem(brand.Id, brand.Name), store.TagOf(brand));
        }, ct);
    }

    public Task<CatalogWriteResult<BrandListItem>> UpdateBrandAsync(int brandId, EntityTag? ifMatch, BrandBody body, CancellationToken ct = default) =>
        RunAsync<BrandListItem>(async token =>
        {
            var (row, failure) = await GuardAsync(ifMatch, () => store.BrandExistsAsync(brandId, token), () => store.LockBrandAsync(brandId, token));
            if (failure is not null) return Rollback<BrandListItem>(failure);

            var issues = new CatalogIssues();
            var name = issues.Text(body.Name, "name", CatalogLimits.BrandNameMaxLength);
            if (issues.Any) return Rollback<BrandListItem>(issues.Failure);

            var brand = row!.Entity;
            brand.Rename(name!);
            if (await store.SaveAsync(token) == CatalogSave.Duplicate) return Rollback<BrandListItem>(DuplicateBrand(name!));
            return Commit(new BrandListItem(brand.Id, brand.Name), store.TagOf(brand));
        }, ct);

    private static CatalogFailure DuplicateBrand(string name) => new CatalogFailure.Duplicate($"A brand named '{name}' already exists.");

    // ---------- product families ----------

    public async Task<CatalogWriteResult<ProductFamilySummary>> CreateFamilyAsync(FamilyBody body, CancellationToken ct = default)
    {
        var issues = new CatalogIssues();
        var valid = await ValidateFamilyAsync(body, issues, ct);
        if (issues.Any || valid is null) return Fail<ProductFamilySummary>(issues.Failure);

        return await RunAsync<ProductFamilySummary>(async token =>
        {
            var family = new ProductFamily(valid.Name, valid.CategoryId, valid.BrandId);
            store.Add(family);
            await store.SaveAsync(token); // no unique index on families (OQ-6)
            return await ReadFamilyAsync(family.Id, token);
        }, ct);
    }

    public Task<CatalogWriteResult<ProductFamilySummary>> UpdateFamilyAsync(int productFamilyId, EntityTag? ifMatch, FamilyBody body, CancellationToken ct = default) =>
        RunAsync<ProductFamilySummary>(async token =>
        {
            var (row, failure) = await GuardAsync(ifMatch, () => store.FamilyExistsAsync(productFamilyId, token), () => store.LockFamilyAsync(productFamilyId, token));
            if (failure is not null) return Rollback<ProductFamilySummary>(failure);

            var issues = new CatalogIssues();
            var valid = await ValidateFamilyAsync(body, issues, token);
            if (issues.Any || valid is null) return Rollback<ProductFamilySummary>(issues.Failure);

            // A2: the family lock is held, and value writers lock the family first, so no value can appear while we check.
            if (row!.Entity.CategoryId != valid.CategoryId && await store.FamilyHasAttributeValuesAsync(productFamilyId, token))
            {
                return Rollback<ProductFamilySummary>(new CatalogFailure.InUse("The category cannot be changed: variants of this family already have attribute values."));
            }

            row.Entity.Update(valid.Name, valid.CategoryId, valid.BrandId);
            await store.SaveAsync(token);
            return await ReadFamilyAsync(productFamilyId, token);
        }, ct);

    private async Task<TransactionOutcome<CatalogWriteResult<ProductFamilySummary>>> ReadFamilyAsync(int productFamilyId, CancellationToken token) =>
        await store.GetFamilyAsync(productFamilyId, token) is { } view
            ? Commit(view.Family, view.ETag)
            : throw new InvalidOperationException("The family saved in this transaction cannot be read back.");

    private async Task<FamilyBody?> ValidateFamilyAsync(FamilyBody body, CatalogIssues issues, CancellationToken ct)
    {
        var name = issues.Text(body.Name, "name", CatalogLimits.ProductFamilyNameMaxLength);
        if (body.CategoryId <= 0 || !await store.CategoryExistsAsync(body.CategoryId, ct)) issues.Add("categoryId", "categoryId must be the id of an existing category.");
        if (body.BrandId is { } brandId && (brandId <= 0 || !await store.BrandExistsAsync(brandId, ct))) issues.Add("brandId", "brandId must be null or the id of an existing brand.");
        return issues.Any ? null : body with { Name = name! };
    }

    // ---------- variants ----------

    public async Task<CatalogWriteResult<ProductVariantDetail>> CreateVariantAsync(int productFamilyId, VariantBody body, CancellationToken ct = default)
    {
        var issues = new CatalogIssues();
        var valid = await ValidateVariantAsync(body, issues, ct);
        if (valid is null) return Fail<ProductVariantDetail>(issues.Failure);
        var (sku, price) = valid.Value;

        return await RunAsync<ProductVariantDetail>(async token =>
        {
            if (await store.LockFamilyAsync(productFamilyId, token) is not { } family) return Rollback<ProductVariantDetail>(new CatalogFailure.NotFound());
            var rules = await store.LockCategoryRulesAsync(family.Entity.CategoryId, token);
            var attributeIssues = new CatalogIssues();
            var values = AttributeValueRules.Validate(body.AttributeValues ?? [], rules, AttributesKey, attributeIssues);
            // The Shelf row is the LAST lock (after family and definitions); the active check below runs under it.
            var shelf = await LockActiveShelfAsync(body.ShelfId, ShelfKey, attributeIssues, token);
            if (attributeIssues.Any || values is null) return Rollback<ProductVariantDetail>(attributeIssues.Failure);
            if (await store.SkuTakenAsync(sku, 0, token)) return Rollback<ProductVariantDetail>(DuplicateSku(sku)); // also spares a sequence value

            var variant = new ProductVariant(productFamilyId, body.UnitId, sku, price);
            store.Add(variant);
            if (await store.SaveAsync(token) == CatalogSave.Duplicate) return Rollback<ProductVariantDetail>(DuplicateSku(sku));
            await store.AddZeroBalancesAsync(variant.Id, token); // same transaction: the variant is readable by stock reads at once (ADR-047)
            if (values.Count > 0) await store.ReplaceAttributeValuesAsync(variant.Id, values, token);
            if (shelf is not null) await shelves.ReplaceAssignmentAsync(variant.Id, shelf.Id, clock.GetUtcNow(), token);
            return await ReadVariantAsync(variant.Id, store.TagOf(variant), token);
        }, ct);
    }

    public async Task<CatalogWriteResult<ProductVariantDetail>> UpdateVariantAsync(int variantId, EntityTag? ifMatch, VariantBody body, CancellationToken ct = default)
    {
        // A unit change must lock the variant's 3 balance rows BEFORE the variant row (stock order first). Whether the unit changes is only
        // certain under the variant lock, so a wrong plan restarts (rare: someone else changed the unit in between).
        for (var attempt = 0; attempt < MaxReplans; attempt++)
        {
            var result = await RunAsync<ProductVariantDetail>(token => TryUpdateVariantAsync(variantId, ifMatch, body, token), ct);
            if (result is not CatalogWriteResult<ProductVariantDetail>.Failed { Failure: CatalogFailure.Replan }) return result;
        }

        return Fail<ProductVariantDetail>(new CatalogFailure.Busy());
    }

    private async Task<TransactionOutcome<CatalogWriteResult<ProductVariantDetail>>> TryUpdateVariantAsync(
        int variantId, EntityTag? ifMatch, VariantBody body, CancellationToken token)
    {
        if (await store.PeekVariantAsync(variantId, token) is not { } peek) return Rollback<ProductVariantDetail>(new CatalogFailure.NotFound());
        if (ifMatch is not { } tag) return Rollback<ProductVariantDetail>(new CatalogFailure.PreconditionRequired());

        var plannedUnitChange = body.UnitId > 0 && body.UnitId != peek.UnitId;
        if (plannedUnitChange) await store.LockVariantBalancesAsync(variantId, token);

        // The family lock (after the stock rows, before the variant) pins the category the attribute rules come from (A2 blocks category changes
        // only while values exist, so without it a value set could be written under a category that is changing).
        if (await store.LockFamilyAsync(peek.ProductFamilyId, token) is not { } family) return Rollback<ProductVariantDetail>(new CatalogFailure.NotFound());
        if (await store.LockVariantAsync(variantId, token) is not { } row) return Rollback<ProductVariantDetail>(new CatalogFailure.NotFound());
        var variant = row.Entity;
        var unitChange = body.UnitId > 0 && body.UnitId != variant.UnitId;
        if (unitChange && !plannedUnitChange) return Rollback<ProductVariantDetail>(new CatalogFailure.Replan());
        if (!tag.Matches(row.ETag)) return Rollback<ProductVariantDetail>(new CatalogFailure.Stale());

        var issues = new CatalogIssues();
        var valid = await ValidateVariantAsync(body, issues, token);
        var rules = await store.LockCategoryRulesAsync(family.Entity.CategoryId, token);
        IReadOnlyList<AttributeValueInput>? newValues = null;
        if (body.AttributeValues is { } given) newValues = AttributeValueRules.Validate(given, rules, AttributesKey, issues);
        else AttributeValueRules.CheckRequired(rules, await store.GetValueDefinitionIdsAsync(variantId, token), AttributesKey, issues); // A1: stored values kept
        if (issues.Any || valid is null) return Rollback<ProductVariantDetail>(issues.Failure);
        var (sku, price) = valid.Value;

        if (!string.Equals(variant.Sku, sku, StringComparison.Ordinal) && await store.SkuTakenAsync(sku, variantId, token))
        {
            return Rollback<ProductVariantDetail>(DuplicateSku(sku));
        }

        if (unitChange && await store.UnitChangeBlockerAsync(variantId, token) is { } blocker)
        {
            return Rollback<ProductVariantDetail>(new CatalogFailure.InUse($"The unit cannot be changed: {blocker}"));
        }

        // S5: a unit without fractions must not leave fractional stock-policy values behind (decision: block, fix the policy first).
        if (unitChange && HasFractionalPolicy(variant) && !await store.UnitAllowsFractionsAsync(body.UnitId, token))
        {
            return Rollback<ProductVariantDetail>(new CatalogFailure.InUse("The unit cannot be changed: the stock policy holds fractional quantities and the new unit does not allow fractions. Fix the stock policy first."));
        }

        // ADR-055 S4: rows are added before the save so the one flush writes them with the variant (a duplicate SKU rolls everything back).
        var oldPrice = variant.SalesPrice;
        var oldUnit = variant.UnitId;
        variant.Update(sku, body.UnitId, price);
        if (price != oldPrice)
        {
            AppendVariantAudit(AuditEventType.VariantPriceChanged, variantId,
                [new AuditChange("salesPrice", oldPrice.ToString("0.00", CultureInfo.InvariantCulture), price.ToString("0.00", CultureInfo.InvariantCulture))]);
        }

        if (unitChange)
        {
            AppendVariantAudit(AuditEventType.VariantUnitChanged, variantId,
                [new AuditChange("unit", await store.UnitCodeAsync(oldUnit, token), await store.UnitCodeAsync(body.UnitId, token))]);
        }

        if (await store.SaveAsync(token) == CatalogSave.Duplicate) return Rollback<ProductVariantDetail>(DuplicateSku(sku));
        if (newValues is not null) await store.ReplaceAttributeValuesAsync(variantId, newValues, token); // after the save: its flush must not hide the SKU duplicate

        var newTag = store.TagOf(variant);
        if (newTag.Matches(row.ETag)) newTag = await store.BumpVariantAsync(variantId, token); // the variant-wide ETag changes on every successful update
        return await ReadVariantAsync(variantId, newTag, token);
    }

    /// <summary>
    /// Replaces the COMPLETE attribute value set of a variant (S3). Child write of the variant-wide ETag (A3): If-Match is compared under the
    /// Variant lock, then the variant row is bumped. Locks: ProductFamily, Variant, AttributeDefinition rows of the category (ids ascending).
    /// </summary>
    public Task<CatalogWriteResult<ProductVariantDetail>> ReplaceVariantAttributesAsync(
        int variantId, EntityTag? ifMatch, IReadOnlyList<AttributeValueInput> values, CancellationToken ct = default) =>
        RunAsync<ProductVariantDetail>(async token =>
        {
            if (await store.PeekVariantAsync(variantId, token) is not { } peek) return Rollback<ProductVariantDetail>(new CatalogFailure.NotFound());
            if (ifMatch is not { } tag) return Rollback<ProductVariantDetail>(new CatalogFailure.PreconditionRequired());

            if (await store.LockFamilyAsync(peek.ProductFamilyId, token) is not { } family) return Rollback<ProductVariantDetail>(new CatalogFailure.NotFound());
            if (await store.LockVariantAsync(variantId, token) is not { } row) return Rollback<ProductVariantDetail>(new CatalogFailure.NotFound());
            if (!tag.Matches(row.ETag)) return Rollback<ProductVariantDetail>(new CatalogFailure.Stale());

            var rules = await store.LockCategoryRulesAsync(family.Entity.CategoryId, token);
            var issues = new CatalogIssues();
            var valid = AttributeValueRules.Validate(values, rules, ValuesKey, issues);
            if (issues.Any || valid is null) return Rollback<ProductVariantDetail>(issues.Failure);

            await store.ReplaceAttributeValuesAsync(variantId, valid, token);
            return await ReadVariantAsync(variantId, await store.BumpVariantAsync(variantId, token), token);
        }, ct);

    /// <summary>
    /// Replaces the variant's single current shelf, or clears it (S4). Child write of the variant-wide ETag (A3): If-Match is compared under the
    /// Variant lock, the shelf is locked LAST and must be ACTIVE (400 <c>shelfId</c>), then the variant row is bumped. A replaced assignment is closed (history).
    /// </summary>
    public Task<CatalogWriteResult<ProductVariantDetail>> ReplaceVariantShelfAssignmentAsync(
        int variantId, EntityTag? ifMatch, int? shelfId, CancellationToken ct = default) =>
        RunAsync<ProductVariantDetail>(async token =>
        {
            var (row, failure) = await GuardAsync(ifMatch, () => store.VariantExistsAsync(variantId, token), () => store.LockVariantAsync(variantId, token));
            if (failure is not null) return Rollback<ProductVariantDetail>(failure);

            var issues = new CatalogIssues();
            var shelf = await LockActiveShelfAsync(shelfId, ShelfKey, issues, token);
            if (issues.Any) return Rollback<ProductVariantDetail>(issues.Failure);

            await shelves.ReplaceAssignmentAsync(variantId, shelf?.Id, clock.GetUtcNow(), token);
            return await ReadVariantAsync(variantId, await store.BumpVariantAsync(variantId, token), token);
        }, ct);

    /// <summary>
    /// Replaces the four stock-policy thresholds (S5; Manager only through <c>Catalog.Manage</c>). Child write of the variant-wide ETag (A3). Locks: the
    /// WAREHOUSE balance row W(v) FIRST (rule G, ADR-049 amendment 1), then the Variant row. After the save the threshold evaluator runs for the variant
    /// (A5: an unset minimum or request quantity creates nothing).
    /// </summary>
    public Task<CatalogWriteResult<ProductVariantDetail>> ReplaceVariantStockPolicyAsync(
        int variantId, EntityTag? ifMatch, StockPolicyBody body, CancellationToken ct = default) =>
        RunAsync<ProductVariantDetail>(async token =>
        {
            var (row, failure) = await GuardAsync(ifMatch, () => store.VariantExistsAsync(variantId, token), () => LockGateAndVariantAsync(variantId, token));
            if (failure is not null) return Rollback<ProductVariantDetail>(failure);

            var fractions = await store.UnitAllowsFractionsAsync(row!.Entity.UnitId, token);
            var issues = new CatalogIssues();
            var shelfMin = PolicyQuantity(body.ShelfMinimum, "shelfMinimum", fractions, issues);
            var request = PolicyQuantity(body.ShelfRequestQuantity, "shelfRequestQuantity", fractions, issues);
            var warehouseMin = PolicyQuantity(body.WarehouseMinimum, "warehouseMinimum", fractions, issues);
            var target = PolicyQuantity(body.TargetStock, "targetStock", fractions, issues);
            if (request is { } r && r.Value <= 0m) issues.Add("shelfRequestQuantity", "shelfRequestQuantity must be greater than \"0.000\" when set.");
            if (target is { } t && warehouseMin is { } w && t < w) issues.Add("targetStock", "targetStock must be greater than or equal to warehouseMinimum.");
            if (issues.Any) return Rollback<ProductVariantDetail>(issues.Failure);

            var v = row.Entity;
            var changes = new List<AuditChange>();
            void Diff(string field, decimal? old, decimal? @new)
            {
                if (old != @new) changes.Add(new AuditChange(field, Q(old), Q(@new)));
            }

            Diff("shelfMinimum", v.ShelfMinimum, shelfMin?.Value);
            Diff("shelfRequestQuantity", v.ShelfRequestQuantity, request?.Value);
            Diff("warehouseMinimum", v.WarehouseMinimum, warehouseMin?.Value);
            Diff("targetStock", v.TargetStock, target?.Value);
            AppendVariantAudit(AuditEventType.StockPolicyChanged, variantId, changes);
            v.SetStockPolicy(shelfMin?.Value, request?.Value, warehouseMin?.Value, target?.Value);
            await store.SaveAsync(token);
            await thresholds.EvaluateAsync([variantId], new ThresholdTrigger(ReplenishmentTriggerType.PolicyChange, null), token);
            return await ReadVariantAsync(variantId, await store.BumpVariantAsync(variantId, token), token);
        }, ct);

    /// <summary>null = unset. Otherwise a canonical Quantity, integral when the unit has no fractions; errors go on <paramref name="key"/>.</summary>
    private static Quantity? PolicyQuantity(string? raw, string key, bool fractionsAllowed, CatalogIssues issues)
    {
        if (raw is null) return null;
        if (!Quantity.TryParse(raw, out var quantity))
        {
            issues.Add(key, $"{key} must be null or a canonical Quantity string like \"10.000\".");
            return null;
        }

        if (!fractionsAllowed && !quantity.IsIntegral)
        {
            issues.Add(key, $"{key} must be a whole number: the unit of this variant does not allow fractions.");
            return null;
        }

        return quantity;
    }

    /// <summary>null id = null (no shelf). Otherwise locks the shelf row; an unknown or inactive shelf adds a 400 on <paramref name="key"/>.</summary>
    private async Task<Shelf?> LockActiveShelfAsync(int? shelfId, string key, CatalogIssues issues, CancellationToken token)
    {
        if (shelfId is not { } id) return null;
        var locked = id > 0 ? await shelves.LockShelfAsync(id, token) : null;
        if (locked is null) issues.Add(key, "shelfId must be null or the id of an existing shelf.");
        else if (!locked.Entity.IsActive) issues.Add(key, "shelfId must be an ACTIVE shelf.");
        else return locked.Entity;
        return null;
    }

    /// <summary>
    /// W(v) before V(v) (rule G, ADR-049 amendment 1) on activation, so the replenishment evaluator that follows an activation holds the per-variant gate; the threshold
    /// evaluator (ADR-049) reads IsActive under the variant lock, never from a snapshot. Deactivation takes only the variant row.
    /// </summary>
    public Task<CatalogWriteResult<ProductVariantDetail>> SetVariantActiveAsync(int variantId, EntityTag? ifMatch, bool active, CancellationToken ct = default) =>
        RunAsync<ProductVariantDetail>(async token =>
        {
            var (row, failure) = await GuardAsync(ifMatch, () => store.VariantExistsAsync(variantId, token),
                () => active ? LockGateAndVariantAsync(variantId, token) : store.LockVariantAsync(variantId, token));
            if (failure is not null) return Rollback<ProductVariantDetail>(failure);

            var variant = row!.Entity;
            var tag = row.ETag;
            if (variant.IsActive != active) // already in the requested state: no-op, current representation and ETag
            {
                if (active && await shelves.GetCurrentShelfIdAsync(variantId, token) is { } shelfId) // the Shelf row is the last lock
                {
                    var locked = await shelves.LockShelfAsync(shelfId, token);
                    if (locked is { Entity.IsActive: false })
                    {
                        return Rollback<ProductVariantDetail>(new CatalogFailure.InUse(
                            $"The variant cannot be activated: its shelf '{locked.Entity.Code}' is inactive. Assign an active shelf first."));
                    }
                }

                AppendVariantAudit(AuditEventType.VariantActivationChanged, variantId, [new AuditChange("isActive", active ? "false" : "true", active ? "true" : "false")]);
                if (active) variant.Activate(); else variant.Deactivate();
                await store.SaveAsync(token);
                tag = store.TagOf(variant);
                if (active) await thresholds.EvaluateAsync([variantId], new ThresholdTrigger(ReplenishmentTriggerType.VariantActivation, null), token);
            }

            return await ReadVariantAsync(variantId, tag, token);
        }, ct);

    /// <summary>W(v) then V(v): the per-variant gate first (rule G). An unknown variant locks nothing and returns null.</summary>
    private async Task<Versioned<ProductVariant>?> LockGateAndVariantAsync(int variantId, CancellationToken token)
    {
        await store.LockWarehouseBalanceAsync(variantId, token);
        return await store.LockVariantAsync(variantId, token);
    }

    private async Task<TransactionOutcome<CatalogWriteResult<ProductVariantDetail>>> ReadVariantAsync(int variantId, EntityTag tag, CancellationToken token) =>
        await queries.GetVariantByIdAsync(variantId, token) is { } detail
            ? Commit(detail, tag)
            : throw new InvalidOperationException("The variant saved in this transaction cannot be read back.");

    private async Task<(string Sku, decimal Price)?> ValidateVariantAsync(VariantBody body, CatalogIssues issues, CancellationToken ct)
    {
        var sku = issues.Text(body.Sku, "sku", CatalogLimits.SkuMaxLength);
        var price = issues.Price(body.SalesPrice, "salesPrice");
        if (body.UnitId <= 0 || !await store.UnitExistsAsync(body.UnitId, ct)) issues.Add("unitId", "unitId must be the id of an existing unit.");
        return issues.Any ? null : (sku!, price!.Value);
    }

    private static bool HasFractionalPolicy(ProductVariant v) =>
        new[] { v.ShelfMinimum, v.ShelfRequestQuantity, v.WarehouseMinimum, v.TargetStock }.Any(q => q is { } x && x != decimal.Truncate(x));

    private static CatalogFailure DuplicateSku(string sku) => new CatalogFailure.Duplicate($"A variant with SKU '{sku}' already exists.");
}

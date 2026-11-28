using System.Globalization;
using YapiMarket.Application.Audit;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Application.Catalog;

/// <summary>
/// The supplier writes of ADR-050 slice S1: create, update, deactivate, and the variant-supplier replacement (ADR-047 child write of the
/// variant-wide ETag). Same pipeline as <see cref="CatalogShelfHandlers"/>: create-body validation, 404, 428 (lock-free), row lock + STALE_VERSION
/// under it, semantic 400, then DUPLICATE_VALUE. No applock, no Idempotency-Key (no stock moves). Locks: Supplier row, or Variant row then the
/// Supplier rows ascending.
/// </summary>
public sealed class SupplierHandlers(ITransactionRunner runner, ISupplierStore store, ICatalogWriteStore catalog, IAuditLog audit, IAuditActor actor)
{
    private static TransactionOutcome<CatalogWriteResult<T>> Rollback<T>(CatalogFailure failure) =>
        TransactionOutcome<CatalogWriteResult<T>>.RollbackWith(new CatalogWriteResult<T>.Failed(failure));

    private static TransactionOutcome<CatalogWriteResult<T>> Commit<T>(T value, EntityTag tag) =>
        TransactionOutcome<CatalogWriteResult<T>>.CommitWith(new CatalogWriteResult<T>.Succeeded(value, tag));

    private async Task<CatalogWriteResult<T>> RunAsync<T>(Func<CancellationToken, Task<TransactionOutcome<CatalogWriteResult<T>>>> work, CancellationToken ct)
    {
        try
        {
            return await runner.ExecuteAsync(work, ct);
        }
        catch (ServiceBusyException)
        {
            return new CatalogWriteResult<T>.Failed(new CatalogFailure.Busy());
        }
    }

    /// <summary>
    /// ADR-055 S4: one SupplierChanged row in the open unit of work. E-mail is never audited (personal data; the audit field guard refuses it).
    /// Create (<paramref name="old"/> null) lists the filled fields; an update lists only the changed ones and appends nothing when none changed.
    /// </summary>
    private void AppendSupplierAudit(int supplierId, SupplierBody? old, SupplierBody @new)
    {
        var changes = new List<AuditChange>();
        void Diff(string field, string? o, string? n)
        {
            if (!string.Equals(o, n, StringComparison.Ordinal)) changes.Add(new AuditChange(field, o, n));
        }

        // Audit rows are never purged: contact personal data is recorded as a marker only (null = absent, set, cleared, changed).
        void Redacted(string field, string? o, string? n)
        {
            var had = !string.IsNullOrEmpty(o);
            var has = !string.IsNullOrEmpty(n);
            if (!had && !has) return;
            if (had && has && string.Equals(o, n, StringComparison.Ordinal)) return;
            changes.Add(new AuditChange(field, had ? "set" : null, has ? (had ? "changed" : "set") : "cleared"));
        }

        Diff("code", old?.Code, @new.Code);
        Diff("name", old?.Name, @new.Name);
        Redacted("contactName", old?.ContactName, @new.ContactName);
        Redacted("phone", old?.Phone, @new.Phone);
        Redacted("address", old?.Address, @new.Address);
        if (changes.Count > 0) audit.Append(AuditEventType.SupplierChanged, "Supplier", supplierId.ToString(CultureInfo.InvariantCulture), changes, actor.UserId);
    }

    private static CatalogFailure DuplicateCode(string code) => new CatalogFailure.Duplicate($"A supplier with code '{code}' already exists.");

    private static TransactionOutcome<CatalogWriteResult<SupplierView>> CommitSupplier(Supplier s, EntityTag tag) =>
        Commit(new SupplierView(s.Id, s.Code, s.Name, s.ContactName, s.Phone, s.Email, s.Address, s.IsActive, tag), tag);

    private static (SupplierBody? Body, CatalogIssues Issues) Validate(SupplierBody body)
    {
        var issues = new CatalogIssues();
        var code = issues.Text(body.Code, "code", CatalogLimits.SupplierCodeMaxLength);
        var name = issues.Text(body.Name, "name", CatalogLimits.SupplierNameMaxLength);
        var contact = issues.OptionalText(body.ContactName, "contactName", CatalogLimits.SupplierContactNameMaxLength);
        var phone = issues.OptionalText(body.Phone, "phone", CatalogLimits.SupplierPhoneMaxLength);
        var email = issues.OptionalText(body.Email, "email", CatalogLimits.SupplierEmailMaxLength);
        var address = issues.OptionalText(body.Address, "address", CatalogLimits.SupplierAddressMaxLength);
        return (issues.Any ? null : new SupplierBody(code!, name!, contact, phone, email, address), issues);
    }

    public Task<CatalogWriteResult<SupplierView>> CreateSupplierAsync(SupplierBody body, CancellationToken ct = default)
    {
        var (valid, issues) = Validate(body);
        if (valid is null) return Task.FromResult<CatalogWriteResult<SupplierView>>(new CatalogWriteResult<SupplierView>.Failed(issues.Failure));

        return RunAsync<SupplierView>(async token =>
        {
            if (await store.CodeTakenAsync(valid.Code, 0, token)) return Rollback<SupplierView>(DuplicateCode(valid.Code));
            var supplier = new Supplier(valid.Code, valid.Name, valid.ContactName, valid.Phone, valid.Email, valid.Address);
            store.Add(supplier);
            if (await store.SaveAsync(token) == CatalogSave.Duplicate) return Rollback<SupplierView>(DuplicateCode(valid.Code));
            AppendSupplierAudit(supplier.Id, null, valid); // the id exists only after the save
            await store.SaveAsync(token);
            return CommitSupplier(supplier, store.TagOf(supplier));
        }, ct);
    }

    public Task<CatalogWriteResult<SupplierView>> UpdateSupplierAsync(int supplierId, EntityTag? ifMatch, SupplierBody body, CancellationToken ct = default) =>
        RunAsync<SupplierView>(async token =>
        {
            var (row, failure) = await CatalogWriteHandlers.GuardAsync(ifMatch, () => store.SupplierExistsAsync(supplierId, token), () => store.LockSupplierAsync(supplierId, token));
            if (failure is not null) return Rollback<SupplierView>(failure);

            var (valid, issues) = Validate(body);
            if (valid is null) return Rollback<SupplierView>(issues.Failure);
            if (await store.CodeTakenAsync(valid.Code, supplierId, token)) return Rollback<SupplierView>(DuplicateCode(valid.Code));

            var supplier = row!.Entity;
            AppendSupplierAudit(supplierId, new SupplierBody(supplier.Code, supplier.Name, supplier.ContactName, supplier.Phone, supplier.Email, supplier.Address), valid);
            supplier.Update(valid.Code, valid.Name, valid.ContactName, valid.Phone, valid.Email, valid.Address);
            if (await store.SaveAsync(token) == CatalogSave.Duplicate) return Rollback<SupplierView>(DuplicateCode(valid.Code));
            return CommitSupplier(supplier, store.TagOf(supplier));
        }, ct);

    /// <summary>Already inactive: no-op, current representation. Existing mappings stay (an inactive supplier only stops being selectable for new mappings and purchase orders).</summary>
    public Task<CatalogWriteResult<SupplierView>> DeactivateSupplierAsync(int supplierId, EntityTag? ifMatch, CancellationToken ct = default) =>
        RunAsync<SupplierView>(async token =>
        {
            var (row, failure) = await CatalogWriteHandlers.GuardAsync(ifMatch, () => store.SupplierExistsAsync(supplierId, token), () => store.LockSupplierAsync(supplierId, token));
            if (failure is not null) return Rollback<SupplierView>(failure);

            var supplier = row!.Entity;
            if (!supplier.IsActive) return CommitSupplier(supplier, row.ETag);
            audit.Append(AuditEventType.SupplierChanged, "Supplier", supplierId.ToString(CultureInfo.InvariantCulture), [new AuditChange("isActive", "true", "false")], actor.UserId);
            supplier.Deactivate();
            await store.SaveAsync(token);
            return CommitSupplier(supplier, store.TagOf(supplier));
        }, ct);

    /// <summary>
    /// Replaces the COMPLETE supplier list of a variant (child write of the variant-wide ETag, A3): If-Match is compared under the Variant lock,
    /// the Supplier rows are locked ascending after it, then the variant row is bumped. 400 keys <c>suppliers</c>, <c>suppliers[i].supplierId</c>,
    /// <c>suppliers[i].isDefault</c>. An INACTIVE supplier may stay mapped but cannot be newly mapped.
    /// </summary>
    public Task<CatalogWriteResult<VariantSuppliersView>> ReplaceVariantSuppliersAsync(
        int variantId, EntityTag? ifMatch, IReadOnlyList<VariantSupplierInput> suppliers, CancellationToken ct = default) =>
        RunAsync<VariantSuppliersView>(async token =>
        {
            var (row, failure) = await CatalogWriteHandlers.GuardAsync(ifMatch, () => catalog.VariantExistsAsync(variantId, token), () => catalog.LockVariantAsync(variantId, token));
            if (failure is not null) return Rollback<VariantSuppliersView>(failure);

            var issues = new CatalogIssues();
            if (suppliers.Count > CatalogLimits.MaxVariantSuppliers) issues.Add("suppliers", $"suppliers must contain at most {CatalogLimits.MaxVariantSuppliers} items.");
            var seen = new HashSet<int>();
            var defaultSeen = false;
            for (var i = 0; i < suppliers.Count; i++)
            {
                var item = suppliers[i];
                if (item.SupplierId <= 0) issues.Add($"suppliers[{i}].supplierId", "supplierId must be the id of an existing supplier.");
                else if (!seen.Add(item.SupplierId)) issues.Add($"suppliers[{i}].supplierId", "supplierId appears more than once.");
                if (item.IsDefault && defaultSeen) issues.Add($"suppliers[{i}].isDefault", "At most one supplier can be the default.");
                defaultSeen |= item.IsDefault;
            }

            if (issues.Any) return Rollback<VariantSuppliersView>(issues.Failure);

            var active = await store.LockSuppliersAsync(seen.Order().ToList(), token);
            var mapped = await store.GetMappedSupplierIdsAsync(variantId, token);
            for (var i = 0; i < suppliers.Count; i++)
            {
                var id = suppliers[i].SupplierId;
                if (!active.TryGetValue(id, out var isActive)) issues.Add($"suppliers[{i}].supplierId", "supplierId must be the id of an existing supplier.");
                else if (!isActive && !mapped.Contains(id)) issues.Add($"suppliers[{i}].supplierId", "supplierId must be an ACTIVE supplier.");
            }

            if (issues.Any) return Rollback<VariantSuppliersView>(issues.Failure);

            // ADR-055 S4: ids ascending, the default marked "*"; the row is flushed by the save inside ReplaceMappingsAsync.
            var before = Describe((await store.ListForVariantAsync(variantId, token))?.Items.Select(i => (i.Supplier.SupplierId, i.IsDefault)) ?? []);
            var after = Describe(suppliers.Select(i => (i.SupplierId, i.IsDefault)));
            if (!string.Equals(before, after, StringComparison.Ordinal))
            {
                audit.Append(AuditEventType.SupplierMappingReplaced, "Variant", variantId.ToString(CultureInfo.InvariantCulture), [new AuditChange("suppliers", before, after)], actor.UserId);
            }

            await store.ReplaceMappingsAsync(variantId, suppliers, token);
            var tag = await catalog.BumpVariantAsync(variantId, token);
            var view = await store.ListForVariantAsync(variantId, token) ?? throw new InvalidOperationException("The variant saved in this transaction cannot be read back.");
            return Commit(view, tag);
        }, ct);

    private static string Describe(IEnumerable<(int Id, bool IsDefault)> items) =>
        string.Join(",", items.OrderBy(i => i.Id).Select(i => i.Id.ToString(CultureInfo.InvariantCulture) + (i.IsDefault ? "*" : string.Empty)));
}

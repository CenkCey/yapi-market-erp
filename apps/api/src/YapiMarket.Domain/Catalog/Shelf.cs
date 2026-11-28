namespace YapiMarket.Domain.Catalog;

/// <summary>
/// A shelf location of the sales area (ADR-047 slice S4). The code is unique. A shelf is never deleted; it is deactivated, which the handler only
/// allows while no ACTIVE variant is assigned to it (rule needs data, so it lives in the handler).
/// </summary>
public class Shelf
{
    private Shelf() { } // EF Core

    public Shelf(string code, string name)
    {
        Code = Guard.RequiredText(code, CatalogLimits.ShelfCodeMaxLength, nameof(code));
        Name = Guard.RequiredText(name, CatalogLimits.ShelfNameMaxLength, nameof(name));
        IsActive = true;
    }

    public int Id { get; private set; }
    public string Code { get; private set; } = null!;
    public string Name { get; private set; } = null!;
    public bool IsActive { get; private set; }

    /// <summary>Full replacement of code and name.</summary>
    public void Update(string code, string name)
    {
        Code = Guard.RequiredText(code, CatalogLimits.ShelfCodeMaxLength, nameof(code));
        Name = Guard.RequiredText(name, CatalogLimits.ShelfNameMaxLength, nameof(name));
    }

    public void Deactivate() => IsActive = false;
}

/// <summary>
/// One period during which a variant was assigned to a shelf (history). At most one row per variant has <see cref="EndedAt"/> null (the current
/// assignment; the database enforces it with a filtered unique index). Rows are closed, never deleted or edited otherwise.
/// </summary>
public class VariantShelfAssignment
{
    private VariantShelfAssignment() { } // EF Core

    public VariantShelfAssignment(int variantId, int shelfId, DateTimeOffset assignedAt)
    {
        VariantId = Guard.PositiveId(variantId, nameof(variantId));
        ShelfId = Guard.PositiveId(shelfId, nameof(shelfId));
        AssignedAt = assignedAt;
    }

    public int Id { get; private set; }
    public int VariantId { get; private set; }
    public int ShelfId { get; private set; }
    public DateTimeOffset AssignedAt { get; private set; }
    public DateTimeOffset? EndedAt { get; private set; }

    public Shelf Shelf { get; private set; } = null!;

    public void End(DateTimeOffset endedAt)
    {
        if (EndedAt is not null) throw new InvalidOperationException("The assignment is already closed.");
        EndedAt = endedAt < AssignedAt ? AssignedAt : endedAt; // a clock step back must not violate EndedAt >= AssignedAt
    }
}

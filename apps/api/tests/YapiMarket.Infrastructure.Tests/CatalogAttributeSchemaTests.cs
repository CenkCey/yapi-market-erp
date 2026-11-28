using Microsoft.EntityFrameworkCore;
using YapiMarket.Domain.Catalog;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Catalog slice S2 (ADR-047): AddCatalogAttributes mapping, unique index names, cascade, option persistence.</summary>
public sealed class CatalogAttributeSchemaTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Category", "LocalDb")]
    public async Task Duplicate_category_name_and_attribute_key_raise_unique_violations_with_stable_names()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var cat = new Category("Kategori S2");
        ctx.Categories.Add(cat);
        await ctx.SaveChangesAsync(Ct);
        ctx.Add(new AttributeDefinition(cat.Id, "renk", "Renk", AttributeType.Text, false));
        await ctx.SaveChangesAsync(Ct);

        ctx.Categories.Add(new Category("KATEGORI S2".Replace("I", "İ")));
        var e1 = await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync(Ct));
        Assert.Contains("IX_Categories_Name", e1.InnerException!.Message);

        await using var ctx2 = db.CreateContext();
        ctx2.Add(new AttributeDefinition(cat.Id, "renk", "Baska", AttributeType.Text, false));
        var e2 = await Assert.ThrowsAsync<DbUpdateException>(() => ctx2.SaveChangesAsync(Ct));
        Assert.Contains("IX_AttributeDefinitions_CategoryId_Key", e2.InnerException!.Message);
    }

    [Fact]
    [Trait("Category", "LocalDb")]
    public async Task Options_round_trip_in_order_and_cascade_with_the_definition_but_category_delete_is_blocked()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var cat = new Category("Kategori S2b");
        ctx.Categories.Add(cat);
        await ctx.SaveChangesAsync(Ct);
        var def = new AttributeDefinition(cat.Id, "boy", "Boy", AttributeType.Option, true);
        def.ReplaceOptions([new(null, "B", true), new(null, "A", false)]);
        ctx.Add(def);
        await ctx.SaveChangesAsync(Ct);

        await using var ctx2 = db.CreateContext();
        var loaded = await ctx2.Set<AttributeDefinition>().Include(x => x.Options).SingleAsync(x => x.Id == def.Id, Ct);
        Assert.Equal(["B", "A"], loaded.Options.Select(o => o.Value));
        Assert.Equal([true, false], loaded.Options.Select(o => o.IsActive));

        await Assert.ThrowsAsync<DbUpdateException>(async () =>
        {
            await using var c = db.CreateContext();
            c.Categories.Remove(await c.Categories.SingleAsync(x => x.Id == cat.Id, Ct));
            await c.SaveChangesAsync(Ct);
        });

        await using var ctx3 = db.CreateContext();
        Assert.Equal(1, await ctx3.Database.ExecuteSqlAsync($"DELETE FROM dbo.AttributeDefinitions WHERE Id = {def.Id}", Ct));
        Assert.Equal(0, await ctx3.Set<AttributeOption>().CountAsync(x => x.AttributeDefinitionId == def.Id, Ct));
    }

    [Fact]
    [Trait("Category", "LocalDb")]
    public async Task Variant_attribute_values_enforce_key_one_value_check_and_no_cascade()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var variantId = (await StockTestData.AddVariantsAsync(ctx, 1, ct: Ct))[0];
        var cat = new Category("Kategori S3");
        ctx.Categories.Add(cat);
        await ctx.SaveChangesAsync(Ct);
        var def = new AttributeDefinition(cat.Id, "boy", "Boy", AttributeType.Option, false);
        def.ReplaceOptions([new(null, "A", true)]);
        var text = new AttributeDefinition(cat.Id, "renk", "Renk", AttributeType.Text, false);
        ctx.AddRange(def, text);
        await ctx.SaveChangesAsync(Ct);
        var optionId = def.Options[0].Id;

        ctx.Add(new VariantAttributeValue(variantId, def.Id, optionId, null));
        ctx.Add(new VariantAttributeValue(variantId, text.Id, null, "Kirmizi"));
        await ctx.SaveChangesAsync(Ct);

        // PK: one value per (variant, definition).
        await using var dup = db.CreateContext();
        dup.Add(new VariantAttributeValue(variantId, text.Id, null, "Mavi"));
        var e1 = await Assert.ThrowsAsync<DbUpdateException>(() => dup.SaveChangesAsync(Ct));
        Assert.Contains("PK_VariantAttributeValues", e1.InnerException!.Message);

        // CHECK: both set and neither set are refused by the database (the entity guard is bypassed with raw SQL).
        var third = new AttributeDefinition(cat.Id, "agirlik", "Agirlik", AttributeType.Text, false); // unused key, so only the CHECK can refuse
        ctx.Add(third);
        await ctx.SaveChangesAsync(Ct);
        var defId = third.Id;
        var bad = new FormattableString[]
        {
            $"INSERT dbo.VariantAttributeValues (VariantId, AttributeDefinitionId, OptionId, Value) VALUES ({variantId}, {defId}, NULL, NULL)",
            $"INSERT dbo.VariantAttributeValues (VariantId, AttributeDefinitionId, OptionId, Value) VALUES ({variantId}, {defId}, {optionId}, N'x')",
        };
        foreach (var sql in bad)
        {
            await using var c = db.CreateContext();
            var e = await Assert.ThrowsAnyAsync<Exception>(() => c.Database.ExecuteSqlAsync(sql, Ct));
            Assert.Contains("CK_VariantAttributeValues_OneValue", e.InnerException?.Message ?? e.Message);
        }

        // FK NO ACTION: referenced option, definition and variant cannot be deleted while a value uses them.
        var textId = text.Id;
        foreach (var sql in new FormattableString[]
        {
            $"DELETE FROM dbo.AttributeOptions WHERE Id = {optionId}",
            $"DELETE FROM dbo.AttributeDefinitions WHERE Id = {textId}",
            $"DELETE FROM dbo.ProductVariants WHERE VariantId = {variantId}",
        })
        {
            await using var c = db.CreateContext();
            await Assert.ThrowsAnyAsync<Exception>(() => c.Database.ExecuteSqlAsync(sql, Ct));
        }
    }
}

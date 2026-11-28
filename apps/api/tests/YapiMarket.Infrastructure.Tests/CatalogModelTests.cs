using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using YapiMarket.Domain.Catalog;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Inspects the EF model only; no database connection is opened.</summary>
public sealed class CatalogModelTests : IDisposable
{
    private readonly YapiMarketDbContext _context = new DesignTimeDbContextFactory().CreateDbContext([]);
    private IModel Model => _context.GetService<IDesignTimeModel>().Model;

    public void Dispose() => _context.Dispose();

    private IEntityType Entity<T>() => Model.FindEntityType(typeof(T))!;

    private static IProperty Prop(IEntityType e, string name) => e.FindProperty(name)!;

    private static StoreObjectIdentifier TableOf(IEntityType e) =>
        StoreObjectIdentifier.Create(e, StoreObjectType.Table)!.Value;

    [Theory]
    [InlineData(typeof(Unit), "Units")]
    [InlineData(typeof(Brand), "Brands")]
    [InlineData(typeof(Category), "Categories")]
    [InlineData(typeof(ProductFamily), "ProductFamilies")]
    [InlineData(typeof(ProductVariant), "ProductVariants")]
    public void Tables_are_plural_in_default_schema(Type type, string table)
    {
        var e = Model.FindEntityType(type)!;
        Assert.Equal(table, e.GetTableName());
        Assert.Null(e.GetSchema());
    }

    [Fact]
    public void SalesPrice_has_non_negative_check_constraint()
    {
        var c = Assert.Single(Entity<ProductVariant>().GetCheckConstraints(), x => x.Name == "CK_ProductVariants_SalesPrice_NonNegative");
        Assert.Equal("CK_ProductVariants_SalesPrice_NonNegative", c.Name);
        Assert.Equal("[SalesPrice] >= 0", c.Sql);
    }

    [Fact]
    public void String_lengths_come_from_CatalogLimits()
    {
        Assert.Equal(CatalogLimits.SkuMaxLength, Prop(Entity<ProductVariant>(), "Sku").GetMaxLength());
        Assert.Equal(CatalogLimits.ProductFamilyNameMaxLength, Prop(Entity<ProductFamily>(), "Name").GetMaxLength());
        Assert.Equal(CatalogLimits.BrandNameMaxLength, Prop(Entity<Brand>(), "Name").GetMaxLength());
        Assert.Equal(CatalogLimits.CategoryNameMaxLength, Prop(Entity<Category>(), "Name").GetMaxLength());
        Assert.Equal(CatalogLimits.UnitCodeMaxLength, Prop(Entity<Unit>(), "Code").GetMaxLength());
        Assert.Equal(CatalogLimits.UnitNameMaxLength, Prop(Entity<Unit>(), "Name").GetMaxLength());
    }

    [Fact]
    public void Required_text_columns_are_not_nullable()
    {
        Assert.False(Prop(Entity<ProductVariant>(), "Sku").IsNullable);
        Assert.False(Prop(Entity<ProductFamily>(), "Name").IsNullable);
        Assert.False(Prop(Entity<Brand>(), "Name").IsNullable);
        Assert.False(Prop(Entity<Category>(), "Name").IsNullable);
        Assert.False(Prop(Entity<Unit>(), "Code").IsNullable);
        Assert.False(Prop(Entity<Unit>(), "Name").IsNullable);
    }

    [Fact]
    public void SalesPrice_is_decimal_18_2()
    {
        var p = Prop(Entity<ProductVariant>(), "SalesPrice");
        Assert.Equal(CatalogLimits.MoneyPrecision, p.GetPrecision());
        Assert.Equal(CatalogLimits.MoneyScale, p.GetScale());
        Assert.Equal(18, p.GetPrecision());
        Assert.Equal(2, p.GetScale());
        Assert.False(p.IsNullable);
    }

    [Fact]
    public void VariantId_uses_sequence_default_and_is_not_identity()
    {
        var e = Entity<ProductVariant>();
        var p = Prop(e, nameof(ProductVariant.Id));
        var table = TableOf(e);

        Assert.Equal("VariantId", p.GetColumnName(table));
        Assert.Equal("int", p.GetColumnType());
        Assert.Equal(ValueGenerated.OnAdd, p.ValueGenerated);
        Assert.Contains("NEXT VALUE FOR [dbo].[VariantIdSequence]", p.GetDefaultValueSql(table));
        Assert.NotEqual(SqlServerValueGenerationStrategy.IdentityColumn, p.GetValueGenerationStrategy(table));
        Assert.Equal(new[] { "Id" }, e.FindPrimaryKey()!.Properties.Select(x => x.Name));
    }

    [Fact]
    public void VariantIdSequence_is_int_min1_start10001()
    {
        var seq = Model.FindSequence("VariantIdSequence", "dbo");
        Assert.NotNull(seq);
        Assert.Equal(typeof(int), seq!.Type);
        Assert.Equal(10001L, seq.StartValue);
        Assert.Equal(1L, seq.MinValue);
        Assert.Equal((long)int.MaxValue, seq.MaxValue);
        Assert.Equal(1, seq.IncrementBy);
        Assert.False(seq.IsCyclic);
        // NO CACHE cannot be expressed in the EF model; it is asserted in the LocalDB test via sys.sequences.
    }

    [Fact]
    public void Other_primary_keys_are_identity()
    {
        foreach (var t in new[] { typeof(Unit), typeof(Brand), typeof(Category), typeof(ProductFamily) })
        {
            var e = Model.FindEntityType(t)!;
            var p = e.FindProperty("Id")!;
            Assert.Equal(SqlServerValueGenerationStrategy.IdentityColumn, p.GetValueGenerationStrategy(TableOf(e)));
        }
    }

    [Fact]
    public void ProductFamily_brand_is_optional_and_category_required()
    {
        var e = Entity<ProductFamily>();
        Assert.True(Prop(e, "BrandId").IsNullable);
        Assert.False(Prop(e, "CategoryId").IsNullable);
    }

    [Fact]
    public void All_foreign_keys_restrict_deletes()
    {
        // Catalog entities only: identity/session tables (ADR-038) have their own FK tests in IdentityModelTests.
        var catalogTypes = new[] { typeof(Unit), typeof(Brand), typeof(Category), typeof(ProductFamily), typeof(ProductVariant) };
        var fks = catalogTypes.SelectMany(t => Model.FindEntityType(t)!.GetForeignKeys()).ToList();
        Assert.Equal(4, fks.Count);
        Assert.All(fks, fk => Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior));
    }

    [Theory]
    [InlineData(typeof(ProductFamily), nameof(ProductFamily.Category), typeof(Category), true)]
    [InlineData(typeof(ProductFamily), nameof(ProductFamily.Brand), typeof(Brand), false)]
    [InlineData(typeof(ProductVariant), nameof(ProductVariant.ProductFamily), typeof(ProductFamily), true)]
    [InlineData(typeof(ProductVariant), nameof(ProductVariant.Unit), typeof(Unit), true)]
    public void Foreign_keys_exist(Type dependent, string nav, Type principal, bool required)
    {
        var fk = Model.FindEntityType(dependent)!.FindNavigation(nav)!.ForeignKey;
        Assert.Equal(principal, fk.PrincipalEntityType.ClrType);
        Assert.Equal(required, fk.IsRequired);
    }

    private static bool HasIndex(IEntityType e, bool unique, params string[] props) =>
        e.GetIndexes().Any(i => i.IsUnique == unique && i.Properties.Select(p => p.Name).SequenceEqual(props));

    [Fact]
    public void Unique_indexes()
    {
        Assert.True(HasIndex(Entity<ProductVariant>(), true, "Sku"));
        Assert.True(HasIndex(Entity<Unit>(), true, "Code"));
        Assert.True(HasIndex(Entity<Brand>(), true, "Name"));
        Assert.True(HasIndex(Entity<Category>(), true, "Name"));
    }

    [Fact]
    public void Filter_and_sort_indexes()
    {
        var family = Entity<ProductFamily>();
        Assert.True(HasIndex(family, false, "CategoryId"));
        Assert.True(HasIndex(family, false, "BrandId"));
        Assert.True(HasIndex(family, false, "Name"));
        var variant = Entity<ProductVariant>();
        Assert.True(HasIndex(variant, false, "ProductFamilyId"));
        Assert.True(HasIndex(variant, false, "UnitId"));
        Assert.True(HasIndex(variant, false, "IsActive"));
        Assert.True(HasIndex(variant, false, "SalesPrice"));
    }

    [Fact]
    public void Collations_are_applied()
    {
        Assert.Equal(Persistence.Collations.TurkishName, Prop(Entity<Brand>(), "Name").GetCollation());
        Assert.Equal(Persistence.Collations.TurkishName, Prop(Entity<Category>(), "Name").GetCollation());
        Assert.Equal(Persistence.Collations.TurkishName, Prop(Entity<ProductFamily>(), "Name").GetCollation());
        Assert.Equal(Persistence.Collations.TurkishName, Prop(Entity<Unit>(), "Name").GetCollation());
        Assert.Equal(Persistence.Collations.CodeNeutral, Prop(Entity<Unit>(), "Code").GetCollation());
        Assert.Equal(Persistence.Collations.CodeNeutral, Prop(Entity<ProductVariant>(), "Sku").GetCollation());
        Assert.Equal("Turkish_100_CI_AS", Persistence.Collations.TurkishName);
        Assert.Equal("Latin1_General_100_CI_AS", Persistence.Collations.CodeNeutral);
    }
}

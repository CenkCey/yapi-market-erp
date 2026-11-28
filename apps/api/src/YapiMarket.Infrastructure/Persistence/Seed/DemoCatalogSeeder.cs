using Microsoft.EntityFrameworkCore;
using YapiMarket.Domain.Catalog;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.Infrastructure.Persistence.Seed;

/// <summary>
/// Development/demo data only. NEVER call from migrations or production startup.
/// Idempotent: does nothing if any catalog table already has rows. VariantIds come from the sequence.
/// </summary>
public static class DemoCatalogSeeder
{
    public static async Task<bool> SeedAsync(YapiMarketDbContext db, CancellationToken ct = default)
    {
        if (await db.Units.AnyAsync(ct) || await db.Brands.AnyAsync(ct) || await db.Categories.AnyAsync(ct)
            || await db.ProductFamilies.AnyAsync(ct) || await db.ProductVariants.AnyAsync(ct))
        {
            return false;
        }

        var adet = new Unit("PCS", "Adet");
        var kg = new Unit("KG", "Kilogram", allowsFractionalQuantity: true);
        var metre = new Unit("M", "Metre", allowsFractionalQuantity: true);
        var cuval = new Unit("BAG", "Çuval");
        db.Units.AddRange(adet, kg, metre, cuval);

        var nuh = new Brand("Nuh Çimento");
        var filli = new Brand("Filli Boya");
        var bosch = new Brand("Bosch");
        db.Brands.AddRange(nuh, filli, bosch);

        var cimento = new Category("Çimento");
        var boya = new Category("Boya");
        var hirdavat = new Category("Hırdavat");
        var agrega = new Category("Agrega");
        db.Categories.AddRange(cimento, boya, hirdavat, agrega);

        await db.SaveChangesAsync(ct); // ids are needed for the FKs

        var cimentoFam = new ProductFamily("Portland Çimento", cimento.Id, nuh.Id);
        var boyaFam = new ProductFamily("İç Cephe Silikonlu Boya", boya.Id, filli.Id);
        var matkap = new ProductFamily("Darbeli Matkap", hirdavat.Id, bosch.Id);
        var vida = new ProductFamily("Ahşap Vidası", hirdavat.Id); // brandless
        var kum = new ProductFamily("Dökme Kum", agrega.Id);       // brandless
        db.ProductFamilies.AddRange(cimentoFam, boyaFam, matkap, vida, kum);
        await db.SaveChangesAsync(ct);

        var variants = new[]
        {
            new ProductVariant(cimentoFam.Id, cuval.Id, "CIM-PC-42-50KG", 215.50m),
            new ProductVariant(cimentoFam.Id, cuval.Id, "CIM-PC-32-25KG", 128.75m),
            new ProductVariant(boyaFam.Id, adet.Id, "BOY-IC-BEYAZ-15L", 1899.90m),
            new ProductVariant(boyaFam.Id, adet.Id, "BOY-IC-BEYAZ-2.5L", 389.00m),
            new ProductVariant(matkap.Id, adet.Id, "MTK-BSH-GSB13RE", 2349.00m),
            new ProductVariant(vida.Id, kg.Id, "VDA-AHS-4X40", 96.40m),
            new ProductVariant(kum.Id, kg.Id, "KUM-DOKME-INSAAT", 1.85m),
            new ProductVariant(boyaFam.Id, adet.Id, "BOY-IC-KIRIK-BEYAZ-7.5L", 949.25m, isActive: false),
        };
        db.ProductVariants.AddRange(variants);
        await db.SaveChangesAsync(ct); // VariantIds come from the sequence

        // ADR-039 D4: every variant gets its zero balance rows (SHELF_AREA, WAREHOUSE, TRANSIT) together with the variant.
        await StockBalanceRows.EnsureAsync(db, variants.Select(v => v.Id).ToArray(), ct);
        await db.SaveChangesAsync(ct);
        return true;
    }
}

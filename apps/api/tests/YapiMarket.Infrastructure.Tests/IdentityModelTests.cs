using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using YapiMarket.Domain.Catalog;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Persistence.Configurations;
using YapiMarket.Infrastructure.Persistence.Migrations;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>ADR-038 identity/session model. Inspects the EF model and migration objects only; no database connection is opened.</summary>
public sealed class IdentityModelTests : IDisposable
{
    private readonly YapiMarketDbContext _context = new DesignTimeDbContextFactory().CreateDbContext([]);
    private IModel Model => _context.GetService<IDesignTimeModel>().Model;

    public void Dispose() => _context.Dispose();

    private IEntityType Entity<T>() => Model.FindEntityType(typeof(T))!;

    private static IProperty Prop(IEntityType e, string name) => e.FindProperty(name)!;

    private static IIndex IndexOn(IEntityType e, string property) =>
        e.GetIndexes().Single(i => i.Properties.Count == 1 && i.Properties[0].Name == property);

    private static IForeignKey Fk(IEntityType e, string property) =>
        e.GetForeignKeys().Single(f => f.Properties.Count == 1 && f.Properties[0].Name == property);

    // ---------- tables ----------

    [Fact]
    public void Model_contains_exactly_the_expected_tables()
    {
        var tables = Model.GetEntityTypes().Select(e => e.GetTableName()).Where(n => n is not null).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(ExpectedSchema.Tables, tables);
        // The only entity without a table is the keyless read projection of StockBalances (ToSqlQuery, not migrated).
        Assert.Equal("StockBalanceReadRow", Assert.Single(Model.GetEntityTypes(), e => e.GetTableName() is null).ClrType.Name);
        // Unused Identity tables are omitted (claims, logins, tokens, passkeys).
        Assert.Null(Model.FindEntityType(typeof(IdentityUserClaim<Guid>)));
        Assert.Null(Model.FindEntityType(typeof(IdentityRoleClaim<Guid>)));
        Assert.Null(Model.FindEntityType(typeof(IdentityUserLogin<Guid>)));
        Assert.Null(Model.FindEntityType(typeof(IdentityUserToken<Guid>)));
        Assert.Null(Model.FindEntityType(typeof(IdentityUserPasskey<Guid>)));
    }

    [Theory]
    [InlineData(typeof(AppUser), "Users")]
    [InlineData(typeof(AppRole), "Roles")]
    [InlineData(typeof(IdentityUserRole<Guid>), "UserRoles")]
    [InlineData(typeof(AuthSession), "AuthSessions")]
    [InlineData(typeof(RefreshToken), "RefreshTokens")]
    public void Identity_tables_are_plural_in_default_schema(Type type, string table)
    {
        var e = Model.FindEntityType(type)!;
        Assert.Equal(table, e.GetTableName());
        Assert.Null(e.GetSchema());
    }

    [Fact]
    public void Catalog_model_is_unchanged_by_the_identity_switch()
    {
        Assert.Equal("dbo", Model.GetSequences().Single().Schema);
        Assert.Equal(ProductVariantConfiguration.VariantIdSequence, Model.GetSequences().Single().Name);
        Assert.Equal("VariantId", Prop(Entity<ProductVariant>(), "Id").GetColumnName());
        Assert.Equal("[SalesPrice] >= 0", Assert.Single(Entity<ProductVariant>().GetCheckConstraints(), x => x.Name == "CK_ProductVariants_SalesPrice_NonNegative").Sql);
    }

    [Fact]
    public void Migration_AddIdentityAndSessions_has_no_operations_on_catalog_objects()
    {
        string[] catalog = ["Units", "Brands", "Categories", "ProductFamilies", "ProductVariants", "VariantIdSequence"];
        var migration = new AddIdentityAndSessions();
        foreach (var op in migration.UpOperations.Concat(migration.DownOperations))
        {
            var touched = op switch
            {
                CreateTableOperation o => o.Name,
                DropTableOperation o => o.Name,
                AlterTableOperation o => o.Name,
                AddColumnOperation o => o.Table,
                DropColumnOperation o => o.Table,
                AlterColumnOperation o => o.Table,
                CreateIndexOperation o => o.Table,
                DropIndexOperation o => o.Table!,
                AddForeignKeyOperation o => o.Table,
                DropForeignKeyOperation o => o.Table,
                AddCheckConstraintOperation o => o.Table,
                InsertDataOperation o => o.Table,
                CreateSequenceOperation o => o.Name,
                SqlOperation o => o.Sql,
                _ => null,
            };
            if (touched is null)
            {
                continue;
            }

            foreach (var name in catalog)
            {
                Assert.DoesNotContain(name, touched);
            }
        }

        Assert.DoesNotContain(migration.UpOperations, o => o is AlterColumnOperation or DropColumnOperation or DropTableOperation or SqlOperation);
    }

    // ---------- Users ----------

    [Fact]
    public void User_name_is_ascii_limited_64_with_neutral_collation_and_unique_normalized_name()
    {
        var u = Entity<AppUser>();
        foreach (var name in new[] { "UserName", "NormalizedUserName" })
        {
            var p = Prop(u, name);
            Assert.Equal(64, p.GetMaxLength());
            Assert.False(p.IsNullable);
            Assert.Equal(Collations.CodeNeutral, p.GetCollation());
        }

        var idx = IndexOn(u, "NormalizedUserName");
        Assert.True(idx.IsUnique);
        Assert.Equal("IX_Users_NormalizedUserName", idx.GetDatabaseName());
        Assert.Null(idx.GetFilter()); // column is NOT NULL, no filter needed

        var check = Assert.Single(u.GetCheckConstraints());
        Assert.Equal("CK_Users_UserName_Format", check.Name);
        Assert.Contains("NOT LIKE '%[^-a-z0-9._]%'", check.Sql);
        Assert.Contains("Latin1_General_100_BIN2", check.Sql);
    }

    [Fact]
    public void Email_is_optional_and_not_unique()
    {
        var u = Entity<AppUser>();
        Assert.True(Prop(u, "Email").IsNullable);
        Assert.True(Prop(u, "NormalizedEmail").IsNullable);
        Assert.False(IndexOn(u, "NormalizedEmail").IsUnique);
        Assert.DoesNotContain(u.GetIndexes(), i => i.IsUnique && i.Properties.Any(p => p.Name is "Email" or "NormalizedEmail"));
    }

    [Fact]
    public void User_extra_columns_match_ADR_038()
    {
        var u = Entity<AppUser>();
        var display = Prop(u, "DisplayName");
        Assert.Equal(100, display.GetMaxLength());
        Assert.False(display.IsNullable);
        Assert.Equal(Collations.TurkishName, display.GetCollation());

        var active = Prop(u, "IsActive");
        Assert.False(active.IsNullable);
        Assert.Equal(true, active.GetDefaultValue());
        Assert.Equal(ValueGenerated.Never, active.ValueGenerated); // EF must send an explicit false, never fall back to the default

        Assert.Equal(typeof(DateTimeOffset), Prop(u, "CreatedAt").ClrType);
        Assert.False(Prop(u, "CreatedAt").IsNullable);
        Assert.Equal(typeof(DateTimeOffset?), Prop(u, "DeactivatedAt").ClrType);
        Assert.True(Prop(u, "DeactivatedAt").IsNullable);
    }

    [Fact]
    public void Identity_optimistic_stamps_and_lockout_columns_exist()
    {
        var u = Entity<AppUser>();
        Assert.True(Prop(u, "ConcurrencyStamp").IsConcurrencyToken);
        foreach (var name in new[] { "PasswordHash", "SecurityStamp", "LockoutEnd", "LockoutEnabled", "AccessFailedCount" })
        {
            Assert.NotNull(u.FindProperty(name));
        }
    }

    // ---------- Roles ----------

    [Fact]
    public void Roles_are_seeded_with_five_fixed_rows()
    {
        var seed = Entity<AppRole>().GetSeedData().ToArray();
        Assert.Equal(5, seed.Length);

        var expected = new (Guid Id, string Name)[]
        {
            (Guid.Parse("0b3ae6a7-3e0a-408e-ba9e-9a5b8e5e19a2"), "Manager"),
            (Guid.Parse("e909f6a2-9d67-40b2-bfdb-d5acd3c47d56"), "Purchasing"),
            (Guid.Parse("f37630e4-67bc-4a53-90eb-b38444044027"), "Warehouse"),
            (Guid.Parse("d8a30736-70c3-4aeb-a016-cd1a458d2fd7"), "Shelf"),
            (Guid.Parse("fa0d788f-6fac-4877-a690-398e54135cda"), "Sales"),
        };
        foreach (var (id, name) in expected)
        {
            var row = Assert.Single(seed, s => (Guid)s["Id"]! == id);
            Assert.Equal(name, row["Name"]);
            Assert.Equal(name.ToUpperInvariant(), row["NormalizedName"]);
            Assert.Equal(id.ToString("D"), row["ConcurrencyStamp"]); // constant: seed must be deterministic
        }
    }

    [Fact]
    public void Role_constants_cover_the_seed_exactly()
    {
        Assert.Equal(new[] { "Manager", "Purchasing", "Warehouse", "Shelf", "Sales" }, AppRoles.All.Select(r => r.Name));
        Assert.Equal(5, AppRoles.All.Select(r => r.Id).Distinct().Count());
        Assert.Equal(AppRoles.ManagerId, AppRoles.All[0].Id);
    }

    [Fact]
    public void Role_name_is_unique_by_normalized_name()
    {
        var idx = IndexOn(Entity<AppRole>(), "NormalizedName");
        Assert.True(idx.IsUnique);
        Assert.Equal("IX_Roles_NormalizedName", idx.GetDatabaseName());
    }

    [Fact]
    public void UserRoles_has_composite_key_and_expected_delete_behaviours()
    {
        var ur = Entity<IdentityUserRole<Guid>>();
        Assert.Equal(new[] { "UserId", "RoleId" }, ur.FindPrimaryKey()!.Properties.Select(p => p.Name));
        Assert.Equal(DeleteBehavior.Restrict, Fk(ur, "RoleId").DeleteBehavior);
        Assert.Equal(DeleteBehavior.Cascade, Fk(ur, "UserId").DeleteBehavior);
    }

    // ---------- AuthSession ----------

    [Fact]
    public void AuthSession_columns()
    {
        var s = Entity<AuthSession>();
        Assert.Equal("Id", s.FindPrimaryKey()!.Properties.Single().Name);
        Assert.Equal(typeof(Guid), Prop(s, "Id").ClrType);
        Assert.Equal(ValueGenerated.Never, Prop(s, "Id").ValueGenerated);

        Assert.Equal("tinyint", Prop(s, "Channel").GetColumnType());
        Assert.Equal(100, Prop(s, "DeviceLabel").GetMaxLength());
        Assert.True(Prop(s, "DeviceLabel").IsNullable);
        Assert.Equal(32, Prop(s, "RevokedReason").GetMaxLength());
        Assert.False(Prop(s, "RevokedReason").IsUnicode()); // varchar
        Assert.Equal(45, Prop(s, "CreatedIp").GetMaxLength());

        foreach (var name in new[] { "CreatedAt", "LastSeenAt", "IdleExpiresAt" })
        {
            Assert.Equal(typeof(DateTimeOffset), Prop(s, name).ClrType);
            Assert.False(Prop(s, name).IsNullable);
        }

        foreach (var name in new[] { "AbsoluteExpiresAt", "RevokedAt", "RevokedByUserId", "RevokedReason", "DeviceLabel", "CreatedIp" })
        {
            Assert.True(Prop(s, name).IsNullable, name);
        }
    }

    [Fact]
    public void AuthSession_has_rowversion_concurrency_token()
    {
        var rv = Prop(Entity<AuthSession>(), "RowVersion");
        Assert.True(rv.IsConcurrencyToken);
        Assert.Equal(ValueGenerated.OnAddOrUpdate, rv.ValueGenerated);
        Assert.Equal("rowversion", rv.GetColumnType());
    }

    [Fact]
    public void AuthSession_foreign_keys_are_restrict()
    {
        var s = Entity<AuthSession>();
        var user = Fk(s, "UserId");
        Assert.Equal(DeleteBehavior.Restrict, user.DeleteBehavior);
        Assert.True(user.IsRequired);
        Assert.Equal(typeof(AppUser), user.PrincipalEntityType.ClrType);

        var by = Fk(s, "RevokedByUserId");
        Assert.Equal(DeleteBehavior.Restrict, by.DeleteBehavior);
        Assert.False(by.IsRequired);
    }

    [Fact]
    public void AuthSession_indexes_are_active_filtered_user_and_idle_expiry()
    {
        var s = Entity<AuthSession>();
        var active = IndexOn(s, "UserId");
        Assert.Equal("[RevokedAt] IS NULL", active.GetFilter());
        Assert.Equal("IX_AuthSessions_UserId_Active", active.GetDatabaseName());
        Assert.False(active.IsUnique);
        Assert.Equal("IX_AuthSessions_IdleExpiresAt", IndexOn(s, "IdleExpiresAt").GetDatabaseName());
    }

    [Fact]
    public void AuthSession_check_constraints_guard_channel_reason_and_revocation_consistency()
    {
        var names = Entity<AuthSession>().GetCheckConstraints().Select(c => c.Name).OrderBy(n => n).ToArray();
        Assert.Equal(
            new[] { "CK_AuthSessions_Channel", "CK_AuthSessions_Revocation_Consistent", "CK_AuthSessions_RevokedReason" },
            names);
    }

    [Fact]
    public void Channel_and_reason_enums_have_the_contract_values()
    {
        Assert.Equal((byte)1, (byte)AuthChannel.Web);
        Assert.Equal((byte)2, (byte)AuthChannel.Mobile);
        Assert.Equal(
            new[] { "Logout", "TokenReuse", "UserDeactivated", "PasswordChanged", "AdminRevoked", "Superseded" },
            Enum.GetNames<SessionRevocationReason>());
        var sql = Entity<AuthSession>().GetCheckConstraints().Single(c => c.Name == "CK_AuthSessions_RevokedReason").Sql;
        foreach (var name in Enum.GetNames<SessionRevocationReason>())
        {
            Assert.Contains($"'{name}'", sql);
        }
    }

    // ---------- RefreshToken ----------

    [Fact]
    public void RefreshToken_columns_and_key()
    {
        var t = Entity<RefreshToken>();
        Assert.Equal(typeof(long), Prop(t, "Id").ClrType);
        Assert.Equal(ValueGenerated.OnAdd, Prop(t, "Id").ValueGenerated);
        Assert.Equal("binary(32)", Prop(t, "TokenHash").GetColumnType());
        Assert.False(Prop(t, "TokenHash").IsNullable);
        Assert.Equal(typeof(byte[]), Prop(t, "TokenHash").ClrType);
        foreach (var name in new[] { "IssuedAt", "ExpiresAt" })
        {
            Assert.Equal(typeof(DateTimeOffset), Prop(t, name).ClrType);
            Assert.False(Prop(t, name).IsNullable);
        }

        Assert.True(Prop(t, "ConsumedAt").IsNullable);
        Assert.True(Prop(t, "ReplacedById").IsNullable);
        // No plaintext token property exists on the entity.
        Assert.DoesNotContain(t.GetProperties(), p => p.ClrType == typeof(string));
    }

    [Fact]
    public void RefreshToken_hash_has_unique_index()
    {
        var idx = IndexOn(Entity<RefreshToken>(), "TokenHash");
        Assert.True(idx.IsUnique);
        Assert.Equal("IX_RefreshTokens_TokenHash", idx.GetDatabaseName());
    }

    [Fact]
    public void RefreshToken_foreign_keys_have_no_cascade()
    {
        var t = Entity<RefreshToken>();
        var session = Fk(t, "SessionId");
        Assert.Equal(DeleteBehavior.Restrict, session.DeleteBehavior);
        Assert.Equal(typeof(AuthSession), session.PrincipalEntityType.ClrType);

        var replaced = Fk(t, "ReplacedById");
        Assert.Equal(DeleteBehavior.Restrict, replaced.DeleteBehavior);
        Assert.Equal(typeof(RefreshToken), replaced.PrincipalEntityType.ClrType);
        Assert.False(replaced.IsRequired);
    }

    // ---------- hasher ----------

    [Fact]
    public void Hasher_returns_32_bytes_and_is_deterministic_and_input_sensitive()
    {
        var a = RefreshTokenHasher.Hash("token-a");
        Assert.Equal(32, a.Length);
        Assert.Equal(a, RefreshTokenHasher.Hash("token-a"));
        Assert.NotEqual(a, RefreshTokenHasher.Hash("token-b"));
        // Known SHA-256 vector ("abc").
        Assert.Equal(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            Convert.ToHexStringLower(RefreshTokenHasher.Hash("abc")));
        Assert.Throws<ArgumentException>(() => RefreshTokenHasher.Hash(""));
    }

    [Fact]
    public void New_tokens_are_256_bit_base64url_and_unique()
    {
        var tokens = Enumerable.Range(0, 50).Select(_ => RefreshTokenHasher.NewToken()).ToArray();
        Assert.Equal(50, tokens.Distinct().Count());
        Assert.All(tokens, t =>
        {
            Assert.Equal(43, t.Length);
            Assert.Matches("^[A-Za-z0-9_-]+$", t);
        });
    }
}

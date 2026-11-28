using YapiMarket.Domain.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Input validation: no database access happens for invalid input (the context points at a database that is never created).</summary>
public sealed class ManagerAccountProvisionerValidationTests
{
    private const string Good = "Tr0ub4dor&3-horse";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = AuthTestData.Now;

    private static async Task<ManagerProvisioningResult> RunAsync(string userName, string displayName, string password)
    {
        await using var ctx = DesignTimeDbContextFactory.CreateDbContext(
            @"Server=(localdb)\MSSQLLocalDB;Database=YapiMarket_Test_NeverCreated;Trusted_Connection=True;TrustServerCertificate=True;Connect Timeout=1");
        var provisioner = new ManagerAccountProvisioner(ctx, PasswordHashing.CreateHasher(1000));
        return await provisioner.CreateFirstManagerAsync(userName, displayName, password, Now, Ct);
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("ünal")]
    [InlineData("a@b")]
    [InlineData("a/b")]
    [InlineData("K.user")] // KELVIN SIGN lower-cases to ASCII 'k'
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123x")] // 65 chars
    [InlineData("a'; DROP TABLE Users;--")]
    [InlineData("ıstanbul")] // dotless i
    public async Task Invalid_user_names_are_rejected_before_any_database_access(string userName) =>
        Assert.IsType<ManagerProvisioningResult.InvalidUserName>(await RunAsync(userName, "Ayşe Yönetici", Good));

    [Fact]
    public async Task Null_inputs_are_rejected_not_thrown()
    {
        Assert.IsType<ManagerProvisioningResult.InvalidUserName>(await RunAsync(null!, "Ayşe", Good));
        Assert.IsType<ManagerProvisioningResult.InvalidDisplayName>(await RunAsync("mgr", null!, Good));
        var rejected = Assert.IsType<ManagerProvisioningResult.PasswordRejected>(await RunAsync("mgr", "Ayşe", null!));
        Assert.Contains(PasswordRejection.TooShort, rejected.Reasons);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n")]
    [InlineData("Ayşe\nYönetici")]
    [InlineData("Ayşe\u0000")]
    [InlineData("Ayşe\u0085Yönetici")]
    public async Task Invalid_display_names_are_rejected(string displayName) =>
        Assert.IsType<ManagerProvisioningResult.InvalidDisplayName>(await RunAsync("mgr", displayName, Good));

    [Theory]
    [InlineData(0x202E, "RIGHT-TO-LEFT OVERRIDE")]
    [InlineData(0x200E, "LEFT-TO-RIGHT MARK")]
    [InlineData(0x200B, "ZERO WIDTH SPACE")]
    [InlineData(0x00AD, "SOFT HYPHEN")]
    [InlineData(0xFEFF, "BOM / ZERO WIDTH NO-BREAK SPACE")]
    [InlineData(0x2066, "LEFT-TO-RIGHT ISOLATE")]
    [InlineData(0xE0001, "LANGUAGE TAG (supplementary plane, surrogate pair)")]
    [InlineData(0x2028, "LINE SEPARATOR")]
    [InlineData(0x2029, "PARAGRAPH SEPARATOR")]
    public async Task Display_names_with_format_or_separator_characters_are_rejected_wherever_they_sit(int codePoint, string name)
    {
        var c = char.ConvertFromUtf32(codePoint);
        Assert.True(await RunAsync("mgr", "Ay" + c + "se", Good) is ManagerProvisioningResult.InvalidDisplayName, name);
        if (!char.IsWhiteSpace(c, 0)) // whitespace at the ends is simply trimmed away, which is fine
        {
            Assert.True(await RunAsync("mgr", c + "Ayse", Good) is ManagerProvisioningResult.InvalidDisplayName, name);
            Assert.True(await RunAsync("mgr", "Ayse" + c, Good) is ManagerProvisioningResult.InvalidDisplayName, name);
        }
    }

    [Fact]
    public async Task A_display_name_with_a_lone_surrogate_is_rejected()
    {
        Assert.IsType<ManagerProvisioningResult.InvalidDisplayName>(await RunAsync("mgr", "Ayse" + (char)0xD800, Good));
        Assert.IsType<ManagerProvisioningResult.InvalidDisplayName>(await RunAsync("mgr", (char)0xDC00 + "Ayse", Good));
    }


    [Fact]
    public async Task Display_name_longer_than_100_characters_is_rejected_after_trimming()
    {
        Assert.IsType<ManagerProvisioningResult.InvalidDisplayName>(await RunAsync("mgr", new string('a', 101), Good));
        Assert.IsType<ManagerProvisioningResult.InvalidDisplayName>(await RunAsync("mgr", "  " + new string('a', 101) + "  ", Good));
    }

    [Theory]
    [InlineData("short1!", PasswordRejection.TooShort)]
    [InlineData("123456789", PasswordRejection.TooShort)] // 9 chars
    [InlineData("Password1234!", PasswordRejection.TooCommon)] // blocklist word + trailing filler
    [InlineData("1234567890", PasswordRejection.TooCommon)]
    [InlineData("qwerty1234567", PasswordRejection.TooCommon)]
    [InlineData("qwertyuiop", PasswordRejection.TooCommon)]
    [InlineData("Parola123456", PasswordRejection.TooCommon)]
    [InlineData("şifre123456", PasswordRejection.TooCommon)] // Turkish folding
    [InlineData("ŞİFRE-12345", PasswordRejection.TooCommon)]
    [InlineData("Galatasaray1905", PasswordRejection.TooCommon)]
    [InlineData("aaaaaaaaaaaa", PasswordRejection.TooCommon)]
    [InlineData("YapiMarket2026!", PasswordRejection.TooCommon)]
    [InlineData("mgr.istanbul-secret", PasswordRejection.ContainsUserName)]
    [InlineData("MGR.ISTANBUL", PasswordRejection.ContainsUserName)]
    public async Task Weak_passwords_are_rejected_with_the_matching_reason(string password, PasswordRejection expected)
    {
        var result = Assert.IsType<ManagerProvisioningResult.PasswordRejected>(await RunAsync("mgr.istanbul", "Ayşe", password));
        Assert.Contains(expected, result.Reasons);
    }

    [Fact]
    public async Task Password_of_129_code_points_is_too_long_and_128_is_not()
    {
        var tooLong = Assert.IsType<ManagerProvisioningResult.PasswordRejected>(await RunAsync("mgr", "Ayşe", Varied(129)));
        Assert.Equal(new[] { PasswordRejection.TooLong }, tooLong.Reasons);
        Assert.Equal(129, ManagerPasswordPolicy.CodePointCount(Varied(129)));
        Assert.Empty(ManagerPasswordPolicy.Evaluate("mgr", Varied(128)));
        Assert.Equal(new[] { PasswordRejection.TooShort }, ManagerPasswordPolicy.Evaluate("mgr", Varied(9)));
        Assert.Empty(ManagerPasswordPolicy.Evaluate("mgr", Varied(10)));
    }

    [Fact]
    public void Length_counts_code_points_not_utf16_units_and_the_password_is_not_trimmed()
    {
        const string tenEmoji = "😀😁😂🤣😃😄😅😆😉😊"; // 10 code points, 20 UTF-16 units, all different
        Assert.Equal(10, ManagerPasswordPolicy.CodePointCount(tenEmoji));
        Assert.Empty(ManagerPasswordPolicy.Evaluate("mgr", tenEmoji));
        Assert.Equal(new[] { PasswordRejection.TooShort }, ManagerPasswordPolicy.Evaluate("mgr", "😀😁😂🤣😃😄😅😆😉")); // 9 code points
        Assert.Empty(ManagerPasswordPolicy.Evaluate("mgr", "  x Y z 1 2  ")); // spaces count, nothing is trimmed
        Assert.Empty(ManagerPasswordPolicy.Evaluate("mgr", "          1a")); // 12 code points, leading spaces kept
    }

    [Fact]
    public void Contains_rule_needs_a_user_name_of_three_or_more_characters_equality_always_applies()
    {
        Assert.Empty(ManagerPasswordPolicy.Evaluate("ab", "xxabxxQ9!zzzz")); // 2-char name: substring not enforced
        Assert.Contains(PasswordRejection.ContainsUserName, ManagerPasswordPolicy.Evaluate("ab", "AB"));
        Assert.Contains(PasswordRejection.ContainsUserName, ManagerPasswordPolicy.Evaluate("abc", "xxABCxxQ9!zzzz"));
        Assert.Empty(ManagerPasswordPolicy.Evaluate("", Good));
    }

    [Fact]
    public void Reasons_can_combine_and_never_include_the_password()
    {
        var reasons = ManagerPasswordPolicy.Evaluate("password", "password");
        Assert.Contains(PasswordRejection.TooShort, reasons);
        Assert.Contains(PasswordRejection.TooCommon, reasons);
        Assert.Contains(PasswordRejection.ContainsUserName, reasons);
        Assert.DoesNotContain("password", string.Join(",", reasons), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Varied, non-repeating, non-blocklisted text of exactly <paramref name="codePoints"/> code points.</summary>
    private static string Varied(int codePoints) =>
        new(Enumerable.Range(0, codePoints).Select(i => (char)(i % 2 == 0 ? 'a' + (i / 2) % 26 : 'A' + (i * 7) % 26)).ToArray());
}

/// <summary>Provisioner against throwaway LocalDB databases (fresh database per test: the rules depend on global Manager state).</summary>
[Trait("Category", "LocalDb")]
public sealed class ManagerAccountProvisionerLocalDbTests
{
    private const string Pw = "Tr0ub4dor&3-horse";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = AuthTestData.Now;

    private static ManagerAccountProvisioner Make(YapiMarketDbContext ctx, int iterations = 1000, ILogger<ManagerAccountProvisioner>? logger = null) =>
        new(ctx, PasswordHashing.CreateHasher(iterations), logger);

    private static async Task<ManagerProvisioningResult> ProvisionAsync(
        LocalDbTestDatabase db, string userName = "first.manager", string displayName = "  Ayşe Yönetici ", string password = Pw)
    {
        await using var ctx = db.CreateContext();
        return await Make(ctx).CreateFirstManagerAsync(userName, displayName, password, Now, Ct);
    }

    private static async Task<(int Users, int ManagerRoles, int AllRoleRows)> CountsAsync(LocalDbTestDatabase db)
    {
        await using var ctx = db.CreateContext();
        return (await ctx.Users.CountAsync(Ct),
            await ctx.UserRoles.CountAsync(ur => ur.RoleId == AppRoles.ManagerId, Ct),
            await ctx.UserRoles.CountAsync(Ct));
    }

    [Fact]
    public async Task Creates_an_active_user_with_the_Manager_role_and_a_verifiable_210k_V3_hash_and_no_plaintext()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var services = new ServiceCollection();
        services.AddSingleton(new AuthLockoutOptions());
        services.AddSingleton<ISecurityEventLog>(new CapturingSecurityEventLog());
        services.AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:YapiMarket"] = db.ConnectionString,
        }).Build());
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        ManagerProvisioningResult result;
        await using (var scope = provider.CreateAsyncScope())
        {
            result = await scope.ServiceProvider.GetRequiredService<ManagerAccountProvisioner>()
                .CreateFirstManagerAsync("First.Manager", "  Ayşe Yönetici ", Pw, Now.AddHours(3), Ct);
        }

        var created = Assert.IsType<ManagerProvisioningResult.Created>(result);
        await using var ctx = db.CreateContext();
        var user = await ctx.Users.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(created.UserId, user.Id);
        Assert.Equal("first.manager", user.UserName);
        Assert.Equal("FIRST.MANAGER", user.NormalizedUserName);
        Assert.Equal("Ayşe Yönetici", user.DisplayName);
        Assert.True(user.IsActive);
        Assert.True(user.LockoutEnabled);
        Assert.Equal(0, user.AccessFailedCount);
        Assert.Equal(Now.AddHours(3), user.CreatedAt);
        Assert.Null(user.DeactivatedAt);
        Assert.False(string.IsNullOrEmpty(user.SecurityStamp));
        Assert.False(string.IsNullOrEmpty(user.ConcurrencyStamp));

        var link = Assert.Single(await ctx.UserRoles.AsNoTracking().ToListAsync(Ct));
        Assert.Equal(user.Id, link.UserId);
        Assert.Equal(AppRoles.ManagerId, link.RoleId);

        // 210000 iterations, V3 (HMAC-SHA512), verifies with the registered hasher; the plaintext is nowhere in the row.
        var hash = Convert.FromBase64String(user.PasswordHash!);
        Assert.Equal(0x01, hash[0]);
        Assert.Equal(2u, ReadUInt32(hash, 1));
        Assert.Equal(210_000u, ReadUInt32(hash, 5));
        await using (var scope = provider.CreateAsyncScope())
        {
            var hasher = scope.ServiceProvider.GetRequiredService<IPasswordHasher<AppUser>>();
            Assert.Equal(PasswordVerificationResult.Success, hasher.VerifyHashedPassword(user, user.PasswordHash!, Pw));
            Assert.Equal(PasswordVerificationResult.Failed, hasher.VerifyHashedPassword(user, user.PasswordHash!, Pw + "x"));
        }

        var row = string.Join('|', new[]
        {
            user.UserName, user.NormalizedUserName, user.Email, user.NormalizedEmail, user.PasswordHash, user.SecurityStamp,
            user.ConcurrencyStamp, user.PhoneNumber, user.DisplayName,
        });
        Assert.DoesNotContain(Pw, row);
        Assert.NotEqual(Pw, user.PasswordHash);
    }

    [Fact]
    public async Task Ordinary_unicode_display_names_are_accepted_and_stored_trimmed()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        Assert.IsType<ManagerProvisioningResult.Created>(await ProvisionAsync(db, displayName: " İbrahim Çağlayan-Öztürk 😀 "));
        await using var ctx = db.CreateContext();
        Assert.Equal("İbrahim Çağlayan-Öztürk 😀", (await ctx.Users.AsNoTracking().SingleAsync(Ct)).DisplayName);
    }

    [Fact]
    public async Task Format_character_display_names_create_nothing_on_a_real_database()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        Assert.IsType<ManagerProvisioningResult.InvalidDisplayName>(await ProvisionAsync(db, displayName: "Ay" + char.ConvertFromUtf32(0x202E) + "e"));
        Assert.Equal((0, 0, 0), await CountsAsync(db));
    }

    [Fact]
    public async Task The_created_account_can_log_in_and_holds_exactly_the_Manager_role()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var created = Assert.IsType<ManagerProvisioningResult.Created>(await ProvisionAsync(db));

        var h = new AuthHarness(db);
        var (auth, ctx) = h.Create();
        await using (ctx)
        {
            var login = Assert.IsType<CredentialVerification.Success>(await auth.VerifyCredentialsAsync("first.manager", Pw, Ct));
            Assert.Equal(created.UserId, login.User.UserId);
            Assert.Equal(new[] { "Manager" }, login.User.Roles);
            Assert.Equal("Ayşe Yönetici", login.User.DisplayName);
            Assert.IsType<CredentialVerification.InvalidCredentials>(await auth.VerifyCredentialsAsync("first.manager", Pw + "!", Ct));
        }
    }

    [Fact]
    public async Task A_second_run_with_the_same_or_another_name_is_refused_while_an_active_Manager_exists()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        Assert.IsType<ManagerProvisioningResult.Created>(await ProvisionAsync(db));
        var before = await CountsAsync(db);

        Assert.IsType<ManagerProvisioningResult.ActiveManagerExists>(await ProvisionAsync(db, "first.manager"));
        Assert.IsType<ManagerProvisioningResult.ActiveManagerExists>(await ProvisionAsync(db, "other.manager"));
        Assert.Equal(before, await CountsAsync(db));
        Assert.Equal((1, 1, 1), before);
    }

    [Fact]
    public async Task An_existing_non_Manager_account_with_the_same_name_is_never_upgraded()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using (var ctx = db.CreateContext())
        {
            var shelfUser = (await AuthTestData.AddUserAsync(ctx, "shelf.person", ct: Ct)).Id;
            await AuthTestData.AddUserRoleAsync(ctx, shelfUser, AppRoles.ShelfId, Ct);
        }

        Assert.IsType<ManagerProvisioningResult.UserNameTaken>(await ProvisionAsync(db, "Shelf.Person")); // case-insensitive

        await using var verify = db.CreateContext();
        var link = Assert.Single(await verify.UserRoles.AsNoTracking().ToListAsync(Ct));
        Assert.Equal(AppRoles.ShelfId, link.RoleId);
        var stored = await verify.Users.AsNoTracking().SingleAsync(Ct);
        Assert.Null(stored.PasswordHash); // the password of the refused request was not set on the existing account
    }

    [Fact]
    public async Task Non_Manager_users_do_not_block_creation_under_another_name()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using (var ctx = db.CreateContext())
        {
            var u = await AuthTestData.AddUserAsync(ctx, "warehouse.person", ct: Ct);
            await AuthTestData.AddUserRoleAsync(ctx, u.Id, AppRoles.WarehouseId, Ct);
        }

        Assert.IsType<ManagerProvisioningResult.Created>(await ProvisionAsync(db));
        Assert.Equal((2, 1, 2), await CountsAsync(db));
    }

    [Fact]
    public async Task Recovery_rule_an_inactive_only_Manager_does_not_block_a_new_Manager_and_is_left_untouched()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        Guid oldManager;
        await using (var ctx = db.CreateContext())
        {
            oldManager = (await AuthTestData.AddUserAsync(ctx, "old.manager", isActive: false, ct: Ct)).Id;
            await AuthTestData.AddUserRoleAsync(ctx, oldManager, AppRoles.ManagerId, Ct);
        }

        // The deactivated Manager's own name stays taken (no silent re-grant or reactivation) ...
        Assert.IsType<ManagerProvisioningResult.UserNameTaken>(await ProvisionAsync(db, "old.manager"));
        // ... but a new name works.
        var created = Assert.IsType<ManagerProvisioningResult.Created>(await ProvisionAsync(db, "new.manager"));

        await using var verify = db.CreateContext();
        Assert.False((await verify.Users.AsNoTracking().SingleAsync(u => u.Id == oldManager, Ct)).IsActive);
        Assert.Equal(2, await verify.UserRoles.CountAsync(ur => ur.RoleId == AppRoles.ManagerId, Ct)); // old (inactive) + new
        Assert.True((await verify.Users.AsNoTracking().SingleAsync(u => u.Id == created.UserId, Ct)).IsActive);
        // Now an active Manager exists again.
        Assert.IsType<ManagerProvisioningResult.ActiveManagerExists>(await ProvisionAsync(db, "third.manager"));
    }

    [Fact]
    public async Task Invalid_input_creates_nothing_even_on_a_real_database()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        Assert.IsType<ManagerProvisioningResult.InvalidUserName>(await ProvisionAsync(db, "bad name"));
        Assert.IsType<ManagerProvisioningResult.InvalidDisplayName>(await ProvisionAsync(db, displayName: " "));
        Assert.IsType<ManagerProvisioningResult.PasswordRejected>(await ProvisionAsync(db, password: "short"));
        Assert.IsType<ManagerProvisioningResult.PasswordRejected>(await ProvisionAsync(db, password: "first.manager-and-more"));
        Assert.Equal((0, 0, 0), await CountsAsync(db));

        // 10 emoji code points are an acceptable password
        Assert.IsType<ManagerProvisioningResult.Created>(await ProvisionAsync(db, password: "😀😁😂🤣😃😄😅😆😉😊"));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(10)]
    public async Task Parallel_attempts_on_an_empty_database_create_exactly_one_Manager(int parallelism)
    {
        for (var round = 0; round < 2; round++)
        {
            await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
            using var gate = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(0, parallelism).Select(i => Task.Run(async () =>
            {
                await using var ctx = db.CreateContext();
                await ctx.Database.OpenConnectionAsync(Ct); // connect before the gate so the attempts really collide
                gate.Wait(Ct);
                // half of the attempts use the same name, the others distinct names
                return await Make(ctx).CreateFirstManagerAsync(i % 2 == 0 ? "same.name" : "mgr." + i, "Yönetici", Pw, Now, Ct);
            }, Ct)).ToArray();
            gate.Set();
            var results = await Task.WhenAll(tasks); // none throws

            Assert.Single(results.OfType<ManagerProvisioningResult.Created>());
            Assert.All(results.Where(r => r is not ManagerProvisioningResult.Created),
                r => Assert.True(r is ManagerProvisioningResult.ActiveManagerExists or ManagerProvisioningResult.UserNameTaken, r.ToString()));
            Assert.Equal((1, 1, 1), await CountsAsync(db));
        }
    }

    [Fact]
    public async Task Output_and_logs_contain_neither_the_password_nor_the_hash()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var logs = new CapturingLogProvider();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        var logger = factory.CreateLogger<ManagerAccountProvisioner>();

        var results = new List<ManagerProvisioningResult>();
        foreach (var (name, pw) in new[] { ("first.manager", Pw), ("first.manager", Pw), ("x y", Pw), ("first.manager", "short") })
        {
            await using var ctx = db.CreateContext();
            results.Add(await Make(ctx, logger: logger).CreateFirstManagerAsync(name, "Ayşe", pw, Now, Ct));
        }

        var created = Assert.IsType<ManagerProvisioningResult.Created>(results[0]);
        Assert.IsType<ManagerProvisioningResult.ActiveManagerExists>(results[1]);
        Assert.IsType<ManagerProvisioningResult.InvalidUserName>(results[2]);
        Assert.IsType<ManagerProvisioningResult.PasswordRejected>(results[3]);

        await using var verify = db.CreateContext();
        var hash = (await verify.Users.AsNoTracking().SingleAsync(Ct)).PasswordHash!;
        var output = string.Join('\n', logs.Lines) + "\n" + string.Join('\n', results.Select(r => r.ToString()));
        Assert.NotEmpty(logs.Lines);
        Assert.DoesNotContain(Pw, output);
        Assert.DoesNotContain(hash, output);
        Assert.DoesNotContain("first.manager", output); // not even the user name is logged
        Assert.Contains(created.UserId.ToString(), output); // user id and outcome are
    }

    private static uint ReadUInt32(byte[] b, int offset) =>
        ((uint)b[offset] << 24) | ((uint)b[offset + 1] << 16) | ((uint)b[offset + 2] << 8) | b[offset + 3];
}

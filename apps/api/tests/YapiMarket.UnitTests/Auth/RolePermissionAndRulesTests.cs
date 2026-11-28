using YapiMarket.Application.Auth;

namespace YapiMarket.UnitTests.Auth;

public class RolePermissionAndRulesTests
{
    [Fact]
    public void Roles_are_the_five_adr_026_roles_in_order()
    {
        Assert.Equal(new[] { "Manager", "Purchasing", "Warehouse", "Shelf", "Sales" }, AuthRoles.All);
    }

    [Fact]
    public void Role_normalisation_drops_unknown_and_duplicates_and_orders_by_adr_026()
    {
        var roles = AuthRoles.Normalize(["Sales", "bogus", "Manager", "Sales", "manager", "Shelf"]);

        Assert.Equal(new[] { "Manager", "Shelf", "Sales" }, roles); // "manager" (wrong case) is unknown
    }

    [Fact]
    public void Permission_names_declared_in_contract_0_5_15_are_exactly_the_eighteen_names()
    {
        Assert.Equal(new[] { "Audit.View", "Catalog.Manage", "Catalog.Read", "Discrepancy.Resolve", "GoodsReceipt.Confirm", "OpeningBalance.Post", "PO.CloseShort", "Procurement.Approve", "Replenishment.CancelRemainder", "Replenishment.Edit", "Replenishment.Fulfil", "Replenishment.Receive", "Reports.View", "Sales.Cancel", "Sales.Create", "Stock.Adjust.Approve", "Stock.Count.Shelf", "Stock.Count.Warehouse", "Stock.Read", "Supplier.Manage", "Support.Submit", "Support.ViewAll", "Users.Manage" }, AuthPermissions.DeclaredInContract.OrderBy(p => p, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("Manager")]
    [InlineData("Purchasing")]
    [InlineData("Warehouse")]
    [InlineData("Shelf")]
    [InlineData("Sales")]
    public void Every_role_grants_catalog_read_and_stock_read(string role)
    {
        Assert.True(RolePermissionMap.Grants(role, "Catalog.Read"));
        Assert.True(RolePermissionMap.Grants(role, "Stock.Read"));
        var expected = role == "Manager" ? new[] { "Audit.View", "Catalog.Manage", "Catalog.Read", "Discrepancy.Resolve", "GoodsReceipt.Confirm", "OpeningBalance.Post", "PO.CloseShort", "Procurement.Approve", "Replenishment.CancelRemainder", "Replenishment.Edit", "Replenishment.Fulfil", "Replenishment.Receive", "Reports.View", "Sales.Cancel", "Sales.Create", "Stock.Adjust.Approve", "Stock.Count.Shelf", "Stock.Count.Warehouse", "Stock.Read", "Supplier.Manage", "Support.Submit", "Support.ViewAll", "Users.Manage" } : role == "Sales" ? new[] { "Catalog.Read", "Sales.Create", "Stock.Read", "Support.Submit" } : role == "Shelf" ? new[] { "Catalog.Read", "Replenishment.Edit", "Replenishment.Receive", "Stock.Count.Shelf", "Stock.Read", "Support.Submit" } : role == "Warehouse" ? new[] { "Catalog.Read", "GoodsReceipt.Confirm", "Replenishment.Fulfil", "Stock.Count.Warehouse", "Stock.Read", "Support.Submit" } : role == "Purchasing" ? new[] { "Catalog.Read", "Procurement.Approve", "Reports.View", "Stock.Read", "Supplier.Manage", "Support.Submit" } : new[] { "Catalog.Read", "Stock.Read", "Support.Submit" }; // ADR-048 D6, ADR-050 S1, S2, S3
        Assert.Equal(expected, RolePermissionMap.PermissionsFor([role]));
    }

    [Theory]
    [InlineData("Manager", true)]
    [InlineData("Purchasing", false)]
    [InlineData("Warehouse", false)]
    [InlineData("Shelf", false)]
    [InlineData("Sales", false)]
    [InlineData("manager", false)]
    [InlineData("Nobody", false)]
    public void OpeningBalance_Post_is_granted_to_Manager_only(string role, bool expected)
    {
        Assert.Equal(expected, RolePermissionMap.Grants(role, AuthPermissions.OpeningBalancePost));
        Assert.Equal("OpeningBalance.Post", AuthPermissions.OpeningBalancePost);
    }

    [Theory]
    [InlineData("Manager", true)]
    [InlineData("Purchasing", false)]
    [InlineData("Warehouse", false)]
    [InlineData("Shelf", false)]
    [InlineData("Sales", false)]
    [InlineData("manager", false)]
    public void Catalog_Manage_is_granted_to_Manager_only(string role, bool expected)
    {
        Assert.Equal(expected, RolePermissionMap.Grants(role, AuthPermissions.CatalogManage));
        Assert.Equal("Catalog.Manage", AuthPermissions.CatalogManage);
        Assert.Contains(AuthPermissions.CatalogManage, AuthPermissions.DeclaredInContract);
    }

    [Fact]
    public void OpeningBalance_Post_is_declared_in_the_contract_and_emitted_for_Manager_only()
    {
        Assert.Contains(AuthPermissions.OpeningBalancePost, AuthPermissions.DeclaredInContract);
        Assert.Contains(AuthPermissions.OpeningBalancePost, RolePermissionMap.PermissionsFor(["Manager"]));
        Assert.DoesNotContain(AuthPermissions.OpeningBalancePost, RolePermissionMap.PermissionsFor(["Purchasing", "Warehouse", "Shelf", "Sales"]));
    }

    [Fact]
    public void Manager_extra_grant_does_not_leak_into_other_roles_read_set()
    {
        Assert.True(RolePermissionMap.Grants("Manager", AuthPermissions.StockRead));
        Assert.True(RolePermissionMap.Grants("Manager", AuthPermissions.CatalogRead));
        Assert.False(RolePermissionMap.Grants("Sales", AuthPermissions.OpeningBalancePost));
    }

    [Theory]
    [InlineData("Nobody")]
    [InlineData("manager")]
    [InlineData("")]
    public void Unknown_roles_grant_nothing(string role)
    {
        Assert.False(RolePermissionMap.Grants(role, "Catalog.Read"));
        Assert.Empty(RolePermissionMap.PermissionsFor([role]));
    }

    [Fact]
    public void Undeclared_permission_names_are_never_granted()
    {
        Assert.False(RolePermissionMap.Grants("Manager", "Catalog.Write"));
        Assert.False(RolePermissionMap.Grants("Manager", "catalog.manage"));
        Assert.False(RolePermissionMap.Grants("Manager", "catalog.read"));
    }

    [Fact]
    public void Permissions_are_unique_ordinal_ordered_and_contract_only_for_any_role_combination()
    {
        var permissions = RolePermissionMap.PermissionsFor(AuthRoles.All.Concat(AuthRoles.All).Append("Bogus"));

        Assert.Equal(permissions.Distinct(StringComparer.Ordinal).Count(), permissions.Count);
        Assert.Equal(permissions.OrderBy(p => p, StringComparer.Ordinal), permissions);
        Assert.All(permissions, p => Assert.Contains(p, AuthPermissions.DeclaredInContract));
        Assert.Empty(RolePermissionMap.PermissionsFor([]));
    }

    [Fact]
    public void Current_user_roles_are_ordered_unique_and_known_only_and_permissions_follow()
    {
        var snapshot = new AuthUserSnapshot(Guid.NewGuid(), "ayse.kaya", "Ayşe Kaya", true, ["Sales", "Sales", "Bogus", "Warehouse", "Manager"]);

        var user = CurrentUser.From(snapshot);

        Assert.Equal(new[] { "Manager", "Warehouse", "Sales" }, user.Roles);
        Assert.Equal(new[] { "Audit.View", "Catalog.Manage", "Catalog.Read", "Discrepancy.Resolve", "GoodsReceipt.Confirm", "OpeningBalance.Post", "PO.CloseShort", "Procurement.Approve", "Replenishment.CancelRemainder", "Replenishment.Edit", "Replenishment.Fulfil", "Replenishment.Receive", "Reports.View", "Sales.Cancel", "Sales.Create", "Stock.Adjust.Approve", "Stock.Count.Shelf", "Stock.Count.Warehouse", "Stock.Read", "Supplier.Manage", "Support.Submit", "Support.ViewAll", "Users.Manage" }, user.Permissions);
        Assert.Equal((snapshot.UserId, "ayse.kaya", "Ayşe Kaya"), (user.UserId, user.UserName, user.DisplayName));
    }

    [Fact]
    public void Current_user_without_roles_has_no_permissions()
    {
        var user = CurrentUser.From(new AuthUserSnapshot(Guid.NewGuid(), "x", "X", true, []));

        Assert.Empty(user.Roles);
        Assert.Empty(user.Permissions);
    }

    [Fact]
    public void Idle_expiry_is_min_of_idle_lifetime_and_absolute_cap()
    {
        var now = new DateTimeOffset(2026, 10, 31, 8, 0, 0, TimeSpan.Zero);
        var idle = TimeSpan.FromDays(7);

        Assert.Equal(now.AddDays(7), SessionLifetimeRules.IdleExpiry(now, idle, now.AddDays(30)));
        Assert.Equal(now.AddDays(7), SessionLifetimeRules.IdleExpiry(now, idle, now.AddDays(7)));
        Assert.Equal(now.AddDays(3), SessionLifetimeRules.IdleExpiry(now, idle, now.AddDays(3)));
        Assert.Equal(now, SessionLifetimeRules.IdleExpiry(now, idle, now));
        Assert.Equal(now.AddDays(7), SessionLifetimeRules.IdleExpiry(now, idle, null));
    }

    [Fact]
    public void Lifetime_check_uses_exclusive_expiry_instants()
    {
        var now = new DateTimeOffset(2026, 10, 31, 8, 0, 0, TimeSpan.Zero);

        Assert.True(SessionLifetimeRules.IsWithinLifetime(now, now.AddSeconds(1), now.AddSeconds(1)));
        Assert.True(SessionLifetimeRules.IsWithinLifetime(now, now.AddSeconds(1), null));
        Assert.False(SessionLifetimeRules.IsWithinLifetime(now, now, now.AddHours(1)));
        Assert.False(SessionLifetimeRules.IsWithinLifetime(now, now.AddHours(1), now));
        Assert.Equal(now.AddHours(12), SessionLifetimeRules.AbsoluteExpiry(now, TimeSpan.FromHours(12)));
    }

    [Fact]
    public void Option_defaults_are_the_accepted_adr_values()
    {
        var s = new AuthSessionOptions();
        Assert.Equal(TimeSpan.FromMinutes(15), s.AccessTokenLifetime);
        Assert.Equal(TimeSpan.FromHours(8), s.WebIdleLifetime);
        Assert.Equal(TimeSpan.FromHours(12), s.WebAbsoluteLifetime);
        Assert.Equal(TimeSpan.FromDays(7), s.MobileRefreshIdleLifetime);
        Assert.Equal(TimeSpan.FromDays(30), s.MobileAbsoluteLifetime);
        s.Validate();

        var l = new AuthLockoutOptions();
        Assert.Equal(5, l.MaxFailedAttempts);
        Assert.Equal(TimeSpan.FromMinutes(15), l.LockoutDuration);
        l.Validate();
    }

    [Fact]
    public void Inconsistent_options_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => new AuthSessionOptions { AccessTokenLifetime = TimeSpan.Zero }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AuthSessionOptions { WebAbsoluteLifetime = TimeSpan.FromHours(1) }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AuthSessionOptions { MobileAbsoluteLifetime = TimeSpan.FromDays(1) }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AuthSessionOptions { SessionTouchInterval = TimeSpan.FromHours(9) }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AuthLockoutOptions { MaxFailedAttempts = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new AuthLockoutOptions { LockoutDuration = TimeSpan.Zero }.Validate());
    }
}

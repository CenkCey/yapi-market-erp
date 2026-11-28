using YapiMarket.Application.Audit;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Stock;
using YapiMarket.UnitTests.Stock;

namespace YapiMarket.UnitTests.Audit;

/// <summary>ADR-055 S1: the closed event type set, the secret-field guard, the cursor binding and the permission grants. No database.</summary>
public class AuditLogTests
{
    private static readonly string[] ExpectedTypes =
    [
        "UserCreated", "UserDisplayNameChanged", "UserRolesChanged", "UserDeactivated", "UserReactivated", "UserPasswordReset", "UserSessionsRevoked", "OwnPasswordChanged",
        "VariantPriceChanged", "StockPolicyChanged", "VariantActivationChanged", "VariantUnitChanged", "SupplierChanged", "SupplierMappingReplaced",
    ];

    [Fact]
    public void Event_type_set_is_closed_and_stored_by_name()
    {
        Assert.Equal(ExpectedTypes, Enum.GetNames<AuditEventType>());
        Assert.Equal("UserRolesChanged", AuditEventType.UserRolesChanged.ToString());
    }

    [Theory]
    [InlineData("UserCreated", true)]
    [InlineData("SupplierMappingReplaced", true)]
    [InlineData("usercreated", false)]
    [InlineData("USERCREATED", false)]
    [InlineData("0", false)]
    [InlineData("", false)]
    [InlineData(" UserCreated", false)]
    [InlineData("Nope", false)]
    [InlineData(null, false)]
    public void TryParse_accepts_exact_member_names_only(string? value, bool ok)
    {
        Assert.Equal(ok, AuditEventTypes.TryParse(value, out _));
    }

    [Theory]
    [InlineData("password")]
    [InlineData("Password")]
    [InlineData("newPassword")]
    [InlineData("currentPassword")]
    [InlineData("passwordHash")]
    [InlineData("hash")]
    [InlineData("securityStamp")]
    [InlineData("userSecurityStamp")]
    [InlineData("STAMP")]
    [InlineData("refreshToken")]
    [InlineData("accessToken")]
    [InlineData("tokenId")]
    [InlineData("clientSecret")]
    [InlineData("pwd")]
    [InlineData("email")]
    public void Secret_field_names_are_rejected(string field)
    {
        Assert.False(AuditChange.IsAllowedField(field));
        Assert.Throws<ArgumentException>(() => new AuditChange(field, "a", "b"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" roles")]
    [InlineData("1roles")]
    [InlineData("a b")]
    [InlineData("a-b")]
    [InlineData("roles\n")]
    public void Malformed_field_names_are_rejected(string field)
    {
        Assert.Throws<ArgumentException>(() => new AuditChange(field, null, null));
    }

    [Fact]
    public void Too_long_field_name_is_rejected_and_the_limit_is_accepted()
    {
        Assert.Throws<ArgumentException>(() => new AuditChange(new string('a', AuditChange.MaxFieldLength + 1), null, null));
        Assert.Equal(AuditChange.MaxFieldLength, new AuditChange(new string('a', AuditChange.MaxFieldLength), null, null).Field.Length);
    }

    [Theory]
    [InlineData("displayName")]
    [InlineData("roles")]
    [InlineData("salesPrice")]
    [InlineData("isActive")]
    [InlineData("unit.code")]
    [InlineData("shelfMinimum")]
    public void Ordinary_field_names_are_accepted_and_null_values_are_kept(string field)
    {
        var change = new AuditChange(field, null, "x");
        Assert.Equal(field, change.Field);
        Assert.Null(change.Old);
        Assert.Equal("x", change.New);
    }

    // ---- cursor binding (movement codec, audit canonical filter) ----

    private static readonly StockMovementCursorCodec Codec = new(new HmacTestProtector());

    private static AuditEventFilter Filter(params AuditEventType[] types) => new(types);

    [Fact]
    public void Audit_cursor_round_trips_with_the_same_filter_and_is_independent_of_event_type_order()
    {
        var cursor = Codec.Encode(42, Filter(AuditEventType.UserCreated, AuditEventType.UserRolesChanged).Canonical());

        Assert.True(Codec.TryDecode(cursor, Filter(AuditEventType.UserRolesChanged, AuditEventType.UserCreated).Canonical(), out var id));
        Assert.Equal(42, id);
    }

    [Fact]
    public void Audit_cursor_is_rejected_for_another_filter_a_tampered_value_and_a_movement_cursor()
    {
        var filter = new AuditEventFilter([AuditEventType.UserCreated], "User", "abc");
        var cursor = Codec.Encode(42, filter.Canonical());

        Assert.False(Codec.TryDecode(cursor, (filter with { EntityId = "abd" }).Canonical(), out _));
        Assert.False(Codec.TryDecode(cursor, (filter with { EventTypes = [] }).Canonical(), out _));
        Assert.False(Codec.TryDecode(cursor, (filter with { From = DateTimeOffset.UnixEpoch }).Canonical(), out _));
        Assert.False(Codec.TryDecode(cursor[..^2] + (cursor[^2] == 'A' ? "B" : "A") + cursor[^1], filter.Canonical(), out _));
        Assert.False(Codec.TryDecode(Codec.Encode(42, new StockMovementFilter()), filter.Canonical(), out _));
        Assert.False(Codec.TryDecode(cursor, new StockMovementFilter(), out _));
    }

    // ---- permissions (ADR-027, ADR-055) ----

    [Theory]
    [InlineData(AuthPermissions.AuditView)]
    [InlineData(AuthPermissions.UsersManage)]
    public void Audit_and_user_permissions_are_declared_and_held_by_the_manager_only(string permission)
    {
        Assert.Contains(permission, AuthPermissions.DeclaredInContract);
        foreach (var role in AuthRoles.All)
        {
            Assert.Equal(role == AuthRoles.Manager, RolePermissionMap.Grants(role, permission));
        }
    }

    [Fact]
    public void Permission_names_are_the_contract_names()
    {
        Assert.Equal("Audit.View", AuthPermissions.AuditView);
        Assert.Equal("Users.Manage", AuthPermissions.UsersManage);
    }
}

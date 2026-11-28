using YapiMarket.Application.Auth;
using YapiMarket.Domain.Support;

namespace YapiMarket.UnitTests.Support;

/// <summary>ADR-057 P2: the customer-side state machine, the input rules and the support permissions.</summary>
public class SupportRulesTests
{
    [Theory]
    [InlineData("OPEN", true, "OPEN")]
    [InlineData("IN_PROGRESS", true, "IN_PROGRESS")]
    [InlineData("WAITING_ON_CUSTOMER", true, "IN_PROGRESS")]
    [InlineData("RESOLVED", true, "OPEN")]
    [InlineData("CLOSED", false, "")]
    [InlineData("bogus", false, "")]
    public void A_customer_reply_follows_the_table(string current, bool allowed, string next)
    {
        Assert.Equal(allowed, SupportStateMachine.TryCustomerReply(current, out var result));
        Assert.Equal(next, result);
    }

    [Theory]
    [InlineData("OPEN", true)]
    [InlineData("IN_PROGRESS", true)]
    [InlineData("WAITING_ON_CUSTOMER", true)]
    [InlineData("RESOLVED", true)]
    [InlineData("CLOSED", false)]
    [InlineData("bogus", false)]
    public void Close_is_allowed_from_every_state_except_closed(string current, bool allowed) =>
        Assert.Equal(allowed, SupportStateMachine.CanClose(current));

    [Fact]
    public void Every_status_is_handled_and_closed_is_a_dead_end()
    {
        foreach (var status in SupportVocabulary.Statuses)
        {
            Assert.Equal(status != SupportVocabulary.Closed, SupportStateMachine.CanClose(status));
            Assert.Equal(status != SupportVocabulary.Closed, SupportStateMachine.TryCustomerReply(status, out _));
        }
    }

    [Theory]
    [InlineData("Kaydet çalışmıyor", true)]
    [InlineData("a", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("two\nlines", false)]
    [InlineData("tab\there", false)]
    public void Title_rules(string? title, bool valid) => Assert.Equal(valid, SupportRules.IsValidTitle(title));

    [Fact]
    public void Unpaired_surrogates_format_and_separator_characters_are_refused_in_title_and_body()
    {
        foreach (var code in new[] { 0xD800, 0x202E, 0x200B, 0x2028, 0x2029 }) // lone surrogate, bidi override, zero-width space, line and paragraph separator
        {
            var broken = "ab" + (char)code + "cd";
            Assert.False(SupportRules.IsValidTitle(broken), code.ToString("X"));
            Assert.False(SupportRules.IsValidBody(broken), code.ToString("X"));
        }
    }

    [Fact]
    public void Title_and_body_length_limits_are_inclusive_in_utf16_units()
    {
        Assert.True(SupportRules.IsValidTitle(new string('t', 120)));
        Assert.False(SupportRules.IsValidTitle(new string('t', 121)));
        Assert.True(SupportRules.IsValidBody(new string('b', 4000)));
        Assert.False(SupportRules.IsValidBody(new string('b', 4001)));
    }

    [Theory]
    [InlineData("line one\nline two\r\n\ttabbed", true)]
    [InlineData("nul\0char", false)]
    [InlineData("bell\a", false)]
    [InlineData("zero​width", false)]
    [InlineData("\U000E0001tag", false)]
    [InlineData("emoji \U0001F600 is fine", true)]
    [InlineData("", false)]
    public void Body_rules(string body, bool valid) => Assert.Equal(valid, SupportRules.IsValidBody(body));

    [Theory]
    [InlineData("0.5.23", true)]
    [InlineData("1.0.0-rc.1+build.5", true)]
    [InlineData("v1.0.0", false)]
    [InlineData("1.0", false)]
    [InlineData("", false)]
    public void App_version_is_a_semantic_version(string value, bool valid) => Assert.Equal(valid, SupportRules.IsValidAppVersion(value));

    [Theory]
    [InlineData("/destek/:id", true)]
    [InlineData("/", true)]
    [InlineData("/stok/:variantId/hareketler", true)]
    [InlineData("/stok?x=1", false)]
    [InlineData("/stok#top", false)]
    [InlineData("stok", false)]
    [InlineData("/has space", false)]
    [InlineData("/ğ", false)]
    public void Route_is_a_template_without_query_or_fragment(string value, bool valid) => Assert.Equal(valid, SupportRules.IsValidRoute(value));

    [Fact]
    public void Route_is_at_most_200_characters()
    {
        Assert.True(SupportRules.IsValidRoute("/" + new string('a', 199)));
        Assert.False(SupportRules.IsValidRoute("/" + new string('a', 200)));
    }

    [Theory]
    [InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01", true)]
    [InlineData("0HN1:00000001", true)]
    [InlineData("has space", false)]
    [InlineData("", false)]
    public void Trace_id_shape(string value, bool valid) => Assert.Equal(valid, SupportRules.IsValidTraceId(value));

    [Fact]
    public void Support_permissions_follow_the_proposal_submit_for_all_roles_and_view_all_for_the_manager_only()
    {
        foreach (var role in AuthRoles.All)
        {
            Assert.True(RolePermissionMap.Grants(role, AuthPermissions.SupportSubmit), role);
            Assert.Equal(role == AuthRoles.Manager, RolePermissionMap.Grants(role, AuthPermissions.SupportViewAll));
            Assert.Contains(AuthPermissions.SupportSubmit, RolePermissionMap.PermissionsFor([role]));
        }

        Assert.False(RolePermissionMap.Grants("bogus", AuthPermissions.SupportSubmit));
    }

    [Fact]
    public void Limits_match_the_accepted_decision()
    {
        Assert.Equal(10, SupportRules.RequestsPerHour);
        Assert.Equal(60, SupportRules.MessagesPerHour);
    }
}

using YapiMarket.Application.Stock;

namespace YapiMarket.UnitTests.Stock;

public class RequestHashTests
{
    [Fact]
    public void Hash_is_stable_lower_case_sha256_hex()
    {
        var hash = RequestHash.ForOpeningBalanceAction(StockOperations.PostOpeningBalance, 501);
        Assert.Equal(64, hash.Length);
        Assert.Matches("^[0-9a-f]{64}$", hash);
        // Pinned value: canonical JSON {"v":1,"operation":"postOpeningBalance","path":{"openingBalanceId":"501"}}.
        // A change here would break replay detection of keys stored by an earlier version.
        Assert.Equal("7a8e8d2c7331beb4002c7fa7e47f3937ed5bdb16cc04aa5cd44b9f7acf50bc13", hash);
    }

    [Fact]
    public void Same_request_gives_the_same_hash()
    {
        Assert.Equal(
            RequestHash.ForOpeningBalanceAction("postOpeningBalance", 501),
            RequestHash.ForOpeningBalanceAction("postOpeningBalance", 501));
    }

    [Fact]
    public void Different_document_gives_a_different_hash() =>
        Assert.NotEqual(
            RequestHash.ForOpeningBalanceAction("postOpeningBalance", 501),
            RequestHash.ForOpeningBalanceAction("postOpeningBalance", 502));

    [Fact]
    public void Different_operation_gives_a_different_hash() =>
        Assert.NotEqual(
            RequestHash.ForOpeningBalanceAction("postOpeningBalance", 501),
            RequestHash.ForOpeningBalanceAction("cancelOpeningBalance", 501));

    [Fact]
    public void Path_parameter_order_does_not_matter()
    {
        var a = RequestHash.Compute("op", new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
        var b = RequestHash.Compute("op", new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" });
        Assert.Equal(a, b);
    }

    [Fact]
    public void Path_names_and_values_are_not_interchangeable()
    {
        var a = RequestHash.Compute("op", new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
        var b = RequestHash.Compute("op", new Dictionary<string, string> { ["a"] = "2", ["b"] = "1" });
        var c = RequestHash.Compute("op", new Dictionary<string, string> { ["a1"] = "b2" });
        Assert.NotEqual(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void Missing_path_is_the_same_as_an_empty_path() =>
        Assert.Equal(RequestHash.Compute("op", null), RequestHash.Compute("op", new Dictionary<string, string>()));

    [Fact]
    public void Special_characters_cannot_forge_another_request()
    {
        var a = RequestHash.Compute("op", new Dictionary<string, string> { ["x"] = "1\",\"y\":\"2" });
        var b = RequestHash.Compute("op", new Dictionary<string, string> { ["x"] = "1", ["y"] = "2" });
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Post_command_hash_ignores_if_match_and_user_and_key()
    {
        var tagA = EntityTag.FromRowVersion([0, 0, 0, 0, 0, 0, 0, 1]);
        var tagB = EntityTag.FromRowVersion([0, 0, 0, 0, 0, 0, 0, 2]);
        var first = new PostOpeningBalanceCommand(Guid.NewGuid(), 501, tagA, "key-1");
        var retry = new PostOpeningBalanceCommand(Guid.NewGuid(), 501, tagB, "key-1");
        Assert.Equal(first.ComputeRequestHash(), retry.ComputeRequestHash());
        Assert.NotEqual(first.ComputeRequestHash(), new PostOpeningBalanceCommand(first.UserId, 502, tagA, "key-1").ComputeRequestHash());
    }

    [Fact]
    public void Post_command_scope_is_user_operation_key()
    {
        var user = Guid.NewGuid();
        var scope = new PostOpeningBalanceCommand(user, 501, null, "abc").Scope;
        Assert.Equal(new IdempotencyScope(user, "postOpeningBalance", "abc"), scope);
    }

    [Fact]
    public void Operation_is_required() => Assert.Throws<ArgumentException>(() => RequestHash.Compute("", null));
}

public class DocumentIdRuleTests
{
    [Theory]
    [InlineData("1", 1L)]
    [InlineData("501", 501L)]
    [InlineData("0501", 501L)]               // leading zeros accepted
    [InlineData("0000000000000000001", 1L)]
    [InlineData("9007199254740991", 9007199254740991L)]
    public void Valid_ids(string text, long expected)
    {
        Assert.True(DocumentIdRules.TryParse(text, out var id));
        Assert.Equal(expected, id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("00")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData("1.0")]
    [InlineData("1e3")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("abc")]
    [InlineData("9007199254740992")]
    [InlineData("99999999999999999999")]
    [InlineData("١")]
    public void Invalid_ids(string? text)
    {
        Assert.False(DocumentIdRules.TryParse(text, out var id));
        Assert.Equal(0, id);
    }

    [Fact]
    public void Leading_zero_id_hashes_like_the_plain_id()
    {
        Assert.True(DocumentIdRules.TryParse("0501", out var a));
        Assert.True(DocumentIdRules.TryParse("501", out var b));
        Assert.Equal(RequestHash.ForOpeningBalanceAction("postOpeningBalance", a), RequestHash.ForOpeningBalanceAction("postOpeningBalance", b));
    }
}

public class IdempotencyKeyRuleTests
{
    [Theory]
    [InlineData("2f6c1d0e-7a53-4b9e-8c21-9d4e5f6a7b80")]
    [InlineData("a")]
    [InlineData("!~")]
    public void Valid_keys(string key) => Assert.True(IdempotencyKeyRules.IsValid(key));

    [Fact]
    public void Length_limit_is_128()
    {
        Assert.True(IdempotencyKeyRules.IsValid(new string('k', 128)));
        Assert.False(IdempotencyKeyRules.IsValid(new string('k', 129)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("has space")]
    [InlineData("tab\there")]
    [InlineData("line\nbreak")]
    [InlineData("çay")]
    public void Invalid_keys(string? key) => Assert.False(IdempotencyKeyRules.IsValid(key));
}

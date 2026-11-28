using System.Security.Cryptography;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.UnitTests.Stock;

/// <summary>Test double: payload || HMAC-SHA256(payload) with a fixed key. The real one (Data Protection) is built in the API step.</summary>
internal sealed class HmacTestProtector : ICursorProtector
{
    private readonly byte[] _key;

    public HmacTestProtector(byte key = 1) => _key = Enumerable.Repeat(key, 32).ToArray();

    public byte[] Protect(byte[] payload) => [.. payload, .. HMACSHA256.HashData(_key, payload)];

    public bool TryUnprotect(byte[] protectedPayload, out byte[] payload)
    {
        payload = [];
        if (protectedPayload.Length <= 32)
        {
            return false;
        }

        var body = protectedPayload[..^32];
        var mac = protectedPayload[^32..];
        if (!CryptographicOperations.FixedTimeEquals(mac, HMACSHA256.HashData(_key, body)))
        {
            return false;
        }

        payload = body;
        return true;
    }
}

public class StockMovementCursorCodecTests
{
    private static readonly StockMovementFilter NoFilter = new();
    private readonly StockMovementCursorCodec _codec = new(new HmacTestProtector());

    [Theory]
    [InlineData(1L)]
    [InlineData(9003L)]
    [InlineData(9_007_199_254_740_991L)]
    public void Round_trip(long id)
    {
        var cursor = _codec.Encode(id, NoFilter);
        Assert.True(_codec.TryDecode(cursor, NoFilter, out var decoded));
        Assert.Equal(id, decoded);
    }

    [Fact]
    public void Cursor_is_opaque_url_safe_and_within_512_characters()
    {
        var cursor = _codec.Encode(9002, new StockMovementFilter(10042, StockLocationCode.Warehouse, MovementType.Opening));
        Assert.True(cursor.Length is >= 1 and <= StockMovementCursorCodec.MaxCursorLength);
        Assert.Matches("^[A-Za-z0-9_-]+$", cursor);
        Assert.DoesNotContain("9002", cursor);
    }

    [Fact]
    public void Round_trip_with_all_filters()
    {
        var filter = new StockMovementFilter(10042, StockLocationCode.Warehouse, MovementType.Opening);
        var cursor = _codec.Encode(77, filter);
        Assert.True(_codec.TryDecode(cursor, filter, out var id));
        Assert.Equal(77, id);
    }

    [Fact]
    public void Encoding_is_deterministic_for_the_test_protector() =>
        Assert.Equal(_codec.Encode(5, NoFilter), _codec.Encode(5, NoFilter));

    public static TheoryData<StockMovementFilter> OtherFilters => new()
    {
        new StockMovementFilter(VariantId: 1),
        new StockMovementFilter(Location: StockLocationCode.Warehouse),
        new StockMovementFilter(MovementType: MovementType.Opening),
        new StockMovementFilter(2, StockLocationCode.Warehouse, MovementType.Opening),
    };

    [Theory]
    [MemberData(nameof(OtherFilters))]
    public void Cursor_is_bound_to_the_filter_values_it_was_issued_for(StockMovementFilter other)
    {
        var cursor = _codec.Encode(100, NoFilter);
        Assert.False(_codec.TryDecode(cursor, other, out var id));
        Assert.Equal(0, id);

        var cursorWithFilter = _codec.Encode(100, other);
        Assert.False(_codec.TryDecode(cursorWithFilter, NoFilter, out _));
    }

    [Fact]
    public void Different_variant_or_location_in_the_filter_is_a_mismatch()
    {
        var a = new StockMovementFilter(1, StockLocationCode.Warehouse);
        var cursor = _codec.Encode(100, a);
        Assert.False(_codec.TryDecode(cursor, new StockMovementFilter(2, StockLocationCode.Warehouse), out _));
        Assert.False(_codec.TryDecode(cursor, new StockMovementFilter(1, StockLocationCode.ShelfArea), out _));
        Assert.True(_codec.TryDecode(cursor, new StockMovementFilter(1, StockLocationCode.Warehouse), out _));
    }

    [Fact]
    public void Every_single_character_change_is_rejected()
    {
        var cursor = _codec.Encode(9002, NoFilter);
        for (var i = 0; i < cursor.Length; i++)
        {
            var replacement = cursor[i] == 'A' ? 'B' : 'A';
            var tampered = cursor[..i] + replacement + cursor[(i + 1)..];
            Assert.False(_codec.TryDecode(tampered, NoFilter, out _), $"position {i}");
        }
    }

    [Fact]
    public void Truncated_and_extended_cursors_are_rejected()
    {
        var cursor = _codec.Encode(9002, NoFilter);
        Assert.False(_codec.TryDecode(cursor[..^1], NoFilter, out _));
        Assert.False(_codec.TryDecode(cursor[..(cursor.Length / 2)], NoFilter, out _));
        Assert.False(_codec.TryDecode(cursor + "A", NoFilter, out _));
        Assert.False(_codec.TryDecode(cursor + "AAAA", NoFilter, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("not a cursor")]
    [InlineData("====")]
    [InlineData("AAAA")]
    [InlineData("EXAMPLE_ONLY_cursor_9002")]
    public void Garbage_is_rejected_without_exceptions(string? cursor) =>
        Assert.False(_codec.TryDecode(cursor, NoFilter, out _));

    [Fact]
    public void Over_long_cursor_is_rejected()
    {
        var cursor = new string('A', StockMovementCursorCodec.MaxCursorLength + 1);
        Assert.False(_codec.TryDecode(cursor, NoFilter, out _));
    }

    [Fact]
    public void Cursor_from_another_key_is_rejected()
    {
        var other = new StockMovementCursorCodec(new HmacTestProtector(key: 2));
        Assert.False(_codec.TryDecode(other.Encode(5, NoFilter), NoFilter, out _)); // key-ring rotation
    }

    [Fact]
    public void Padded_base64_is_rejected()
    {
        var cursor = _codec.Encode(5, NoFilter);
        Assert.False(_codec.TryDecode(cursor + "==", NoFilter, out _));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(9_007_199_254_740_992L)]
    public void Encode_rejects_out_of_range_ids(long id) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => _codec.Encode(id, NoFilter));

    [Fact]
    public void A_protector_that_returns_a_short_or_wrong_version_payload_is_rejected()
    {
        // A valid MAC over a payload with a different version byte must still be refused.
        var protector = new HmacTestProtector();
        var payload = new byte[41];
        payload[0] = 2; // unknown version
        var cursor = System.Buffers.Text.Base64Url.EncodeToString(protector.Protect(payload));
        Assert.False(_codec.TryDecode(cursor, NoFilter, out _));

        var shortCursor = System.Buffers.Text.Base64Url.EncodeToString(protector.Protect([1, 2, 3]));
        Assert.False(_codec.TryDecode(shortCursor, NoFilter, out _));
    }

    [Fact]
    public void Error_key_is_cursor() => Assert.Equal("cursor", StockMovementCursorCodec.ErrorKey);
}

public class EntityTagTests
{
    [Fact]
    public void Row_version_is_base64_quoted_like_the_contract_example()
    {
        var tag = EntityTag.FromRowVersion([0, 0, 0, 0, 0, 0, 0x07, 0xD1]);
        Assert.Equal("\"AAAAAAAAB9E=\"", tag.ToHeaderValue());
        Assert.Equal("AAAAAAAAB9E=", tag.Value);
        Assert.Equal("\"AAAAAAAAB9E=\"", tag.ToString());
    }

    [Fact]
    public void Empty_row_version_is_refused() =>
        Assert.Throws<ArgumentException>(() => EntityTag.FromRowVersion([]));

    [Fact]
    public void Different_row_versions_give_different_tags() =>
        Assert.NotEqual(
            EntityTag.FromRowVersion([0, 0, 0, 0, 0, 0, 0, 1]),
            EntityTag.FromRowVersion([0, 0, 0, 0, 0, 0, 0, 2]));

    [Theory]
    [InlineData("\"AAAAAAAAB9E=\"", "AAAAAAAAB9E=")]
    [InlineData("\"a\"", "a")]
    [InlineData("\"v1/abc+def==\"", "v1/abc+def==")]
    [InlineData("\"{!#~}\"", "{!#~}")]
    public void Strong_quoted_tag_parses(string header, string value)
    {
        Assert.True(EntityTag.TryParse(header, out var tag));
        Assert.Equal(value, tag.Value);
        Assert.Equal(header, tag.ToHeaderValue());
    }

    [Theory]
    [InlineData("W/\"abc\"")]          // weak
    [InlineData("w/\"abc\"")]
    [InlineData("\"a\", \"b\"")]       // list
    [InlineData("\"a\",\"b\"")]
    [InlineData("*")]                  // any
    [InlineData("abc")]                // unquoted
    [InlineData("\"abc")]              // unterminated
    [InlineData("abc\"")]
    [InlineData("\"\"")]               // empty tag
    [InlineData("\"a b\"")]            // space inside
    [InlineData("\"a\"b\"")]           // quote inside
    [InlineData(" \"abc\"")]
    [InlineData("\"abc\" ")]
    [InlineData("\"çay\"")]            // non-ASCII
    [InlineData("\"a\tb\"")]           // control character
    [InlineData("")]
    [InlineData("\"")]
    public void Malformed_values_are_rejected(string header)
    {
        Assert.False(EntityTag.TryParse(header, out _));
        var parsed = EntityTag.ParseIfMatch(header);
        Assert.Equal(IfMatchState.Malformed, parsed.State);
    }

    [Fact]
    public void Tag_length_limit_is_128()
    {
        Assert.True(EntityTag.TryParse("\"" + new string('a', 128) + "\"", out _));
        Assert.False(EntityTag.TryParse("\"" + new string('a', 129) + "\"", out _));
    }

    [Fact]
    public void Absent_header_is_missing_not_malformed()
    {
        var parsed = EntityTag.ParseIfMatch(null);
        Assert.Equal(IfMatchState.Missing, parsed.State);
    }

    [Fact]
    public void Valid_header_yields_the_tag()
    {
        var parsed = EntityTag.ParseIfMatch("\"AAAAAAAAB9E=\"");
        Assert.Equal(IfMatchState.Valid, parsed.State);
        Assert.Equal("AAAAAAAAB9E=", parsed.Tag.Value);
    }

    [Fact]
    public void Comparison_is_strong_ordinal_and_case_sensitive()
    {
        EntityTag.TryParse("\"AbC=\"", out var a);
        EntityTag.TryParse("\"AbC=\"", out var same);
        EntityTag.TryParse("\"abc=\"", out var otherCase);
        Assert.True(a.Matches(same));
        Assert.False(a.Matches(otherCase));
        Assert.False(default(EntityTag).Matches(default));
    }

    [Fact]
    public void Round_trip_from_row_version_through_header()
    {
        var current = EntityTag.FromRowVersion([0, 0, 0, 0, 0, 0, 0x07, 0xD1]);
        Assert.True(EntityTag.TryParse(current.ToHeaderValue(), out var sent));
        Assert.True(sent.Matches(current));
    }

    [Fact]
    public void Default_tag_has_no_header_form() =>
        Assert.Throws<InvalidOperationException>(() => default(EntityTag).ToHeaderValue());
}

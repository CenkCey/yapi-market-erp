using System.Text;
using YapiMarket.Platform.Infrastructure;

namespace YapiMarket.Platform.Tests;

/// <summary>ADR-057 P3 MFA design sections 1 and 5: RFC 6238 SHA1 vectors (Appendix B, last six of the eight digits), skew, Base32 and the recovery code format.</summary>
public sealed class PlatformTotpTests
{
    private static readonly byte[] Rfc = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1111111111L, "050471")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    [InlineData(20000000000L, "353130")]
    public void Rfc_6238_appendix_B_SHA1_vectors(long unixSeconds, string expected)
    {
        Assert.Equal(expected, PlatformTotp.Compute(Rfc, unixSeconds / 30));
        Assert.Equal(unixSeconds / 30, PlatformTotp.Match(Rfc, expected, DateTimeOffset.FromUnixTimeSeconds(unixSeconds)));
    }

    [Fact]
    public void The_window_is_exactly_minus_one_to_plus_one_step()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_010);
        var step = PlatformTotp.TimeStep(now);
        foreach (var d in new[] { -1, 0, 1 }) Assert.Equal(step + d, PlatformTotp.Match(Rfc, PlatformTotp.Compute(Rfc, step + d), now));
        foreach (var d in new[] { -2, 2, 100 }) Assert.Null(PlatformTotp.Match(Rfc, PlatformTotp.Compute(Rfc, step + d), now));
        Assert.Null(PlatformTotp.Match(Rfc, "000000" == PlatformTotp.Compute(Rfc, step) ? "000001" : "000000", now));
    }

    [Fact]
    public void Base32_round_trips_and_rejects_foreign_characters()
    {
        var secret = PlatformTotp.NewSecret();
        Assert.Equal(20, secret.Length);
        var text = PlatformTotp.Base32Encode(secret);
        Assert.Matches("^[A-Z2-7]{32}$", text);
        Assert.Equal(secret, PlatformTotp.Base32Decode(text));
        Assert.Equal("MFRGGZDFMZTWQ2LK", PlatformTotp.Base32Encode(Encoding.ASCII.GetBytes("abcdefghij"))); // RFC 4648 vector family
        Assert.Null(PlatformTotp.Base32Decode("abc1"));
    }

    [Fact]
    public void Recovery_codes_are_16_base32_characters_shown_in_groups_and_normalised_leniently()
    {
        var code = PlatformTotp.NewRecoveryCode();
        Assert.Matches("^[A-Z2-7]{16}$", code);
        var shown = PlatformTotp.FormatRecoveryCode(code);
        Assert.Matches("^[A-Z2-7]{4}(-[A-Z2-7]{4}){3}$", shown);
        Assert.Equal(code, PlatformTotp.NormalizeRecoveryCode(shown.ToLowerInvariant()));
        Assert.Equal(code, PlatformTotp.NormalizeRecoveryCode(" " + shown.Replace('-', ' ') + " "));
        Assert.Null(PlatformTotp.NormalizeRecoveryCode("AAAA-AAAA-AAAA"));
        Assert.Null(PlatformTotp.NormalizeRecoveryCode("AAAA-AAAA-AAAA-AAA1")); // 1 is not Base32
        Assert.Null(PlatformTotp.NormalizeRecoveryCode(null));
        Assert.Equal(32, PlatformTotp.HashRecoveryCode(code).Length);
        Assert.Equal(10, Enumerable.Range(0, 10).Select(_ => PlatformTotp.NewRecoveryCode()).Distinct().Count());
    }

    [Theory]
    [InlineData("123456", true)]
    [InlineData("12345", false)]
    [InlineData("1234567", false)]
    [InlineData("12345a", false)]
    [InlineData("１２３４５６", false)] // full-width digits are not accepted
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_six_ASCII_digits_are_a_well_formed_code(string? code, bool expected) => Assert.Equal(expected, PlatformTotp.IsWellFormedCode(code));
}

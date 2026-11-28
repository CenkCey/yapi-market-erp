using System.Globalization;
using YapiMarket.Application.Stock;

namespace YapiMarket.UnitTests.Stock;

/// <summary>ADR-056 S1: range validation, Monday weeks, month buckets and <see cref="StoreDay.StartOf"/>.</summary>
public class ReportRulesTests
{
    private static DateOnly D(string s) => DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("2026-03-10", "2026-03-09T21:00:00Z")]
    [InlineData("2026-01-01", "2025-12-31T21:00:00Z")]
    public void StartOf_is_store_midnight_in_UTC(string date, string utc) =>
        Assert.Equal(DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture), StoreDay.StartOf(D(date)));

    [Fact]
    public void StartOf_matches_the_StoreDay_of_an_instant_inside_the_day()
    {
        var day = StoreDay.Of(DateTimeOffset.Parse("2026-11-17T20:59:59Z", CultureInfo.InvariantCulture));
        Assert.Equal(day.StartUtc, StoreDay.StartOf(day.Date));
        Assert.Equal(day.EndUtc, StoreDay.StartOf(day.Date.AddDays(1)));
    }

    [Theory]
    [InlineData("2026-03-01", "2026-03-02", true)]    // one day
    [InlineData("2026-01-01", "2027-01-02", true)]    // 366 days
    [InlineData("2026-01-01", "2027-01-03", false)]   // 367 days
    [InlineData("2026-03-02", "2026-03-02", false)]   // to is exclusive: empty
    [InlineData("2026-03-03", "2026-03-02", false)]
    [InlineData("2026-3-1", "2026-03-02", false)]
    [InlineData("2026-03-01T00:00:00Z", "2026-03-02", false)]
    [InlineData("01.03.2026", "02.03.2026", false)]
    [InlineData("2026-02-30", "2026-03-02", false)]
    [InlineData("", "2026-03-02", false)]
    [InlineData(null, "2026-03-02", false)]
    [InlineData("2026-03-01", null, false)]
    public void Range_accepts_only_1_to_366_days_of_YYYY_MM_DD(string? from, string? to, bool ok)
    {
        Assert.Equal(ok, ReportRange.TryCreate(from, to, out var range, out var errors));
        Assert.Equal(ok, errors.Count == 0);
        if (ok)
        {
            Assert.Equal(DateOnly.Parse(from!, CultureInfo.InvariantCulture), range.From);
        }
    }

    [Fact]
    public void Range_errors_are_keyed_by_parameter_name()
    {
        ReportRange.TryCreate(null, "x", out _, out var errors);
        Assert.Equal(["from", "to"], errors.Keys.Order());
        ReportRange.TryCreate("2026-01-01", "2028-01-01", out _, out errors);
        Assert.Equal(["to"], errors.Keys);
    }

    [Theory]
    [InlineData("2026-03-02", "2026-03-02")] // Monday
    [InlineData("2026-03-04", "2026-03-02")] // Wednesday
    [InlineData("2026-03-08", "2026-03-02")] // Sunday belongs to the week that started on Monday the 2nd
    [InlineData("2026-03-09", "2026-03-09")]
    [InlineData("2026-01-01", "2025-12-29")] // across the year
    public void Weeks_start_on_Monday(string date, string start)
    {
        Assert.Equal(D(start), ReportBuckets.Start(D(date), ReportGranularity.Week));
        Assert.Equal(DayOfWeek.Monday, ReportBuckets.Start(D(date), ReportGranularity.Week).DayOfWeek);
    }

    [Fact]
    public void Months_start_on_the_first()
    {
        Assert.Equal(D("2026-02-01"), ReportBuckets.Start(D("2026-02-28"), ReportGranularity.Month));
        Assert.Equal(D("2026-12-01"), ReportBuckets.Start(D("2026-12-31"), ReportGranularity.Month));
    }

    [Fact]
    public void Bucket_list_covers_the_range_in_order_and_the_first_bucket_may_start_before_from()
    {
        var days = ReportBuckets.Range(new ReportRange(D("2026-03-01"), D("2026-03-04")), ReportGranularity.Day);
        Assert.Equal([D("2026-03-01"), D("2026-03-02"), D("2026-03-03")], days);

        var weeks = ReportBuckets.Range(new ReportRange(D("2026-03-04"), D("2026-03-17")), ReportGranularity.Week); // Wed .. Mon 16th
        Assert.Equal([D("2026-03-02"), D("2026-03-09"), D("2026-03-16")], weeks);

        var months = ReportBuckets.Range(new ReportRange(D("2026-01-15"), D("2026-03-02")), ReportGranularity.Month);
        Assert.Equal([D("2026-01-01"), D("2026-02-01"), D("2026-03-01")], months);

        // to is exclusive: a range ending on a Monday does not include that Monday's week
        Assert.Equal([D("2026-03-02")], ReportBuckets.Range(new ReportRange(D("2026-03-02"), D("2026-03-09")), ReportGranularity.Week));
    }

    [Theory]
    [InlineData("2026-03-01", "2026-03-11", "2026-03-05", 5)]  // today is day 5 of 10: cut off at the end of today
    [InlineData("2026-03-01", "2026-03-11", "2026-03-10", 10)] // today is the last day
    [InlineData("2026-03-01", "2026-03-11", "2026-04-01", 10)] // fully elapsed
    [InlineData("2026-03-01", "2026-03-11", "2026-03-01", 1)]  // today is the first day
    [InlineData("2026-03-05", "2026-03-11", "2026-03-04", 0)]  // wholly in the future
    public void Elapsed_days_are_cut_off_at_the_end_of_today(string from, string to, string today, int expected) =>
        Assert.Equal(expected, ReportRules.ElapsedDays(new ReportRange(D(from), D(to)), D(today)));

    [Fact]
    public void Cover_math_rounds_away_from_zero_and_is_null_when_nothing_sold_or_no_day_elapsed()
    {
        Assert.Equal(1.667m, ReportRules.AveragePerDay(5m, 3));
        Assert.Null(ReportRules.AveragePerDay(5m, 0));
        Assert.Equal(0m, ReportRules.AveragePerDay(0m, 4));
        Assert.Equal(6.0m, ReportRules.DaysOfCover(10m, 5m, 3));    // 10 / (5/3) = 6
        Assert.Equal(0.3m, ReportRules.DaysOfCover(0.25m, 5m, 6));  // 0.3 exactly
        Assert.Equal(0.1m, ReportRules.DaysOfCover(0.05m, 1m, 1));  // 0.05 -> 0.1 (away from zero)
        Assert.Equal(0m, ReportRules.DaysOfCover(0m, 5m, 3));
        Assert.Null(ReportRules.DaysOfCover(10m, 0m, 3));
        Assert.Null(ReportRules.DaysOfCover(10m, 5m, 0));
    }
}

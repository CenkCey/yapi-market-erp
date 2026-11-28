using System.Globalization;
using YapiMarket.Application.Stock;

namespace YapiMarket.UnitTests.Stock;

public class StoreDayTests
{
    [Theory]
    [InlineData("2026-11-17T20:59:59Z", "2026-11-17", "2026-11-16T21:00:00Z")]
    [InlineData("2026-11-17T21:00:00Z", "2026-11-18", "2026-11-17T21:00:00Z")]
    [InlineData("2026-11-17T00:00:00Z", "2026-11-17", "2026-11-16T21:00:00Z")]
    public void Store_day_is_the_Istanbul_calendar_day_with_UTC_bounds(string now, string date, string startUtc)
    {
        var day = StoreDay.Of(DateTimeOffset.Parse(now, CultureInfo.InvariantCulture));

        Assert.Equal(DateOnly.Parse(date, CultureInfo.InvariantCulture), day.Date);
        Assert.Equal(DateTimeOffset.Parse(startUtc, CultureInfo.InvariantCulture), day.StartUtc);
        Assert.Equal(day.StartUtc.AddDays(1), day.EndUtc);
    }

    // 21:30Z on 11-17 is already 11-18 in the store (UTC+3): the one-year window of the expected date is centred on 11-18, not on the UTC date.
    [Theory]
    [InlineData("2026-11-17T21:30:00Z", "2027-11-18", true)]
    [InlineData("2026-11-17T21:30:00Z", "2027-11-19", false)]
    [InlineData("2026-11-17T21:30:00Z", "2025-11-18", true)]
    [InlineData("2026-11-17T21:30:00Z", "2025-11-17", false)]
    [InlineData("2026-11-17T20:30:00Z", "2027-11-18", false)]
    [InlineData("2026-11-17T20:30:00Z", "2025-11-17", true)]
    public void Shipment_date_window_is_one_year_around_the_store_day(string now, string date, bool accepted)
    {
        var today = StoreDay.Of(DateTimeOffset.Parse(now, CultureInfo.InvariantCulture)).Date;
        var command = new SetPurchaseOrderShipmentCommand(Guid.NewGuid(), 1, null, "IN_TRANSIT", date);

        var (issues, parsed) = PurchaseOrderHandlers.ValidateShipment(command, today);

        Assert.Equal(accepted, issues.Count == 0);
        Assert.Equal(accepted ? DateOnly.Parse(date, CultureInfo.InvariantCulture) : null, parsed);
    }
}

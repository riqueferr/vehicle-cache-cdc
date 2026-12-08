using NsTech.VehicleCache.Worker.Cdc;

namespace NsTech.VehicleCache.Worker.Tests.Cdc;

public sealed class TimestampsTests
{
    [Theory] // variable fraction, right-padded to microseconds
    [InlineData("2026-12-07T10:00:00Z", 1796637600000000L)]
    [InlineData("2026-12-07T10:00:00.5Z", 1796637600500000L)]
    [InlineData("2026-12-07T10:00:03.123456Z", 1796637603123456L)]
    [InlineData("2026-12-07T10:00:00.000000Z", 1796637600000000L)]
    public void Converts_iso_utc_to_unix_microseconds(string iso, long expected) =>
        Assert.Equal(expected, Timestamps.ToUnixMicros(iso));

    [Theory]
    [InlineData("2026-12-07T10:00:00")]             // no Z
    [InlineData("2026-12-07T10:00:00.1234567Z")]    // 7 fraction digits
    [InlineData("2026-12-07T10:00:00+00:00")]       // offset instead of Z
    [InlineData("2026-13-07T10:00:00Z")]            // impossible date
    [InlineData("")]
    public void Rejects_anything_outside_the_strict_format(string iso) =>
        Assert.Throws<FormatException>(() => Timestamps.ToUnixMicros(iso));
}

using System.Text.Json;
using NsTech.VehicleCache.Worker.Cdc;
using NsTech.VehicleCache.Worker.Projection;

namespace NsTech.VehicleCache.Worker.Tests.Cdc;

public sealed class CdcEventParserTests
{
    private const string Vehicles = "fleet.public.vehicles";
    private const string Positions = "fleet.public.positions";

    public static TheoryData<string, string, CacheCommand> Fixtures => new()
    {
        { "vehicles-r.json", Vehicles, new ApplyState("v-001", "REGISTERED", 1796637600000000) },
        { "vehicles-c.json", Vehicles, new ApplyState("v-002", "REGISTERED", 1796637602500000) },
        { "vehicles-u.json", Vehicles, new ApplyState("v-001", "ACTIVE", 1796637603123456) },
        { "vehicles-d.json", Vehicles, new ApplyDelete("v-002", 1796637604000000) },
        { "positions-r.json", Positions, new ApplyPosition("v-001", 1, "-23.5", "-46.6", 1796637601000000) },
        { "positions-c.json", Positions, new ApplyPosition("v-003", 4, "10.123456789012344", "20.5", 1796637605123456) },
    };

    [Theory] // the six real Debezium events, field by field
    [MemberData(nameof(Fixtures))]
    public void Real_fixture_becomes_the_expected_command(string file, string topic, CacheCommand expected) =>
        Assert.Equal(expected, CdcEventParser.Parse(topic, Fixture(file)));

    [Fact] // TB-05: tombstone is ignored
    public void Tombstone_yields_no_command() =>
        Assert.Null(CdcEventParser.Parse(Vehicles, null));

    [Fact] // ADR-0002: coordinates are the raw JSON token, never a double
    public void Coordinates_keep_the_raw_json_token()
    {
        var command = CdcEventParser.Parse(Positions, Position("-46.60", "1.0"));

        var position = Assert.IsType<ApplyPosition>(command);
        Assert.Equal("-46.60", position.Lat);
        Assert.Equal("1.0", position.Lng);
    }

    [Theory] // ADR-0004: positions are insert-only; an update or delete is ignored, never a poison event
    [InlineData("""{"before":null,"after":{"position_id":1,"vehicle_id":"v-1","lat":1,"lng":2,"recorded_at":"2026-12-07T10:00:00Z"},"op":"u"}""")]
    [InlineData("""{"before":{"position_id":1,"vehicle_id":null,"lat":null,"lng":null,"recorded_at":null},"after":null,"op":"d"}""")]
    public void Update_or_delete_of_a_position_yields_no_command(string value) =>
        Assert.Null(CdcEventParser.Parse(Positions, value));

    [Theory] // ADR-0003: anything else outside the accepted shape is a processing error
    [InlineData(Vehicles,"""{"before":null,"after":{"vehicle_id":"v-1","state":"A","updated_at":"2026-12-07T10:00:00Z"},"op":"t"}""")]
    [InlineData(Vehicles, """{"before":null,"after":{"vehicle_id":"v-1","state":"A"},"op":"c"}""")]
    [InlineData(Vehicles, """{"before":null,"after":null,"op":"c"}""")]
    [InlineData(Vehicles, """{"before":null,"after":{"vehicle_id":"","state":"A","updated_at":"2026-12-07T10:00:00Z"},"op":"c"}""")]
    [InlineData(Vehicles, """{"before":null,"after":{"vehicle_id":"v-1","state":null,"updated_at":"2026-12-07T10:00:00Z"},"op":"c"}""")]
    [InlineData(Vehicles, """{"before":{"vehicle_id":"v-1","state":"A"},"after":null,"op":"d"}""")]
    [InlineData(Positions, """{"before":null,"after":{"position_id":1,"vehicle_id":"v-1","lat":"1","lng":2,"recorded_at":"2026-12-07T10:00:00Z"},"op":"c"}""")]
    [InlineData(Positions, """{"before":null,"after":{"position_id":1.5,"vehicle_id":"v-1","lat":1,"lng":2,"recorded_at":"2026-12-07T10:00:00Z"},"op":"c"}""")]
    [InlineData(Vehicles, """[]""")]
    [InlineData("fleet.public.drivers", """{"before":null,"after":{"vehicle_id":"v-1","state":"A","updated_at":"2026-12-07T10:00:00Z"},"op":"c"}""")]
    public void Invalid_event_throws(string topic, string value) =>
        Assert.Throws<FormatException>(() => CdcEventParser.Parse(topic, value));

    [Theory]
    [InlineData("{")]
    [InlineData("not json")]
    public void Malformed_json_throws(string value) =>
        Assert.ThrowsAny<JsonException>(() => CdcEventParser.Parse(Vehicles, value));

    [Fact] // a malformed timestamp fails through Timestamps
    public void Malformed_timestamp_throws() =>
        Assert.Throws<FormatException>(() => CdcEventParser.Parse(Vehicles,
            """{"before":null,"after":{"vehicle_id":"v-1","state":"A","updated_at":"2026-12-07 10:00:00"},"op":"c"}"""));

    internal static string Fixture(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file));

    private static string Position(string lat, string lng) =>
        $$"""{"before":null,"after":{"position_id":7,"vehicle_id":"v-1","lat":{{lat}},"lng":{{lng}},"recorded_at":"2026-12-07T10:00:00Z"},"op":"c"}""";
}

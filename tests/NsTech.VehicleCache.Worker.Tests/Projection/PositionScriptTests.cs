using System.Globalization;
using NsTech.VehicleCache.Worker.Projection;
using static NsTech.VehicleCache.Worker.Tests.Projection.ValkeyFixture;

namespace NsTech.VehicleCache.Worker.Tests.Projection;

[Trait("Category", "Integration")]
public sealed class PositionScriptTests(ValkeyFixture valkey)
{
    private readonly string _id = NewVehicleId();

    [Fact] // TB-02
    public async Task Newer_position_replaces_the_stored_one_and_keeps_the_state()
    {
        await valkey.ApplyAsync(
            new ApplyState(_id, "ACTIVE", At(10, 0)),
            new ApplyPosition(_id, 1, "-23.55", "-46.63", At(10, 1)),
            new ApplyPosition(_id, 5, "-23.56", "-46.64", At(10, 10)));

        Assert.Equal(
            Hash(("state", "ACTIVE"), ("updated_at", At(10, 0)), ("deleted", 0),
                ("lat", "-23.56"), ("lng", "-46.64"), ("recorded_at", At(10, 10)), ("position_id", 5)),
            await valkey.HashAsync(_id));
    }

    [Fact] // TB-03, HC-01
    public async Task Older_position_is_ignored()
    {
        await valkey.ApplyAsync(new ApplyPosition(_id, 5, "-23.56", "-46.64", At(10, 10)));
        var before = await valkey.HashAsync(_id);

        await valkey.ApplyAsync(new ApplyPosition(_id, 8, "-23.4", "-46.5", At(10, 5)));

        Assert.Equal("5", before["position_id"]);
        Assert.Equal(before, await valkey.HashAsync(_id));
    }

    [Fact] // TB-03: recorded_at tie broken by position_id, both arrival orders
    public async Task Tie_keeps_the_greater_position_id()
    {
        var otherId = NewVehicleId();
        CacheCommand P11(string id) => new ApplyPosition(id, 11, "-22.95", "-43.21", At(10, 16));
        CacheCommand P12(string id) => new ApplyPosition(id, 12, "-22.96", "-43.22", At(10, 16));

        await valkey.ApplyAsync(P11(_id), P12(_id));
        await valkey.ApplyAsync(P12(otherId), P11(otherId));

        var expected = Hash(("deleted", 0),
            ("lat", "-22.96"), ("lng", "-43.22"), ("recorded_at", At(10, 16)), ("position_id", 12));
        Assert.Equal(expected, await valkey.HashAsync(_id));
        Assert.Equal(expected, await valkey.HashAsync(otherId));
    }

    [Fact] // TB-04 type B, HC-04: duplicate insert, same content in two rows
    public async Task Duplicate_insert_shows_the_same_visible_fields_as_a_single_insert()
    {
        var singleId = NewVehicleId();
        await valkey.ApplyAsync(
            new ApplyState(_id, "DECOMMISSIONED", At(10, 12)),
            new ApplyPosition(_id, 3, "-22.91", "-43.17", At(10, 1)),
            new ApplyPosition(_id, 11, "-22.95", "-43.21", At(10, 16)),
            new ApplyPosition(_id, 12, "-22.95", "-43.21", At(10, 16)));
        await valkey.ApplyAsync(
            new ApplyState(singleId, "DECOMMISSIONED", At(10, 12)),
            new ApplyPosition(singleId, 3, "-22.91", "-43.17", At(10, 1)),
            new ApplyPosition(singleId, 12, "-22.95", "-43.21", At(10, 16)));

        Assert.Equal(await valkey.HashAsync(singleId), await valkey.HashAsync(_id));
        Assert.Equal("12", (await valkey.HashAsync(_id))["position_id"]);
    }

    [Fact] // TB-05, Q-14: position after the delete is stored, vehicle stays deleted
    public async Task Position_after_delete_is_stored_with_deleted_flag()
    {
        await valkey.ApplyAsync(
            new ApplyState(_id, "ACTIVE", At(10, 13)),
            new ApplyDelete(_id, At(10, 13)),
            new ApplyPosition(_id, 9, "-19.95", "-43.95", At(10, 15)));

        Assert.Equal(
            Hash(("state", "ACTIVE"), ("updated_at", At(10, 13)), ("deleted_at", At(10, 13)), ("deleted", 1),
                ("lat", "-19.95"), ("lng", "-43.95"), ("recorded_at", At(10, 15)), ("position_id", 9)),
            await valkey.HashAsync(_id));
    }

    [Fact] // TB-05, HC-06: late position older than the delete
    public async Task Late_position_before_delete_is_ignored()
    {
        await valkey.ApplyAsync(new ApplyState(_id, "ACTIVE", At(10, 13)), new ApplyDelete(_id, At(10, 13)));
        var before = await valkey.HashAsync(_id);

        await valkey.ApplyAsync(new ApplyPosition(_id, 10, "-15.78", "-47.93", At(10, 9)));

        Assert.Equal(before, await valkey.HashAsync(_id));
    }

    [Fact] // TB-06, HC-05: position before the vehicle, then the join, in either order
    public async Task Position_before_vehicle_is_kept_and_joined()
    {
        var otherId = NewVehicleId();
        var position = Hash(("lat", "-25.43"), ("lng", "-49.27"), ("recorded_at", At(10, 12)), ("position_id", 6));

        await valkey.ApplyAsync(new ApplyPosition(_id, 6, "-25.43", "-49.27", At(10, 12)));
        Assert.Equal(new Dictionary<string, string>(position) { ["deleted"] = "0" }, await valkey.HashAsync(_id));

        await valkey.ApplyAsync(new ApplyState(_id, "REGISTERED", At(10, 14)));
        await valkey.ApplyAsync(
            new ApplyState(otherId, "REGISTERED", At(10, 14)),
            new ApplyPosition(otherId, 6, "-25.43", "-49.27", At(10, 12)));

        var joined = new Dictionary<string, string>(position)
        {
            ["state"] = "REGISTERED",
            ["updated_at"] = At(10, 14).ToString(CultureInfo.InvariantCulture),
            ["deleted"] = "0",
        };
        Assert.Equal(joined, await valkey.HashAsync(_id));
        Assert.Equal(joined, await valkey.HashAsync(otherId));
    }

    [Fact] // TB-06: delete before any state, then a later position
    public async Task Position_after_delete_without_state_is_stored_as_deleted()
    {
        await valkey.ApplyAsync(
            new ApplyDelete(_id, At(10, 13)),
            new ApplyPosition(_id, 7, "-10.5", "-40.5", At(10, 15)));

        Assert.Equal(
            Hash(("deleted_at", At(10, 13)), ("deleted", 1),
                ("lat", "-10.5"), ("lng", "-40.5"), ("recorded_at", At(10, 15)), ("position_id", 7)),
            await valkey.HashAsync(_id));
    }

    [Fact] // ADR-0002: lat/lng stored as the raw text token
    public async Task Coordinates_are_stored_as_the_received_text()
    {
        await valkey.ApplyAsync(new ApplyPosition(_id, 4, "10.123456789012344", "20.50", At(10, 5)));

        var hash = await valkey.HashAsync(_id);
        Assert.Equal("10.123456789012344", hash["lat"]);
        Assert.Equal("20.50", hash["lng"]);
    }

    [Fact] // TB-04 type A, over a sequence of state, delete and position events
    public async Task Reapplying_every_event_keeps_the_whole_hash()
    {
        var events = new CacheCommand[]
        {
            new ApplyState(_id, "ACTIVE", At(10, 0)),
            new ApplyPosition(_id, 1, "-19.92", "-43.94", At(10, 2)),
            new ApplyState(_id, "ACTIVE", At(10, 13)),
            new ApplyDelete(_id, At(10, 13)),
            new ApplyPosition(_id, 9, "-19.95", "-43.95", At(10, 15)),
        };
        await valkey.ApplyAsync(events);
        var before = await valkey.HashAsync(_id);

        await valkey.ApplyAsync(events);

        Assert.Equal("9", before["position_id"]);
        Assert.Equal(before, await valkey.HashAsync(_id));
    }
}

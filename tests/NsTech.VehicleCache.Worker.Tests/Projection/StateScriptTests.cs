using NsTech.VehicleCache.Worker.Projection;
using static NsTech.VehicleCache.Worker.Tests.Projection.ValkeyFixture;

namespace NsTech.VehicleCache.Worker.Tests.Projection;

[Trait("Category", "Integration")]
public sealed class StateScriptTests(ValkeyFixture valkey)
{
    private readonly string _id = NewVehicleId();

    [Fact] // TB-01
    public async Task Newer_update_replaces_the_created_state()
    {
        await valkey.ApplyAsync(
            new ApplyState(_id, "REGISTERED", At(10, 0)),
            new ApplyState(_id, "ACTIVE", At(10, 10)));

        Assert.Equal(
            Hash(("state", "ACTIVE"), ("updated_at", At(10, 10)), ("deleted", 0)),
            await valkey.HashAsync(_id));
    }

    [Fact] // TB-01, Q-04
    public async Task Decommissioned_is_a_regular_state()
    {
        await valkey.ApplyAsync(
            new ApplyState(_id, "ACTIVE", At(10, 11)),
            new ApplyState(_id, "DECOMMISSIONED", At(10, 12)));

        Assert.Equal(
            Hash(("state", "DECOMMISSIONED"), ("updated_at", At(10, 12)), ("deleted", 0)),
            await valkey.HashAsync(_id));
    }

    [Fact] // TB-03, HC-02
    public async Task Older_update_is_ignored()
    {
        await valkey.ApplyAsync(new ApplyState(_id, "IDLE", At(10, 11)));
        var before = await valkey.HashAsync(_id);

        await valkey.ApplyAsync(new ApplyState(_id, "ACTIVE", At(10, 5)));

        Assert.Equal(before, await valkey.HashAsync(_id));
        Assert.Equal("IDLE", before["state"]);
    }

    [Theory] // TB-03: tie on updated_at, byte order of state, both arrival orders
    [InlineData("ACTIVE", "IDLE", "IDLE")]
    [InlineData("B", "a", "a")]             // ordinal, not culture order
    [InlineData("ACTIVE", "ACTIVE2", "ACTIVE2")]
    public async Task Tie_keeps_the_bytewise_greater_state(string first, string second, string winner)
    {
        var otherId = NewVehicleId();

        await valkey.ApplyAsync(new ApplyState(_id, first, At(10, 0)), new ApplyState(_id, second, At(10, 0)));
        await valkey.ApplyAsync(new ApplyState(otherId, second, At(10, 0)), new ApplyState(otherId, first, At(10, 0)));

        var expected = Hash(("state", winner), ("updated_at", At(10, 0)), ("deleted", 0));
        Assert.Equal(expected, await valkey.HashAsync(_id));
        Assert.Equal(expected, await valkey.HashAsync(otherId));
    }

    [Fact] // TB-04 type A
    public async Task Reapplying_the_same_event_keeps_the_whole_hash()
    {
        var events = new CacheCommand[]
        {
            new ApplyState(_id, "REGISTERED", At(10, 0)),
            new ApplyState(_id, "ACTIVE", At(10, 10)),
        };
        await valkey.ApplyAsync(events);
        var before = await valkey.HashAsync(_id);

        await valkey.ApplyAsync(events);

        Assert.Equal("ACTIVE", before["state"]);
        Assert.Equal(before, await valkey.HashAsync(_id));
    }
}

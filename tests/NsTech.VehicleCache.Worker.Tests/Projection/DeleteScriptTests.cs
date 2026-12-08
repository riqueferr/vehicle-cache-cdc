using NsTech.VehicleCache.Worker.Projection;
using static NsTech.VehicleCache.Worker.Tests.Projection.ValkeyFixture;

namespace NsTech.VehicleCache.Worker.Tests.Projection;

[Trait("Category", "Integration")]
public sealed class DeleteScriptTests(ValkeyFixture valkey)
{
    private readonly string _id = NewVehicleId();

    [Fact] // TB-05: delete of a vehicle with position; on the updated_at tie the delete wins
    public async Task Delete_keeps_the_last_state_and_removes_the_whole_position()
    {
        await valkey.ApplyAsync(
            new ApplyState(_id, "ACTIVE", At(10, 0)),
            new ApplyPosition(_id, 1, "-19.92", "-43.94", At(10, 2)),
            new ApplyState(_id, "ACTIVE", At(10, 13)),
            new ApplyDelete(_id, At(10, 13)));

        Assert.Equal(
            Hash(("state", "ACTIVE"), ("updated_at", At(10, 13)), ("deleted_at", At(10, 13)), ("deleted", 1)),
            await valkey.HashAsync(_id));
    }

    [Fact] // TB-05: position and delete in either order
    public async Task Position_and_delete_in_either_order_give_the_same_hash()
    {
        var otherId = NewVehicleId();

        await valkey.ApplyAsync(new ApplyPosition(_id, 1, "-23.5", "-46.6", At(10, 5)), new ApplyDelete(_id, At(10, 8)));
        await valkey.ApplyAsync(new ApplyDelete(otherId, At(10, 8)), new ApplyPosition(otherId, 1, "-23.5", "-46.6", At(10, 5)));

        var expected = Hash(("deleted_at", At(10, 8)), ("deleted", 1));
        Assert.Equal(expected, await valkey.HashAsync(_id));
        Assert.Equal(expected, await valkey.HashAsync(otherId));
    }

    [Fact] // TB-05, TB-04 type A: repeated or older delete
    public async Task Repeated_or_older_delete_changes_nothing()
    {
        await valkey.ApplyAsync(
            new ApplyState(_id, "ACTIVE", At(10, 13)),
            new ApplyDelete(_id, At(10, 13)),
            new ApplyPosition(_id, 9, "-19.95", "-43.95", At(10, 15)));
        var before = await valkey.HashAsync(_id);

        await valkey.ApplyAsync(new ApplyDelete(_id, At(10, 13)), new ApplyDelete(_id, At(10, 10)));

        Assert.Equal("1", before["deleted"]);
        Assert.Equal(before, await valkey.HashAsync(_id));
    }

    [Fact] // TB-05: delete before any state
    public async Task Delete_before_any_state_marks_the_later_older_insert_as_deleted()
    {
        await valkey.ApplyAsync(new ApplyDelete(_id, At(10, 13)), new ApplyState(_id, "REGISTERED", At(10, 0)));

        Assert.Equal(
            Hash(("state", "REGISTERED"), ("updated_at", At(10, 0)), ("deleted_at", At(10, 13)), ("deleted", 1)),
            await valkey.HashAsync(_id));
    }

    [Fact] // TB-05, AC-23: reinsertion after delete
    public async Task Reinsertion_after_delete_revives_the_vehicle()
    {
        await valkey.ApplyAsync(
            new ApplyState(_id, "ACTIVE", At(10, 13)),
            new ApplyDelete(_id, At(10, 13)),
            new ApplyState(_id, "REGISTERED", At(10, 20)),
            new ApplyState(_id, "IDLE", At(10, 11)));

        Assert.Equal(
            Hash(("state", "REGISTERED"), ("updated_at", At(10, 20)), ("deleted_at", At(10, 13)), ("deleted", 0)),
            await valkey.HashAsync(_id));
    }
}

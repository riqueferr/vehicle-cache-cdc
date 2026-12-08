using NsTech.VehicleCache.Worker.Cdc;
using NsTech.VehicleCache.Worker.Tests.Projection;
using static NsTech.VehicleCache.Worker.Tests.Projection.ValkeyFixture;

namespace NsTech.VehicleCache.Worker.Tests.Cdc;

/// <summary>TB-09 (AC-22): the real write path, parser then Lua, with source.lsn and ts_ms that would invert the order.</summary>
[Trait("Category", "Integration")]
public sealed class SnapshotTransitionTests(ValkeyFixture valkey)
{
    private readonly string _id = NewVehicleId();

    [Fact] // HC-07: old op=r read by the snapshot after a newer streamed update
    public async Task Old_snapshot_read_after_newer_update_changes_nothing()
    {
        await Apply(Event("u", "ACTIVE", "2026-12-07T10:10:00.000000Z", lsn: 26558200, tsMs: 1796642148000));
        var before = await valkey.HashAsync(_id);

        await Apply(Event("r", "REGISTERED", "2026-12-07T10:00:00.000000Z", lsn: 26559000, tsMs: 1796642149000));

        Assert.Equal("ACTIVE", before["state"]);
        Assert.Equal(before, await valkey.HashAsync(_id));
    }

    [Fact] // HC-07b: a transaction crossing the snapshot point has a smaller lsn than the op=r
    public async Task Update_with_smaller_lsn_than_the_snapshot_read_still_wins()
    {
        await Apply(
            Event("r", "REGISTERED", "2026-12-07T10:00:00.000000Z", lsn: 26559000, tsMs: 1796642149000),
            Event("u", "ACTIVE", "2026-12-07T10:03:00.000000Z", lsn: 26558200, tsMs: 1796642148000));

        Assert.Equal(
            Hash(("state", "ACTIVE"), ("updated_at", At(10, 3)), ("deleted", 0)),
            await valkey.HashAsync(_id));
    }

    private async Task Apply(params string[] values)
    {
        foreach (var value in values)
            await valkey.ApplyAsync(CdcEventParser.Parse("fleet.public.vehicles", value)!);
    }

    private string Event(string op, string state, string updatedAt, long lsn, long tsMs) =>
        $$"""
        {"before":null,"after":{"vehicle_id":"{{_id}}","state":"{{state}}","updated_at":"{{updatedAt}}"},"source":{"version":"3.7.1.Final","connector":"postgresql","name":"fleet","ts_ms":{{tsMs}},"snapshot":"{{(op == "r" ? "true" : "false")}}","db":"fleet","schema":"public","table":"vehicles","lsn":{{lsn}}},"transaction":null,"op":"{{op}}","ts_ms":{{tsMs + 50}}}
        """;
}

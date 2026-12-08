namespace NsTech.VehicleCache.Writers.Tests;

public sealed class ReplayFileTests
{
    [Fact] // case §2.1: an out-of-order update must be injectable, so that it reaches CDC
    public void Update_bypasses_the_guard_only_when_the_line_asks_for_it()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(file,
            [
                """{"op":"update_vehicle","vehicle_id":"v-1","state":"A","updated_at":"2026-12-07T10:00:00Z"}""",
                """{"op":"update_vehicle","vehicle_id":"v-1","state":"A","updated_at":"2026-12-07T10:00:00Z","bypass_guard":true}""",
            ]);

            var updates = ReplayFile.Read(file).Cast<UpdateVehicle>().ToList();

            Assert.False(updates[0].BypassGuard);
            Assert.True(updates[1].BypassGuard);
        }
        finally
        {
            File.Delete(file);
        }
    }
}

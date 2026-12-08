using NsTech.VehicleCache.Worker.Projection;
using static NsTech.VehicleCache.Worker.Tests.Projection.ValkeyFixture;

namespace NsTech.VehicleCache.Worker.Tests.Projection;

[Trait("Category", "Integration")]
public sealed class ProjectionPropertyTests(ValkeyFixture valkey)
{
    private const int Seed = 20261207;
    private const int Histories = 200;
    private const int Permutations = 5;
    private const double RedeliveryRate = 0.3;

    // ASCII only, so ordinal order equals Lua byte order; "B" < "a" in bytes but not in culture order.
    private static readonly string[] States = ["ACTIVE", "IDLE", "REGISTERED", "DECOMMISSIONED", "B", "a"];
    private static readonly string[] Coordinates = ["-23.5", "-23.55", "10.123456789012344", "0.5"];

    [Fact] // TB-03, TB-04 (AC-15): any arrival order and redelivery give the reference hash
    public async Task Any_interleaving_with_redelivery_matches_the_reference_projection()
    {
        var random = new Random(Seed);

        for (var h = 0; h < Histories; h++)
        {
            var history = NewHistory(random);
            var expected = history.GroupBy(e => e.VehicleId)
                .ToDictionary(g => g.Key, g => ReferenceProjection.Expected(g.ToList()));

            for (var p = 0; p < Permutations; p++)
            {
                var run = Guid.NewGuid().ToString("N");
                var delivery = history.Concat(history.Where(_ => random.NextDouble() < RedeliveryRate)).ToArray();
                random.Shuffle(delivery);

                await valkey.ApplyAsync(delivery.Select(e => e with { VehicleId = run + e.VehicleId }).ToArray());

                foreach (var (vehicleId, hash) in expected)
                {
                    var actual = await valkey.HashAsync(run + vehicleId);
                    if (!Same(hash, actual))
                        Assert.Fail(
                            $"seed {Seed}, history {h}, permutation {p}, vehicle {vehicleId}\n" +
                            $"events: {string.Join(" | ", history.Where(e => e.VehicleId == vehicleId))}\n" +
                            $"delivery: {string.Join(" | ", delivery.Where(e => e.VehicleId == vehicleId))}\n" +
                            $"expected: {Show(hash)}\nactual:   {Show(actual)}");
                }
            }
        }
    }

    /// <summary>1 to 3 vehicles, timestamps within a few minutes to force ties.</summary>
    private static List<CacheCommand> NewHistory(Random random)
    {
        var events = new List<CacheCommand>();
        long positionId = 0;
        var vehicles = random.Next(1, 4);
        for (var v = 0; v < vehicles; v++)
        {
            var id = "-v" + v;
            var count = random.Next(1, 9);
            for (var i = 0; i < count; i++)
            {
                var ts = At(10, random.Next(0, 6));
                events.Add(random.Next(3) switch
                {
                    0 => new ApplyState(id, States[random.Next(States.Length)], ts),
                    1 => new ApplyDelete(id, ts),
                    _ => new ApplyPosition(id, ++positionId,
                        Coordinates[random.Next(Coordinates.Length)], Coordinates[random.Next(Coordinates.Length)], ts),
                });
            }
        }
        return events;
    }

    private static bool Same(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var value) && value == kv.Value);

    private static string Show(Dictionary<string, string> hash) =>
        string.Join(", ", hash.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
}

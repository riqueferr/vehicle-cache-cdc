namespace NsTech.VehicleCache.Writers;

public sealed record PositionInsert(string VehicleId, double Lat, double Lng, DateTimeOffset RecordedAt) : ReplayOperation;

public sealed record GeneratorOptions(int Seed, int Vehicles, bool OutOfOrderPositions, bool DuplicatePositions);

/// <summary>
/// The <c>run</c> mode position stream (SPEC-0001): a pure function of the seed. recorded_at comes from a logical
/// clock, never the wall clock, so the insert rate changes the pace and never the values.
/// </summary>
public static class ScenarioGenerator
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static IEnumerable<PositionInsert> Generate(GeneratorOptions options)
    {
        var random = new Random(options.Seed);
        PositionInsert? previous = null;
        for (var step = 0L; ; step++)
        {
            var clock = Start.AddSeconds(step);
            if (options.DuplicatePositions && previous is not null && random.NextDouble() < 0.05)
            {
                yield return previous; // same content, a new row: duplicate insert (HC-04)
                continue;
            }

            var recordedAt = options.OutOfOrderPositions && random.NextDouble() < 0.10
                ? clock.AddSeconds(-random.Next(1, 31))
                : clock;
            previous = new PositionInsert(
                $"v-{random.Next(1, options.Vehicles + 1):D4}",
                random.NextDouble() * 180 - 90,
                random.NextDouble() * 360 - 180,
                recordedAt);
            yield return previous;
        }
    }
}

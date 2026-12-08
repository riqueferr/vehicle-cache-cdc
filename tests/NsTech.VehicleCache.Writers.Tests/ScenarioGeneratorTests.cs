namespace NsTech.VehicleCache.Writers.Tests;

public sealed class ScenarioGeneratorTests
{
    private static readonly DateTimeOffset Base = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static List<PositionInsert> Take(int seed, bool outOfOrder = false, bool duplicates = false, int count = 1000) =>
        ScenarioGenerator.Generate(new GeneratorOptions(seed, Vehicles: 10, outOfOrder, duplicates)).Take(count).ToList();

    [Fact] // AC-18: same seed, same sequence; another seed, another sequence
    public void Same_seed_gives_the_same_sequence()
    {
        Assert.Equal(Take(42, true, true), Take(42, true, true));
        Assert.NotEqual(Take(42, true, true), Take(43, true, true));
    }

    [Fact] // SPEC-0001: recorded_at comes from a logical clock, never from the wall clock
    public void Without_flags_recorded_at_advances_one_second_per_step_from_the_fixed_base()
    {
        var positions = Take(7);

        Assert.All(positions.Select((p, i) => (p, i)), x => Assert.Equal(Base.AddSeconds(x.i), x.p.RecordedAt));
    }

    [Fact] // AC-19, flags off: no regression and no duplicate
    public void Without_flags_there_is_no_out_of_order_nor_duplicate_position()
    {
        var positions = Take(7);

        Assert.Equal(0, Regressions(positions));
        Assert.Equal(0, Duplicates(positions));
    }

    [Fact] // AC-19, flags on: both injections happen
    public void With_flags_there_are_out_of_order_and_duplicate_positions()
    {
        var positions = Take(7, outOfOrder: true, duplicates: true);

        Assert.InRange(Regressions(positions), 1, positions.Count);
        Assert.InRange(Duplicates(positions), 1, positions.Count);
    }

    [Fact]
    public void Each_flag_only_injects_its_own_anomaly()
    {
        Assert.Equal(0, Duplicates(Take(7, outOfOrder: true)));
        Assert.Equal(0, Regressions(Take(7, duplicates: true)));
    }

    [Fact]
    public void Positions_are_valid_rows_for_the_vehicles_table_range()
    {
        Assert.All(Take(7, true, true), p =>
        {
            Assert.Matches("^v-00(0[1-9]|10)$", p.VehicleId);
            Assert.InRange(p.Lat, -90, 90);
            Assert.InRange(p.Lng, -180, 180);
        });
    }

    /// <summary>Positions whose recorded_at is older than one already emitted.</summary>
    private static int Regressions(List<PositionInsert> positions) =>
        positions.Where((p, i) => i > 0 && p.RecordedAt < positions.Take(i).Max(q => q.RecordedAt)).Count();

    /// <summary>Positions equal, field by field, to the previous one.</summary>
    private static int Duplicates(List<PositionInsert> positions) =>
        positions.Where((p, i) => i > 0 && p == positions[i - 1]).Count();
}

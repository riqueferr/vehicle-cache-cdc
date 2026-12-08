using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Npgsql;
using NsTech.VehicleCache.Writers;

const string Usage = """
    usage: writers replay <file.jsonl>
           writers run --seed <n> --positions-per-second <r> [--vehicles <n>] [--count <n>]
                       [--out-of-order-positions] [--duplicate-positions]
    """;

// Parse the command line before touching the database, so a usage error needs no connection.
Func<PostgresWriter, CancellationToken, Task<Stats>> mode;
try
{
    mode = args switch
    {
        ["replay", var file] => (writer, ct) => ReplayAsync(writer, file, ct),
        ["run", .. var options] => RunMode(options),
        _ => throw new ArgumentException("unknown mode"),
    };
}
catch (Exception e) when (e is ArgumentException or FormatException or IndexOutOfRangeException)
{
    Console.Error.WriteLine($"{e.Message}\n{Usage}");
    return 2;
}

using var cancellation = new CancellationTokenSource();
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; cancellation.Cancel(); });
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; cancellation.Cancel(); });

// The connection string is built here and never logged.
var connection = new NpgsqlConnectionStringBuilder
{
    Host = Env("Postgres__Host"),
    Database = Env("Postgres__Database"),
    Username = Env("Postgres__Username"),
    Password = Env("Postgres__Password"),
};
await using var dataSource = NpgsqlDataSource.Create(connection);

var stats = await mode(new PostgresWriter(dataSource), cancellation.Token);
Console.WriteLine(JsonSerializer.Serialize(new
{
    operations = stats.Operations, refusedUpdates = stats.RefusedUpdates, refusedDeletes = stats.RefusedDeletes,
}));
return 0;

static async Task<Stats> ReplayAsync(PostgresWriter writer, string file, CancellationToken ct)
{
    var stats = new Stats();
    foreach (var operation in ReplayFile.Read(file))
    {
        switch (operation)
        {
            case InsertVehicle v:
                await writer.InsertVehicleAsync(v, ct);
                break;
            case UpdateVehicle v:
                if (!await writer.UpdateVehicleAsync(v, ct))
                {
                    stats.RefusedUpdates++;
                    Log("update refused: the row is missing or not older", v.VehicleId);
                }
                break;
            case DeleteVehicle d:
                if (!await writer.DeleteVehicleAsync(d, ct))
                {
                    stats.RefusedDeletes++;
                    Log("delete refused: no row", d.VehicleId);
                }
                break;
            case PositionInsert p:
                await writer.InsertPositionAsync(p, ct);
                break;
        }
        stats.Operations++;
    }
    return stats;
}

static Func<PostgresWriter, CancellationToken, Task<Stats>> RunMode(string[] options)
{
    int? seed = null;
    double? rate = null;
    int vehicles = 10, count = 0;
    bool outOfOrder = false, duplicates = false;
    for (var i = 0; i < options.Length; i++)
    {
        switch (options[i])
        {
            case "--seed": seed = int.Parse(options[++i], CultureInfo.InvariantCulture); break;
            case "--positions-per-second": rate = double.Parse(options[++i], CultureInfo.InvariantCulture); break;
            case "--vehicles": vehicles = int.Parse(options[++i], CultureInfo.InvariantCulture); break;
            case "--count": count = int.Parse(options[++i], CultureInfo.InvariantCulture); break;
            case "--out-of-order-positions": outOfOrder = true; break;
            case "--duplicate-positions": duplicates = true; break;
            default: throw new ArgumentException($"unknown option '{options[i]}'");
        }
    }
    if (seed is null || rate is not > 0 || vehicles < 1 || count < 0)
        throw new ArgumentException("--seed and a positive --positions-per-second are required");

    var generator = new GeneratorOptions(seed.Value, vehicles, outOfOrder, duplicates);
    return async (writer, ct) =>
    {
        var stats = new Stats();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1 / rate.Value)); // the rate sets the pace, never the values
        try
        {
            foreach (var position in ScenarioGenerator.Generate(generator).Take(count > 0 ? count : int.MaxValue))
            {
                await timer.WaitForNextTickAsync(ct);
                await writer.InsertPositionAsync(position, ct);
                stats.Operations++;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        return stats;
    };
}

static string Env(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Environment variable {name} is required.");

static void Log(string message, string vehicleId) =>
    Console.WriteLine(JsonSerializer.Serialize(new { level = "warning", message, vehicle_id = vehicleId }));

internal sealed class Stats
{
    public int Operations { get; set; }
    public int RefusedUpdates { get; set; }
    public int RefusedDeletes { get; set; }
}

using System.Globalization;
using System.Text.Json;

namespace NsTech.VehicleCache.Writers;

public abstract record ReplayOperation;

public sealed record InsertVehicle(string VehicleId, string State, DateTimeOffset UpdatedAt) : ReplayOperation;

/// <param name="BypassGuard">Fault injection (case §2.1): write even an older state, as a producer outside the
/// contract would, so that the out-of-order update reaches CDC.</param>
public sealed record UpdateVehicle(string VehicleId, string State, DateTimeOffset UpdatedAt, bool BypassGuard = false)
    : ReplayOperation;

public sealed record DeleteVehicle(string VehicleId, DateTimeOffset DeletedAt) : ReplayOperation;

/// <summary>The fixed operation sequence of the <c>replay</c> mode: JSON Lines, one operation per line (SPEC-0001).</summary>
public static class ReplayFile
{
    public static IEnumerable<ReplayOperation> Read(string path) =>
        File.ReadLines(path)
            .Select((line, index) => (line, number: index + 1))
            .Where(l => !string.IsNullOrWhiteSpace(l.line))
            .Select(l => Parse(l.line, $"{path}:{l.number}"));

    private static ReplayOperation Parse(string line, string where)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var row = document.RootElement;
            string Text(string name) => row.GetProperty(name).GetString()
                ?? throw new FormatException($"'{name}' is null");
            DateTimeOffset Time(string name) => DateTimeOffset.Parse(Text(name), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

            return Text("op") switch
            {
                "insert_vehicle" => new InsertVehicle(Text("vehicle_id"), Text("state"), Time("updated_at")),
                "update_vehicle" => new UpdateVehicle(Text("vehicle_id"), Text("state"), Time("updated_at"),
                    row.TryGetProperty("bypass_guard", out var bypass) && bypass.GetBoolean()),
                "delete_vehicle" => new DeleteVehicle(Text("vehicle_id"), Time("deleted_at")),
                "insert_position" => new PositionInsert(Text("vehicle_id"),
                    row.GetProperty("lat").GetDouble(), row.GetProperty("lng").GetDouble(), Time("recorded_at")),
                var op => throw new FormatException($"unknown op '{op}'"),
            };
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new FormatException($"{where}: {e.Message}", e);
        }
    }
}

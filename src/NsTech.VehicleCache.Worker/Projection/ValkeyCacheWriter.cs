using System.Globalization;
using StackExchange.Redis;

namespace NsTech.VehicleCache.Worker.Projection;

/// <summary>Runs one Lua script per command type; each script is the whole conditional write (ADR-0001).</summary>
public sealed class ValkeyCacheWriter(IDatabase db) : ICacheWriter
{
    private static readonly string StateScript = Load("apply_state.lua");
    private static readonly string DeleteScript = Load("apply_delete.lua");
    private static readonly string PositionScript = Load("apply_position.lua");

    // StackExchange.Redis takes no CancellationToken; a script is one atomic round trip.
    public Task ApplyAsync(CacheCommand command, CancellationToken ct) => command switch
    {
        ApplyState c => Run(StateScript, c.VehicleId, c.State, Text(c.UpdatedAt)),
        ApplyDelete c => Run(DeleteScript, c.VehicleId, Text(c.DeletedAt)),
        ApplyPosition c => Run(PositionScript, c.VehicleId, Text(c.PositionId), c.Lat, c.Lng, Text(c.RecordedAt)),
        _ => throw new ArgumentOutOfRangeException(nameof(command), command, "Unknown cache command."),
    };

    private Task Run(string script, string vehicleId, params RedisValue[] args) =>
        db.ScriptEvaluateAsync(script, [new RedisKey("vehicle:" + vehicleId)], args);

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Load(string name)
    {
        using var stream = typeof(ValkeyCacheWriter).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded script {name} not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

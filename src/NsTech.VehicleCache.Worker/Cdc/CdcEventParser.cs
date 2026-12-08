using System.Text.Json;
using NsTech.VehicleCache.Worker.Projection;

namespace NsTech.VehicleCache.Worker.Cdc;

/// <summary>
/// Debezium envelope (JSON without schema) to a cache command. Reads only <c>op</c>, <c>after</c> and <c>before</c>:
/// never the message key, <c>source</c>, <c>ts_ms</c> or <c>transaction</c> (ADR-0001).
/// Anything outside the accepted shape throws, and the worker stops without skipping the event (ADR-0003).
/// </summary>
public static class CdcEventParser
{
    /// <returns><c>null</c> for a record the projection ignores: a tombstone (ADR-0002) or an update or delete of a
    /// position (ADR-0004).</returns>
    public static CacheCommand? Parse(string topic, string? value)
    {
        if (value is null)
            return null;

        using var document = JsonDocument.Parse(value);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw Invalid("the value is not a JSON object");
        var op = String(root, "op");

        // Debezium names topics <prefix>.<schema>.<table>; the table decides the event shape.
        return (Table(topic), op) switch
        {
            ("vehicles", "r" or "c" or "u") => State(Object(root, "after")),
            ("vehicles", "d") => Delete(Object(root, "before")),
            ("positions", "r" or "c") => Position(Object(root, "after")),
            ("positions", "u" or "d") => null,
            var (table, _) => throw Invalid($"op '{op}' is not accepted for table '{table}'"),
        };
    }

    private static ApplyState State(JsonElement after) =>
        new(VehicleId(after), String(after, "state"), Timestamp(after, "updated_at"));

    private static ApplyDelete Delete(JsonElement before) =>
        new(VehicleId(before), Timestamp(before, "updated_at"));

    private static ApplyPosition Position(JsonElement after) =>
        new(VehicleId(after), Int64(after, "position_id"), RawNumber(after, "lat"), RawNumber(after, "lng"),
            Timestamp(after, "recorded_at"));

    private static string Table(string topic) => topic[(topic.LastIndexOf('.') + 1)..];

    private static JsonElement Field(JsonElement parent, string name, JsonValueKind kind) =>
        parent.TryGetProperty(name, out var field) && field.ValueKind == kind
            ? field
            : throw Invalid($"field '{name}' is missing or not a {kind}");

    private static JsonElement Object(JsonElement parent, string name) => Field(parent, name, JsonValueKind.Object);

    private static string String(JsonElement parent, string name) => Field(parent, name, JsonValueKind.String).GetString()!;

    private static string VehicleId(JsonElement row)
    {
        var id = String(row, "vehicle_id");
        return id.Length > 0 ? id : throw Invalid("field 'vehicle_id' is empty");
    }

    private static long Timestamp(JsonElement row, string name) => Timestamps.ToUnixMicros(String(row, name));

    /// <summary>The number token as received, never parsed to double (ADR-0002).</summary>
    private static string RawNumber(JsonElement row, string name) => Field(row, name, JsonValueKind.Number).GetRawText();

    private static long Int64(JsonElement row, string name) =>
        Field(row, name, JsonValueKind.Number).TryGetInt64(out var number)
            ? number
            : throw Invalid($"field '{name}' is not an integer");

    private static FormatException Invalid(string reason) => new($"Invalid CDC event: {reason}.");
}

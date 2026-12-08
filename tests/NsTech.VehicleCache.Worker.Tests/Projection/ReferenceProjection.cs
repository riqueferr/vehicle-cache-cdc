using System.Globalization;
using NsTech.VehicleCache.Worker.Projection;

namespace NsTech.VehicleCache.Worker.Tests.Projection;

/// <summary>
/// The ADR-0001 model computed over the whole event set, with no notion of arrival order:
/// state and delete are maxima, the position is the maximum among positions newer than the greatest delete.
/// It is the oracle of the property test, a different formulation from the incremental Lua scripts.
/// </summary>
public static class ReferenceProjection
{
    public static Dictionary<string, string> Expected(IReadOnlyCollection<CacheCommand> vehicleEvents)
    {
        var state = vehicleEvents.OfType<ApplyState>()
            .OrderBy(s => s.UpdatedAt).ThenBy(s => s.State, StringComparer.Ordinal)
            .LastOrDefault();
        long? deletedAt = vehicleEvents.OfType<ApplyDelete>().Select(d => (long?)d.DeletedAt).Max();
        var position = vehicleEvents.OfType<ApplyPosition>()
            .Where(p => deletedAt is null || p.RecordedAt > deletedAt)
            .OrderBy(p => p.RecordedAt).ThenBy(p => p.PositionId)
            .LastOrDefault();

        var hash = new Dictionary<string, string>();
        if (vehicleEvents.Count == 0)
            return hash;
        if (state is not null)
        {
            hash["state"] = state.State;
            hash["updated_at"] = Text(state.UpdatedAt);
        }
        if (deletedAt is not null)
            hash["deleted_at"] = Text(deletedAt.Value);
        hash["deleted"] = deletedAt is not null && (state is null || state.UpdatedAt <= deletedAt) ? "1" : "0";
        if (position is not null)
        {
            hash["lat"] = position.Lat;
            hash["lng"] = position.Lng;
            hash["recorded_at"] = Text(position.RecordedAt);
            hash["position_id"] = Text(position.PositionId);
        }
        return hash;
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
}

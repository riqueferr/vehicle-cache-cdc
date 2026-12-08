namespace NsTech.VehicleCache.Worker.Projection;

/// <summary>One CDC event translated into a cache write. Timestamps are microseconds since the Unix epoch.</summary>
public abstract record CacheCommand(string VehicleId);

public sealed record ApplyState(string VehicleId, string State, long UpdatedAt) : CacheCommand(VehicleId);

public sealed record ApplyDelete(string VehicleId, long DeletedAt) : CacheCommand(VehicleId);

/// <summary><paramref name="Lat"/> and <paramref name="Lng"/> are the raw JSON number tokens, never parsed (ADR-0002).</summary>
public sealed record ApplyPosition(string VehicleId, long PositionId, string Lat, string Lng, long RecordedAt)
    : CacheCommand(VehicleId);

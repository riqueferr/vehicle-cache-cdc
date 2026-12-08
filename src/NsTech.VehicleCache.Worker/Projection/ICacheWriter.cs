namespace NsTech.VehicleCache.Worker.Projection;

/// <summary>Valkey write boundary; the only test seam of the consume loop (AC-16, ADR-0003).</summary>
public interface ICacheWriter
{
    Task ApplyAsync(CacheCommand command, CancellationToken ct);
}

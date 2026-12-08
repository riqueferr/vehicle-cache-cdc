namespace NsTech.VehicleCache.Worker;

/// <summary>Bound from configuration (<c>Kafka__*</c>, <c>Valkey__*</c>). The worker has no PostgreSQL setting (AC-06).</summary>
public sealed record WorkerOptions
{
    public required KafkaOptions Kafka { get; init; }
    public required ValkeyOptions Valkey { get; init; }
}

public sealed record KafkaOptions
{
    public required string BootstrapServers { get; init; }
    public required string GroupId { get; init; }
    public required string VehiclesTopic { get; init; }
    public required string PositionsTopic { get; init; }
    public required int TopicMetadataRefreshIntervalMs { get; init; }
}

public sealed record ValkeyOptions
{
    public required string Endpoint { get; init; }
}

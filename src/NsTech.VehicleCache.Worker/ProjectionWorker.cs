using Confluent.Kafka;
using NsTech.VehicleCache.Worker.Cdc;
using NsTech.VehicleCache.Worker.Projection;

namespace NsTech.VehicleCache.Worker;

/// <summary>
/// One message at a time: parse, apply to Valkey, then store the offset (SPEC-0001, ADR-0003).
/// Any processing error stops the process without storing the offset; the restart reprocesses the event.
/// </summary>
public sealed class ProjectionWorker(
    WorkerOptions options,
    ICacheWriter writer,
    IHostApplicationLifetime lifetime,
    ILogger<ProjectionWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Run(() => ConsumeAsync(stoppingToken), stoppingToken); // Consume blocks; keep it off the host's start path

    private async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = options.Kafka.BootstrapServers,
            GroupId = options.Kafka.GroupId,
            TopicMetadataRefreshIntervalMs = options.Kafka.TopicMetadataRefreshIntervalMs,
            // Fixed, not configurable: changing any of them breaks an invariant (ADR-0003).
            EnableAutoOffsetStore = false,
            EnableAutoCommit = true,
            AutoOffsetReset = AutoOffsetReset.Earliest,
        };
        using var consumer = new ConsumerBuilder<Ignore, string?>(config)
            .SetErrorHandler((_, error) =>
            {
                if (!error.IsFatal)
                {
                    logger.LogWarning("Kafka client error {Code}: {Reason}", error.Code, error.Reason);
                    return;
                }
                logger.LogCritical("Fatal Kafka client error {Code}: {Reason}", error.Code, error.Reason);
                Fail();
            })
            .Build();
        consumer.Subscribe([options.Kafka.VehiclesTopic, options.Kafka.PositionsTopic]);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ConsumeResult<Ignore, string?> result;
                try
                {
                    result = consumer.Consume(stoppingToken);
                }
                catch (ConsumeException e) when (!e.Error.IsFatal)
                {
                    // e.g. UNKNOWN_TOPIC_OR_PART while the connector has not created the topics yet
                    logger.LogWarning("Consume error {Code}: {Reason}", e.Error.Code, e.Error.Reason);
                    continue;
                }

                try
                {
                    var command = CdcEventParser.Parse(result.Topic, result.Message.Value);
                    if (command is not null)
                        await writer.ApplyAsync(command, stoppingToken);
                    else if (result.Message.Value is not null) // not a tombstone: say that a change was left out
                        logger.LogWarning("Ignored {Topic} [{Partition}] @{Offset}: positions are insert-only",
                            result.Topic, result.Partition.Value, result.Offset.Value);
                    consumer.StoreOffset(result);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogCritical(e, "Failed to process {Topic} [{Partition}] @{Offset}; stopping without storing the offset",
                        result.Topic, result.Partition.Value, result.Offset.Value);
                    Fail();
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (ConsumeException e)
        {
            logger.LogCritical(e, "Fatal consume error {Code}: {Reason}", e.Error.Code, e.Error.Reason);
            Fail();
        }
        finally
        {
            consumer.Close(); // with auto-commit on, commits the stored offsets
        }
    }

    private void Fail()
    {
        Environment.ExitCode = 1;
        lifetime.StopApplication();
    }
}

using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NsTech.VehicleCache.Worker.Cdc;
using NsTech.VehicleCache.Worker.Projection;
using NsTech.VehicleCache.Worker.Tests.Projection;

namespace NsTech.VehicleCache.Worker.Tests.Worker;

/// <summary>TB-07 (AC-16): the real consume loop against real Kafka and Valkey, crashing at event N.</summary>
[Trait("Category", "Integration")]
public sealed class ProjectionWorkerTests(KafkaFixture kafka, ValkeyFixture valkey) : IClassFixture<KafkaFixture>
{
    private const int CrashAt = 4;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    [Theory]
    [InlineData(false)] // crash before delegating to the real writer
    [InlineData(true)]  // crash after the real writer applied the event
    public async Task Restart_after_a_crash_at_event_n_loses_no_event(bool afterDelegating)
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Guid.NewGuid().ToString("N")[..8];
        var options = Options(run);
        var events = Events(run, options.Kafka);
        var expected = events
            .Select(e => CdcEventParser.Parse(e.Topic, e.Value)!)
            .GroupBy(c => c.VehicleId)
            .ToDictionary(g => g.Key, g => ReferenceProjection.Expected(g.ToList()));

        // Worker 1 starts before the topics exist (non-fatal unknown topic), then crashes at event N.
        var crashing = new CrashingWriter(valkey.Writer, afterDelegating);
        var lifetime1 = new TestLifetime();
        var worker1 = new ProjectionWorker(options, crashing, lifetime1, NullLogger<ProjectionWorker>.Instance);
        await worker1.StartAsync(ct);
        await kafka.CreateTopicsAsync(options.Kafka.VehiclesTopic, options.Kafka.PositionsTopic);
        var topicsCreated = Stopwatch.GetTimestamp();
        await kafka.ProduceAsync(events);

        await lifetime1.StopRequested.WaitAsync(Patience, ct);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"first event applied {Stopwatch.GetElapsedTime(topicsCreated, crashing.FirstCall)} after the topics were created");
        await worker1.StopAsync(ct);

        Assert.Equal(CrashAt, crashing.Calls);
        Assert.Equal(1, Environment.ExitCode);
        Environment.ExitCode = 0;
        // Close() committed exactly the stored offsets: every event before N, never N itself.
        Assert.Equal(CrashAt - 1,
            kafka.CommittedTotal(options.Kafka.GroupId, options.Kafka.VehiclesTopic, options.Kafka.PositionsTopic));

        // Worker 2, same group, real writer: consumes to the end.
        var lifetime2 = new TestLifetime();
        var worker2 = new ProjectionWorker(options, valkey.Writer, lifetime2, NullLogger<ProjectionWorker>.Instance);
        await worker2.StartAsync(ct);
        var converged = await ConvergedAsync(expected, ct);
        await worker2.StopAsync(ct);

        Assert.False(lifetime2.StopRequested.IsCompleted, "worker 2 stopped on its own");
        Assert.Equal(0, Environment.ExitCode);
        foreach (var (vehicleId, hash) in expected)
            Assert.Equal(hash, converged[vehicleId]);
    }

    [Fact] // ADR-0004, ADR-0002: ignored records are not errors; the loop goes past them and stores their offsets
    public async Task Position_delete_and_tombstone_do_not_stop_the_loop()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Guid.NewGuid().ToString("N")[..8];
        var options = Options(run);
        var id = $"v-{run}";
        string Insert(int n) =>
            $$"""{"before":null,"after":{"position_id":{{n}},"vehicle_id":"{{id}}","lat":-23.{{n}},"lng":-46.6,"recorded_at":"2026-12-07T10:0{{n}}:00Z"},"op":"c"}""";
        var events = new List<(string Topic, string Value)>
        {
            (options.Kafka.PositionsTopic, Insert(1)),
            (options.Kafka.PositionsTopic, """{"before":{"position_id":1},"after":null,"op":"d"}"""),
            (options.Kafka.PositionsTopic, null!), // tombstone
            (options.Kafka.PositionsTopic, Insert(2)),
        };
        var expected = new Dictionary<string, Dictionary<string, string>>
        {
            [id] = ValkeyFixture.Hash(("deleted", 0), ("lat", "-23.2"), ("lng", "-46.6"),
                ("recorded_at", ValkeyFixture.At(10, 2)), ("position_id", 2)),
        };
        await kafka.CreateTopicsAsync(options.Kafka.VehiclesTopic, options.Kafka.PositionsTopic);
        await kafka.ProduceAsync(events);

        var lifetime = new TestLifetime();
        var worker = new ProjectionWorker(options, valkey.Writer, lifetime, NullLogger<ProjectionWorker>.Instance);
        await worker.StartAsync(ct);
        await Task.WhenAny(ConvergedAsync(expected, ct), lifetime.StopRequested);
        var stoppedOnItsOwn = lifetime.StopRequested.IsCompleted;
        await worker.StopAsync(ct);

        Assert.False(stoppedOnItsOwn, "the worker stopped on an ignored record");
        Assert.Equal(expected[id], await valkey.HashAsync(id));
        Assert.Equal(events.Count,
            kafka.CommittedTotal(options.Kafka.GroupId, options.Kafka.VehiclesTopic, options.Kafka.PositionsTopic));
    }

    private WorkerOptions Options(string run) => new()
    {
        Kafka = new KafkaOptions
        {
            BootstrapServers = kafka.BootstrapServers,
            GroupId = $"vehicle-cache-{run}",
            VehiclesTopic = $"{run}.public.vehicles",
            PositionsTopic = $"{run}.public.positions",
            TopicMetadataRefreshIntervalMs = 5000,
        },
        Valkey = new ValkeyOptions { Endpoint = "unused: the test injects the writer" },
    };

    /// <summary>Ten events, each the only one that sets what it sets: losing any of them changes the view.</summary>
    private static List<(string Topic, string Value)> Events(string run, KafkaOptions kafka)
    {
        var events = new List<(string, string)>();
        for (var i = 1; i <= 5; i++)
        {
            var id = $"v-{run}-{i}";
            events.Add((kafka.VehiclesTopic,
                $$"""{"before":null,"after":{"vehicle_id":"{{id}}","state":"ACTIVE","updated_at":"2026-12-07T10:0{{i}}:00Z"},"op":"c"}"""));
            events.Add((kafka.PositionsTopic,
                $$"""{"before":null,"after":{"position_id":{{i}},"vehicle_id":"{{id}}","lat":-23.5,"lng":-46.6,"recorded_at":"2026-12-07T10:0{{i}}:30Z"},"op":"c"}"""));
        }
        return events;
    }

    private async Task<Dictionary<string, Dictionary<string, string>>> ConvergedAsync(
        Dictionary<string, Dictionary<string, string>> expected, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            var actual = new Dictionary<string, Dictionary<string, string>>();
            foreach (var vehicleId in expected.Keys)
                actual[vehicleId] = await valkey.HashAsync(vehicleId);
            var done = expected.All(e => e.Value.Count == actual[e.Key].Count
                && e.Value.All(kv => actual[e.Key].GetValueOrDefault(kv.Key) == kv.Value));
            if (done || deadline.Elapsed > Patience)
                return actual;
            await Task.Delay(200, ct);
        }
    }

    private sealed class CrashingWriter(ICacheWriter inner, bool afterDelegating) : ICacheWriter
    {
        public int Calls { get; private set; }
        public long FirstCall { get; private set; }

        public async Task ApplyAsync(CacheCommand command, CancellationToken ct)
        {
            Calls++;
            if (Calls == 1)
                FirstCall = Stopwatch.GetTimestamp();
            if (Calls > CrashAt)
                throw new InvalidOperationException("The worker kept consuming after the crash.");
            if (Calls == CrashAt && !afterDelegating)
                throw new InvalidOperationException("Simulated crash before delegating.");
            await inner.ApplyAsync(command, ct);
            if (Calls == CrashAt)
                throw new InvalidOperationException("Simulated crash after delegating.");
        }
    }

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StopRequested => _stop.Task;
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stop.TrySetResult();
    }
}

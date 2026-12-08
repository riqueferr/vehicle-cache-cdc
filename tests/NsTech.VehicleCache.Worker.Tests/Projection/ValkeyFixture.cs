using System.Globalization;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using NsTech.VehicleCache.Worker.Projection;
using StackExchange.Redis;

[assembly: AssemblyFixture(typeof(NsTech.VehicleCache.Worker.Tests.Projection.ValkeyFixture))]

namespace NsTech.VehicleCache.Worker.Tests.Projection;

/// <summary>One real Valkey for the whole test assembly; every test uses its own vehicle ids.</summary>
public sealed class ValkeyFixture : IAsyncLifetime
{
    private readonly IContainer _container = new ContainerBuilder("valkey/valkey:8.1.12")
        .WithPortBinding(6379, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Ready to accept connections"))
        .Build();

    private ConnectionMultiplexer? _redis;
    private ValkeyCacheWriter? _writer;

    public IDatabase Db => _redis!.GetDatabase();

    public ValkeyCacheWriter Writer => _writer!;

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync(TestContext.Current.CancellationToken);
        _redis = await ConnectionMultiplexer.ConnectAsync(
            $"{_container.Hostname}:{_container.GetMappedPublicPort(6379)}");
        _writer = new ValkeyCacheWriter(_redis.GetDatabase());
    }

    public async ValueTask DisposeAsync()
    {
        if (_redis is not null)
            await _redis.DisposeAsync();
        await _container.DisposeAsync();
    }

    public async Task ApplyAsync(params CacheCommand[] commands)
    {
        foreach (var command in commands)
            await _writer!.ApplyAsync(command, TestContext.Current.CancellationToken);
    }

    public async Task<Dictionary<string, string>> HashAsync(string vehicleId) =>
        (await Db.HashGetAllAsync("vehicle:" + vehicleId))
            .ToDictionary(e => e.Name.ToString(), e => e.Value.ToString());

    public static string NewVehicleId() => "v-" + Guid.NewGuid().ToString("N");

    /// <summary>Microseconds since the Unix epoch for hh:mm on 2026-12-07 UTC.</summary>
    public static long At(int hour, int minute) =>
        1796637600000000L + ((hour - 10) * 60L + minute) * 60_000_000L;

    public static Dictionary<string, string> Hash(params (string Field, object Value)[] fields) =>
        fields.ToDictionary(f => f.Field, f => Convert.ToString(f.Value, CultureInfo.InvariantCulture)!);
}

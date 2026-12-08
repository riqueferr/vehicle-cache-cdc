using NsTech.VehicleCache.Worker;
using NsTech.VehicleCache.Worker.Projection;
using StackExchange.Redis;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders().AddJsonConsole(); // SPEC-0001

var options = builder.Configuration.Get<WorkerOptions>();
if (string.IsNullOrWhiteSpace(options?.Kafka?.BootstrapServers) || string.IsNullOrWhiteSpace(options.Valkey?.Endpoint))
    throw new InvalidOperationException("Kafka__BootstrapServers and Valkey__Endpoint are required.");

builder.Services.AddSingleton(options);
// A Valkey that is unreachable at start fails the process; Kubernetes restarts it (ADR-0003).
builder.Services.AddSingleton<ICacheWriter>(_ =>
    new ValkeyCacheWriter(ConnectionMultiplexer.Connect(options.Valkey.Endpoint).GetDatabase()));
builder.Services.AddHostedService<ProjectionWorker>();

builder.Build().Run();

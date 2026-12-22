using Lab.Common;
using Lab.Relay;
using Npgsql;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("relay", traceDb: false);
builder.Services.ConfigureOpenTelemetryTracerProvider(t => t.AddSource(OutboxRelay.SourceName));
builder.Services.AddSingleton<Faults>();
// Config key `Db` (a full connection string) wins; otherwise the lab's own: host postgres, role api (the relay works on
// the api's outbox, and creates no tables), DB_PASSWORD.
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
    builder.Configuration["Db"] ?? new NpgsqlConnectionStringBuilder
    {
        Host = "postgres",
        Database = "lab",
        Username = "api",
        Password = Environment.GetEnvironmentVariable("DB_PASSWORD"),
    }.ConnectionString));
builder.Services.AddSingleton<OutboxRelay>();
builder.Services.AddHostedService<RelayWorker>();

var app = builder.Build();
app.MapGet("/health", () => "ok");
app.MapFaults();
app.Run();

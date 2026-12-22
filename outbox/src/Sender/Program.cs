using Lab.Common;
using Lab.Sender;
using Microsoft.AspNetCore.Mvc;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);
builder.AddLab("sender");
builder.Services.ConfigureOpenTelemetryTracerProvider(t => t.AddSource(BankAdapter.SourceName));
builder.Services.AddSingleton<Faults>();
builder.Services.AddSingleton(_ => Inbox.FromConfig(builder.Configuration));
// The bank: Bank:Url (default http://bank:8080). The adapter applies Sender:BankTimeoutMs itself.
builder.Services.AddHttpClient("bank", c =>
{
    c.BaseAddress = new Uri(builder.Configuration["Bank:Url"] ?? "http://bank:8080");
    c.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddSingleton(sp => new BankAdapter(
    sp.GetRequiredService<Inbox>(),
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("bank"),
    sp.GetRequiredService<Faults>(),
    sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<ILogger<BankAdapter>>()));
builder.Services.AddHostedService<SenderWorker>();

var app = builder.Build();
app.MapGet("/health", () => "ok");
app.MapFaults();
await app.Services.GetRequiredService<Inbox>().CreateTables();

app.MapGet("/lab/deliveries", async ([FromQuery] Guid payment, Inbox inbox) => Results.Ok(await inbox.Deliveries(payment)));
app.MapPost("/lab/reset", async (Inbox inbox, Faults faults) =>
{
    await inbox.Reset();
    faults.Clear();
    return Results.Ok();
});

app.Run();

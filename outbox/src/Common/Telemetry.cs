using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Lab.Common;

public static class Telemetry
{
    /// Traces to Jaeger (traceDb false leaves out the Npgsql source, for a poller that would flood it), and one JSON log line per event carrying the trace and span ids, so the page can show the
    /// lines that belong to a step.
    public static WebApplicationBuilder AddLab(this WebApplicationBuilder builder, string service, bool traceDb = true)
    {
        var otlp = builder.Configuration["Otlp:Endpoint"] ?? "http://jaeger:4317";

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(service))
            .WithTracing(t =>
            {
                t.AddAspNetCoreInstrumentation(o => o.Filter = ctx =>
                        ctx.Request.Path != "/health" && ctx.Request.Path != "/ready" && ctx.Request.Path != "/last-step")
                    .AddHttpClientInstrumentation();
                if (traceDb) t.AddSource("Npgsql"); // Npgsql traces its own commands; this only listens.
                t.AddOtlpExporter(o =>
                {
                    o.Endpoint = new Uri(otlp);
                    o.Protocol = OtlpExportProtocol.Grpc;
                    o.BatchExportProcessorOptions.ScheduledDelayMilliseconds = 500;
                });
            });

        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole(o =>
        {
            o.IncludeScopes = true;
            o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
            o.UseUtcTimestamp = true;
        });
        // HttpClient's own lines ("Sending HTTP request ...") are noise next to the services' decisions and reasons.
        builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Extensions.Http", LogLevel.Warning);
        builder.Logging.Configure(o =>
            o.ActivityTrackingOptions = ActivityTrackingOptions.TraceId | ActivityTrackingOptions.SpanId);
        return builder;
    }
}

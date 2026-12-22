using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Lab.Common;

/// The faults a step switches on in a service: flags, counters ("fail the next 2") and values ("delay 3000 ms").
/// A fault is a setting the service reads; the service then really fails (a dead address, a sleep), never a pretend error.
public sealed class Faults
{
    readonly ConcurrentDictionary<string, JsonNode?> _set = new();
    readonly object _gate = new();

    public void Set(JsonObject f)
    {
        lock (_gate)
            foreach (var (name, value) in f)
                _set[name] = value?.DeepClone();
    }

    public void Clear()
    {
        lock (_gate) _set.Clear();
    }

    /// True when the fault is set to true or to a number above 0.
    public bool On(string name)
    {
        lock (_gate)
        {
            if (!_set.TryGetValue(name, out var v) || v is null) return false;
            if (v is JsonValue jv)
            {
                if (jv.TryGetValue<bool>(out var b)) return b;
                if (jv.TryGetValue<int>(out var n)) return n > 0;
                if (jv.TryGetValue<string>(out var s)) return s.Length > 0;
            }
            return false;
        }
    }

    /// True, and one fewer left, when the counter is above 0.
    public bool TakeOne(string name)
    {
        lock (_gate)
        {
            if (!_set.TryGetValue(name, out var v) || v is not JsonValue jv || !jv.TryGetValue<int>(out var n) || n <= 0)
                return false;
            _set[name] = JsonValue.Create(n - 1);
            return true;
        }
    }

    public int? Number(string name)
    {
        lock (_gate)
            return _set.TryGetValue(name, out var v) && v is JsonValue jv && jv.TryGetValue<int>(out var n) ? n : null;
    }

    public string? Text(string name)
    {
        lock (_gate)
            return _set.TryGetValue(name, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;
    }
}

public static class FaultRoutes
{
    /// `POST /lab/faults` sets the faults in the body; `DELETE /lab/faults` clears them. Lab network only: no host port
    /// reaches the services.
    public static WebApplication MapFaults(this WebApplication app)
    {
        app.MapPost("/lab/faults", (JsonObject body, Faults faults, ILoggerFactory lf) =>
        {
            faults.Set(body);
            lf.CreateLogger("Faults").LogInformation("Fault set {Faults}", body.ToJsonString());
            return Results.Ok();
        });
        app.MapDelete("/lab/faults", (Faults faults, ILoggerFactory lf) =>
        {
            faults.Clear();
            lf.CreateLogger("Faults").LogInformation("Faults cleared");
            return Results.Ok();
        });
        return app;
    }
}

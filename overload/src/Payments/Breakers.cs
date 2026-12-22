using Polly.CircuitBreaker;

namespace Lab.Payments;

/// The state of the `breaker` and `standard` pipelines' circuit breakers, one each. Held here, not in the pipeline,
/// so the lab can read and close them.
public sealed class Breakers
{
    public static readonly string[] Names = ["breaker", "standard"];

    readonly Dictionary<string, (CircuitBreakerStateProvider State, CircuitBreakerManualControl Control)> _all =
        Names.ToDictionary(n => n, _ => (new CircuitBreakerStateProvider(), new CircuitBreakerManualControl()));

    public CircuitBreakerStateProvider StateProvider(string pipeline) => _all[pipeline].State;
    public CircuitBreakerManualControl ManualControl(string pipeline) => _all[pipeline].Control;

    /// `closed`, `open`, `half-open` or `isolated` (held open by hand). Closed until the pipeline's first call.
    public string State(string pipeline) => _all[pipeline].State.CircuitState switch
    {
        CircuitState.Closed => "closed",
        CircuitState.Open => "open",
        CircuitState.HalfOpen => "half-open",
        CircuitState.Isolated => "isolated",
        var other => other.ToString(),
    };

    public async Task CloseAll()
    {
        foreach (var (_, control) in _all.Values)
            await control.CloseAsync();
    }
}

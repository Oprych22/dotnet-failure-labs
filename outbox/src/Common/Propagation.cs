using System.Diagnostics;

namespace Lab.Common;

/// The trace crosses the queue as a W3C `traceparent` message attribute: the writer saves the current one, the next
/// service makes it the parent of its own span.
public static class Propagation
{
    public static string? Current() => Activity.Current?.Id;

    public static ActivityContext Parent(string? traceparent) =>
        ActivityContext.TryParse(traceparent, null, out var ctx) ? ctx : default;
}

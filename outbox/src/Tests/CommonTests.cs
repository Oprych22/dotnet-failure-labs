using System.Diagnostics;
using System.Text.Json.Nodes;
using Lab.Common;

namespace Lab.Tests;

public class CommonTests
{
    [Fact]
    public void Faults_TakeOne_counts_down()
    {
        var f = new Faults();
        f.Set(new JsonObject { ["publishFails"] = 2, ["slow"] = true, ["delayMs"] = 3000, ["mode"] = "x" });
        Assert.True(f.TakeOne("publishFails"));
        Assert.True(f.TakeOne("publishFails"));
        Assert.False(f.TakeOne("publishFails"));
        Assert.False(f.On("publishFails"));
        Assert.True(f.On("slow"));
        Assert.Equal(3000, f.Number("delayMs"));
        Assert.Equal("x", f.Text("mode"));
        f.Clear();
        Assert.False(f.On("slow"));
        Assert.Null(f.Number("delayMs"));
    }

    [Fact]
    public void Propagation_parent_of_current_is_the_same_trace()
    {
        using var source = new ActivitySource("test");
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        using var a = source.StartActivity("one")!;
        var tp = Propagation.Current();
        Assert.NotNull(tp);
        Assert.Equal(a.TraceId, Propagation.Parent(tp).TraceId);
        Assert.Equal(default, Propagation.Parent(null));
        Assert.Equal(default, Propagation.Parent("nonsense"));
    }
}

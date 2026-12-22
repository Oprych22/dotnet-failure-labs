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
}

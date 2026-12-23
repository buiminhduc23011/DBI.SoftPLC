using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Services;

namespace DBI.Controller.Tests;

public sealed class LiveCodeOverlayServiceTests
{
    [Fact]
    public void Analyze_MatchesContainerParameters_AndSkipsText()
    {
        var overlay = new LiveCodeOverlayService();
        var refs = overlay.Analyze("""
            void Step(IOContainer signals) {
                if (signals . StartButton) signals.Output = true;
                var text = "IO.Hidden"; // signals.Other
            }
            """);
        Assert.Equal(["StartButton", "Output"], refs.Select(r => r.TagName));
    }

    [Fact]
    public void AnalyzeNeverBorrowsContainerFromUnrelatedMethod()
    {
        var refs = new LiveCodeOverlayService().Analyze("""
            class Block {
                void Scan(global::DBI.Controller.SDK.IO.IOContainer @in) { @in.Motor = IO.Power; }
                void Compute(Settings @in, Settings IO) { @in.Other = IO.Other; }
                void Calculate(IOContainer? signals) { signals.Part = data.signals.Hidden; }
            }
            """);
        Assert.Equal(["Motor", "Power", "Part"], refs.Select(r => r.TagName));
    }

    [Fact]
    public void Analyze_MapsIoMembersToSourceLines()
    {
        var overlay = new LiveCodeOverlayService();
        var refs = overlay.Analyze("if (IO.StartButton)\n    IO.ConveyorRun = true;\n// IO.NotCode");
        Assert.Equal(2, refs.Count);
        Assert.DoesNotContain(refs, r => r.TagName == "NotCode");
        Assert.Equal((1, "StartButton"), (refs[0].Line, refs[0].TagName));
        Assert.Equal((2, "ConveyorRun"), (refs[1].Line, refs[1].TagName));
    }

    [Fact]
    public void Apply_StoresLatestValueForOverlayLookup()
    {
        var overlay = new LiveCodeOverlayService();
        overlay.Apply(new TagValueUpdate("StartButton", "true", 1));
        Assert.True(overlay.TryGetValue("StartButton", out var value));
        Assert.Equal("true", value.ValueJson);
    }

    [Fact]
    public void BuildVisibleMarkers_OnlyReturnsVisibleKnownValues()
    {
        var overlay = new LiveCodeOverlayService();
        var refs = overlay.Analyze("if (IO.StartButton)\nIO.Missing = false;\nIO.StartButton = false;");
        overlay.Apply(new TagValueUpdate("StartButton", "true", 1));

        var markers = overlay.BuildVisibleMarkers(refs, 3, 3);

        var marker = Assert.Single(markers);
        Assert.Equal(3, marker.Line);
        Assert.Equal("TRUE", marker.DisplayValue);
    }
}

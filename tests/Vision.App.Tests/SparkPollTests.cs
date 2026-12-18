using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Ported from SettingsResponsivenessTests.swift (testAnUnchangedStatusPollDoesNotRedrawTheBox): a Spark Swapper poll
/// that brings the same answer tells nothing watching the box, and the controller says IsSwitching only when it flips.</summary>
public sealed class SparkPollTests : RunControlHarness
{
    /// <summary>A fresh copy of the same answer each time: new lists, new dictionary.</summary>
    private static SwapperStatus Status(bool busy = false, string stepState = "running") => new(
        Active: "flash", Loading: null, Busy: busy,
        Models: new Dictionary<string, SwapperModel>
        {
            ["flash"] = new("flash", "Flash", null, "vllm", 262_144, null, "flash", null, Running: true, Healthy: true, Order: 1),
        },
        Job: new SwapperJob("j1", "flash", null, "done", null, null, 1_727_550_000, 1_727_550_100,
            [new SwapperStep("start", "Starting flash", stepState)]),
        OpenclawPrimary: null, Version: "2.2.0", Platform: SwapperPlatforms.DgxSpark, Hostname: "spark");

    [Fact]
    public void AnUnchangedStatusPollDoesNotRedrawTheBox() => Run(host =>
    {
        var spark = new SparkController(host.Config, host);
        var box = new SwapperBox(host.Config, new SwapperConnection { Name = "Spark", Url = "https://box.test:8999", Platform = SwapperPlatforms.DgxSpark })
        {
            Demo = true,
        };
        spark.AttachForTesting(box);
        spark.Apply(box, Status());
        Assert.True(box.Online);

        var told = new List<string?>();
        box.PropertyChanged += (_, e) => told.Add(e.PropertyName);
        spark.PropertyChanged += (_, e) => told.Add("controller." + e.PropertyName);
        spark.Apply(box, Status());
        Assert.Empty(told); // nothing changed on the box, so nothing watching it is redrawn

        spark.Apply(box, Status(busy: true));
        Assert.Contains(nameof(SwapperBox.Status), told);
        Assert.Contains("controller." + nameof(SparkController.IsSwitching), told); // it flipped

        told.Clear();
        spark.Apply(box, Status(busy: true, stepState: "done"));
        Assert.Contains(nameof(SwapperBox.Status), told);
        Assert.DoesNotContain("controller." + nameof(SparkController.IsSwitching), told); // still switching: not said again
        return Task.CompletedTask;
    });
}

namespace Vision.Core.Tests;

/// <summary>Settings › General › Planning (Vision for macOS TurnStyle): the stored values, the words, and when the plan card
/// shows.</summary>
public sealed class TurnStyleTests
{
    [Fact]
    public void StoredValuesAreTheMacsAndAnUnknownOneIsNone()
    {
        Assert.Equal(["automatic", "alwaysPlan", "conversational"], TurnStyles.All.Select(s => s.Raw()));
        foreach (var style in TurnStyles.All) Assert.Equal(style, TurnStyles.FromRaw(style.Raw()));
        Assert.Null(TurnStyles.FromRaw("planned"));
        Assert.Null(TurnStyles.FromRaw(null));
        Assert.Equal(TurnStyle.Automatic, TurnStyles.Default);
    }

    [Fact]
    public void EachStyleSaysWhatItDoes()
    {
        Assert.Equal(["Automatic", "Always plan", "Just talk"], TurnStyles.All.Select(s => s.Label()));
        Assert.Equal("Every turn shows Planning → Execution → Validation → Results.", TurnStyle.AlwaysPlan.Detail());
        Assert.StartsWith("Questions and small tasks are simply answered.", TurnStyle.Automatic.Detail());
        Assert.EndsWith("A /goal or a queue task still gets one.", TurnStyle.Conversational.Detail());
    }

    [Fact]
    public void TheCardShowsForPlannedWorkAndJustTalkKeepsItForGoalsAndTasks()
    {
        Assert.True(TurnStyle.AlwaysPlan.PlannedFromTheStart());
        Assert.False(TurnStyle.Automatic.PlannedFromTheStart());
        Assert.True(TurnStyle.Automatic.ShowsPlannedWork(longRunning: false));
        Assert.False(TurnStyle.Conversational.ShowsPlannedWork(longRunning: false));
        Assert.True(TurnStyle.Conversational.ShowsPlannedWork(longRunning: true));
    }
}

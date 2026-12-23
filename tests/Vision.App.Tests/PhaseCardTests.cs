using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Vision.App.Model;
using Vision.App.Views.Chat;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>The phase card says when the reader opens or shuts something in it, so the transcript, which can't tell from the press,
/// keeps what they opened in view (ChatView.Follow.cs).</summary>
public sealed class PhaseCardTests
{
    /// <summary>The card's own button reading <paramref name="text"/>, clicked (a click, Enter and a screen reader all raise it).</summary>
    private static void Click(DependencyObject card, string text)
    {
        var button = Buttons(card).Single(b => b.Content is TextBlock label && label.Text == text);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    private static IEnumerable<Button> Buttons(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is Button button) yield return button;
            foreach (var deeper in Buttons(child)) yield return deeper;
        }
    }

    [Fact]
    public void OpeningTheDraftOrTheStepsSaysSoBeforeTheCardIsDrawnAgain() => UiThread.Run(() =>
    {
        var state = new TurnPhaseState
        {
            Phase = TurnPhase.Planning,
            Draft = "1. Read Stock.cs\n2. Add a test",
            StartedAt = DateTimeOffset.Now,
            Steps = [new PhaseStep(DateTimeOffset.Now, "Read Stock.cs")],
        };
        var chat = new SessionVM("c", "Chat", null) { TurnPhase = state };
        var card = new PhaseCardView { DataContext = new PhaseFooter { Session = chat } };
        var said = new List<(bool Open, bool Drawn)>();
        // (Drawn again, the line reads "Show less" or "Hide what it's doing".)
        card.AddHandler(PhaseCardView.ToggledEvent, new RoutedEventHandler((_, e) => said.Add((((PhaseCardView)e.OriginalSource).IsOpen,
            Buttons(card).Any(b => b.Content is TextBlock { Text: "Show less" or "Hide what it's doing" })))));

        Click(card, "Show the draft");
        Assert.Equal([(true, false)], said);
        Click(card, "Show less");
        Assert.Equal((false, true), said[^1]);

        // While it works, the line opens the steps: a draft left open while it planned doesn't count.
        Click(card, "Show the draft");
        state.Phase = TurnPhase.Execution;
        card.Redraw();
        Click(card, "What it's doing");
        Assert.Equal((true, false), said[^1]);
        Click(card, "Hide what it's doing");
        Assert.Equal((false, true), said[^1]);
        Assert.Equal(5, said.Count);
        return Task.CompletedTask;
    });
}

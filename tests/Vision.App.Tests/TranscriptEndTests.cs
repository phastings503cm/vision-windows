using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Vision.App.Views.Chat;
using Vision.Core;
using Host = Vision.App.Tests.TranscriptFollowDriverTests.Host;
using Row = Vision.App.Tests.TranscriptFollowDriverTests.Row;

namespace Vision.App.Tests;

/// <summary>A transcript is never a blank pane (Vision for macOS 0.23.2 and 0.25, TranscriptFollowTests): content shrinking under a
/// reader never shows past the end, a chat whose rows arrive after the switch opens at its last row, and a transcript pinned to an
/// end that isn't laid out has its rows built afresh — a few times at most.</summary>
public sealed class TranscriptEndTests
{
    /// <summary>A row the test can make disappear from the panel (its container collapses), the way the end of a transcript the
    /// panel never laid out is missing.</summary>
    internal sealed class Line(int n, double height) : INotifyPropertyChanged
    {
        private bool _shown = true;
        public int N { get; } = n;
        public double Height { get; } = height;
        public bool Shown
        {
            get => _shown;
            set
            {
                _shown = value;
                Changed();
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>Rows replaced in one change, as a chat's timeline read from disk lands.</summary>
    private sealed class BulkRows(IEnumerable<Row> rows) : ObservableCollection<Row>(rows)
    {
        public void ReplaceAll(IEnumerable<Row> rows)
        {
            Items.Clear();
            foreach (var row in rows) Items.Add(row);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    /// <summary>What ChatView does when the rows are replaced wholesale (PinWhileSettling): pinned once they are laid out, and once
    /// more after, with the panel's own moves meanwhile not taken for the reader scrolling.</summary>
    private static void PinWhileSettling(Host host)
    {
        var driver = host.Driver;
        var dispatcher = host.Items.Dispatcher;
        driver.BeginSettling();
        dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            driver.Pin();
            dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                driver.Pin();
                dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, driver.EndSettling);
            });
        });
    }

    /// <summary>What ChatView's RebuildTranscript does: the rows built afresh, then pinned once they are laid out.</summary>
    private static void BuildAfresh(Host host)
    {
        var source = host.Items.ItemsSource;
        host.Items.ItemsSource = null;
        host.Items.ItemsSource = source;
        PinWhileSettling(host);
    }

    /// <summary>How far the bottom of the visible area is below the bottom of the last row (blank space under it when positive).</summary>
    private static double GapUnderTheLastRow(Host host)
    {
        var count = host.Items.Items.Count;
        var last = Assert.IsAssignableFrom<FrameworkElement>(host.Items.ItemContainerGenerator.ContainerFromIndex(count - 1));
        var bottom = last.TranslatePoint(new Point(0, last.ActualHeight), host.Scroller).Y;
        return host.Scroller.ViewportHeight - bottom;
    }

    private static Task Spin(int milliseconds = 300) => Task.Delay(milliseconds);

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(15);
        }
    }

    /// <summary>The transcript as Host.Of builds it, over <see cref="Line"/>s whose containers collapse when they aren't shown.</summary>
    private static Host LinesHost(ObservableCollection<Line> lines)
    {
        var host = Host.Of(lines);
        var style = new Style(typeof(ContentPresenter));
        style.Setters.Add(new Setter(UIElement.VisibilityProperty, new Binding(nameof(Line.Shown)) { Converter = new BooleanToVisibilityConverter() }));
        host.Items.ItemContainerStyle = style;
        host.Window.UpdateLayout();
        host.Driver.Pin();
        return host;
    }

    // MARK: The end really being there (0.25)

    /// <summary>Pinned to an end that isn't laid out, the chat was an empty pane: the rows are built afresh, followed at their end
    /// like the ones before, and left alone once the end is there (or when it won't come).</summary>
    [Fact]
    public void ATranscriptWhoseEndIsNotThereIsBuiltAfresh() => UiThread.Run(async () =>
    {
        var lines = new ObservableCollection<Line>(Enumerable.Range(0, 100).Select(i => new Line(i, 20)));
        var end = new Line(-1, 1);
        lines.Add(end);
        var host = LinesHost(lines);
        var rebuilds = 0;
        var comesBack = true;
        host.Driver.Rebuild = () =>
        {
            rebuilds++;
            end.Shown = comesBack;
            BuildAfresh(host);
        };
        try
        {
            host.Driver.Pin();
            await Spin(600);
            Assert.True(host.Driver.EndInView, "laid out, at the bottom of the window");
            host.Driver.ContentChanged();
            await Spin(600);
            Assert.Equal(0, rebuilds); // an end that is there is left alone

            // The end goes missing under a transcript pinned to it (and the content says it changed, as a chat's rows do).
            end.Shown = false;
            host.Driver.ContentChanged();
            await WaitUntil("built afresh", () => rebuilds >= 1);
            await Spin(600);
            Assert.Equal(1, rebuilds); // once
            Assert.True(host.Driver.EndInView);
            Assert.True(Math.Abs(host.Distance) < 1, $"at the end ({host.Distance:F1} px from it)");
            Assert.True(host.Driver.Following);

            // One that never comes: a few times, not one after another for good.
            comesBack = false;
            end.Shown = false;
            host.Driver.ContentChanged();
            await WaitUntil("the last rebuild", () => rebuilds >= 1 + TranscriptScrollDriver.MaxRebuilds);
            await Spin(800);
            Assert.Equal(1 + TranscriptScrollDriver.MaxRebuilds, rebuilds);
            host.Driver.ContentChanged();
            await Spin(800);
            Assert.Equal(1 + TranscriptScrollDriver.MaxRebuilds, rebuilds);
            Assert.True(Math.Abs(host.Distance) < 1, $"and still at the end ({host.Distance:F1} px from it)");

            // Asked for again (the jump pill, a send, another chat): looked for afresh, and it comes this time.
            comesBack = true;
            host.Driver.Send(new TranscriptFollow.Event.JumpRequested(), animated: false);
            await WaitUntil("built afresh again", () => rebuilds >= 2 + TranscriptScrollDriver.MaxRebuilds);
            await Spin(600);
            Assert.True(host.Driver.EndInView);
            Assert.Equal(2 + TranscriptScrollDriver.MaxRebuilds, rebuilds);
        }
        finally
        {
            host.Window.Close();
        }
    });

    /// <summary>A reader scrolled away isn't pinned, so nothing is looked for or built afresh under them.</summary>
    [Fact]
    public void NothingIsBuiltAfreshUnderSomeoneReadingFurtherUp() => UiThread.Run(async () =>
    {
        var lines = new ObservableCollection<Line>(Enumerable.Range(0, 100).Select(i => new Line(i, 20)));
        var end = new Line(-1, 1);
        lines.Add(end);
        var host = LinesHost(lines);
        var rebuilds = 0;
        host.Driver.Rebuild = () =>
        {
            rebuilds++;
            BuildAfresh(host);
        };
        try
        {
            await Spin(400);
            host.Wheel(host.Scroller.ScrollToTop);
            await Spin((int)TranscriptScrollDriver.WheelQuiet.TotalMilliseconds + 300);
            Assert.False(host.Driver.Following);
            end.Shown = false;
            host.Driver.ContentChanged();
            await Spin(1_000);
            Assert.Equal(0, rebuilds);
            Assert.True(host.Scroller.VerticalOffset < 1, "the reader stays at the top");
        }
        finally
        {
            host.Window.Close();
        }
    });

    // MARK: Never past the end (0.23.2)

    /// <summary>Content that shrinks under someone a little way up from the end (a reply re-laid out shorter, a card folding, rows let
    /// go) never leaves the view past the end of the chat with blank space under its last line.</summary>
    [Fact]
    public void ShrinkingUnderAReaderNearTheEndNeverShowsPastTheEnd() => UiThread.Run(async () =>
    {
        var rows = TranscriptFollowDriverTests.Rows(300);
        var host = Host.Of(rows);
        try
        {
            await Spin();
            Assert.True(Math.Abs(host.Distance) < 1);
            // Up 200 px from the end, by the reader: following stops.
            host.Wheel(() => host.Scroller.ScrollToVerticalOffset(host.Scroller.VerticalOffset - 200));
            await Spin((int)TranscriptScrollDriver.WheelQuiet.TotalMilliseconds + 300);
            Assert.False(host.Driver.Following);
            Assert.Equal(200, host.Distance, 1);

            // 40 rows (800 px) go from the end: more than the 200 the reader was above it.
            for (var i = 0; i < 40; i++) rows.RemoveAt(rows.Count - 1);
            await Spin();
            Assert.True(host.Distance > -1, $"never past the end of the content ({host.Distance:F1} px from it)");
            Assert.True(GapUnderTheLastRow(host) <= 1, $"no blank space under the last row ({GapUnderTheLastRow(host):F1} px)");
        }
        finally
        {
            host.Window.Close();
        }
    });

    /// <summary>Another chat shown, its rows read from disk a moment later in one change (uneven, so the panel's guesses miss): it
    /// opens at its last row, not somewhere past it or above it.</summary>
    [Fact]
    public void AChatWhoseRowsArriveAfterTheSwitchOpensAtItsLastRow() => UiThread.Run(async () =>
    {
        var rows = new BulkRows(TranscriptFollowDriverTests.Rows(40, uneven: true));
        var host = Host.Of(rows);
        host.Driver.Rebuild = () => BuildAfresh(host);
        try
        {
            await Spin();
            // The switch: the old rows go and the chat is shown afresh (ChatView.ChatShown); the new chat's arrive on a later turn.
            rows.ReplaceAll([]);
            host.Driver.Send(new TranscriptFollow.Event.ChatSwitched(), animated: false);
            PinWhileSettling(host);
            await Spin(50);
            rows.ReplaceAll(Enumerable.Range(0, 600).Select(i => new Row(i, TranscriptFollowDriverTests.Uneven(i))));
            // (ChatView.RowsReplaced: the whole timeline in one change, while following.)
            PinWhileSettling(host);
            await Spin(800);
            Assert.True(Math.Abs(host.Distance) < 1, $"at the end ({host.Distance:F1} px from it)");
            Assert.True(GapUnderTheLastRow(host) <= 1, $"no blank space under the last row ({GapUnderTheLastRow(host):F1} px)");
            Assert.True(host.Driver.EndInView);
            Assert.True(host.Driver.Following);
        }
        finally
        {
            host.Window.Close();
        }
    });
}

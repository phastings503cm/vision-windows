using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - Following the newest output (Vision for macOS 0.22/0.23)
//
// The transcript follows its newest output until the reader scrolls up themselves — a reply growing faster than the screen
// keeps up never stops it, nor does opening a card near the end — and follows again once they scroll back to the end, send,
// switch chats or click "Jump to latest". The rules are TranscriptFollow's (Vision.Core); TranscriptScrollDriver applies them to
// the transcript's scroll viewer. While it isn't following, a pill over the bottom of the transcript leads back to the end and
// names what the agent is running down there.

public partial class ChatView
{
    private readonly TranscriptScrollDriver _follow = new();
    /// <summary>When a row was last jumped to (Find, Prompts): the transcript appearing right after is that jump's doing.</summary>
    private long _jumpedAt = long.MinValue / 2;

    /// <summary>The follow flag as code written before the follow rules uses it (<c>_pinned = true; ScrollIfPinned();</c> after
    /// sending something for the reader): read, whether the transcript follows; set true, what the reader's own message does (the
    /// newest page, its end in view, following again); set false, stop following, as a jump elsewhere does. New code calls
    /// <see cref="JumpToLatest"/> or uses <c>_follow</c>.</summary>
    private bool _pinned
    {
        get => _follow.Following;
        set
        {
            if (value) JumpToLatest(sent: true);
            else _follow.Send(new TranscriptFollow.Event.BreakAway());
        }
    }

    private void InitFollow()
    {
        _follow.FollowingChanged += _ => UpdateJumpPill();
        _follow.ReaderScrolled += OnReaderScrolled;
        // Following, the end is what stays in view: rows held in place for a page that came in would pull it back up.
        _follow.Pinning += EndHold;
        // Back down to the end by hand: pages read earlier can go while a reply streams. On a later dispatcher turn: this can
        // come from inside a scroll change, and letting rows go lays the transcript out again.
        _follow.ReturnedToEnd += () => Dispatcher.BeginInvoke(DispatcherPriority.Background, TrimWhileFollowing);
        // The pager rows' buttons are not the reader scrolling.
        _follow.IgnoresPress = source => PagerRowOf(source) is not null;
        // Pinned to an end that isn't there: the rows built afresh (ChatView.TranscriptEnd.cs).
        InitTranscriptEnd();
        // Show more opens a row like any other. Show less: the message's own scroll back to its top is the app's, not the reader
        // breaking away.
        Transcript.AddHandler(MessageBody.ToggledEvent, new RoutedEventHandler((_, e) =>
        {
            if (e.OriginalSource is not MessageBody body) return;
            _follow.ReaderToggled(opening: body.IsOpen);
            if (!body.IsOpen) _follow.ProgrammaticUntilSettled();
        }));
        Transcript.AddHandler(PhaseCardView.ToggledEvent, new RoutedEventHandler((_, e) =>
        {
            if (e.OriginalSource is PhaseCardView card) _follow.ReaderToggled(opening: card.IsOpen);
        }));
        // The transcript coming on screen (the chat's first row, the chat shown again in another mode) follows its end.
        Transcript.IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) TranscriptAppeared();
        };
    }

    /// <summary>A chat shown afresh: its newest page, followed at its end.</summary>
    private void ChatShown()
    {
        EndHold();
        _follow.Send(new TranscriptFollow.Event.WindowChanged(_window is not { IsLive: false }));
        _follow.Send(new TranscriptFollow.Event.ChatSwitched(), animated: false);
        UpdateJumpPill();
        PinWhileSettling();
    }

    /// <summary>The rows were replaced wholesale (another chat, the transcript rebuilt at another width): pinned once they are
    /// laid out, and once more after (virtualized rows measure as they appear), and the panel's own moves meanwhile — an offset
    /// clamped to the new content — are not taken for the reader scrolling away.</summary>
    private void PinWhileSettling(Action? instead = null)
    {
        _follow.BeginSettling();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (instead is not null) instead();
            else _follow.Pin();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (instead is null) _follow.Pin();
                // After that pin's own layout pass.
                Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, _follow.EndSettling);
            });
        });
    }

    /// <summary>The chat's rows were replaced in one change (its whole timeline read in at once): while following, its end once
    /// they are laid out, and the panel's own moves meanwhile are not taken for the reader scrolling away.</summary>
    private void RowsReplaced()
    {
        if (_follow.Following) PinWhileSettling();
    }

    private void TranscriptAppeared()
    {
        // A window short of the end (a jump to an old row) is being read: it stays. So does a jump made just now.
        if (_session is null || _window is { IsLive: false } || Environment.TickCount64 - _jumpedAt < 1_000) return;
        _follow.Send(new TranscriptFollow.Event.Appeared(), animated: false);
    }

    /// <summary>The window's reach changed (a page, a jump, the newest page again): a window short of the end can't follow.</summary>
    private void FollowWindowChanged()
    {
        if (_window is null) return;
        _follow.Send(new TranscriptFollow.Event.WindowChanged(_window.IsLive));
        UpdateJumpPill();
    }

    /// <summary>The reader's own scroll moved the transcript or ended: what they see now is what a hold keeps; an edge may want
    /// its next page.</summary>
    private void OnReaderScrolled()
    {
        _rowHold.ReaderMoved();
        PageOnScroll();
    }

    // MARK: The jump pill

    /// <summary>"Jump to end" while the chat is idle, "Jump to latest" while it runs, "Jump to latest · Run dotnet test" while a
    /// tool runs — shown while the transcript isn't following and the chat has rows.</summary>
    internal static string JumpPillTitle(bool running, ToolEntryVM? tool) =>
        !running ? "Jump to end"
        : tool is null ? "Jump to latest"
        // (A skill's label already names it: "Using the pdf skill".)
        : tool.IsSkill ? $"Jump to latest · {tool.Label}"
        : $"Jump to latest · {tool.Label} {tool.Preview.Replace('\r', ' ').Replace('\n', ' ')}".TrimEnd();

    private void UpdateJumpPill()
    {
        var show = !_follow.Following && _session is { Entries.Count: > 0 };
        JumpPill.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show || _session is not { } session) return;
        JumpPillText.Text = JumpPillTitle(session.Running, session.RunningTool);
        AutomationProperties.SetName(JumpPill, JumpPillText.Text);
    }

    private void JumpPill_Click(object sender, RoutedEventArgs e) => JumpToLatest();

    /// <summary>The pager row (Load earlier / newer, Jump to latest) <paramref name="source"/> is in, if any.</summary>
    private TranscriptPagerRow? PagerRowOf(DependencyObject? source)
    {
        while (source is not null && !ReferenceEquals(source, _scroller))
        {
            if (source is ContentPresenter { Content: TranscriptPagerRow row }) return row;
            source = source is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    // MARK: Trimming while following

    /// <summary>Following at the end with no scroll of the reader's under way: a live window grown well past its cap (pages read
    /// earlier, then back down to the end) lets its oldest rows go — while a reply streams, not only when the next row comes.</summary>
    private void TrimWhileFollowing() => _rowHold.TrimWhileFollowing(_window);

    // MARK: Self-test

    internal TranscriptScrollDriver SelfTestFollow => _follow;
    internal string? SelfTestJumpPill => JumpPill.Visibility == Visibility.Visible ? JumpPillText.Text : null;
}

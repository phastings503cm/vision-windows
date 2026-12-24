using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Model.Code;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - The worktree bars above the composer
//
// For a worktree chat: its branch, what the worktree holds now, its Auto-merge checkbox and Merge Back… (Finish… while there is
// nothing to merge). For a new code chat in a repository: the "Use worktree" checkbox; then "Creating worktree…" while its first
// message waits on git, or what went wrong and what to do about it (Edit Message, Try Again, Send in My Checkout). The repository
// is looked up in the background, and the bars follow the chat's own changes and its list of entries — never each streamed token.
// The same bars and words as Vision for macOS (ChatBars.swift, AutoWorktreeBar). In Code mode, one more while the file tree, editor
// and terminal show another folder than the chat works in (they stay when a terminal or unsaved changes would go), with the button
// that moves them.

public partial class ChatView
{
    private SessionVM? _worktreeSession;
    private Border _worktreeStrip = null!;
    private TextBlock _worktreeBranch = null!;
    private TextBlock _worktreeStatusText = null!;
    private CheckBox _worktreeAutoMergeBox = null!;
    private Button _worktreeMergeButton = null!;
    private Border _worktreeChoice = null!;
    private CheckBox _useWorktreeBox = null!;
    private TextBlock _useWorktreeHint = null!;
    private Border _worktreeCreating = null!;
    private Border _worktreeFailed = null!;
    private TextBlock _worktreeFailedText = null!;
    private Border _filesElsewhere = null!;
    private TextBlock _filesElsewhereText = null!;

    public const string UseWorktreeHelp =
        "Each new code chat in this repository works in its own git worktree, on a branch named after its first message (vision/…), " +
        "so chats running side by side never touch each other's files or your checkout. Remembered for this repository.";

    private void InitWorktreeBar()
    {
        var bars = new StackPanel();
        bars.Children.Add(_filesElsewhere = BuildFilesElsewhere());
        bars.Children.Add(_worktreeStrip = BuildWorktreeStrip());
        bars.Children.Add(_worktreeChoice = BuildWorktreeChoice());
        bars.Children.Add(_worktreeCreating = BuildWorktreeCreating());
        bars.Children.Add(_worktreeFailed = BuildWorktreeFailed());
        WorktreeBarHost.Content = bars;
        _model.Host.RepoStateChanged += _ => UpdateWorktreeBar();
        _model.Host.WorktreesChanged += UpdateWorktreeBar;
        _model.Config.WorktreeProjectsChanged += UpdateWorktreeBar;
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppModel.Mode)) UpdateFilesElsewhere();
        };
        _model.Code.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CodeWorkspace.Root)) UpdateFilesElsewhere();
        };
        UpdateWorktreeBar();
    }

    private static Border Strip(string brushKey)
    {
        var border = new Border
        {
            Margin = new Thickness(0, 0, 0, 6),
            Visibility = Visibility.Collapsed,
        };
        // The look every bar above the composer shares; the plain one for the usual fill.
        StatusStrip.Apply(border, brushKey == "SubtleFillColorSecondaryBrush" ? StatusStrip.Surface : brushKey);
        return border;
    }

    private static TextBlock Line(string text, bool secondary = false, bool semiBold = false)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = semiBold ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (secondary) block.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return block;
    }

    /// <summary>A worktree chat's strip: ⎇ branch · status … Auto-merge [Merge Back…].</summary>
    private Border BuildWorktreeStrip()
    {
        var border = Strip("SubtleFillColorSecondaryBrush");
        var dock = new DockPanel();
        _worktreeMergeButton = new Button { Padding = new Thickness(10, 2, 10, 2), FontSize = 12, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        _worktreeMergeButton.Click += (_, _) =>
        {
            if (_session is { } session) _model.FinishWorktree(session);
        };
        DockPanel.SetDock(_worktreeMergeButton, Dock.Right);
        dock.Children.Add(_worktreeMergeButton);
        _worktreeAutoMergeBox = new CheckBox { Content = "Auto-merge", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        AutomationProperties.SetName(_worktreeAutoMergeBox, "Auto-merge");
        _worktreeAutoMergeBox.Click += (_, _) =>
        {
            if (_session is { } session) _model.Host.SetWorktreeAutoMerge(session, _worktreeAutoMergeBox.IsChecked == true);
            UpdateWorktreeBar();
        };
        DockPanel.SetDock(_worktreeAutoMergeBox, Dock.Right);
        dock.Children.Add(_worktreeAutoMergeBox);
        var glyph = Line("⎇");
        glyph.Margin = new Thickness(0, 0, 7, 0);
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        dock.Children.Add(glyph);
        DockPanel.SetDock(glyph, Dock.Left);
        _worktreeBranch = Line("", semiBold: true);
        _worktreeBranch.Margin = new Thickness(0, 0, 6, 0);
        DockPanel.SetDock(_worktreeBranch, Dock.Left);
        dock.Children.Add(_worktreeBranch);
        _worktreeStatusText = Line("", secondary: true);
        dock.Children.Add(_worktreeStatusText);
        border.Child = dock;
        return border;
    }

    /// <summary>A new code chat in a repository: ☐ Use worktree — what it means for this chat.</summary>
    private Border BuildWorktreeChoice()
    {
        var border = Strip("SubtleFillColorSecondaryBrush");
        border.Background = System.Windows.Media.Brushes.Transparent;
        border.Padding = new Thickness(2, 0, 2, 0);
        // (A checkbox line, not a bar: no hairline.)
        border.BorderThickness = new Thickness(0);
        border.ToolTip = UseWorktreeHelp;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        _useWorktreeBox = new CheckBox { Content = "Use worktree", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(_useWorktreeBox, "Use worktree");
        AutomationProperties.SetHelpText(_useWorktreeBox, UseWorktreeHelp);
        _useWorktreeBox.Click += (_, _) =>
        {
            if (_session is { WorkspacePath: { } folder }) _model.Host.SetUsesWorktrees(folder, _useWorktreeBox.IsChecked == true);
            UpdateWorktreeBar();
        };
        row.Children.Add(_useWorktreeBox);
        _useWorktreeHint = Line("", secondary: true);
        _useWorktreeHint.Margin = new Thickness(8, 0, 0, 0);
        _useWorktreeHint.SetResourceReference(StyleProperty, "MetaText");
        row.Children.Add(_useWorktreeHint);
        border.Child = row;
        return border;
    }

    /// <summary>The first message waits on git: "Creating worktree…".</summary>
    private Border BuildWorktreeCreating()
    {
        var border = Strip("SubtleFillColorSecondaryBrush");
        var dock = new DockPanel();
        var stop = Line("Ctrl+. to stop");
        stop.SetResourceReference(StyleProperty, "MetaText");
        stop.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(stop, Dock.Right);
        dock.Children.Add(stop);
        var spinner = new Spinner { Width = 12, Height = 12 };
        spinner.SetResourceReference(Spinner.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        var slot = StatusStrip.Slot(spinner);
        DockPanel.SetDock(slot, Dock.Left);
        dock.Children.Add(slot);
        var title = Line("Creating worktree…", semiBold: true);
        title.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(title, Dock.Left);
        dock.Children.Add(title);
        dock.Children.Add(Line("Your message runs in its own branch once it's ready.", secondary: true));
        border.Child = dock;
        AutomationProperties.SetName(border, "Creating worktree");
        return border;
    }

    /// <summary>Git couldn't: the reason, and Edit Message / Try Again / Send in My Checkout.</summary>
    private Border BuildWorktreeFailed()
    {
        var border = Strip("SystemFillColorCautionBackgroundBrush");
        var panel = new StackPanel();
        var top = new DockPanel();
        var warning = Line(Icons.Warning);
        warning.SetResourceReference(StyleProperty, "Glyph");
        warning.FontSize = 12;
        warning.Margin = new Thickness(0, 1, 7, 0);
        warning.VerticalAlignment = VerticalAlignment.Top;
        warning.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
        DockPanel.SetDock(warning, Dock.Left);
        top.Children.Add(warning);
        _worktreeFailedText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        top.Children.Add(_worktreeFailedText);
        panel.Children.Add(top);
        var edit = Ui.Button("Edit Message", () => Act(session => _model.Host.CancelWorktreeSend(session)));
        var retry = Ui.Button("Try Again", () => Act(session => _model.Host.RetryWorktreeSend(session)));
        var checkout = Ui.Button("Send in My Checkout", () => Act(session => _model.Host.SendInMainCheckout(session)), accent: true,
            tooltip: "Run this chat in the project folder itself, without a worktree");
        foreach (var button in new[] { edit, retry, checkout })
        {
            button.FontSize = 12;
            button.Padding = new Thickness(10, 2, 10, 2);
            button.MinWidth = 0;
        }
        var buttons = Ui.Buttons(edit, retry, checkout);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 6, 0, 0);
        panel.Children.Add(buttons);
        border.Child = panel;
        return border;

        void Act(Action<SessionVM> action)
        {
            if (_session is { } session) action(session);
        }
    }

    /// <summary>Code mode shows another folder than the chat works in: which one, and the button that moves the panes.</summary>
    private Border BuildFilesElsewhere()
    {
        var border = Strip("SubtleFillColorSecondaryBrush");
        var dock = new DockPanel();
        var show = Ui.Button(AutoWorktree.ShowFilesButton, () =>
        {
            if (_session is { } session) _model.ShowChatFiles(session);
        }, tooltip: "Move the file tree, editor and terminal to the folder this chat works in. It asks before it ends a terminal or closes a file with unsaved changes.");
        show.FontSize = 12;
        show.Padding = new Thickness(10, 2, 10, 2);
        show.MinWidth = 0;
        show.Margin = new Thickness(10, 0, 0, 0);
        show.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(show, Dock.Right);
        dock.Children.Add(show);
        _filesElsewhereText = Line("", secondary: true);
        dock.Children.Add(_filesElsewhereText);
        border.Child = dock;
        return border;
    }

    private void UpdateFilesElsewhere()
    {
        var shown = _session is { } session ? _model.FilesShownElsewhere(session) : null;
        _filesElsewhere.Visibility = shown is null ? Visibility.Collapsed : Visibility.Visible;
        if (shown is null) return;
        _filesElsewhereText.Text = $"The file tree, editor and terminal show “{shown}”.";
        _filesElsewhere.ToolTip = $"{_filesElsewhereText.Text}\nThis chat works in {_session!.WorkspacePath}";
    }

    /// <summary>The chat shown changed (called at the start of Attach): follow its changes, and find out — in the background —
    /// whether its folder is a repository when it could still choose a worktree.</summary>
    private void AttachWorktreeBar(SessionVM? session)
    {
        if (_worktreeSession is { } old)
        {
            old.PropertyChanged -= OnWorktreeSessionChanged;
            old.Entries.CollectionChanged -= OnWorktreeEntriesChanged;
        }
        _worktreeSession = session;
        if (session is not null)
        {
            session.PropertyChanged += OnWorktreeSessionChanged;
            session.Entries.CollectionChanged += OnWorktreeEntriesChanged;
        }
        ResolveWorktreeChoice();
        UpdateWorktreeBar();
    }

    private void OnWorktreeSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SessionVM.Cwd):
            case nameof(SessionVM.IsCodeChat):
            case nameof(SessionVM.IsAgent):
                ResolveWorktreeChoice();
                UpdateWorktreeBar();
                break;
            case nameof(SessionVM.Worktree):
            case nameof(SessionVM.WorktreeStatus):
            case nameof(SessionVM.WorktreeSetup):
            case nameof(SessionVM.Running):
                UpdateWorktreeBar();
                break;
        }
    }

    // Entries added or removed (not each streamed token): a chat that has begun has nothing left to choose.
    private void OnWorktreeEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateWorktreeBar();

    /// <summary>The folder of a code chat that may still choose where it runs, by what is cheap to read (whether it has begun is
    /// asked last, and only for a folder known to be a repository).</summary>
    private static string? WorktreeChoiceFolder(SessionVM session) =>
        !session.WorktreeOptOut && !session.HasWorktree && session.IsCodeChat && !session.IsAgent ? session.WorkspacePath : null;

    private void ResolveWorktreeChoice()
    {
        if (_session is { } session && WorktreeChoiceFolder(session) is { } folder
            && _model.Host.RepoStateOf(folder).State == RepoState.Unknown && !_model.Host.HasConversation(session))
            _ = _model.Host.ResolveRepoAsync(folder);
    }

    private void UpdateWorktreeBar()
    {
        if (_worktreeStrip is null) return;
        UpdateFilesElsewhere();
        var session = _session;
        // A worktree chat: its branch and what it holds.
        if (session?.Worktree is { } reference)
        {
            _worktreeStrip.Visibility = Visibility.Visible;
            _worktreeBranch.Text = reference.Branch;
            _worktreeStatusText.Text = DescribeWorktree(session.WorktreeStatus);
            _worktreeStrip.ToolTip = $"{reference.WorktreePath}\nCut from “{reference.BaseBranch}” in {reference.RepoPath}";
            _worktreeAutoMergeBox.IsChecked = reference.AutoMerge == true;
            _worktreeAutoMergeBox.ToolTip = WorktreeAutoMerge.HelpFor(reference);
            var ready = session.WorktreeStatus is { HasWork: true } && !session.Running;
            _worktreeMergeButton.Content = ready ? "Merge Back…" : "Finish…";
            _worktreeMergeButton.IsEnabled = !session.Running;
            _worktreeMergeButton.ToolTip = $"Merge into {reference.BaseBranch} and remove the worktree";
            if (ready) _worktreeMergeButton.SetResourceReference(StyleProperty, "AccentButtonStyle");
            else _worktreeMergeButton.ClearValue(StyleProperty);
            StatusStrip.Tint(_worktreeStrip, ready ? "SystemFillColorSuccessBackgroundBrush" : StatusStrip.Surface);
        }
        else
        {
            _worktreeStrip.Visibility = Visibility.Collapsed;
        }

        // A new code chat: the choice, then "Creating worktree…" or what went wrong.
        var setup = session?.WorktreeSetup;
        _worktreeCreating.Visibility = setup is WorktreeSetup.Creating ? Visibility.Visible : Visibility.Collapsed;
        if (setup is WorktreeSetup.Failed failed)
        {
            _worktreeFailedText.Text = $"Couldn't create a worktree for this chat. {failed.Reason}";
            _worktreeFailed.Visibility = Visibility.Visible;
        }
        else
        {
            _worktreeFailed.Visibility = Visibility.Collapsed;
        }
        var choice = setup is null && session is not null && WorktreeChoiceFolder(session) is { } folder
                     && _model.Host.RepoStateOf(folder).State == RepoState.Repository && !_model.Host.HasConversation(session)
            ? folder
            : null;
        if (choice is not null)
        {
            var on = _model.Host.UsesWorktrees(choice);
            _useWorktreeBox.IsChecked = on;
            _useWorktreeHint.Text = on ? "This chat gets its own branch and folder when you send." : "Runs in your checkout.";
            _worktreeChoice.Visibility = Visibility.Visible;
        }
        else
        {
            _worktreeChoice.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>"· 2 commits, 1 uncommitted", "· no changes yet", or "· the folder is gone".</summary>
    internal static string DescribeWorktree(WorktreeStatus? status)
    {
        if (status is null) return "";
        if (!status.Exists) return "· the folder is gone";
        var parts = new List<string>();
        if (status.Ahead > 0) parts.Add($"{status.Ahead} commit{(status.Ahead == 1 ? "" : "s")}");
        if (status.IsDirty) parts.Add($"{status.Changes.Count} uncommitted");
        return parts.Count == 0 ? "· no changes yet" : "· " + string.Join(", ", parts);
    }
}

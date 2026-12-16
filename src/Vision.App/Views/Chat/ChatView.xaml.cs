using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Model.Code;
using Vision.App.Views.Skills;
using Vision.Core;
using Microsoft.Win32;
using MessageRole = Vision.App.Model.MessageRole;
using System.Runtime.InteropServices;

namespace Vision.App.Views.Chat;

/// <summary>The conversation: transcript, permission prompts, and the composer. One instance serves
/// every chat (and both modes); drafts and queued attachments are kept per chat.</summary>
public partial class ChatView : UserControl
{
    private readonly AppModel _model;
    private SessionVM? _session;
    private ScrollViewer? _scroller;
    private readonly ObservableCollection<ComposerChip> _attachments = [];
    /// <summary>Files and folders linked to the prompt by their full path (issue #3), shown as chips above the box.</summary>
    private readonly ObservableCollection<LinkedPath> _links = [];
    private readonly Dictionary<string, (string Text, List<ComposerChip> Attachments, List<LinkedPath> Links)> _drafts = new();
    /// <summary>Pictures and files the prompt's text names by path ("Attached image: C:\…" — a recalled prompt), shown as
    /// cards beside the attachments; sending the prompt attaches them again.</summary>
    private readonly ObservableCollection<ReferenceCard> _referenced = [];
    private readonly DispatcherTimer _referenceTimer;
    /// <summary>The chats whose prompt's pictures and files are being read for sending, so Enter twice sends once (and a
    /// slow read in one chat doesn't hold another's).</summary>
    private readonly HashSet<string> _readingReferenced = [];
    private readonly ThinkingFooter _thinking = new();
    private readonly PhaseFooter _phase = new();
    private readonly FilesFooter _files = new();
    private IReadOnlyList<Skill> _slashSkills = [];
    private int _slashSkillsRevision = -1;
    private readonly DispatcherTimer _gaugeTimer;
    /// <summary>The walk through the prompts sent before (Ctrl+Up / Ctrl+Down), while it is on.</summary>
    private PromptRecall? _recall;
    /// <summary>Set while the recall is writing the box, so the box's own change doesn't end the walk.</summary>
    private bool _recalling;
    private GateVM? _gate;

    /// <summary>Attachments larger than this are refused: no model reads a 50 MB file usefully.</summary>
    private const long MaxAttachmentBytes = 25L * 1024 * 1024;

    public ChatView(AppModel model)
    {
        _model = model;
        InitializeComponent();
        InitPaging();
        AttachmentList.ItemsSource = _attachments;
        _attachments.CollectionChanged += (_, _) =>
        {
            AttachmentList.Visibility = _attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateSendState();
            RefreshChipDeliveries();
        };
        ReferenceList.ItemsSource = _referenced;
        _referenced.CollectionChanged += (_, _) =>
            ReferenceList.Visibility = _referenced.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // The cards follow the text a moment after typing stops (and at once when a prompt is recalled or a chat opens).
        _referenceTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) =>
        {
            _referenceTimer!.Stop();
            UpdateReferences();
        }, Dispatcher);
        _referenceTimer.Stop();
        LinkList.ItemsSource = _links;
        _links.CollectionChanged += (_, _) =>
        {
            LinkList.Visibility = _links.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateSendState();
            _gaugeTimer.Stop();
            _gaugeTimer.Start();
        };
        // Every way text is pasted (Ctrl+V, Shift+Insert, the context menu) and dropped: a very large block becomes a chip.
        DataObject.AddPastingHandler(Composer, OnComposerPasting);
        // Every way Paste is asked for (Ctrl+V, Shift+Insert, the context menu): a picture or files on the clipboard attach.
        CommandManager.AddPreviewExecutedHandler(Composer, OnComposerPasteCommand);
        CommandManager.AddPreviewCanExecuteHandler(Composer, OnComposerCanPaste);
        Composer.PreviewDragOver += OnComposerDragOver;
        Composer.PreviewDrop += OnComposerDrop;
        _gaugeTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) =>
        {
            _gaugeTimer!.Stop();
            UpdateGauge();
        }, Dispatcher);
        _gaugeTimer.Stop();

        Transcript.Loaded += (_, _) => HookScroller();
        _model.Config.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppConfig.ActiveRoute) or nameof(AppConfig.ActiveProvider))
            {
                UpdateMeta();
                RefreshChipDeliveries();
            }
            if (e.PropertyName is nameof(AppConfig.Privacy) or nameof(AppConfig.ActiveRoute) or nameof(AppConfig.ActiveProvider)) UpdateSensitiveStrip();
        };
        _model.Host.SensitivityChanged += UpdateSensitiveStrip;
        _model.Host.ContextInfoChanged += () =>
        {
            UpdateMeta();
            UpdateGauge();
            RefreshChipDeliveries();
        };
        _model.Host.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AgentHost.SkillsRevision)) UpdateSkillsButton();
        };
        _model.Host.PendingDrafts.CollectionChanged += (_, _) => UpdateSkillsButton();
        _model.Spark.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SparkController.ProgressLine) or nameof(SparkController.Revision)) UpdateSpark();
        };
        // While the plan panel shows the plan, the transcript's plan card is a single line.
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppModel.PlanPanelVisible)) UpdateTodoCards();
        };
        _model.Code.MentionRequested += MentionInChat;
        HookWorktreeBar();
        _thinking.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ThinkingFooter.IsVisible)) ScrollIfPinned();
        };
        InitVoice();
    }

    // MARK: - Session

    public SessionVM? Session
    {
        get => _session;
        set
        {
            if (ReferenceEquals(value, _session)) return;
            // Voice input belongs to the chat it started in: another chat on screen stops it (nothing is sent).
            if (VoiceInput.Shared.IsActive) VoiceInput.Shared.Stop();
            Detach();
            _session = value;
            Attach();
        }
    }

    private void Detach()
    {
        if (_session is not { } old) return;
        _drafts[old.Id] = (Composer.Text, _attachments.ToList(), _links.ToList());
        old.PropertyChanged -= OnSessionChanged;
        old.Entries.CollectionChanged -= OnEntriesChanged;
        old.PendingGates.CollectionChanged -= OnGatesChanged;
        old.ContentChanged -= ScrollIfPinned;
        old.ToolsChanged -= QueueFold;
        old.BackgroundJobs.CollectionChanged -= OnBackgroundJobsChanged;
        DetachPaging();
    }

    private void Attach()
    {
        _wasRunning = _session?.Running == true;
        _thinking.Session = _session;
        _phase.Session = _session;
        _files.Session = _session;
        _attachments.Clear();
        _links.Clear();
        if (_session is not { } session)
        {
            Transcript.ItemsSource = null;
            Composer.Text = "";
            UpdateSensitiveStrip();
            UpdateJumpButton();
            return;
        }
        session.PropertyChanged += OnSessionChanged;
        session.Entries.CollectionChanged += OnEntriesChanged;
        session.PendingGates.CollectionChanged += OnGatesChanged;
        session.ContentChanged += ScrollIfPinned;
        session.ToolsChanged += QueueFold;
        session.BackgroundJobs.CollectionChanged += OnBackgroundJobsChanged;

        Transcript.ItemsSource = TranscriptSource(session);
        if (_drafts.Remove(session.Id, out var draft))
        {
            Composer.Text = draft.Text;
            foreach (var attachment in draft.Attachments) _attachments.Add(attachment);
            foreach (var link in draft.Links) _links.Add(link);
        }
        else
        {
            Composer.Text = "";
        }
        Composer.CaretIndex = Composer.Text.Length;
        // A message the chat handed back while it wasn't on screen (or kept across a quit) goes back in the box.
        TakeReturnedMessage();
        ResolveWorktreeRepository();
        UpdateWorktreeBar();
        UpdateReferences();

        UpdateStarter();
        UpdateTodoCards();
        UpdateGate();
        UpdateComposerState();
        UpdateMeta();
        UpdateSkillsButton();
        UpdateSpark();
        UpdateGoal();
        UpdateBackgroundBar();
        UpdateRunningTool();
        UpdateGauge();
        UpdateSensitiveStrip();
        Follow(TranscriptFollow.Event.Switched);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _scroller?.ScrollToEnd();
            // Virtualized rows measure as they appear; a second pass lands on the true bottom.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _scroller?.ScrollToEnd());
        });
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SessionVM.Running):
            case nameof(SessionVM.Stopping):
                UpdateComposerState();
                NoticeTurnEnd();
                break;
            case nameof(SessionVM.Preset):
            case nameof(SessionVM.Thinking):
                UpdateMeta();
                break;
            case nameof(SessionVM.Cwd):
                UpdateMeta();
                ResolveWorktreeRepository();
                UpdateWorktreeBar();
                break;
            case nameof(SessionVM.WorktreeSetup):
            case nameof(SessionVM.WorktreeOptOut):
                UpdateWorktreeBar();
                break;
            case nameof(SessionVM.ReturnedMessage):
                TakeReturnedMessage();
                break;
            case nameof(SessionVM.Sensitive):
                UpdateSensitiveStrip();
                // Dictation is heard by Microsoft's speech service: a chat that turns Sensitive stops it.
                if (_session?.Sensitive == true && VoiceInput.Shared.IsActive) VoiceInput.Shared.Stop();
                break;
            case nameof(SessionVM.RouteId):
                UpdateSensitiveStrip();
                UpdateMeta();
                UpdateGauge();
                UpdateStarter();
                // Another model, another "sent as …" (pictures, the window that decides the parts).
                RefreshChipDeliveries();
                break;
            case nameof(SessionVM.LastUsage):
            case nameof(SessionVM.ContextUsed):
                UpdateMeta();
                UpdateGauge();
                break;
            case nameof(SessionVM.Goal):
                UpdateGoal();
                break;
            case nameof(SessionVM.RunningTool):
            // "Waiting for the mouse…" (see SessionVM.ShowMachineWait) rides on the activity line.
            case nameof(SessionVM.Activity):
                UpdateRunningTool();
                UpdateJumpButton();
                break;
        }
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateStarter();
        // The checkbox is for a chat that hasn't begun.
        if (WorktreeChoice.Visibility == Visibility.Visible) UpdateWorktreeBar();
        if (e.NewItems is { } added && added.OfType<TodosEntryVM>().Any()) UpdateTodoCards();
        PageOnEntriesChanged();
        ScrollIfPinned();
        if (_session is { Entries.Count: 0 }) UpdateJumpButton();
    }

    /// <summary>The plan card in the transcript shrinks to "Plan updated — 3 of 7 done · Show" while the plan panel is open,
    /// so the plan isn't shown twice.</summary>
    private void UpdateTodoCards()
    {
        if (_session is null) return;
        foreach (var card in _session.Entries.OfType<TodosEntryVM>()) card.Compact = _model.PlanPanelVisible;
    }

    private void ShowTodoCard_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TodosEntryVM card)
        {
            ReaderToggled(opening: !card.Expanded);
            card.Expanded = true;
        }
    }

    private void OnGatesChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateGate();

    private void OnBackgroundJobsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateBackgroundBar();

    private void UpdateBackgroundBar()
    {
        var jobs = _session?.RunningBackgroundJobs ?? [];
        BackgroundBar.Visibility = jobs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (jobs.Count == 0) return;
        BackgroundTitle.Text = $"{jobs.Count} background agent{(jobs.Count == 1 ? "" : "s")}";
        BackgroundText.Text = string.Join(" · ", jobs.Select(j => $"{j.Id} “{j.Description}”"));
        BackgroundBar.ToolTip = string.Join("\n", jobs.Select(j => $"{j.Id} “{j.Description}” — running {j.Elapsed.FormattedDuration()}"));
    }

    private void BackgroundStop_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } session) return;
        var jobs = session.RunningBackgroundJobs;
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        foreach (var job in jobs)
        {
            var item = new MenuItem { Header = $"Stop {job.Id} “{job.Description}”".Replace("_", "__") };
            item.Click += (_, _) => _model.Host.StopBackgroundAgent(session.Id, job.Id);
            menu.Items.Add(item);
        }
        if (jobs.Count > 1)
        {
            menu.Items.Add(new Separator());
            var all = new MenuItem { Header = "Stop all" };
            all.Click += (_, _) => _model.Host.StopBackgroundAgents(session.Id);
            menu.Items.Add(all);
        }
        menu.IsOpen = true;
    }

    /// <summary>Re-create the transcript's rows, scrolled as they were, after its width shrank (the chat moved beside the
    /// editor): the virtualizing panel would otherwise keep arranging them at the width they had.</summary>
    public void RelayoutTranscript()
    {
        if (Transcript.ItemsSource is not { } source) return;
        var pinned = _follow.Following;
        var offset = _scroller?.VerticalOffset ?? 0;
        Transcript.ItemsSource = null;
        Transcript.ItemsSource = source;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (pinned) _scroller?.ScrollToEnd();
            else _scroller?.ScrollToVerticalOffset(offset);
        });
    }

    // MARK: - Self-test hooks

    /// <summary>The composer, for the self-test's measurements.</summary>
    internal TextBox SelfTestComposer => Composer;

    /// <summary>Attachments waiting in the composer, for the self-test.</summary>
    internal int SelfTestAttachmentCount => _attachments.Count;

    /// <summary>The composer's chips as they read ("PDF · 3 pages · sent as text"), for the self-test.</summary>
    internal IReadOnlyList<string> SelfTestChipLabels => _attachments.Select(c => (c.ShowsName ? c.Name + "  " : "") + c.Label).ToList();

    /// <summary>The composer's picture chips whose small preview is showing, for the self-test.</summary>
    internal int SelfTestChipThumbnails => _attachments.Count(c => c.HasThumbnail);

    /// <summary>The cards for pictures and files the prompt names by path ("shot.png — 12 KB · attached again when sent"),
    /// for the self-test.</summary>
    internal IReadOnlyList<string> SelfTestReferenceCards =>
        _referenced.Select(c => $"{c.Name} — {c.Detail}{(c.HasThumbnail ? " (picture showing)" : "")}").ToList();

    /// <summary>Attach a file the way a drop does, for the self-test.</summary>
    internal void SelfTestStage(string path) => Stage(path);

    /// <summary>Empty the composer's attachments (as sending does), for the self-test.</summary>
    internal void SelfTestClearAttachments() => _attachments.Clear();

    /// <summary>Press "Add to tasks" (Ctrl+Enter), for the self-test.</summary>
    internal void SelfTestAddToTasks() => AddToTasks();

    /// <summary>What the correction notice says, or null when no correction is showing, for the self-test.</summary>
    internal string? SelfTestCorrectionNotice => CorrectionCard.Visibility == Visibility.Visible ? CorrectionText.Text : null;

    /// <summary>Run the prompt box's auto-correct now (instead of waiting for the typing pause), for the self-test.</summary>
    internal void SelfTestAutoCorrect() => RunAutoCorrect();

    /// <summary>Press the correction notice's Undo, for the self-test.</summary>
    internal void SelfTestUndoCorrection() => UndoCorrection_Click(this, new RoutedEventArgs());

    /// <summary>Paste whatever is on the clipboard into the prompt box, for the self-test.</summary>
    internal bool SelfTestPasteAttachments() => PasteAttachments();

    /// <summary>The context-menu / Shift+Insert paste route, for the self-test.</summary>
    internal bool SelfTestAttachFromPaste(System.Windows.IDataObject data) => AttachFromDataObject(data);

    /// <summary>The transcript's scroll viewer, for the self-test's measurements.</summary>
    internal ScrollViewer? SelfTestScroller
    {
        get
        {
            HookScroller();
            return _scroller;
        }
    }

    // MARK: - Scrolling

    private void HookScroller()
    {
        if (_scroller is not null) return;
        _scroller = Transcript.Template.FindName("Scroller", Transcript) as ScrollViewer;
        if (_scroller is null) return;
        _scroller.ScrollChanged += OnTranscriptScrollChanged;
        WatchReaderScrolling(_scroller);
    }

    // MARK: - Chrome updates

    private void UpdateStarter()
    {
        var empty = _session is { Entries.Count: 0 };
        Starter.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        Transcript.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        if (!empty || _session is not { } session) return;
        StarterSubtitle.Text = _model.Host.ChatRoute(session) is { } provider ? $"Running on {provider.DisplayName}" : "No model configured";
        // A chat without a project is a regular chat: general openers (and a skill or two), and a quiet way to open a folder.
        StarterTitle.Text = session.ProjectName ?? session.Title;
        OpenFolderLink.Visibility = session.IsPlain ? Visibility.Visible : Visibility.Collapsed;
        Suggestions.ItemsSource = session.IsPlain ? PlainOpeners(session) : new List<Suggestion>
        {
            new(Icons.Globe, "Give me a tour of this codebase — the entry points and how it fits together"),
            new(Icons.Wrench, "Find and fix any bugs you can verify with the tests"),
            new(Icons.Document, "Write a README section describing how to build and run this"),
            new(Icons.CheckList, "What would you improve first in this project, and why?"),
        };
    }

    /// <summary>What a regular chat offers to start with: general openers, and up to two of the user's skills.</summary>
    private List<Suggestion> PlainOpeners(SessionVM session)
    {
        var openers = new List<Suggestion>
        {
            new(Icons.Lightbulb, "Explain something simply"),
            new(Icons.Edit, "Help me write or rewrite something"),
            new(Icons.Globe, "Summarise a web page"),
            new(Icons.CheckList, "Plan something with me"),
        };
        try
        {
            var disabled = _model.Config.DisabledSkills;
            foreach (var skill in _model.Host.Skills(session)
                         .Where(s => !s.Shadowed && s.ModelInvocable && !s.AlwaysApply && !disabled.Contains(s.Id))
                         .Take(2))
                openers.Add(new Suggestion(Icons.Education, $"Use the {skill.Name} skill"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No skills to offer; the general openers stand.
        }
        return openers;
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) => _model.ChooseProject();

    private void UpdateGate()
    {
        _gate = _session?.PendingGates.LastOrDefault();
        GateHost.Visibility = _gate is null ? Visibility.Collapsed : Visibility.Visible;
        if (_gate is null) return;
        GateDetail.Text = _gate.Detail;
        GateTool.Text = _gate.ToolLabel + (_session!.PendingGates.Count > 1 ? $"  ·  {_session.PendingGates.Count} waiting" : "");
        ScrollIfPinned();
    }

    private void UpdateComposerState()
    {
        var running = _session?.Running == true;
        SendButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        StopButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        AddTaskButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        StopButton.IsEnabled = _session?.Stopping != true;
        StopGlyph.Text = _session?.Stopping == true ? Icons.Stopwatch : Icons.Stop;
        StopButton.ToolTip = _session?.Stopping == true ? "Stopping…" : "Stop the agent (Ctrl+.)";
        AttachButton.IsEnabled = !running;
        ModelMenuButton.IsEnabled = !running;
        ThinkingButton.IsEnabled = !running;
        UpdateSendState();
    }

    private void UpdateSendState()
    {
        SendButton.IsEnabled = Composer.Text.Trim().Length > 0 || _attachments.Count > 0 || _links.Count > 0;
        AddTaskButton.IsEnabled = Composer.Text.Trim().Length > 0 || _links.Count > 0;
    }

    private void UpdateMeta()
    {
        if (_session is not { } session) return;
        PresetGlyph.Text = Icons.ForPreset(session.Preset);
        PresetText.Text = session.Preset.Label();
        var fullAccess = session.Preset == PermissionPreset.FullAccess;
        PresetGlyph.SetResourceReference(TextBlock.ForegroundProperty, fullAccess ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
        PresetText.SetResourceReference(TextBlock.ForegroundProperty, fullAccess ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
        PresetInfo.ToolTip = session.Preset.Detail();

        // This chat's own model: another chat (another project) may be on another one at the same time.
        var route = _model.Host.ChatRoute(session);
        if (_model.Host.GuardianSignInNeeded(session))
        {
            // On one of Guardian's models while signed out: it waits for the sign-in rather than moving to another model.
            // What to do first: the composer's line is narrow and a Bedrock-style id is long.
            ModelMenuText.Text = $"Sign in to Guardian · {GuardianRoutes.ModelOfRouteId(session.RouteId) ?? "Guardian"}";
            ModelMenuButton.ToolTip = GuardianRoutes.SignInNeeded + " (Settings › Guardian), or pick another model for this chat.";
        }
        else
        {
            var current = _model.Host.ModelLabelFor(session) ?? route?.Model ?? "No model";
            var limit = _model.Host.ContextLimit(session);
            ModelMenuText.Text = $"{current} · {Menus.ShortTokens(limit)}";
            var claudeCode = ClaudeCodeRoutes.IsClaudeCode(route);
            var masked = route is { IsPrivateRoute: false } && _model.Config.Privacy.Mask && !claudeCode;
            ModelMenuButton.ToolTip = $"This chat's model{(route is null ? "" : $" ({route.DisplayName})")} and its context window. Pick another model for this chat " +
                                      "(other chats keep theirs; new chats in this project start with it), or a Spark Swapper model to switch what that box serves (also /swap)." +
                                      (masked ? "\nNot private: sensitive details are masked before anything is sent to it." : "") +
                                      (claudeCode ? "\nClaude Code on this computer, on your Claude plan: it reads your files itself, so what it reads isn't masked" +
                                                    (_model.Config.Privacy.Mask ? " (what Vision hands it — the chat so far, secrets in your messages — is)." : ".") : "");
        }

        ThinkingText.Text = Menus.ThinkingLabel(_model, session);
        ThinkingButton.ToolTip = "How hard the model thinks before answering (sent as reasoning_effort / enable_thinking). Also: /think <level>";

        ProjectInfo.Visibility = session.ProjectName is null ? Visibility.Collapsed : Visibility.Visible;
        ProjectText.Text = session.ProjectName ?? "";
        ProjectInfo.ToolTip = session.WorkspacePath;

        UsageText.Text = session.LastUsage is { } usage ? $"{usage.PromptTokens:N0} in · {usage.CompletionTokens:N0} out" : "";
        UsageText.Visibility = session.LastUsage is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateGauge()
    {
        if (_session is not { } session) return;
        var limit = _model.Host.ContextLimit(session);
        var used = _model.Host.ContextUsed(session.Id, ComposedText());
        var fraction = limit > 0 ? Math.Min(1.0, used / (double)limit) : 0;
        GaugeFill.Width = Math.Max(fraction > 0 ? 3 : 0, 64 * fraction);
        var key = fraction >= 0.9 ? "SystemFillColorCriticalBrush" : fraction >= 0.7 ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush";
        GaugeFill.SetResourceReference(Border.BackgroundProperty, key);
        // The Mac's meter: the percentage used and "41K / 256K" beside it, the accent while there is room, amber from
        // 70%, red from 90%.
        var percent = (int)Math.Round(fraction * 100);
        GaugeText.Text = $"{percent}%  ·  {Fmt.N(used)} / {Fmt.N(limit)}";
        GaugeText.SetResourceReference(TextBlock.ForegroundProperty, key);
        var model = _model.Host.ModelIdFor(session) ?? "this model";
        var free = Math.Max(0, limit - used);
        Gauge.ToolTip = GaugeText.ToolTip =
            $"{model}: {used:N0} of {limit:N0} tokens used — {free:N0} left. The window comes from {_model.Host.ContextSource(session)}.\n" +
            $"Auto-compaction starts near {(int)(Vision.Core.Compaction.TriggerFraction * 100)}%; /compact compacts now.";
    }

    private void UpdateSkillsButton()
    {
        if (_session is not { } session) return;
        var pinned = _model.Config.SkillsFor(session.Id).Pinned.Count;
        SkillsText.Text = pinned > 0 ? $"Skills · {pinned}" : "Skills";
        var key = pinned > 0 ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush";
        SkillsText.SetResourceReference(TextBlock.ForegroundProperty, key);
        SkillsGlyph.SetResourceReference(TextBlock.ForegroundProperty, key);
        var drafts = _model.Host.PendingDrafts.Count;
        DraftsBadge.Visibility = drafts > 0 ? Visibility.Visible : Visibility.Collapsed;
        DraftsCount.Text = drafts.ToString();
        SkillsButton.ToolTip = "Choose the skills this chat uses. Also: /skills, /skill <name>, or /<name> to run one." +
                               (drafts > 0 ? $"\n{drafts} drafted skill{(drafts == 1 ? "" : "s")} awaiting approval." : "");
    }

    private void UpdateSpark()
    {
        var line = _model.Spark.ProgressLine;
        SparkBanner.Visibility = line is null ? Visibility.Collapsed : Visibility.Visible;
        SparkText.Text = line ?? "";
        UpdateMeta();
    }

    private void UpdateGoal()
    {
        var goal = _session?.Goal;
        GoalBanner.Visibility = goal is null ? Visibility.Collapsed : Visibility.Visible;
        if (goal is null) return;
        GoalTitle.Text = $"Goal · round {goal.Round}";
        GoalText.Text = goal.Text;
        GoalBanner.ToolTip = goal.Text;
    }

    private void UpdateRunningTool()
    {
        var tool = _session?.RunningTool;
        RunningToolLine.Visibility = tool is null ? Visibility.Collapsed : Visibility.Visible;
        if (tool is null) return;
        RunningToolText.Text = $"{tool.Label.ToLowerInvariant()} {tool.Preview.Replace('\n', ' ')}";
        // A click or keystroke waiting its turn at the real mouse says so here, where it can be read in full.
        if (_session?.Activity is { } activity && activity.StartsWith("Waiting for", StringComparison.Ordinal))
            RunningToolText.Text += " — " + activity;
    }

    // MARK: - Composer

    public void FocusComposer()
    {
        Composer.Focus();
        Keyboard.Focus(Composer);
        Composer.CaretIndex = Composer.Text.Length;
    }

    private void Composer_FocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        ComposerBorder.SetResourceReference(Border.BorderBrushProperty,
            Composer.IsKeyboardFocused ? "AccentFillColorDefaultBrush" : "ControlStrokeColorDefaultBrush");
        if (!Composer.IsKeyboardFocusWithin) SlashPopup.IsOpen = false;
    }

    private void Composer_TextChanged(object sender, TextChangedEventArgs e)
    {
        // Typing over a recalled prompt ends the walk and keeps what was typed.
        if (!_recalling && _recall is not null) EndRecall();
        UpdateSendState();
        UpdateSlashHints();
        _referenceTimer.Stop();
        _referenceTimer.Start();
        // Fix spelling and grammar in what was typed, once the user pauses (never mid-word, never while undoing).
        ScheduleAutoCorrect();
        _gaugeTimer.Stop();
        _gaugeTimer.Start();
    }

    // MARK: - Auto-correct in the prompt box
    //
    // Corrections are applied after a short pause in typing and only to the word just finished, with the caret put back
    // where the user left it. One Ctrl+Z undoes a whole correction. Anything that looks like code is left alone
    // (AutoCorrect in the core): backticks, paths, --flags, URLs and ALL_CAPS names are copied through untouched.

    /// <summary>How long typing must pause before a correction is applied.</summary>
    private static readonly TimeSpan AutoCorrectPause = TimeSpan.FromMilliseconds(700);

    private DispatcherTimer? _autoCorrectTimer;
    /// <summary>Set while auto-correct is writing the box, so its own change is not corrected again.</summary>
    private bool _correcting;
    /// <summary>The text as it was before the correction now showing, for the notice's Undo.</summary>
    private string? _beforeCorrection;
    /// <summary>The last correction applied, so the next pass only looks at what came after it.</summary>
    private int _correctedThrough;
    private string? _lastCorrectedText;

    private void ScheduleAutoCorrect()
    {
        if (_correcting) return;
        // Any edit the user makes ends the offer to undo the last correction.
        HideCorrectionNotice();
        // Not while voice input types: the recognizer's words are spelled already, and a fix underneath would move them.
        if (!_model.Config.AutoCorrectPrompts || VoiceInput.Shared.IsActive) return;
        _autoCorrectTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
        _autoCorrectTimer.Interval = AutoCorrectPause;
        _autoCorrectTimer.Stop();
        _autoCorrectTimer.Tick += AutoCorrectTimer_Tick;
        _autoCorrectTimer.Start();
    }

    private void AutoCorrectTimer_Tick(object? sender, EventArgs e)
    {
        _autoCorrectTimer?.Stop();
        // A pass scheduled just before voice input started would rewrite the box under the words about to go in.
        if (VoiceInput.Shared.IsActive) return;
        RunAutoCorrect();
    }

    /// <summary>Corrects the composer's text in place, keeping the caret where it was. Called by the timer, and directly
    /// by tests and by the "Fix now" action.</summary>
    internal void RunAutoCorrect()
    {
        if (_correcting || !_model.Config.AutoCorrectPrompts || _session is null) return;
        var text = Composer.Text;
        if (text.Length == 0) return;

        var result = Vision.Core.AutoCorrect.Apply(text);
        if (!result.Changed) return;

        var caret = Composer.CaretIndex;
        var selectionStart = Composer.SelectionStart;
        var selectionLength = Composer.SelectionLength;

        _correcting = true;
        try
        {
            _beforeCorrection = text;
            Composer.Text = result.Text;
            // Put the caret back where the user left it, shifted by however much the text grew or shrank before it.
            var shift = result.Text.Length - text.Length;
            Composer.CaretIndex = Math.Clamp(caret + shift, 0, result.Text.Length);
            if (selectionLength > 0)
            {
                Composer.SelectionStart = Math.Clamp(selectionStart + shift, 0, result.Text.Length);
                Composer.SelectionLength = Math.Min(selectionLength, result.Text.Length - Composer.SelectionStart);
            }
        }
        finally
        {
            _correcting = false;
        }

        _lastCorrectedText = result.Text;
        _correctedThrough = result.Text.Length;
        ShowCorrectionNotice(result);
        UpdateSendState();
        UpdateSlashHints();
    }

    /// <summary>The notice under the box describing what was fixed, with Undo.</summary>
    private void ShowCorrectionNotice(AutoCorrectResult result)
    {
        CorrectionText.Text = result.Summary();
        CorrectionCard.Visibility = Visibility.Visible;
        CorrectionCard.ToolTip = "Fixed as you typed. Ctrl+Z, or Undo, puts it back.";
    }

    private void HideCorrectionNotice()
    {
        if (CorrectionCard.Visibility != Visibility.Visible) return;
        CorrectionCard.Visibility = Visibility.Collapsed;
        _beforeCorrection = null;
    }

    private void UndoCorrection_Click(object sender, RoutedEventArgs e)
    {
        if (_beforeCorrection is not { } before) return;
        _correcting = true;
        try
        {
            var caret = Composer.CaretIndex;
            Composer.Text = before;
            Composer.CaretIndex = Math.Clamp(caret - (Composer.Text.Length - before.Length), 0, Composer.Text.Length);
        }
        finally
        {
            _correcting = false;
        }
        HideCorrectionNotice();
        UpdateSendState();
    }

    private void CorrectNow_Click(object sender, RoutedEventArgs e) => RunAutoCorrect();

    private void HideCorrection_Click(object sender, RoutedEventArgs e) => HideCorrectionNotice();

    private void Composer_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        // Earlier prompts: Ctrl+Up / Ctrl+Down, or Alt+Up / Alt+Down.
        if (e.Key is Key.Up or Key.Down && modifiers is ModifierKeys.Control or ModifierKeys.Alt)
        {
            WalkEarlierPrompts(older: e.Key == Key.Up);
            e.Handled = true;
            return;
        }
        if (SlashPopup.IsOpen && SlashList.Items.Count > 0)
        {
            switch (e.Key)
            {
                case Key.Down:
                    SlashList.SelectedIndex = (SlashList.SelectedIndex + 1) % SlashList.Items.Count;
                    SlashList.ScrollIntoView(SlashList.SelectedItem);
                    e.Handled = true;
                    return;
                case Key.Up:
                    SlashList.SelectedIndex = SlashList.SelectedIndex <= 0 ? SlashList.Items.Count - 1 : SlashList.SelectedIndex - 1;
                    SlashList.ScrollIntoView(SlashList.SelectedItem);
                    e.Handled = true;
                    return;
                case Key.Tab:
                    AcceptSlashHint();
                    e.Handled = true;
                    return;
                case Key.Escape:
                    SlashPopup.IsOpen = false;
                    e.Handled = true;
                    return;
            }
        }

        switch (e.Key)
        {
            // Ctrl+Z while the correction notice is up: put the user's own text back.
            case Key.Z when modifiers == ModifierKeys.Control && CorrectionCard.Visibility == Visibility.Visible:
                UndoCorrection_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.Enter when modifiers == ModifierKeys.Control && _gate is not null:
                Answer(true);
                e.Handled = true;
                break;
            case Key.Enter when modifiers == ModifierKeys.Control:
                // Ctrl+Enter any time: on this chat's tasks, after whatever is there.
                AddToTasks();
                e.Handled = true;
                break;
            case Key.Enter when modifiers == ModifierKeys.None:
                // With the hint list open, Enter picks the highlighted command.
                if (SlashPopup.IsOpen && SlashList.SelectedItem is not null && !Composer.Text.Contains(' '))
                    AcceptSlashHint();
                else
                    Send();
                e.Handled = true;
                break;
            case Key.Escape when _gate is not null:
                Answer(false);
                e.Handled = true;
                break;
            case Key.Up when modifiers == ModifierKeys.None && Composer.Text.Length == 0 && _links.Count == 0:
                // Recall the last thing you sent, like a shell (not a huge one: that is what the chip is for). Its linked files
                // and folders come back as their full paths, so not while chips wait: they would go twice. Its pictures and
                // files come back as "Attached image:" / "Attached file:" lines — cards here, attached again when it is sent.
                if (_session?.Entries.OfType<MessageEntryVM>().LastOrDefault(m => m.IsUser) is { } last && !PastedText.IsLarge(last.Text))
                {
                    var store = _model.Host.AttachmentStoreFor(_session!.Id);
                    Composer.Text = AttachedLines.RecallText(last.Text, AttachedLines.Kept(last.Attachments, store.ImagePath));
                    Composer.CaretIndex = Composer.Text.Length;
                    e.Handled = true;
                }
                break;
        }
    }

    private void Send_Click(object sender, RoutedEventArgs e) => Send();

    private void Send()
    {
        if (_session is not { } session) return;
        // A last correction on the way out, so a prompt typed fast enough to beat the pause is still corrected.
        // (RunAutoCorrect leaves the box alone when the setting is off, or when there is nothing to fix.)
        RunAutoCorrect();
        WithReferenced(session, (text, named) => Deliver(session, text, named));
    }

    /// <summary>
    /// Go on with the prompt and, when its text names pictures and files by path ("Attached image: C:\…", a recalled
    /// prompt), with each one still on disk read to go along as an attachment again (off the UI thread; the lines stay in
    /// the text, so the model has the paths too). A send that waited doesn't go to another chat, or take a prompt edited
    /// meanwhile: the chat says so, and Enter sends it again.
    /// </summary>
    private async void WithReferenced(SessionVM session, Action<string, AttachedLines.Loaded?> go)
    {
        var links = AttachedLines.Referenced(Composer.Text);
        if (links.Count == 0)
        {
            go(ComposedText(), null);
            return;
        }
        if (!_readingReferenced.Add(session.Id)) return;
        var typed = Composer.Text;
        AttachedLines.Loaded loaded;
        try
        {
            loaded = await Task.Run(() => AttachedLines.Load(links, MaxAttachmentBytes));
        }
        finally
        {
            _readingReferenced.Remove(session.Id);
        }
        if (!ReferenceEquals(_session, session))
        {
            session.Note("Not sent: the chat changed while its pictures and files were read. It is still in the box; press Enter to send it.");
            return;
        }
        if (Composer.Text != typed)
        {
            session.Note("Not sent: the prompt changed while its pictures and files were read. Press Enter to send it as it is now.");
            return;
        }
        go(ComposedText(), loaded);
    }

    /// <summary>The attachments that go with the prompt: the chips, then what its lines named (<see cref="WithReferenced"/>,
    /// <see cref="AttachedLines.Attach"/>).</summary>
    private AttachedLines.Outgoing Outgoing(AttachedLines.Loaded? named) =>
        AttachedLines.Attach(_attachments.Select(c => c.Attachment).ToList(), named, ImageTools.ToAttachmentPng);

    /// <summary>After a send that took them: say which lines named nothing that could go, and why.</summary>
    private static void NoteSkipped(SessionVM session, AttachedLines.Outgoing outgoing)
    {
        if (outgoing.Skipped.Count > 0) session.Note(AttachedLines.SkippedNote(outgoing.Skipped, MaxAttachmentBytes));
    }

    private void Deliver(SessionVM session, string text, AttachedLines.Loaded? named)
    {
        var outgoing = Outgoing(named);
        var attachments = outgoing.Attachments;
        // Sending stops a reply being read aloud.
        if (text.Length > 0 || attachments.Count > 0) SpeechReader.Shared.Stop();
        // While the agent works, Enter sends into the running turn: the model reads it at its next step (Vision for macOS
        // 0.21). One that lands after the run ended goes as the next prompt.
        if (session.Running && (text.Length > 0 || attachments.Count > 0))
        {
            if (!_model.Host.AcceptsSteering(session.Id))
            {
                session.Note("The agent is working on a task from its list, which doesn't take messages — press Ctrl+Enter to queue this after it.");
                QueueComposed(session, text, named);
                return;
            }
            if (_model.Host.Steer(session.Id, text, attachments) is null)
            {
                session.Note("The agent is still working; what you typed stays in the box.");
                return;
            }
            _attachments.Clear();
            _links.Clear();
            Composer.Clear();
            SlashPopup.IsOpen = false;
            NoteSkipped(session, outgoing);
            FollowLatest(TranscriptFollow.Event.Sent);
            return;
        }
        if (text.Length == 0 && attachments.Count == 0) return;
        // The chat's first message is waiting on its worktree: what was typed stays in the box.
        if (AgentHost.WorktreeHold(session) is { } hold)
        {
            session.Note(hold);
            ScrollIfPinned();
            return;
        }
        // A Sensitive chat on a model it may not use: say why, and keep what was typed (a command still runs — /sensitive off —
        // but not what sends the conversation to the model: a message, /goal, /compact, /skill new …).
        if (GoesToModel(text) && _model.Host.SensitiveRefusal(session) is { } refusal)
        {
            session.Note(refusal, MessageRole.Error);
            ScrollIfPinned();
            return;
        }
        Composer.Clear();
        _attachments.Clear();
        _links.Clear();
        SlashPopup.IsOpen = false;
        EndRecall();
        FollowLatest(TranscriptFollow.Event.Sent);
        _model.Send(text, session, attachments);
        NoteSkipped(session, outgoing);
        ScrollIfPinned();
    }

    /// <summary>Whether what was typed goes to the chat's model: a message, or a command that sends the conversation.</summary>
    internal static bool GoesToModel(string text) => SlashCommand.Parse(text) switch
    {
        null or SlashCommand.Goal or SlashCommand.Compact => true,
        SlashCommand.Skill { Argument: { } argument } => argument.Split(' ', 2)[0].ToLowerInvariant() is "new" or "generate" or "create",
        _ => false,
    };

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } session) return;
        // Quiet, and the reply that stopping cuts short isn't read out (said first: the turn may end at once).
        SpeechReader.Shared.Stop(hushing: session.Id);
        _model.Host.StopSession(session.Id);
    }

    private void AddTask_Click(object sender, RoutedEventArgs e) => AddToTasks();

    /// <summary>"Add to tasks": what is typed — and the files, pictures and large pastes in the box — goes on this chat's
    /// tasks, after whatever is there, and runs as the chat's next prompt once the work before it is done (at once when the
    /// chat is free).</summary>
    private void AddToTasks()
    {
        if (_session is not { } session) return;
        // Corrected the same way a sent prompt is.
        RunAutoCorrect();
        WithReferenced(session, (text, named) => QueueComposed(session, text, named));
    }

    /// <summary>Put the prompt and what goes with it on the chat's tasks, and clear the box. An empty "Use worktree" code chat's
    /// first message makes the chat's worktree first however it is sent: on a free chat the task would run at once, in the
    /// checkout, so it goes the way Enter sends it.</summary>
    private void QueueComposed(SessionVM session, string text, AttachedLines.Loaded? named)
    {
        if (_model.Host.FirstTaskMakesWorktree(session, text, _attachments.Count > 0 || named is { }, _model.IsCodeMode))
        {
            Deliver(session, text, named);
            return;
        }
        var outgoing = Outgoing(named);
        if (text.Length == 0 && outgoing.Attachments.Count == 0) return;
        if (_model.Host.AddToTasks(session.Id, text, attachments: outgoing.Attachments) is null) return;
        _attachments.Clear();
        _links.Clear();
        Composer.Clear();
        SlashPopup.IsOpen = false;
        NoteSkipped(session, outgoing);
        FollowLatest(TranscriptFollow.Event.Sent);
    }

    /// <summary>
    /// Ctrl+Up / Ctrl+Down in the composer: walk the prompts sent before — this chat's first, then every other chat's,
    /// newest first, each text once. Past the newest, what was being typed comes back; typing over one keeps it.
    /// </summary>
    private void WalkEarlierPrompts(bool older)
    {
        if (_session is not { } session) return;
        _recall ??= new PromptRecall(_model.Host.EarlierPrompts(session.Id), Composer.Text);
        if (_recall.Count == 0)
        {
            RecallLabel.Visibility = Visibility.Collapsed;
            return;
        }
        var moved = older ? _recall.Older() : _recall.Newer();
        if (!moved)
        {
            if (!older) EndRecall();
            return;
        }
        _recalling = true;
        Composer.Text = _recall.Current;
        Composer.CaretIndex = Composer.Text.Length;
        _recalling = false;
        UpdateReferences();
        RecallLabel.Text = _recall.Label ?? "";
        RecallLabel.Visibility = _recall.Label is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateSendState();
    }

    private void EndRecall()
    {
        _recall = null;
        RecallLabel.Visibility = Visibility.Collapsed;
    }

    /// <summary>Drop <paramref name="text"/> into the composer (the Prompts timeline's "Add to composer"), after what is there.</summary>
    public void InsertText(string text)
    {
        if (Composer.Text.Length > 0 && !Composer.Text.EndsWith('\n')) Composer.Text += "\n\n";
        Composer.Text += text;
        FocusComposer();
    }

    /// <summary>Scroll the transcript to an entry and flash it (the Prompts timeline's "Jump to it"): the windowed transcript
    /// moves its window to the entry when it is outside (see <see cref="ShowEntry"/>). False when the chat no longer has it.</summary>
    public bool ScrollToEntry(string entryId) => ShowEntry(entryId);

    private void Suggestion_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Suggestion suggestion || _session is not { } session) return;
        if (suggestion.OpensFolder)
        {
            _model.ChooseProject();
            return;
        }
        FollowLatest(TranscriptFollow.Event.Sent);
        _model.Send(suggestion.Text, session);
    }

    // MARK: - Linked files and folders (issue #3)

    /// <summary>The prompt as it is sent, queued and kept: what is typed, then each linked file and folder by its full path.</summary>
    private string ComposedText() => PromptPaths.Compose(Composer.Text.Trim(), _links.Select(l => l.Path));

    /// <summary>"Mention in Chat" from the code view or a changed-file chip: the file or folder is linked to the prompt.</summary>
    private void MentionInChat(string path)
    {
        LinkPath(path);
        _model.Code.ShowChat = true;
        FocusComposer();
    }

    /// <summary>Link a file or folder to the prompt by its full path (once): a chip in the composer, the path in the prompt.
    /// A pasted path on a network share (<paramref name="pasted"/>) is not looked up: with its server away that would hold
    /// the window for the share's timeout, so it is a folder only when it ends with a separator.</summary>
    private void LinkPath(string path, bool pasted = false)
    {
        if (pasted && PromptPaths.IsNetwork(path))
        {
            PromptPaths.AddLink(_links, path, p => p.EndsWith('\\') || p.EndsWith('/'));
            return;
        }
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }
        PromptPaths.AddLink(_links, full, Directory.Exists);
    }

    private void RemoveLink_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is LinkedPath link) _links.Remove(link);
    }

    private static LinkedPath? LinkOf(object sender) => (sender as FrameworkElement)?.DataContext as LinkedPath;

    private void RevealLinkedPath_Click(object sender, RoutedEventArgs e)
    {
        if (LinkOf(sender) is { } link) ShellIntegration.RevealInExplorer(link.Bare);
    }

    private void CopyLinkedPath_Click(object sender, RoutedEventArgs e) => Copy(LinkOf(sender)?.Path);

    // MARK: - Pictures and files the prompt names by path (Vision for macOS 0.22)

    /// <summary>The cards follow the "Attached image:" / "Attached file:" lines in the box: a card for each one named, in
    /// order; one already showing keeps what it read.</summary>
    private void UpdateReferences()
    {
        _referenceTimer.Stop();
        var links = AttachedLines.Referenced(Composer.Text);
        if (links.Count == _referenced.Count && links.Zip(_referenced).All(p => p.First.Equals(p.Second.Link))) return;
        var keep = _referenced.ToDictionary(c => c.Link);
        _referenced.Clear();
        foreach (var link in links)
        {
            if (keep.TryGetValue(link, out var card))
            {
                _referenced.Add(card);
                continue;
            }
            card = new ReferenceCard(link);
            _referenced.Add(card);
            _ = ReadReferenceAsync(card);
        }
    }

    /// <summary>A card's size and whether it can go (the same look sending takes, <see cref="AttachedLines.Probe"/>), and a
    /// picture's thumbnail, read off the UI thread. A path on a network share is not looked up while it only sits in the
    /// box — text pasted from anywhere would otherwise reach any server it names (as <see cref="LinkPath"/>): it is read
    /// when the prompt is sent.</summary>
    private static async Task ReadReferenceAsync(ReferenceCard card)
    {
        if (PromptPaths.IsNetwork(card.Link.Path))
        {
            card.OnNetwork = true;
            return;
        }
        var probed = await Task.Run(() => AttachedLines.Probe(card.Link, MaxAttachmentBytes));
        if (probed.Problem != AttachedProblem.NotFound) card.Size = AttachmentFormat.Bytes(probed.Bytes);
        card.Problem = probed.Problem;
        // Only a picture that would go is decoded: its header checked, and no larger than an attachment may be.
        if (card.IsImage && probed.Problem is null) card.Thumbnail = await ImageThumbnails.LoadAsync(card.Link.Path, ImageThumbnails.ChipEdge);
    }

    private static ReferenceCard? ReferenceOf(object sender) => (sender as FrameworkElement)?.DataContext as ReferenceCard;

    /// <summary>A card's ×: its line comes out of the prompt.</summary>
    private void RemoveReference_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceOf(sender) is not { } card) return;
        Composer.Text = AttachedLines.Removing(card.Link, Composer.Text);
        Composer.CaretIndex = Composer.Text.Length;
        UpdateReferences();
    }

    private void ReferencePicture_Click(object sender, MouseButtonEventArgs e) => OpenReference_Click(sender, e);

    private void OpenReference_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceOf(sender) is not { Problem: not AttachedProblem.NotFound } card) return;
        if (card.IsImage) ImageViewerWindow.Show(Window.GetWindow(this), card.Link.Path);
        else ShellIntegration.RevealInExplorer(card.Link.Path);
    }

    private void CopyReferencePicture_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceOf(sender) is { IsImage: true } card) ImageClipboard.CopyFile(card.Link.Path);
    }

    private void SaveReferencePicture_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceOf(sender) is { IsImage: true } card) ImageFiles.SaveCopy(Window.GetWindow(this), card.Link.Path);
    }

    private void CopyReferencePath_Click(object sender, RoutedEventArgs e) => Copy(ReferenceOf(sender)?.Link.Path);

    private void RevealReference_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceOf(sender) is { } card) ShellIntegration.RevealInExplorer(card.Link.Path);
    }

    // MARK: - Slash hints

    /// <summary>Commands and skills matching what's typed, while the draft is a bare "/word".</summary>
    private void UpdateSlashHints()
    {
        var text = Composer.Text.Trim().ToLowerInvariant();
        if (_session is null || !text.StartsWith('/') || text.Contains(' ') || text.Contains('\n') || text.Length >= 24 || !Composer.IsKeyboardFocused)
        {
            SlashPopup.IsOpen = false;
            return;
        }
        if (_slashSkillsRevision != _model.Host.SkillsRevision || _slashSkills.Count == 0)
        {
            _slashSkillsRevision = _model.Host.SkillsRevision;
            _slashSkills = _model.Host.Skills(_session);
        }
        var disabled = _model.Config.DisabledSkills;
        var matches = SlashCommand.Catalog.Where(c => c.Usage.StartsWith(text, StringComparison.Ordinal)).ToList();
        matches.AddRange(_slashSkills
            .Where(s => s.UserInvocable && !s.Shadowed && !disabled.Contains(s.Id) && ("/" + s.Slug).StartsWith(text, StringComparison.Ordinal))
            .Take(8)
            .Select(s => new SlashCommand.Info("/" + s.Slug + (s.ArgumentHint is { } hint ? " " + hint : ""),
                $"{(s.Kind == SkillKind.Skill ? "Skill" : s.Kind.Label())}: {TextUtil.Prefix(s.Description, 70)}")));
        SlashList.ItemsSource = matches;
        SlashList.SelectedIndex = matches.Count > 0 ? 0 : -1;
        SlashPopup.IsOpen = matches.Count > 0;
    }

    private void AcceptSlashHint()
    {
        if (SlashList.SelectedItem is not SlashCommand.Info info) return;
        var word = info.Usage.Split(' ')[0];
        Composer.Text = word + " ";
        Composer.CaretIndex = Composer.Text.Length;
        SlashPopup.IsOpen = false;
    }

    private void SlashList_Click(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is SlashCommand.Info info)
        {
            SlashList.SelectedItem = info;
            AcceptSlashHint();
            FocusComposer();
        }
    }

    // MARK: - Gate

    private void Allow_Click(object sender, RoutedEventArgs e) => Answer(true);
    private void Deny_Click(object sender, RoutedEventArgs e) => Answer(false);

    private void Answer(bool allow)
    {
        if (_gate is null || _session is null) return;
        _model.Host.AnswerGate(_session.Id, _gate.Id, allow);
        FocusComposer();
    }

    // MARK: - Menus

    private void ModelMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_model.Spark.Boxes.Any(b => b.Status is null)) _ = _model.Spark.RefreshAsync();
        Menus.Open(Menus.Model(_model, _session), ModelMenuButton, PlacementMode.Top);
    }

    private void Thinking_Click(object sender, RoutedEventArgs e)
    {
        if (_session is { } session) Menus.Open(Menus.Thinking(_model, session), ThinkingButton, PlacementMode.Top);
    }

    private void Skills_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not { } session) return;
        SkillsPopup.Child = new SkillPickerView(_model, session, () => SkillsPopup.IsOpen = false);
        SkillsPopup.Closed += OnSkillsClosed;
        SkillsPopup.IsOpen = true;
    }

    private void OnSkillsClosed(object? sender, EventArgs e)
    {
        SkillsPopup.Closed -= OnSkillsClosed;
        SkillsPopup.Child = null;
        UpdateSkillsButton();
    }

    // MARK: - Attachments

    private void Attach_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Attach files",
            Multiselect = true,
            Filter = "All files|*.*|Images|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.webp|Text and code|*.txt;*.md;*.cs;*.py;*.js;*.ts;*.json;*.log",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        foreach (var path in dialog.FileNames) Stage(path);
        FocusComposer();
    }

    private void RemoveAttachment_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ComposerChip chip) _attachments.Remove(chip);
    }

    /// <summary>Read a file and queue it; images are re-encoded to PNG so any vision model can read them. A folder — or any
    /// file when <paramref name="link"/> (dropped with Alt held) — is linked by its path instead of read.</summary>
    private void Stage(string path, bool link = false)
    {
        try
        {
            var info = new FileInfo(path);
            var staging = PromptPaths.Stage(Directory.Exists(path), info.Exists ? info.Length : null, link, MaxAttachmentBytes);
            if (staging == PromptPaths.Staging.Skip) return;
            if (staging == PromptPaths.Staging.Link)
            {
                LinkPath(path);
                if (info.Exists && !link && info.Length > MaxAttachmentBytes)
                    _session?.Note($"{info.Name} is too large to attach ({info.Length / 1024 / 1024} MB), so it is linked by its path instead: the agent can read the part it needs.");
                return;
            }
            var data = File.ReadAllBytes(path);
            if (FileFilter.IsImage(path) && ImageTools.ToAttachmentPng(data) is { } png)
            {
                Add(new MessageAttachment(AttachmentKind.Image, Path.ChangeExtension(info.Name, ".png"), png));
            }
            else
            {
                // Its path goes with it, so a recalled prompt can name it again ("Attached file: C:\…").
                Add(new MessageAttachment(AttachmentKind.File, info.Name, data) { Source = info.FullName });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session?.Note($"Couldn't attach {Path.GetFileName(path)}: {ex.Message}", MessageRole.Error);
        }
    }

    private void Add(MessageAttachment attachment)
    {
        if (_attachments.Any(c => c.Name == attachment.Name && c.Attachment.Data.AsSpan().SequenceEqual(attachment.Data))) return;
        var chip = new ComposerChip(attachment);
        _attachments.Add(chip);
        _ = ReadAsync(chip);
        if (chip.IsImage) _ = LoadThumbnailAsync(chip);
    }

    /// <summary>A picture's chip shows the picture, small (decoded off the UI thread).</summary>
    private static async Task LoadThumbnailAsync(ComposerChip chip) =>
        chip.Thumbnail = await ImageThumbnails.DecodeAsync(chip.Attachment.Data, ImageThumbnails.ChipEdge);

    /// <summary>Read what is in a file off the UI thread (a PDF page by page, an Office file from its XML, a picture with
    /// OCR), so the chip can say what will be sent and the message goes out without the wait.</summary>
    private async Task ReadAsync(ComposerChip chip)
    {
        if (chip.Attachment.Digest is not null)
        {
            RefreshChipDeliveries();
            return;
        }
        var original = chip.Attachment;
        var digested = await Task.Run(() => AttachmentReader.Digested(original));
        // Edited or removed meanwhile: the newer state stands.
        if (!ReferenceEquals(chip.Attachment, original)) return;
        chip.Attachment = digested;
        RefreshChipDeliveries();
    }

    /// <summary>Each chip's "sent as …" for the route in use now, with the parts a long file will go in.</summary>
    private void RefreshChipDeliveries()
    {
        if (_attachments.Count == 0) return;
        // This chat's own model and window, as PrepareAttachmentsAsync will use them (not the app's primary).
        var profile = _model.Host.ChatRoute(_session);
        var route = _model.Host.AttachmentRouteFor(profile);
        var readable = _attachments.Count(c => c.Attachment.Kind == AttachmentKind.File && c.Attachment.Digest?.Readable == true);
        var budget = new AttachmentBudget(_model.Host.ContextLimit(profile), Math.Max(1, readable));
        foreach (var chip in _attachments)
        {
            if (chip.IsReading)
            {
                chip.Delivery = "";
                continue;
            }
            var parts = chip.Attachment.Kind == AttachmentKind.File ? chip.PartCount(budget) : 1;
            chip.Delivery = AttachmentWire.Delivery(chip.Attachment, route, parts).Label();
        }
    }

    // MARK: - Large pastes

    /// <summary>A paste over 400 lines or 20,000 characters goes in as a "Pasted text" chip, not as text in the box.</summary>
    private void OnComposerPasting(object sender, DataObjectPastingEventArgs e)
    {
        // A picture pasted with the context menu or Shift+Insert: Ctrl+V is handled on the way down, but every paste
        // route lands here, and without this one an image would appear to do nothing at all.
        if (_model.Config.PasteAttachmentsEnabled && AttachFromDataObject(e.DataObject))
        {
            e.CancelCommand();
            return;
        }
        if (!e.DataObject.GetDataPresent(DataFormats.UnicodeText, autoConvert: true)) return;
        if (e.DataObject.GetData(DataFormats.UnicodeText, autoConvert: true) is not string text) return;
        if (PastedText.IsLarge(text))
        {
            e.CancelCommand();
            AddPasted(text);
            return;
        }
        // Several full paths, one per line (Explorer's "Copy as path"), that are all there: linked, not pasted as text.
        if (PromptPaths.PasteLinks(text, p => File.Exists(p) || Directory.Exists(p)) is { } paths)
        {
            e.CancelCommand();
            foreach (var path in paths) LinkPath(path, pasted: true);
        }
    }

    /// <summary>
    /// Attach a picture or files from a paste's data object. Only when there is no plain text to paste instead: copying
    /// text often also offers a rendered bitmap (rich-text editors do), and pasting prose must never turn into an
    /// attachment. Ctrl+V with a picture keeps its own path, which prefers the picture over the text.
    /// </summary>
    private bool AttachFromDataObject(IDataObject? data)
    {
        if (data is null) return false;
        try
        {
            if (data.GetDataPresent(DataFormats.UnicodeText, autoConvert: true)
                && data.GetData(DataFormats.UnicodeText, autoConvert: true) is string text && text.Length > 0)
                return false;

            if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
            {
                foreach (var path in paths) Stage(path);
                FocusComposer();
                return true;
            }
            if (data.GetDataPresent(DataFormats.Bitmap) && data.GetData(DataFormats.Bitmap, autoConvert: true) is BitmapSource image
                && ImageTools.ToAttachmentPng(image) is { } png)
            {
                AddPastedImage(png);
                return true;
            }
        }
        catch (ExternalException)
        {
            // Another app holds the clipboard; let the normal paste go ahead.
        }
        return false;
    }

    private void OnComposerDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.UnicodeText, autoConvert: true) is string text && PastedText.IsLarge(text))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnComposerDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.UnicodeText, autoConvert: true) is not string text || !PastedText.IsLarge(text)) return;
        e.Handled = true;
        AddPasted(text);
    }

    /// <summary>Queue a large block of text as an attachment.</summary>
    internal void AddPasted(string text)
    {
        var names = _attachments.Select(c => c.Name).Concat(SentNames());
        Add(PastedText.Attachment(text, names));
        FocusComposer();
    }

    /// <summary>Names of the attachments this chat already sent, so a new paste gets a name of its own.</summary>
    private IEnumerable<string> SentNames() =>
        _session?.Entries.OfType<MessageEntryVM>().SelectMany(m => m.Attachments).Select(a => a.Name) ?? [];

    private void EditPasted_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ComposerChip { IsPasted: true } chip) return;
        var current = chip.Attachment.Digest?.Text ?? TextUtil.Utf8NoBom.GetString(chip.Attachment.Data);
        if (TextViewerWindow.Edit(Window.GetWindow(this), "Pasted text", current) is not { } edited || edited == current) return;
        if (edited.Trim().Length == 0)
        {
            _attachments.Remove(chip);
            return;
        }
        chip.Attachment = AttachmentReader.Pasted(edited, chip.Name);
        RefreshChipDeliveries();
    }

    private void ShowAllText_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MessageEntryVM message)
            TextViewerWindow.View(Window.GetWindow(this), $"Your message · {AttachmentFormat.Count(AttachmentFormat.LineCount(message.Text), "line", "lines")}", message.Text);
    }

    /// <summary>Paste — Ctrl+V, Shift+Insert or the context menu — with a picture or files on the clipboard attaches them
    /// instead of pasting text; text pastes as always (a very large block as a chip, OnComposerPasting).</summary>
    private void OnComposerPasteCommand(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Command == ApplicationCommands.Paste && PasteAttachments()) e.Handled = true;
    }

    /// <summary>The context menu's Paste is on for a picture or files too, not only for text.</summary>
    private void OnComposerCanPaste(object sender, CanExecuteRoutedEventArgs e)
    {
        if (e.Command != ApplicationCommands.Paste || Composer.IsReadOnly || !ClipboardHasAttachments()) return;
        e.CanExecute = true;
        e.Handled = true;
    }

    private static bool ClipboardHasAttachments()
    {
        try
        {
            return Clipboard.ContainsFileDropList() || Clipboard.ContainsImage()
                || PictureClipboardFormats.Any(Clipboard.ContainsData);
        }
        catch (ExternalException)
        {
            return false;
        }
    }


    /// <summary>
    /// Ctrl+V with pictures or files on the clipboard attaches them instead of pasting text.
    /// Handles every format an app puts a picture in: a bitmap (a screenshot, a copied image), a copied picture
    /// <em>file</em> (PNG, JPEG, GIF, BMP, TIFF, WebP), an HTML fragment that carries an image (what a copied web page
    /// gives), and several at once. Falls back to a plain text paste when there is no picture, so Ctrl+V never loses text.
    /// </summary>
    private bool PasteAttachments()
    {
        if (!_model.Config.PasteAttachmentsEnabled) return false;

        // Several items at once: a copy from File Explorer, and some apps, put files on the drop list.
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var paths = Clipboard.GetFileDropList().Cast<string>().ToList();
                if (paths.Count > 0)
                {
                    foreach (var path in paths) Stage(path);
                    FocusComposer();
                    return true;
                }
            }
        }
        catch (ExternalException)
        {
            // Another app holds the clipboard; try the other shapes, then fall through to a normal paste.
        }

        // A picture on the clipboard as a bitmap: a screenshot, or an image copied out of an app.
        if (Clipboard.ContainsImage())
        {
            try
            {
                if (Clipboard.GetImage() is { } image && ImageTools.ToAttachmentPng(image) is { } png)
                {
                    AddPastedImage(png);
                    return true;
                }
            }
            catch (ExternalException) { }
        }

        // A picture file copied from Explorer, or an image some apps leave in the drop list only.
        try
        {
            foreach (var format in PictureClipboardFormats)
            {
                if (!Clipboard.ContainsData(format) || Clipboard.GetData(format) is not { } data) continue;
                if (data is byte[] bytes && ImageTools.ToAttachmentPng(bytes) is { } fromFile)
                {
                    AddPastedImage(fromFile);
                    return true;
                }
            }
        }
        catch (ExternalException) { }

        // An image inside a copied HTML fragment (a copied web page or rich-text editor).
        try
        {
            if (Clipboard.ContainsData(DataFormats.Html) && Clipboard.GetData(DataFormats.Html) is string html
                && HtmlImage.Url(html) is { } url && HtmlImage.Png(url) is { } pngFromHtml)
            {
                AddPastedImage(pngFromHtml);
                return true;
            }
        }
        catch (ExternalException) { }

        return false;
    }

    /// <summary>The clipboard formats that carry a picture file's bytes.</summary>
    private static readonly string[] PictureClipboardFormats =
    [
        "PNG", "image/png", "JFIF", "JPEG", "GIF", "GIF+HTML", "image/gif", "Bitmap", "TIFF", "image/tiff",
    ];

    /// <summary>Attach a picture the user pasted, named like the others so several stay apart.</summary>
    private void AddPastedImage(byte[] png)
    {
        var index = _attachments.Count(a => a.Name.StartsWith("pasted-image", StringComparison.Ordinal)) + 1;
        Add(new MessageAttachment(AttachmentKind.Image, $"pasted-image-{index}.png", png));
        FocusComposer();
    }

    protected override void OnDragEnter(DragEventArgs e)
    {
        base.OnDragEnter(e);
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        DropHint.Visibility = Visibility.Visible;
    }

    /// <summary>A drop links its files when Alt is held and the source allows a link; otherwise they are copied in as usual.</summary>
    private static bool DropLinks(DragEventArgs e) =>
        (e.KeyStates & DragDropKeyStates.AltKey) != 0 && (e.AllowedEffects & DragDropEffects.Link) != 0;

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        // Alt links what is dropped (as Explorer's Alt makes a shortcut): the cursor says so.
        e.Effects = !e.Data.GetDataPresent(DataFormats.FileDrop) || _session is not { Running: false } ? DragDropEffects.None
            : DropLinks(e) ? DragDropEffects.Link : DragDropEffects.Copy;
        e.Handled = true;
    }

    protected override void OnDragLeave(DragEventArgs e)
    {
        base.OnDragLeave(e);
        DropHint.Visibility = Visibility.Collapsed;
    }

    protected override void OnDrop(DragEventArgs e)
    {
        base.OnDrop(e);
        DropHint.Visibility = Visibility.Collapsed;
        if (_session is not { Running: false } || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        var link = DropLinks(e);
        foreach (var path in paths) Stage(path, link);
        FocusComposer();
    }

    // MARK: - Transcript interactions

    private void ToolHeader_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ToolEntryVM { HasOutput: true, IsFinished: true } tool)
        {
            ReaderToggled(opening: !tool.IsExpanded);
            tool.IsExpanded = !tool.IsExpanded;
        }
    }

    private void Compaction_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CompactionEntryVM note)
        {
            ReaderToggled(opening: !note.IsExpanded);
            note.IsExpanded = !note.IsExpanded;
        }
    }

    private void ToolImage_Click(object sender, MouseButtonEventArgs e) => OpenToolImage_Click(sender, e);

    private void OpenToolImage_Click(object sender, RoutedEventArgs e)
    {
        if (ToolPicture(sender) is { } image) ImageViewerWindow.Show(Window.GetWindow(this), image);
    }

    private void CopyToolImage_Click(object sender, RoutedEventArgs e)
    {
        if (ToolPicture(sender) is { } image) ImageClipboard.Copy(image);
    }

    /// <summary>A tool's picture whole, as it captured it, while its card still keeps it (the newest few do); else the
    /// thumbnail the transcript shows.</summary>
    private BitmapSource? ToolPicture(object sender)
    {
        if ((sender as FrameworkElement)?.DataContext is not BitmapSource thumbnail) return null;
        var original = _session?.Entries.OfType<ToolEntryVM>().Select(t => t.OriginalOf(thumbnail)).FirstOrDefault(o => o is not null);
        return original is not null && ImageTools.Load(original) is { } whole ? whole : thumbnail;
    }

    // MARK: - Pictures in messages and chips

    /// <summary>Where a sent picture is kept with the open chat; null when it is gone.</summary>
    private string? BadgePicturePath(object sender) =>
        (sender as FrameworkElement)?.DataContext is AttachmentBadge { HasPreview: true } badge && _session is { } session
            ? _model.Host.AttachmentStoreFor(session.Id).ImagePath(badge.Preview!)
            : null;

    /// <summary>A sent picture's thumbnail, decoded off the UI thread; none (just its badge) when the file is gone.</summary>
    private async void BadgePicture_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Border { Child: Image picture } border || border.DataContext is not AttachmentBadge { HasPreview: true } badge) return;
        if (picture.Source is not null) return;
        var image = BadgePicturePath(sender) is { } path ? await ImageThumbnails.LoadAsync(path, ImageThumbnails.MessageEdge) : null;
        // Its row may have been reused for another message meanwhile.
        if (!ReferenceEquals(border.DataContext, badge)) return;
        if (image is null) border.Visibility = Visibility.Collapsed;
        else picture.Source = image;
    }

    private void BadgePicture_Click(object sender, MouseButtonEventArgs e) => OpenBadgePicture_Click(sender, e);

    private void OpenBadgePicture_Click(object sender, RoutedEventArgs e)
    {
        if (BadgePicturePath(sender) is { } path) ImageViewerWindow.Show(Window.GetWindow(this), path);
    }

    private void CopyBadgePicture_Click(object sender, RoutedEventArgs e)
    {
        if (BadgePicturePath(sender) is { } path) ImageClipboard.CopyFile(path);
    }

    private void SaveBadgePicture_Click(object sender, RoutedEventArgs e)
    {
        if (BadgePicturePath(sender) is { } path) ImageFiles.SaveCopy(Window.GetWindow(this), path);
    }

    private static ComposerChip? PictureChipOf(object sender) =>
        (sender as FrameworkElement)?.DataContext is ComposerChip { IsImage: true } chip ? chip : null;

    private void ChipPicture_Click(object sender, MouseButtonEventArgs e) => OpenChipPicture_Click(sender, e);

    private void OpenChipPicture_Click(object sender, RoutedEventArgs e)
    {
        if (PictureChipOf(sender) is { } chip && ImageTools.Load(chip.Attachment.Data) is { } image)
            ImageViewerWindow.Show(Window.GetWindow(this), image, chip.Name);
    }

    private void CopyChipPicture_Click(object sender, RoutedEventArgs e)
    {
        if (PictureChipOf(sender) is { } chip && ImageTools.Load(chip.Attachment.Data) is { } image) ImageClipboard.Copy(image);
    }

    private void SaveChipPicture_Click(object sender, RoutedEventArgs e)
    {
        if (PictureChipOf(sender) is { } chip) ImageFiles.Save(Window.GetWindow(this), chip.Name, chip.Attachment.Data);
    }

    /// <summary>A file card's right-click (one attached from the disk): its full path.</summary>
    private static string? ChipSourceOf(object sender) => ((sender as FrameworkElement)?.DataContext as ComposerChip)?.Source;

    private void CopyChipPath_Click(object sender, RoutedEventArgs e) => Copy(ChipSourceOf(sender));

    private void RevealChip_Click(object sender, RoutedEventArgs e)
    {
        if (ChipSourceOf(sender) is { } path) ShellIntegration.RevealInExplorer(path);
    }

    private static ToolEntryVM? ToolOf(object sender) => (sender as FrameworkElement)?.DataContext as ToolEntryVM;

    private void CopyToolOutput_Click(object sender, RoutedEventArgs e) => Copy(ToolOf(sender)?.Output);
    private void CopyToolPreview_Click(object sender, RoutedEventArgs e) => Copy(ToolOf(sender)?.Preview);

    private void CopyCompaction_Click(object sender, RoutedEventArgs e) =>
        Copy(((sender as FrameworkElement)?.DataContext as CompactionEntryVM)?.Summary);

    private static void Copy(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); } catch (Exception) { }
    }

    /// <summary>The file a read/write/edit card is about, resolved against the chat's project.</summary>
    private string? ToolPath(ToolEntryVM? tool)
    {
        if (tool is null || tool.Name is not ("read_file" or "write_file" or "edit") || tool.Preview.Length == 0) return null;
        var preview = tool.Preview.Trim().Trim('"');
        try
        {
            if (Path.IsPathRooted(preview)) return Path.GetFullPath(preview);
            // (A chat without a project works in its scratch folder.)
            return _session?.WorkingFolder is { } root ? Path.GetFullPath(Path.Combine(root, preview)) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private void OpenToolFile_Click(object sender, RoutedEventArgs e)
    {
        if (ToolPath(ToolOf(sender)) is { } path) Reveal(path);
    }

    private void RevealToolFile_Click(object sender, RoutedEventArgs e)
    {
        if (ToolPath(ToolOf(sender)) is { } path) ShellIntegration.RevealInExplorer(path);
    }

    private void Reveal(string path)
    {
        _model.Mode = WorkspaceMode.Code;
        if (_model.Project is null && _session?.WorkspacePath is { } root) _model.OpenProject(root, activateSession: false);
        _model.Code.Reveal(path);
    }

    private static ChangedFileChip? ChipOf(object sender) => (sender as FrameworkElement)?.DataContext as ChangedFileChip;

    private void ChangedFile_Click(object sender, RoutedEventArgs e)
    {
        if (ChipOf(sender) is { } chip) Reveal(chip.Path);
    }

    private void RevealChangedFile_Click(object sender, RoutedEventArgs e)
    {
        if (ChipOf(sender) is { } chip) ShellIntegration.RevealInExplorer(chip.Path);
    }

    private void CopyChangedFile_Click(object sender, RoutedEventArgs e) => Copy(ChipOf(sender)?.Path);

    private void MentionChangedFile_Click(object sender, RoutedEventArgs e)
    {
        if (ChipOf(sender) is { } chip) MentionInChat(chip.Path);
    }
}

/// <summary>An opener on an empty chat.</summary>
public sealed record Suggestion(string Glyph, string Text, bool OpensFolder = false);

/// <summary>A changed-file chip under the transcript.</summary>
public sealed record ChangedFileChip(string Path, string Name, Brush Tint, string Tooltip);

/// <summary>The one steady "working" row at the end of the transcript while a turn runs (Vision for macOS 0.22): what the agent
/// is doing (the tool running, a retry, thinking) and how long the turn has taken, and a live tail of its reasoning. It changes
/// its words as tools come and go instead of a spinner on every card; the icon stays still and the row redraws once a second.</summary>
public sealed partial class ThinkingFooter : ObservableObject
{
    private SessionVM? _session;
    private readonly DispatcherTimer _timer;

    [ObservableProperty] private bool _isVisible;
    [ObservableProperty] private string _headline = "Working…";
    [ObservableProperty] private string? _elapsed;
    [ObservableProperty] private string? _tail;

    public ThinkingFooter()
    {
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => UpdateText(), Dispatcher.CurrentDispatcher);
        _timer.Stop();
    }

    public SessionVM? Session
    {
        get => _session;
        set
        {
            if (_session is not null)
            {
                _session.PropertyChanged -= OnChanged;
                _session.Entries.CollectionChanged -= OnEntries;
            }
            _session = value;
            if (_session is not null)
            {
                _session.PropertyChanged += OnChanged;
                _session.Entries.CollectionChanged += OnEntries;
            }
            Refresh();
        }
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionVM.Running) or nameof(SessionVM.Stopping) or nameof(SessionVM.Activity)
            or nameof(SessionVM.Reasoning) or nameof(SessionVM.RunningTool) or nameof(SessionVM.Retry))
            Refresh();
    }

    private void OnEntries(object? sender, NotifyCollectionChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        // Shown for the whole turn, whatever runs in it: one row that stays, not one that comes and goes with each tool.
        IsVisible = _session is { Running: true };
        if (IsVisible) _timer.Start(); else _timer.Stop();
        UpdateText();
    }

    private void UpdateText()
    {
        if (_session is not { } session) return;
        var now = DateTimeOffset.Now;
        Headline = HeadlineFor(session, now);
        Elapsed = session.RunStarted is { } started ? (now - started).FormattedDuration() : null;
        var reasoning = session.Reasoning;
        Tail = reasoning.Length == 0 ? null : TextUtil.Suffix(reasoning, 400).Replace('\n', ' ').Trim();
    }

    /// <summary>What the row says: stopping, a retry's countdown, the host's activity line, the tool running ("Read
    /// src/App.cs"), seconds of thinking, or "Working…".</summary>
    internal static string HeadlineFor(SessionVM session, DateTimeOffset now)
    {
        if (session.Stopping) return "Stopping…";
        if (session.Retry is { } retry)
        {
            var wait = (int)Math.Ceiling((retry.NextAttempt - now).TotalSeconds);
            var when = wait > 0 ? $"retrying in {wait}s" : "retrying now";
            return $"Model unavailable ({retry.Reason}) — {when} · attempt {retry.Attempt + 1}. Stop to give up.";
        }
        if (session.Activity is { } activity) return activity;
        if (session.RunningTool is { } tool) return RunningLabel(tool);
        if (session.Reasoning.Length > 0 && session.ReasoningStarted is { } started)
            return $"Thinking… {(int)(now - started).TotalSeconds}s";
        return "Working…";
    }

    /// <summary>"Read src/App.cs": the tool running and what it works on, on one line.</summary>
    internal static string RunningLabel(ToolEntryVM tool)
    {
        var preview = TextUtil.Prefix(tool.Preview.Replace('\n', ' ').Trim(), 120);
        return tool.IsSkill || preview.Length == 0 ? tool.Label : $"{tool.Label} {preview}";
    }
}

/// <summary>The "Files changed" chips at the end of the transcript.</summary>
public sealed partial class FilesFooter : ObservableObject
{
    private SessionVM? _session;

    public ObservableCollection<ChangedFileChip> Files { get; } = [];
    [ObservableProperty] private bool _isVisible;

    public SessionVM? Session
    {
        get => _session;
        set
        {
            if (_session is not null) _session.ChangedFiles.CollectionChanged -= OnChanged;
            _session = value;
            if (_session is not null) _session.ChangedFiles.CollectionChanged += OnChanged;
            Rebuild();
        }
    }

    private void OnChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rebuild();

    private void Rebuild()
    {
        Files.Clear();
        if (_session is { } session)
        {
            foreach (var change in session.ChangedFiles)
            {
                var name = session.WorkspacePath is { } root && change.Path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                    ? Path.GetRelativePath(root, change.Path)
                    : Path.GetFileName(change.Path);
                var (key, fallback, label) = change.Kind switch
                {
                    FileChangeKind.Created => ("SystemFillColorSuccessBrush", Colors.SeaGreen, "created"),
                    FileChangeKind.Deleted => ("SystemFillColorCriticalBrush", Colors.IndianRed, "deleted"),
                    _ => ("SystemFillColorCautionBrush", Colors.DarkOrange, "modified"),
                };
                Files.Add(new ChangedFileChip(change.Path, name, ThemeService.Brush(key, fallback), $"{change.Path} — {label}"));
            }
        }
        IsVisible = Files.Count > 0;
    }
}

using System.ComponentModel;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views;

/// <summary>The Knowledge Packs window (Ctrl+Shift+J; Vision for macOS's KnowledgePacksSheet): what the user's private models
/// should know (facts) and how they should answer (behaviours), shared with Periscope. Facts the chat's model proposed wait here
/// for the user to confirm; only confirmed facts reach chats and Periscope. "Make My Own Model…" picks a .gguf and starts the
/// Model Workshop in the open chat with the selected pack. The pack files are read and written off the UI thread.</summary>
public sealed class KnowledgePacksWindow : Window
{
    private readonly AppModel _model;
    private AgentHost Host => _model.Host;
    private AppConfig Config => _model.Config;

    private readonly ListBox _packList = new() { BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent };
    private readonly TextBox _newPack = Ui.Field(placeholder: "New pack", width: 150);
    private readonly ContentControl _detail = new() { Focusable = false };
    private readonly TextBlock _error = Ui.Status("", "SystemFillColorCriticalBrush");

    private List<(KnowledgePack Pack, KnowledgePack.SummaryInfo Summary)> _packs = [];
    private string? _selected;
    private string _filter = "proposed";
    private List<JsonObject> _facts = [];
    private string _newFact = "";
    private bool _refreshing;
    /// <summary>Each read of the packs or the facts takes a number: one that lands after a later one started is dropped, so the
    /// window always shows the latest.</summary>
    private int _packsRead, _factsRead;

    public KnowledgePacksWindow(AppModel model)
    {
        _model = model;
        Title = "Knowledge Packs";
        Width = 900;
        Height = 600;
        MinWidth = 720;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");

        // Header
        var header = new DockPanel { Margin = new Thickness(18, 14, 18, 12) };
        var done = Ui.Button("Done", Close);
        done.IsCancel = true;
        DockPanel.SetDock(done, Dock.Right);
        header.Children.Add(done);
        var folder = Ui.Button("Open Folder", OpenFolder, tooltip: "The selected pack's folder (or the packs' folder) in Explorer");
        folder.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(folder, Dock.Right);
        header.Children.Add(folder);
        var workshop = Ui.Button("Make My Own Model…", StartWorkshop, accent: true,
            tooltip: "Pick a model file (.gguf); the chat's model walks you through making your own version of it with these packs, using Periscope");
        workshop.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(workshop, Dock.Right);
        header.Children.Add(workshop);
        var glyph = Ui.Glyph(Icons.Library, 18, "AccentTextFillColorPrimaryBrush");
        glyph.Margin = new Thickness(0, 0, 10, 0);
        DockPanel.SetDock(glyph, Dock.Left);
        header.Children.Add(glyph);
        var title = Ui.Subtitle("Knowledge Packs");
        title.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(title);

        // Left: the packs, and a new one
        _packList.SelectionChanged += (_, _) =>
        {
            if (_refreshing || _packList.SelectedItem is not ListBoxItem { Tag: string id }) return;
            _selected = id;
            _ = LoadFactsAsync();
        };
        var addPack = Ui.Button("Add", CreatePack);
        addPack.Margin = new Thickness(6, 0, 0, 0);
        _newPack.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            CreatePack();
        };
        var newRow = new DockPanel { Margin = new Thickness(8) };
        DockPanel.SetDock(addPack, Dock.Right);
        newRow.Children.Add(addPack);
        newRow.Children.Add(_newPack);
        var left = new DockPanel { Width = 250 };
        DockPanel.SetDock(newRow, Dock.Bottom);
        left.Children.Add(newRow);
        left.Children.Add(new ScrollViewer { Content = _packList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var leftEdge = new Border { Child = left, BorderThickness = new Thickness(0, 0, 1, 0) };
        leftEdge.SetResourceReference(Border.BorderBrushProperty, "DividerStrokeColorDefaultBrush");
        leftEdge.SetResourceReference(Border.BackgroundProperty, "LayerFillColorDefaultBrush");

        var body = new DockPanel();
        DockPanel.SetDock(leftEdge, Dock.Left);
        body.Children.Add(leftEdge);
        body.Children.Add(new Border { Child = _detail, Padding = new Thickness(20, 14, 20, 12) });

        _error.Margin = new Thickness(18, 6, 18, 6);
        _error.Visibility = Visibility.Collapsed;

        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var rule = Ui.Divider();
        DockPanel.SetDock(rule, Dock.Top);
        root.Children.Add(rule);
        DockPanel.SetDock(_error, Dock.Bottom);
        root.Children.Add(_error);
        root.Children.Add(body);
        Content = root;

        Host.PropertyChanged += OnHostChanged;
        Closed += (_, _) => Host.PropertyChanged -= OnHostChanged;
        Loaded += (_, _) => _ = ReloadAsync();
    }

    private KnowledgePack? Pack => _packs.FirstOrDefault(p => p.Pack.Id == _selected).Pack;

    // What the window shows, for tests: the packs' names, the selected pack, and the facts under the filter.
    internal IReadOnlyList<string> ShownPacks => _packs.Select(p => p.Summary.Name).ToList();
    internal string? ShownPack => Pack?.Name;
    internal IReadOnlyList<string> ShownFacts => _facts.Select(f => KnowledgeJson.Str(f, "statement")).ToList();
    internal IReadOnlyList<string> ShownFactIds => _facts.Select(f => KnowledgeJson.Str(f, "id")).ToList();
    internal string? ShownError => _error.Visibility == Visibility.Visible ? _error.Text : null;

    /// <summary>Show the facts with this status ("proposed", "confirmed" or "rejected").</summary>
    internal Task ShowFiltered(string status)
    {
        _filter = status;
        return LoadFactsAsync();
    }

    /// <summary>Read the packs again (tests; the window does it by itself when a pack changes from the app).</summary>
    internal Task RefreshAsync() => ReloadAsync();

    private void OnHostChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A chat taught something, or the agent added to a pack.
        if (e.PropertyName == nameof(AgentHost.KnowledgeRevision)) _ = ReloadAsync();
    }

    private void ShowError(string? text)
    {
        _error.Text = text ?? "";
        _error.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    // MARK: - Loading

    private async Task ReloadAsync()
    {
        var roots = Config.KnowledgeRoots;
        var read = ++_packsRead;
        List<(KnowledgePack, KnowledgePack.SummaryInfo)> packs;
        try
        {
            packs = await Task.Run(() => KnowledgePacks.List(roots).Select(p => (p, p.Summary())).ToList());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowError(error.Message);
            return;
        }
        if (read != _packsRead) return;
        _packs = packs;
        if (_selected is null || _packs.All(p => p.Pack.Id != _selected))
            _selected = (_packs.FirstOrDefault(p => p.Summary.Name == Config.DefaultPackName).Pack ?? _packs.FirstOrDefault().Pack)?.Id;
        RenderList();
        await LoadFactsAsync();
    }

    private async Task LoadFactsAsync()
    {
        var pack = Pack;
        var filter = _filter;
        var read = ++_factsRead;
        var facts = pack is null ? [] : await Task.Run(() => pack.AllFacts().Where(f => KnowledgeJson.StrOrNull(f, "status") == filter).Reverse().ToList());
        if (read != _factsRead) return;
        _facts = facts;
        RenderDetail();
    }

    // MARK: - The list

    private void RenderList()
    {
        _refreshing = true;
        _packList.Items.Clear();
        foreach (var (pack, s) in _packs)
        {
            var name = new StackPanel { Orientation = Orientation.Horizontal };
            name.Children.Add(Ui.Text(s.Name, 13, FontWeights.Medium, wrap: false));
            if (s.Name == Config.DefaultPackName)
            {
                var label = Ui.Secondary("default", 10.5);
                label.Margin = new Thickness(6, 2, 0, 0);
                name.Children.Add(label);
            }
            var counts = Ui.Text($"{s.ConfirmedFacts} facts · {s.Behaviours} behaviours" + (s.ProposedFacts > 0 ? $" · {s.ProposedFacts} to confirm" : ""), 11.5,
                brushKey: s.ProposedFacts > 0 ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
            var item = new ListBoxItem
            {
                Tag = pack.Id,
                Content = new StackPanel { Margin = new Thickness(6, 4, 6, 4), Children = { name, counts } },
                IsSelected = pack.Id == _selected,
            };
            var menu = new ContextMenu();
            var makeDefault = new MenuItem { Header = "Make Default" };
            makeDefault.Click += (_, _) =>
            {
                Config.KnowledgeDefaultPack = s.Name;
                _ = ReloadAsync();
            };
            menu.Items.Add(makeDefault);
            var reveal = new MenuItem { Header = "Show in Explorer" };
            reveal.Click += (_, _) => ShellIntegration.RevealInExplorer(pack.Folder);
            menu.Items.Add(reveal);
            item.ContextMenu = menu;
            _packList.Items.Add(item);
        }
        _refreshing = false;
    }

    // MARK: - The selected pack

    private void RenderDetail()
    {
        if (Pack is not { } pack)
        {
            var empty = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 440 };
            var heading = Ui.Subtitle("No pack selected");
            heading.HorizontalAlignment = HorizontalAlignment.Center;
            empty.Children.Add(heading);
            var hint = Ui.Secondary($"“Teach This Answer to My Models” on a reply, or /teach in a chat, starts “{Config.DefaultPackName}”.", 12.5);
            hint.TextAlignment = TextAlignment.Center;
            hint.Margin = new Thickness(0, 8, 0, 0);
            empty.Children.Add(hint);
            _detail.Content = empty;
            return;
        }

        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var segments = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (label, value) in new[] { ("To confirm", "proposed"), ("Confirmed", "confirmed"), ("Rejected", "rejected") })
        {
            var segment = new RadioButton { Content = label, GroupName = "KnowledgeFilter", IsChecked = _filter == value, Tag = value };
            segment.SetResourceReference(StyleProperty, "Segment");
            segment.Checked += (_, _) =>
            {
                if (_filter == value) return;
                _filter = value;
                _ = LoadFactsAsync();
            };
            segments.Children.Add(segment);
        }
        var segmentHost = new Border { Child = segments, VerticalAlignment = VerticalAlignment.Center };
        segmentHost.SetResourceReference(StyleProperty, "SegmentHost");
        DockPanel.SetDock(segmentHost, Dock.Right);
        top.Children.Add(segmentHost);
        var path = Ui.Secondary($"v{pack.Version} · {pack.Folder}", 11.5);
        path.TextTrimming = TextTrimming.CharacterEllipsis;
        path.TextWrapping = TextWrapping.NoWrap;
        top.Children.Add(Ui.Stack(Ui.Text(pack.Name, 15, FontWeights.SemiBold), path));

        var panel = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);

        if (_filter == "proposed" && _facts.Count > 0)
        {
            var proposedRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var confirmAll = Ui.Button("Confirm All", () => SetStatus("confirmed", _facts.Select(f => KnowledgeJson.Str(f, "id")).Where(id => id.Length > 0).ToList()));
            DockPanel.SetDock(confirmAll, Dock.Right);
            proposedRow.Children.Add(confirmAll);
            var note = Ui.Secondary("Proposed by your teacher model or an import. Only confirmed facts reach chats and Periscope.", 11.5);
            note.VerticalAlignment = VerticalAlignment.Center;
            proposedRow.Children.Add(note);
            DockPanel.SetDock(proposedRow, Dock.Top);
            panel.Children.Add(proposedRow);
        }

        // Bottom: add a fact, and what Periscope does with a pack.
        var footer = Ui.Secondary("Periscope tests packs against your models and trains them in (Periscope › Strands, or ask a chat to use the " +
                                  "periscope tool). Python: `from periscope.packs import PackStore`.", 11.5);
        footer.Margin = new Thickness(0, 8, 0, 0);
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);
        var factField = Ui.Field(_newFact, placeholder: "Add a fact, e.g. “In Godot 4, CharacterBody2D replaces KinematicBody2D.”");
        factField.TextChanged += (_, _) => _newFact = factField.Text;
        var addFact = Ui.Button("Add Fact", () => AddFact(factField.Text));
        addFact.Margin = new Thickness(6, 0, 0, 0);
        factField.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            AddFact(factField.Text);
        };
        var addRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(addFact, Dock.Right);
        addRow.Children.Add(addFact);
        addRow.Children.Add(factField);
        DockPanel.SetDock(addRow, Dock.Bottom);
        panel.Children.Add(addRow);

        var rows = new StackPanel();
        foreach (var fact in _facts) rows.Children.Add(FactRow(fact));
        if (_facts.Count == 0)
        {
            rows.Children.Add(Ui.Secondary(_filter == "proposed"
                ? "Nothing waiting. /teach in a chat has the model propose facts from it."
                : $"No {_filter} facts.", 12.5));
        }
        panel.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        _detail.Content = panel;
    }

    private UIElement FactRow(JsonObject fact)
    {
        var id = KnowledgeJson.Str(fact, "id");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        void Add(string label, string status)
        {
            var button = Ui.Button(label, () => SetStatus(status, [id]));
            button.Margin = new Thickness(6, 0, 0, 0);
            buttons.Children.Add(button);
        }
        if (_filter != "confirmed") Add("Confirm", "confirmed");
        if (_filter != "rejected") Add("Reject", "rejected");
        else Add("Back to proposed", "proposed");
        var statement = new TextBox { Text = KnowledgeJson.Str(fact, "statement"), TextWrapping = TextWrapping.Wrap };
        statement.SetResourceReference(StyleProperty, "SelectableText");
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        DockPanel.SetDock(buttons, Dock.Right);
        row.Children.Add(buttons);
        row.Children.Add(Ui.Stack(statement, Ui.Secondary(FactMeta(fact), 11)));
        return new Border { Child = row, Padding = new Thickness(0, 2, 0, 6), BorderThickness = new Thickness(0, 0, 0, 1) }
            .Also(b => b.SetResourceReference(Border.BorderBrushProperty, "DividerStrokeColorDefaultBrush"));
    }

    /// <summary>Who added a fact, where it came from (and the words it was taken from), and its kind when it isn't new.</summary>
    internal static string FactMeta(JsonObject fact)
    {
        var parts = new List<string>();
        if (KnowledgeJson.StrOrNull(fact, "added_by") is { } by) parts.Add($"by {by}");
        if (fact["source"] is JsonObject source)
        {
            if (KnowledgeJson.StrOrNull(source, "kind") is { } kind) parts.Add(kind);
            if (KnowledgeJson.StrOrNull(source, "span") is { Length: > 0 } span) parts.Add($"“{TextUtil.Prefix(span, 120)}”");
        }
        if (KnowledgeJson.StrOrNull(fact, "kind") is { } factKind && factKind != "new") parts.Add(factKind);
        return string.Join(" · ", parts);
    }

    // MARK: - Changes

    private void SetStatus(string status, List<string> ids) => _ = SetStatusAsync(status, ids);

    internal async Task SetStatusAsync(string status, List<string> ids)
    {
        if (Pack is not { } pack || ids.Count == 0) return;
        try
        {
            await Task.Run(() => pack.SetStatus(status, ids, "user"));
            Host.KnowledgeRevision++;
            ShowError(null);
        }
        catch (Exception error) when (error is KnowledgePackException or IOException or UnauthorizedAccessException)
        {
            ShowError(error.Message);
        }
        await ReloadAsync();
    }

    private void AddFact(string text) => _ = AddFactAsync(text);

    internal async Task AddFactAsync(string text)
    {
        var statement = text.Trim();
        if (Pack is not { } pack || statement.Length == 0) return;
        try
        {
            await Task.Run(() => pack.AddFacts([new JsonObject { ["statement"] = statement, ["source"] = new JsonObject { ["kind"] = "note" } }], "user"));
            _newFact = "";
            Host.KnowledgeRevision++;
            ShowError(null);
        }
        catch (Exception error) when (error is KnowledgePackException or IOException or UnauthorizedAccessException)
        {
            ShowError(error.Message);
        }
        await ReloadAsync();
    }

    private void CreatePack() => _ = CreatePackAsync(_newPack.Text);

    internal async Task CreatePackAsync(string typed)
    {
        var name = typed.Trim();
        if (name.Length == 0) return;
        var roots = Config.KnowledgeRoots;
        try
        {
            var id = await Task.Run(() => KnowledgePacks.Create(name, roots, by: "user").Id);
            _newPack.Text = "";
            _selected = id;
            ShowError(null);
        }
        catch (Exception error) when (error is KnowledgePackException or IOException or UnauthorizedAccessException)
        {
            ShowError(error.Message);
        }
        await ReloadAsync();
    }

    private void OpenFolder()
    {
        if (Pack is { } pack) ShellIntegration.OpenFolder(pack.Folder);
        else if (Config.KnowledgeRoots.FirstOrDefault() is { } root) ShellIntegration.OpenFolder(root);
    }

    // MARK: - Make My Own Model…

    /// <summary>Pick a model file and start the model-workshop skill in the open chat, with the selected pack.</summary>
    private void StartWorkshop()
    {
        if (_model.SelectedSession is not { } session)
        {
            ShowError("Open a chat first: the Workshop runs in a chat.");
            return;
        }
        if (session.Running)
        {
            ShowError("This chat is busy. Wait for it to finish, or open another chat.");
            return;
        }
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose the model file (.gguf) you want your own version of",
            Filter = "Model files (*.gguf)|*.gguf",
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true) return;
        Host.Send(WorkshopCommand(dialog.FileName, Pack?.Name ?? Config.DefaultPackName), session.Id);
        // Whatever the chat makes of it (it starts, or it says why it can't yet) shows in the chat.
        Close();
    }

    /// <summary>The message that starts the Workshop: "/workshop &lt;model file&gt; using the pack “&lt;pack&gt;”".</summary>
    internal static string WorkshopCommand(string modelPath, string packName) => $"/workshop {Quoted(modelPath)} using the pack “{packName}”";

    /// <summary>A path as one shell-style argument: quoted when it has spaces or quotes.</summary>
    internal static string Quoted(string path) =>
        path.Any(c => c is ' ' or '"' or '\'') ? "\"" + path.Replace("\"", "\\\"") + "\"" : path;
}

file static class ElementExtensions
{
    public static T Also<T>(this T element, Action<T> action)
    {
        action(element);
        return element;
    }
}

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Vision.App.Infrastructure;
using Vision.Core;

namespace Vision.App.Views.Import;

/// <summary>"Import from Keeper": choose a Keeper Security export (JSON or CSV), see every password, two-factor code
/// and set of notes it would add to the Credentials Vault — with what happens to names the vault already uses — and
/// bring in what is ticked. Values are never shown here: names, logins, websites and fingerprints only.</summary>
public sealed class KeeperImportWindow : Window
{
    private readonly CredentialVault _vault;
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (CheckBox Box, TextBlock Outcome)> _rows = new(StringComparer.Ordinal);

    private readonly StackPanel _start;
    private readonly DockPanel _preview = new() { Visibility = Visibility.Collapsed };
    private readonly ScrollViewer _done = new() { Visibility = Visibility.Collapsed, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly StackPanel _list = new() { Margin = new Thickness(24, 0, 24, 8) };
    private readonly TextBlock _summary = Ui.Secondary("");
    private readonly StackPanel _problems = new() { Visibility = Visibility.Collapsed };
    private readonly Button _problemsToggle;
    private readonly ComboBox _access = new() { MinWidth = 150 };
    private readonly ComboBox _conflict = new() { MinWidth = 150 };
    private readonly CheckBox _notes;
    private readonly TextBlock _status = Ui.Secondary("");
    private readonly Spinner _spinner = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _import;
    private readonly StackPanel _previewButtons;
    private readonly StackPanel _doneButtons;
    private readonly Button _doneButton;

    private string? _path;
    private KeeperExport? _export;
    private KeeperImportPlan? _plan;
    private bool _busy;

    public KeeperImportWindow(CredentialVault vault)
    {
        _vault = vault;
        Title = "Import from Keeper";
        Width = 820;
        Height = 660;
        MinWidth = 620;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        _spinner.SetResourceReference(Spinner.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        _status.TextWrapping = TextWrapping.Wrap;
        _status.VerticalAlignment = VerticalAlignment.Center;
        _status.MaxWidth = 380;

        var header = new StackPanel { Margin = new Thickness(24, 20, 24, 8) };
        header.Children.Add(Ui.Title("Import from Keeper"));
        var intro = Ui.Secondary(
            "Brings the passwords, two-factor codes and notes from a Keeper export into the Credentials Vault, encrypted for your Windows account. " +
            "You see everything before it is saved, and the agent uses them only as {{vault:NAME}}, never seeing a value.");
        intro.Margin = new Thickness(0, 6, 0, 0);
        header.Children.Add(intro);

        // Before a file is chosen.
        _start = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 460 };
        var glyph = Ui.Glyph(Icons.Import, 32, "TextFillColorTertiaryBrush");
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        _start.Children.Add(glyph);
        var how = Ui.Text("In Keeper, open Settings › Export and save your vault as JSON (CSV works too, but JSON keeps more). Then choose that file here.", 13,
            brushKey: "TextFillColorSecondaryBrush");
        how.TextAlignment = TextAlignment.Center;
        how.Margin = new Thickness(0, 12, 0, 14);
        _start.Children.Add(how);
        var choose = Ui.Button("Choose Export File…", ChooseFile, accent: true);
        choose.HorizontalAlignment = HorizontalAlignment.Center;
        _start.Children.Add(choose);

        // The preview.
        foreach (var access in Enum.GetValues<VaultAccess>()) _access.Items.Add(new ComboBoxItem { Content = access.Label(), Tag = access });
        _access.SelectedIndex = (int)VaultAccess.Ask;
        _access.ToolTip = "What the agent may do with what comes in. “Ask first” asks once per chat before it uses one.";
        foreach (var (conflict, label) in new[] { (OpenClawConflict.KeepBoth, "Keep both"), (OpenClawConflict.Replace, "Replace mine"), (OpenClawConflict.Skip, "Leave mine") })
            _conflict.Items.Add(new ComboBoxItem { Content = label, Tag = conflict });
        _conflict.SelectedIndex = 0;
        _conflict.ToolTip = "When the vault already has a credential of that name with a different value. The same value is never stored twice.";
        _conflict.SelectionChanged += (_, _) => RefreshOutcomes();
        _notes = Ui.Check("Notes and custom fields", true, _ => Replan());
        _notes.ToolTip = "Each record's notes and extra fields (security questions, PINs, recovery codes) as one encrypted NAME_NOTES credential, kept from the agent.";
        _notes.VerticalAlignment = VerticalAlignment.Center;

        var options = new WrapPanel { Margin = new Thickness(24, 4, 24, 6) };
        options.Children.Add(Labeled("Agent access", _access));
        options.Children.Add(Labeled("Name already used", _conflict));
        options.Children.Add(_notes);

        var links = Ui.Stack(Orientation.Horizontal,
            Ui.LinkButton("All", () => SelectAll(true)), Ui.LinkButton("None", () => SelectAll(false)), Ui.LinkButton("Another file…", ChooseFile));
        var top = new DockPanel { Margin = new Thickness(24, 4, 24, 0) };
        DockPanel.SetDock(links, Dock.Right);
        top.Children.Add(links);
        _summary.VerticalAlignment = VerticalAlignment.Center;
        _summary.TextWrapping = TextWrapping.Wrap;
        top.Children.Add(_summary);

        _problemsToggle = Ui.LinkButton("", () =>
        {
            _problems.Visibility = _problems.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            SetProblemsLabel();
        });
        var bottom = Ui.Stack(_problemsToggle, _problems);
        bottom.Margin = new Thickness(24, 4, 24, 4);

        // Notes are for the user's eyes (KeeperImporter.IsNotes): whatever access is chosen, the agent never gets them.
        var notesHint = Ui.Text("Notes and custom fields are kept from the agent (Never); change one in the vault if a task needs it.", 11,
            brushKey: "TextFillColorTertiaryBrush");
        notesHint.Margin = new Thickness(24, 0, 24, 6);
        var heading = Ui.Stack(top, options, notesHint);
        DockPanel.SetDock(heading, Dock.Top);
        _preview.Children.Add(heading);
        DockPanel.SetDock(bottom, Dock.Bottom);
        _preview.Children.Add(bottom);
        _preview.Children.Add(new ScrollViewer { Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var stages = new Grid();
        stages.Children.Add(_start);
        stages.Children.Add(_preview);
        stages.Children.Add(_done);

        _import = Ui.Button("Import", () => _ = ImportAsync(), accent: true);
        _previewButtons = Ui.Buttons(Ui.Button("Close", Close), _import);
        _previewButtons.Visibility = Visibility.Collapsed;
        _doneButton = Ui.Button("Done", Close, accent: true);
        _doneButtons = Ui.Buttons(_doneButton);
        _doneButtons.Visibility = Visibility.Collapsed;

        var footer = new DockPanel { Margin = new Thickness(24, 10, 24, 16) };
        var right = Ui.Stack(Orientation.Horizontal, _previewButtons, _doneButtons);
        DockPanel.SetDock(right, Dock.Right);
        footer.Children.Add(right);
        footer.Children.Add(Ui.Stack(Orientation.Horizontal, _spinner, _status));

        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(header);
        root.Children.Add(footer);
        root.Children.Add(stages);
        Content = root;

        ShowStage(Stage.Start);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !_busy)
            {
                Close();
                e.Handled = true;
            }
        };
    }

    private static UIElement Labeled(string label, FrameworkElement control)
    {
        var text = Ui.Text(label, 12.5, brushKey: "TextFillColorSecondaryBrush");
        text.VerticalAlignment = VerticalAlignment.Center;
        text.Margin = new Thickness(0, 0, 8, 0);
        var panel = Ui.Stack(Orientation.Horizontal, text, control);
        panel.Margin = new Thickness(0, 0, 20, 4);
        return panel;
    }

    private VaultAccess Access => (VaultAccess)((ComboBoxItem)_access.SelectedItem).Tag;
    private OpenClawConflict Conflict => (OpenClawConflict)((ComboBoxItem)_conflict.SelectedItem).Tag;

    // MARK: - Reading

    private void ChooseFile()
    {
        if (_busy) return;
        var dialog = new OpenFileDialog
        {
            Title = "Choose a Keeper export",
            Filter = "Keeper export (*.json;*.csv)|*.json;*.csv|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Directory.Exists(downloads)) dialog.InitialDirectory = downloads;
        if (dialog.ShowDialog(this) != true) return;
        _ = ReadAsync(dialog.FileName);
    }

    /// <summary>Read <paramref name="path"/> and show what it would bring.</summary>
    public async Task ReadAsync(string path)
    {
        Busy(true, $"Reading {Path.GetFileName(path)}…");
        try
        {
            var export = await Task.Run(() => KeeperReader.ReadFile(path));
            _path = path;
            _export = export;
            _selected.Clear();
            _plan = null;
            Replan();
            ShowStage(Stage.Preview);
            Busy(false, "");
        }
        catch (KeeperFormatException error)
        {
            Busy(false, "");
            Fail(error.Message);
        }
    }

    /// <summary>Work the plan out again (the notes option changed, or a new file): what was ticked stays ticked.</summary>
    private void Replan()
    {
        if (_export is null) return;
        var previous = _plan;
        _plan = KeeperImportPlan.Build(_export, _vault, _notes.IsChecked == true);
        foreach (var item in _plan.Items)
        {
            // New items start ticked; an item seen before keeps the user's choice.
            if (previous?.Items.Any(i => i.Id == item.Id) == true) continue;
            if (item.Status != KeeperItemStatus.AlreadyInVault) _selected.Add(item.Id);
        }
        _selected.IntersectWith(_plan.Items.Select(i => i.Id));
        BuildList();
    }

    private void BuildList()
    {
        _list.Children.Clear();
        _rows.Clear();
        if (_plan is not { } plan) return;
        if (plan.Items.Count == 0)
        {
            var empty = Ui.Card(Ui.Stack(Ui.Subtitle("Nothing to bring in"),
                Ui.Secondary("No record in this export has a password, a two-factor code or notes Vision can keep.")));
            empty.Margin = new Thickness(0, 8, 0, 0);
            _list.Children.Add(empty);
        }
        foreach (var record in plan.Items.GroupBy(i => i.Id[..i.Id.IndexOf(':')]))
        {
            var items = record.ToList();
            var title = Ui.Text(items[0].RecordTitle, 13, FontWeights.SemiBold);
            var login = string.Join(" · ", new[] { items[0].Username, items[0].Url }.Where(s => !string.IsNullOrEmpty(s)));
            var line = Ui.Stack(Orientation.Horizontal, title);
            if (login.Length > 0)
            {
                var detail = Ui.Text(login, 12, brushKey: "TextFillColorTertiaryBrush", wrap: false);
                detail.Margin = new Thickness(10, 1, 0, 0);
                line.Children.Add(detail);
            }
            line.Margin = new Thickness(0, 10, 0, 2);
            _list.Children.Add(line);
            foreach (var item in items) _list.Children.Add(ItemRow(item));
        }

        _problems.Children.Clear();
        foreach (var problem in plan.Problems)
        {
            var text = Ui.Secondary(problem);
            text.Margin = new Thickness(8, 2, 0, 2);
            _problems.Children.Add(text);
        }
        _problems.Visibility = Visibility.Collapsed;
        _problemsToggle.Visibility = plan.Problems.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SetProblemsLabel();
        RefreshOutcomes();
    }

    private UIElement ItemRow(KeeperImportItem item)
    {
        var box = new CheckBox { IsChecked = _selected.Contains(item.Id), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        System.Windows.Automation.AutomationProperties.SetName(box, $"Import {item.Name}");
        box.Click += (_, _) =>
        {
            if (box.IsChecked == true) _selected.Add(item.Id);
            else _selected.Remove(item.Id);
            RefreshChrome();
        };
        var icon = Ui.Glyph(item.Kind switch
        {
            VaultKind.Password => Icons.Lock,
            VaultKind.OneTimeCode => Icons.Stopwatch,
            _ => Icons.Document,
        }, 13);
        icon.Width = 20;
        icon.VerticalAlignment = VerticalAlignment.Center;
        var name = Ui.Text(item.Name, 12.5, wrap: false);
        name.SetResourceReference(FontFamilyProperty, "MonoFont");
        var kind = Ui.Text($"{item.Kind.Label()} · {item.Detail}", 11.5, brushKey: "TextFillColorTertiaryBrush", wrap: false);
        kind.TextTrimming = TextTrimming.CharacterEllipsis;
        var outcome = Ui.Text("", 11.5, brushKey: "TextFillColorSecondaryBrush", wrap: false);
        outcome.Margin = new Thickness(12, 0, 0, 0);
        outcome.VerticalAlignment = VerticalAlignment.Center;
        var dock = new DockPanel { Margin = new Thickness(14, 2, 0, 2) };
        DockPanel.SetDock(box, Dock.Left);
        dock.Children.Add(box);
        DockPanel.SetDock(icon, Dock.Left);
        dock.Children.Add(icon);
        DockPanel.SetDock(outcome, Dock.Right);
        dock.Children.Add(outcome);
        dock.Children.Add(Ui.Stack(name, kind));
        _rows[item.Id] = (box, outcome);
        return dock;
    }

    /// <summary>The words beside each item and which can be ticked follow the "name already used" choice.</summary>
    private void RefreshOutcomes()
    {
        if (_plan is null) return;
        foreach (var item in _plan.Items)
        {
            if (!_rows.TryGetValue(item.Id, out var row)) continue;
            row.Outcome.Text = KeeperImportPlan.Outcome(item, Conflict);
            var possible = KeeperImportPlan.WouldImport(item, Conflict);
            row.Box.IsEnabled = possible;
            row.Box.IsChecked = possible && _selected.Contains(item.Id);
            row.Outcome.SetResourceReference(TextBlock.ForegroundProperty, item.Status == KeeperItemStatus.NameTaken && possible
                ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
        }
        RefreshChrome();
    }

    private IEnumerable<KeeperImportItem> Chosen =>
        _plan?.Items.Where(i => _selected.Contains(i.Id) && KeeperImportPlan.WouldImport(i, Conflict)) ?? [];

    private void RefreshChrome()
    {
        if (_plan is not { } plan) return;
        var chosen = Chosen.ToList();
        var file = _path is null ? "" : $" in {Path.GetFileName(_path)}";
        var already = plan.Items.Count(i => i.Status == KeeperItemStatus.AlreadyInVault);
        _summary.Text = $"{Count(plan.RecordCount, "record", "records")}{file} · {Count(plan.Items.Count, "credential", "credentials")} to bring in" +
                        (already > 0 ? $" · {already} already in the vault" : "");
        _import.Content = chosen.Count == 0 ? "Import" : $"Import {chosen.Count}";
        _import.IsEnabled = chosen.Count > 0 && !_busy;
    }

    private static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";

    private void SelectAll(bool on)
    {
        if (_plan is null) return;
        foreach (var item in _plan.Items)
        {
            if (on && KeeperImportPlan.WouldImport(item, Conflict)) _selected.Add(item.Id);
            else if (!on) _selected.Remove(item.Id);
        }
        RefreshOutcomes();
    }

    private void SetProblemsLabel()
    {
        var count = _plan?.Problems.Count ?? 0;
        var open = _problems.Visibility == Visibility.Visible;
        ((TextBlock)_problemsToggle.Content).Text = $"{(open ? "Hide" : "Show")} what's left out ({count})";
    }

    // MARK: - Importing

    private async Task ImportAsync()
    {
        if (_busy || _plan is not { } plan) return;
        var chosen = Chosen.Select(i => i.Id).ToList();
        if (chosen.Count == 0) return;
        var access = Access;
        var conflict = Conflict;
        Busy(true, $"Adding {Count(chosen.Count, "credential", "credentials")} to the vault…");
        try
        {
            var result = await Task.Run(() => KeeperImporter.Import(plan, chosen, _vault, access, conflict));
            Busy(false, "");
            ShowDone(result);
        }
        catch (VaultException error)
        {
            Busy(false, "");
            Fail($"Nothing was imported: {error.Message}");
        }
    }

    private void ShowDone(KeeperImportResult result)
    {
        var panel = new StackPanel { Margin = new Thickness(24, 8, 24, 8) };
        panel.Children.Add(Ui.Subtitle(result.Added.Count + result.Replaced.Count > 0 ? "Imported" : "Nothing new"));
        var summary = Ui.Text(result.Summary, 13);
        summary.Margin = new Thickness(0, 6, 0, 0);
        panel.Children.Add(summary);
        if (result.OneTimeCodes > 0)
        {
            var codes = Ui.Secondary("Open a One-time code credential in the vault to see its current code. When the agent writes its {{vault:NAME}}, it gets the code of the moment, never the secret.");
            codes.Margin = new Thickness(0, 8, 0, 0);
            panel.Children.Add(codes);
        }
        if (result.Skipped.Count > 0)
        {
            panel.Children.Add(Ui.Section("Left out"));
            foreach (var (name, reason) in result.Skipped)
            {
                var line = Ui.Secondary($"{name}: {reason}");
                line.Margin = new Thickness(8, 2, 0, 2);
                panel.Children.Add(line);
            }
        }
        var warning = Ui.Card(Ui.Stack(
            Ui.Text("Delete the export file", 13, FontWeights.SemiBold),
            Ui.Secondary($"{(_path is null ? "The export" : Path.GetFileName(_path))} still holds every password in plain text. Once you've checked the vault, delete it — and empty the Recycle Bin.")));
        warning.Margin = new Thickness(0, 16, 0, 0);
        panel.Children.Add(warning);
        _done.Content = panel;
        ShowStage(Stage.Done);
    }

    // MARK: - Chrome

    private enum Stage { Start, Preview, Done }

    private void ShowStage(Stage stage)
    {
        _import.IsDefault = stage == Stage.Preview; // a collapsed button must not keep answering Enter
        _doneButton.IsDefault = stage == Stage.Done;
        _start.Visibility = stage == Stage.Start ? Visibility.Visible : Visibility.Collapsed;
        _preview.Visibility = stage == Stage.Preview ? Visibility.Visible : Visibility.Collapsed;
        _done.Visibility = stage == Stage.Done ? Visibility.Visible : Visibility.Collapsed;
        _previewButtons.Visibility = stage == Stage.Done ? Visibility.Collapsed : Visibility.Visible;
        _import.Visibility = stage == Stage.Preview ? Visibility.Visible : Visibility.Collapsed;
        _doneButtons.Visibility = stage == Stage.Done ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Busy(bool busy, string status)
    {
        _busy = busy;
        _spinner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _status.Text = status;
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        _access.IsEnabled = _conflict.IsEnabled = _notes.IsEnabled = !busy;
        RefreshChrome();
    }

    private void Fail(string message)
    {
        _status.Text = message;
        _status.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
    }
}

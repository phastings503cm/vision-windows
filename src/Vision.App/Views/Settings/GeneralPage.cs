using System.Windows;
using System.Windows.Controls;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Views.Dialogs;
using Vision.Core;

namespace Vision.App.Views.Settings;

/// <summary>Appearance, permissions for new chats, the agent's shell, updates, and setup.</summary>
public sealed class GeneralPage : UserControl
{
    private readonly AppModel _model;
    /// <summary>Re-fills the Permissions by mode pickers.</summary>
    private readonly List<Action> _presetPickers = [];

    /// <summary>Under the presets: what choosing one does (Vision for macOS 0.24's words, with the Windows-only modes).</summary>
    private const string EveryChatNote =
        "Choosing one moves every chat to it, the ones already open included; new chats start with it, and Code mode, Agent " +
        "mode and Automations follow it again. Under Full access " +
        "nothing asks, ever — in the chat and in every subagent it starts — and a question already waiting is answered yes; " +
        "credentials marked Never in the vault stay off-limits. One chat can still be moved from the top bar's permission " +
        "menu, and a mode set apart below.";

    public GeneralPage(AppModel model)
    {
        _model = model;
        var config = model.Config;
        var page = new StackPanel { MaxWidth = 760 };
        page.Children.Add(Ui.Title("General"));

        // Appearance
        page.Children.Add(Ui.Section("Appearance"));
        // Light or dark for the Vision theme; the colour themes are on their own page (Settings › Themes).
        page.Children.Add(LightOrDarkRow.Build(config));

        // How the agent answers: Planning (Automatic, Always plan, Just talk)
        TurnStyleSection.AddTo(page, config);
        // How long a turn may run, and the picture of a finished goal
        TurnCapSection.AddTo(page, config);

        // Permissions
        page.Children.Add(Ui.Section("Permissions (every chat, open ones included)"));
        var presets = new StackPanel();
        foreach (var preset in PermissionPresets.All)
        {
            var radio = new RadioButton
            {
                GroupName = "preset",
                IsChecked = config.AsPreset == preset,
                Margin = new Thickness(0, 4, 0, 8),
                Content = Ui.Stack(Ui.Text(preset.Label(), 13.5, FontWeights.SemiBold), Ui.Secondary(preset.Detail())),
            };
            radio.Checked += (_, _) => Choose(preset, radio);
            presets.Children.Add(radio);
        }
        presets.Children.Add(Ui.Secondary(EveryChatNote));
        page.Children.Add(Ui.Card(presets));

        // Each mode can be set apart from the default. Agent threads and automation runs are unattended: nobody is at
        // the keyboard to answer an approval, so what they may do without asking is decided here, ahead of time.
        page.Children.Add(Ui.Section("Permissions by mode"));
        var perMode = new StackPanel();
        foreach (var section in PresetSections.All)
        {
            var picker = new ComboBox { MinWidth = 210 };
            void Tick()
            {
                picker.Items.Clear();
                picker.Items.Add(new ComboBoxItem
                {
                    Content = "Same as new chats (" + config.AsPreset.Label() + ")",
                    Tag = PresetSections.Inherit,
                    IsSelected = config.RawPresetFor(section) == PresetSections.Inherit,
                });
                foreach (var preset in PermissionPresets.All)
                    picker.Items.Add(new ComboBoxItem
                    {
                        Content = preset.Label(),
                        Tag = preset.RawValue(),
                        IsSelected = config.RawPresetFor(section) == preset.RawValue(),
                    });
            }
            Tick();
            _presetPickers.Add(Tick); // brought up to date when a preset is chosen for every chat (they all follow it again)
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem is not ComboBoxItem { Tag: string raw }) return;
                if (PermissionPresets.FromRaw(raw) == PermissionPreset.FullAccess
                    && !Dialog.Confirm("Turn on full access for " + section.Label() + "?",
                        "Every new " + section.Label() + " chat will write files and run shell commands without asking, " +
                        "anywhere your user account can reach. Automations and Agent threads run unattended, so no one is " +
                        "there to approve a command. Existing chats keep the preset they were created with.",
                        "Enable Full Access", destructive: true))
                {
                    Tick();
                    return;
                }
                config.SetPresetFor(section, raw);
                // The thread on screen follows at once, so the choice is not something to discover next visit.
                if (section == PresetSection.Agent && _model.Host.Selected is { IsAgent: true } agent
                    && PermissionPresets.FromRaw(raw) is { } chosen && agent.Preset != chosen)
                    _model.Host.SetSessionPreset(agent, chosen);
            };
            perMode.Children.Add(Ui.Row(section.Label(), section.Detail(), picker,
                section == PresetSection.Agent ? Icons.Robot : section == PresetSection.Code ? Icons.Code : Icons.History));
        }
        // What used to be the one-switch Agent mode section.
        perMode.Children.Add(Ui.Row("Let the agent save skills on its own (Agent mode)",
            "Off: skills it writes wait in Settings › Skills as drafts for you to approve.",
            Ui.Toggle(config.AgentSavesSkills, on => config.AgentSavesSkills = on), Icons.Robot).WithHelp(
            "On: skills the agent writes in Agent mode (Ctrl+3) go live straight away, available from the next turn in every chat. " +
            "Off: they wait in Settings › Skills as drafts for you to approve, like a skill any other chat writes."));
        page.Children.Add(Ui.Card(perMode));

        // Agent shell
        page.Children.Add(Ui.Section("Agent shell"));
        var shell = new ComboBox { MinWidth = 260 };
        var options = new (string Value, string Label)[]
        {
            (AgentShell.Auto, "Automatic (PowerShell 7 if installed)"),
            (AgentShell.PowerShellPreference, "PowerShell 7 (pwsh)"),
            (AgentShell.WindowsPowerShellPreference, "Windows PowerShell 5.1"),
            (AgentShell.CmdPreference, "Command Prompt (cmd.exe)"),
            (AgentShell.BashPreference, "Git Bash"),
        };
        var known = options.Any(o => string.Equals(o.Value, config.AgentShell, StringComparison.OrdinalIgnoreCase));
        foreach (var (value, label) in options)
            shell.Items.Add(new ComboBoxItem { Content = label, Tag = value, IsSelected = string.Equals(value, config.AgentShell, StringComparison.OrdinalIgnoreCase) });
        var custom = new ComboBoxItem { Content = "Custom executable\u2026", Tag = "custom", IsSelected = !known };
        shell.Items.Add(custom);
        var customPath = Ui.Field(known ? "" : config.AgentShell, @"C:\Program Files\PowerShell\7\pwsh.exe", mono: true);
        customPath.Margin = new Thickness(0, 8, 0, 0);
        customPath.Visibility = known ? Visibility.Collapsed : Visibility.Visible;
        var resolved = Ui.Secondary("");
        resolved.Margin = new Thickness(0, 6, 0, 0);
        void Describe()
        {
            var current = config.ResolvedAgentShell;
            resolved.Text = $"Commands run in {current.DisplayName} ({current.Executable}).";
        }
        shell.SelectionChanged += (_, _) =>
        {
            if (shell.SelectedItem is not ComboBoxItem { Tag: string value }) return;
            customPath.Visibility = value == "custom" ? Visibility.Visible : Visibility.Collapsed;
            if (value != "custom") config.AgentShell = value;
            else if (customPath.Text.Trim().Length > 0) config.AgentShell = customPath.Text.Trim();
            Describe();
        };
        customPath.LostFocus += (_, _) =>
        {
            if (customPath.Text.Trim().Length > 0) config.AgentShell = customPath.Text.Trim();
            Describe();
        };
        Describe();
        page.Children.Add(Ui.Card(Ui.Stack(
            DockRow(Ui.Stack(Ui.Text("Shell for the agent's commands", 13.5),
                             Ui.Secondary("What run_shell_command uses. The agent is told which shell it is so it writes commands for it.")), shell),
            customPath, resolved)));

        // The prompt box
        page.Children.Add(Ui.Section("The prompt box"));
        // One caption line each; the full explanation is the row's tooltip (UiHelp).
        page.Children.Add(Ui.Row("Fix spelling and grammar as I type",
            "Fixes typos as you type; code, paths and anything in backticks are left alone.",
            Ui.Toggle(config.AutoCorrectPrompts, on => config.AutoCorrectPrompts = on), Icons.Edit).WithHelp(
            "Corrects a misspelled word (teh → the), a missing apostrophe (dont → don't) and a doubled word (the the) in " +
            "the prompt box, and tidies spacing around punctuation. Code is never touched: anything in backticks, a path, " +
            "a --flag, a URL or an ALL_CAPS name is left exactly as written. Ctrl+Z undoes any correction."));
        page.Children.Add(Ui.Row("Paste pictures and long text into the prompt",
            "Ctrl+V attaches pictures and files; very long text becomes a chip.",
            Ui.Toggle(config.PasteAttachmentsEnabled, on => config.PasteAttachmentsEnabled = on), Icons.Picture).WithHelp(
            "Ctrl+V with a picture on the clipboard attaches it to the prompt; several files attach at once. A very large " +
            "block of text becomes a “Pasted text” chip instead of a wall of text, so it can be read, edited or removed."));

        // Chats: how the model names them
        ChatNamingSection.AddTo(page, config);

        // Voice: voice input (Ctrl+Shift+Space) and reading replies aloud
        VoiceSettings.AddTo(page, _model);

        // Power (Keep computer awake) and Usage limits (waiting out a plan's used-up window)
        LongRunsSettings.AddTo(page, _model);

        // Computer use
        page.Children.Add(Ui.Section("Computer use"));
        page.Children.Add(Ui.Row("Let the agent see and use this PC",
            "Screenshots, clicks and keystrokes; each chat asks before its first use.",
            Ui.Toggle(config.ComputerToolsEnabled, on => config.ComputerToolsEnabled = on), Icons.Mouse).WithHelp(
            "Screenshots, the window list, UI trees, mouse clicks and keystrokes — for testing an app or game it built. " +
            "Each chat asks before the first use (full-access chats don't). Typing into terminals, the Run box and Explorer is always refused."));
        page.Children.Add(Ui.Row("Keep each chat to the apps it started",
            "Clicks and keystrokes go only to programs the chat launched.",
            Ui.Toggle(config.MachineOwnAppsOnly, on => config.MachineOwnAppsOnly = on), Icons.Shield).WithHelp(
            "A chat's clicks and keystrokes go only to windows of programs it launched itself (and what those launched), so chats " +
            "working side by side can't touch each other's apps — or yours. Clicks reach apps in the background where they can; " +
            "when one needs the real mouse, chats take turns and wait while you use it. Ctrl+Alt+. stops them from any app."));

        // Your browser (Ludworks Browser's browser_* tools)
        BrowserSettings.AddTo(page, _model);

        // Knowledge packs and Periscope: teaching your own models (KnowledgeSettings.cs)
        KnowledgeSettings.AddTo(page, _model);

        // The local API server
        page.Children.Add(Ui.Section("Local API server"));
        var apiPort = Ui.Field(config.ApiServerPort.ToString(System.Globalization.CultureInfo.InvariantCulture), placeholder: "8337", width: 90);
        apiPort.LostFocus += (_, _) =>
        {
            if (int.TryParse(apiPort.Text.Trim(), out var port) && port is > 0 and < 65536)
            {
                config.ApiServerPort = port;
                if (config.ApiServerEnabled) _model.Host.RestartApiServer();
            }
            else
            {
                apiPort.Text = config.ApiServerPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        };
        var apiState = Ui.Secondary("");
        void ShowApiState()
        {
            apiState.Text = !config.ApiServerEnabled
                ? "Off. Lets other programs — Periscope's teacher, scripts — use your models."
                : _model.Host.Api is { IsRunning: true, BoundPort: { } bound }
                    ? $"Listening on http://127.0.0.1:{bound}/v1 — POST /v1/chat/completions, GET /v1/models, GET /health. A request with no model gets the primary; one naming a model you've set up gets that one."
                    : "Switched on but not listening" + (_model.Host.ApiError is { } why ? $": {why}" : ".");
        }
        var apiToggle = Ui.Toggle(config.ApiServerEnabled, on =>
        {
            config.ApiServerEnabled = on;
            _model.Host.RestartApiServer();
            ShowApiState();
        });
        var apiStack = Ui.Stack(
            DockRow(Ui.Stack(Ui.Text("Serve your models to programs on this PC", 13.5)), apiToggle).WithHelp(
                "An OpenAI-shaped endpoint on 127.0.0.1 only (nothing off this PC can reach it), for a script, an editor plugin or a " +
                "scheduled job that wants your models without its own provider. A request with no model gets the primary: change it in " +
                "the app and the next request follows. One naming any model you've set up (by name or model id) gets that model — so " +
                "Periscope can use a big hosted model as its teacher. GET /v1/models lists them all, primary first."),
            new StackPanel
            {
                Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0),
                Children = { Ui.Secondary("Port"), apiPort },
            },
            apiState);
        ShowApiState();
        _model.Host.ApiChanged += ShowApiState;
        page.Children.Add(Ui.Card(apiStack));

        // Git
        page.Children.Add(Ui.Section("Git"));
        page.Children.Add(Ui.Row("Keep git in sync before turns",
            "Fetch, fast-forward when clean, push when ahead — never force.",
            Ui.Toggle(config.GitSyncEnabled, on => config.GitSyncEnabled = on), Icons.Refresh).WithHelp(
            "When the open project has a git remote, fetch and level the working branch with origin before the agent works: " +
            "fast-forward when the tree is clean, push when ahead, rebase a clean diverged branch and abort on the first conflict. " +
            "Never forces, never resets, never touches uncommitted work — anything it refuses to guess at is said in the chat. " +
            "`/git-sync off` in a chat turns it off there; a prompt that says “don't sync” is honored by itself."));
        page.Children.Add(Ui.Row("Clean up a worktree when its chat is archived",
            "Only when everything is merged; otherwise Merge or Discard Worktree… opens.",
            Ui.Toggle(config.CleanUpWorktreeWhenArchived, on => config.CleanUpWorktreeWhenArchived = on), Icons.Delete).WithHelp(
            "Worktree chats can be archived from the sidebar; the worktree and branch go with them only when they hold nothing that " +
            "isn't merged. Unmerged work is never deleted — Merge or Discard Worktree… opens instead."));

        // What a request may carry
        page.Children.Add(Ui.Section("Pictures"));
        var pictures = new ComboBox { MinWidth = 170 };
        foreach (var (value, label) in new[]
                 {
                     (0, "No limit"), (2, "2 per request"), (4, "4 per request"), (6, "6 per request"),
                     (8, "8 per request (default)"), (16, "16 per request"), (32, "32 per request"),
                 })
            pictures.Items.Add(new ComboBoxItem { Content = label, Tag = value, IsSelected = config.PicturesPerRequest == value });
        pictures.SelectionChanged += (_, _) =>
        {
            if (pictures.SelectedItem is ComboBoxItem { Tag: int value })
            {
                config.PicturesPerRequest = value;
                _model.Host.ResetRouteCache();
            }
        };
        page.Children.Add(Ui.Row("Pictures per request",
            "The newest stay in view; older ones roll off and can be asked for again.",
            pictures, Icons.Picture).WithHelp(
            "A vision model takes only so many pictures in one request (a Spark Swapper serves some with eight, and vLLM refuses " +
            "the whole request past its limit). Each request carries at most this many: what a tool captured last and the pictures " +
            "on your newest message travel, and older ones roll off — kept on disk, replaced by a line naming them, so the model " +
            "can ask for one again with view_image."));

        // Windows integration
        page.Children.Add(Ui.Section("Windows"));
        page.Children.Add(Ui.Row("\u201COpen with Vision\u201D in Explorer",
            "Adds Vision to the right-click menu of folders, so any folder opens as a project.",
            Ui.Toggle(ShellIntegration.IsFolderMenuInstalled, on =>
            {
                if (!ShellIntegration.SetFolderMenu(on)) Dialog.Info("Couldn't change the Explorer menu", "Windows refused the registry change.");
            }), Icons.Folder));
        // The notification-area icon: closing the window can leave Vision running there, and Ctrl+Alt+Space opens its launcher.
        foreach (var row in TrayRows.Make(config)) page.Children.Add(row);
        page.Children.Add(Ui.Row("Check for updates", "Look for a newer release on startup. Nothing downloads without you clicking through.",
            Ui.Toggle(config.CheckForUpdates, on => config.CheckForUpdates = on), Icons.Download));

        // Setup
        page.Children.Add(Ui.Section("Setup"));
        page.Children.Add(Ui.Row("Configuration wizard", "Pick a model server, test it, and set permissions again.",
            Ui.Button("Run Again\u2026", model.ShowWizard), Icons.Play));
        page.Children.Add(Ui.Row("Project", model.Project ?? "No folder open",
            Ui.Button("Change\u2026", () =>
            {
                model.ChooseProject();
                Content = new GeneralPage(model).Content;
            }), Icons.OpenFolder));
        page.Children.Add(Ui.Row("Data folder", $"{AppPaths.Root} \u2014 settings, conversations, skills, plugins and logs.",
            Ui.Button("Open", () => ShellIntegration.OpenFolder(AppPaths.Root)), Icons.OpenInWindow));

        Content = Ui.Scroll(page);
    }

    private static DockPanel DockRow(UIElement left, FrameworkElement right)
    {
        var dock = new DockPanel();
        right.VerticalAlignment = VerticalAlignment.Center;
        right.Margin = new Thickness(16, 0, 0, 0);
        DockPanel.SetDock(right, Dock.Right);
        dock.Children.Add(right);
        dock.Children.Add(left);
        return dock;
    }

    private void Choose(PermissionPreset preset, RadioButton radio)
    {
        if (preset == _model.Config.AsPreset) return;
        if (preset == PermissionPreset.FullAccess && !Dialog.Confirm("Turn on full access?",
                AgentHost.FullAccessConfirmation, "Enable Full Access", destructive: true))
        {
            Dispatcher.BeginInvoke(() => Content = new GeneralPage(_model).Content);
            return;
        }
        // Every chat, the ones already open included, and every mode follows it again (AgentHost.Permissions.cs).
        _model.Host.ApplyPreset(preset);
        foreach (var tick in _presetPickers) tick();
    }
}

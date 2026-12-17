using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.App.Views.Dialogs;
using Vision.Core;

namespace Vision.App.Views.Settings;

// MARK: - Settings › Integrations
//
// ElevenLabs and Meshy: the user's own API key for each, kept in Windows Credential Manager. A key is typed into a password
// box, shown afterwards only as its last four characters, tested against the service's cheapest call off the UI thread, and
// removed with one button. While a key is saved its tool is offered to the agent; the key itself never is. The sections
// and words are Vision for macOS's (IntegrationsSettings.swift), with Credential Manager for the Keychain.

public sealed class IntegrationsPage : UserControl
{
    private readonly AppModel _model;
    private readonly Dictionary<Integration, IntegrationSection> _sections = [];

    public IntegrationsPage(AppModel model)
    {
        _model = model;
        var page = new StackPanel { MaxWidth = 760 };
        page.Children.Add(Ui.Title("Integrations"));
        var intro = Ui.Secondary("Your own accounts with services the agent can use besides its model. Keys stay in Windows Credential Manager on this PC: " +
                                 "the agent gets the tools, never the keys, and each use spends from your account.");
        intro.Margin = new Thickness(0, 6, 0, 4);
        page.Children.Add(intro);
        foreach (var integration in Integrations.All)
        {
            var section = new IntegrationSection(model.Config, integration);
            _sections[integration] = section;
            page.Children.Add(section);
        }
        Content = Ui.Scroll(page);

        Loaded += (_, _) =>
        {
            _model.Config.IntegrationsChanged -= OnIntegrationsChanged;
            _model.Config.IntegrationsChanged += OnIntegrationsChanged;
        };
        Unloaded += (_, _) =>
        {
            _model.Config.IntegrationsChanged -= OnIntegrationsChanged;
            foreach (var section in _sections.Values) section.Stop();
        };
    }

    /// <summary>A key was saved or removed (here, or in another Settings window): that section catches up.</summary>
    private void OnIntegrationsChanged(Integration integration)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnIntegrationsChanged(integration));
            return;
        }
        if (_sections.TryGetValue(integration, out var section)) section.KeyChanged();
    }

    /// <summary>One integration: what it does, its saved key (masked) with Test and Remove, a box to paste a key into, what the
    /// last check said, and where to get a key.</summary>
    private sealed class IntegrationSection : StackPanel
    {
        private readonly AppConfig _config;
        private readonly Integration _integration;
        private CancellationTokenSource _work = new();

        // State.
        /// <summary>The saved key's last four characters, read off the UI thread (null until read, or with no key).</summary>
        private string? _mask;
        private string? _problem;
        private bool _testing;
        private IntegrationCheck? _result;
        private int _maskRead;
        /// <summary>Counts tests (and saves and removals): only the latest test's answer is shown.</summary>
        private int _testRun;

        // Controls, made once and updated in place (so what is typed, and the focus, survive).
        private readonly TextBlock _tool = Ui.Secondary("", 13);
        private readonly DockPanel _keyRow = new();
        private readonly TextBlock _maskText = Ui.Text("Saved", 13, brushKey: "TextFillColorSecondaryBrush", wrap: false);
        private readonly Button _test;
        private readonly PasswordBox _box = new() { Padding = new Thickness(8, 5, 8, 5), VerticalContentAlignment = VerticalAlignment.Center };
        private readonly TextBlock _hint = Ui.Text("", 13, brushKey: "TextFillColorTertiaryBrush", wrap: false);
        private readonly Button _save;
        private readonly DockPanel _problemLine = new() { Margin = new Thickness(0, 8, 0, 0) };
        private readonly TextBlock _problemText = Ui.Text("", 12, brushKey: "SystemFillColorCautionBrush");
        private readonly DockPanel _resultLine = new() { Margin = new Thickness(0, 8, 0, 0) };
        private readonly TextBlock _resultGlyph = Ui.Glyph(Icons.CheckMark, 13);
        private readonly TextBox _resultText = new() { FontSize = 12 };

        public IntegrationSection(AppConfig config, Integration integration)
        {
            _config = config;
            _integration = integration;

            // Header: the name, and the tool it brings while a key is saved.
            var name = Ui.Text(integration.DisplayName(), 13, FontWeights.SemiBold, wrap: false);
            _tool.Margin = new Thickness(6, 0, 0, 0);
            _tool.VerticalAlignment = VerticalAlignment.Bottom;
            var header = Ui.Stack(Orientation.Horizontal, name, _tool);
            header.Margin = new Thickness(2, 18, 0, 6);
            Children.Add(header);

            var body = new StackPanel();
            var summary = Ui.Secondary(integration.Summary());
            body.Children.Add(summary);

            // The saved key: its last four characters, Test and Remove.
            _maskText.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
            _maskText.VerticalAlignment = VerticalAlignment.Center;
            _test = Ui.Button("Test", () => _ = TestAsync());
            var remove = Ui.Button("Remove", Remove);
            var keyControls = Ui.Buttons(_maskText, _test, remove);
            keyControls.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(keyControls, Dock.Right);
            _keyRow.Children.Add(keyControls);
            var keyLabel = Ui.Text("API key", 13.5);
            keyLabel.VerticalAlignment = VerticalAlignment.Center;
            _keyRow.Children.Add(keyLabel);
            _keyRow.Margin = new Thickness(0, 10, 0, 0);
            body.Children.Add(_keyRow);

            // A key to save: a password box with its hint, and Save (Enter saves too).
            _save = Ui.Button("Save", Save, accent: true);
            _save.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(_save, Dock.Right);
            AutomationProperties.SetName(_box, $"{integration.DisplayName()} API key");
            _box.PasswordChanged += (_, _) => Update();
            _box.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                Save();
            };
            _hint.IsHitTestVisible = false;
            _hint.VerticalAlignment = VerticalAlignment.Center;
            _hint.Margin = new Thickness(11, 0, 8, 0);
            var field = new Grid();
            field.Children.Add(_box);
            field.Children.Add(_hint);
            var entry = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            entry.Children.Add(_save);
            entry.Children.Add(field);
            body.Children.Add(entry);

            // What's wrong with what was pasted (caught before asking the service).
            var warning = Ui.Glyph(Icons.Warning, 13, "SystemFillColorCautionBrush");
            warning.Margin = new Thickness(0, 1, 6, 0);
            warning.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(warning, Dock.Left);
            _problemLine.Children.Add(warning);
            _problemLine.Children.Add(_problemText);
            body.Children.Add(_problemLine);

            // What the last check said: the plan and characters, the credits, or why it didn't work.
            _resultGlyph.Margin = new Thickness(0, 1, 6, 0);
            _resultGlyph.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(_resultGlyph, Dock.Left);
            _resultText.SetResourceReference(StyleProperty, "SelectableText");
            _resultLine.Children.Add(_resultGlyph);
            _resultLine.Children.Add(_resultText);
            body.Children.Add(_resultLine);

            // What a key looks like, and where to make one.
            var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var link = Ui.LinkButton("Get a key…", () => ShellIntegration.Open(integration.KeyPage()));
            link.ToolTip = integration.KeyPage();
            link.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(link, Dock.Right);
            footer.Children.Add(link);
            var keyHint = Ui.Secondary(integration.KeyHint());
            keyHint.Margin = new Thickness(0, 2, 8, 0);
            footer.Children.Add(keyHint);
            body.Children.Add(footer);

            Children.Add(Ui.Card(body));
            Update();
            if (Configured) _ = LoadMaskAsync();
        }

        private bool Configured => _config.ConfiguredIntegrations.Contains(_integration);

        /// <summary>Stop whatever this section was waiting for (the page closed).</summary>
        public void Stop()
        {
            _work.Cancel();
            _work = new CancellationTokenSource();
        }

        /// <summary>The key was saved or removed: read its mask again (or forget it).</summary>
        public void KeyChanged()
        {
            if (Configured)
            {
                if (_mask is null) _ = LoadMaskAsync();
            }
            else
            {
                _mask = null;
            }
            Update();
        }

        private void Update()
        {
            var configured = Configured;
            _tool.Text = configured ? "· " + _integration.ToolName() : "";
            _keyRow.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
            _maskText.Text = _mask ?? "Saved";
            AutomationProperties.SetName(_maskText, $"Saved key ending {(_mask is { Length: > 4 } m ? m[^4..] : "")}");
            _test.Content = _testing ? "Testing…" : "Test";
            _test.IsEnabled = !_testing;
            _hint.Text = configured ? "Replace the key" : "API key";
            _hint.Visibility = _box.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            _save.IsEnabled = _box.Password.Trim().Length > 0;
            _problemText.Text = _problem ?? "";
            _problemLine.Visibility = _problem is null ? Visibility.Collapsed : Visibility.Visible;
            if (_result is { } result)
            {
                var brush = result.Ok ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush";
                _resultGlyph.Text = result.Ok ? Icons.CheckMark : Icons.Error;
                _resultGlyph.SetResourceReference(TextBlock.ForegroundProperty, brush);
                _resultText.Text = result.Message;
                _resultText.SetResourceReference(ForegroundProperty, brush);
                _resultLine.Visibility = Visibility.Visible;
            }
            else
            {
                _resultLine.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>Read the saved key off the UI thread and keep only its mask.</summary>
        private async Task LoadMaskAsync()
        {
            var read = ++_maskRead;
            var keys = _config.IntegrationKeys;
            var integration = _integration;
            var mask = await Task.Run(() => keys.Key(integration) is { } key ? Integrations.Mask(key) : null);
            if (read != _maskRead || !Configured) return;
            _mask = mask;
            Update();
        }

        private void Save()
        {
            var key = _box.Password.Trim();
            if (key.Length == 0) return;
            if (Integrations.KeyProblem(key, _integration) is { } found)
            {
                _problem = found;
                Update();
                return;
            }
            _problem = null;
            _maskRead++; // a read already on its way would show the old key's mask
            if (_config.SetIntegrationKey(key, _integration) is { } failure)
            {
                _problem = failure;
                Update();
                return;
            }
            _box.Clear();
            _mask = Integrations.Mask(key);
            Update();
            _ = TestAsync();
        }

        private void Remove()
        {
            var name = _integration.DisplayName();
            if (!Dialog.Confirm($"Remove the {name} key?",
                    $"It's deleted from Credential Manager and the agent loses {_integration.ToolName()}. You can paste it again later.",
                    "Remove Key", destructive: true))
                return;
            _maskRead++;
            _testRun++;
            var failure = _config.SetIntegrationKey(null, _integration);
            _mask = null;
            _testing = false;
            _result = null;
            _problem = failure;
            Update();
        }

        /// <summary>Ask the service whether the saved key works (off the UI thread), and show what it said.</summary>
        private async Task TestAsync()
        {
            // A test of a key saved since replaces the one on its way (whose answer was about the old key).
            var run = ++_testRun;
            _testing = true;
            _result = null;
            Update();
            var keys = _config.IntegrationKeys;
            var integration = _integration;
            var ct = _work.Token;
            IntegrationCheck check;
            try
            {
                check = await Task.Run(async () => keys.Key(integration) is { } key
                    ? await IntegrationCheck.RunAsync(integration, key, cancellationToken: ct).ConfigureAwait(false)
                    : new IntegrationCheck(false, "No key is saved."), CancellationToken.None);
            }
            catch (Exception error)
            {
                check = new IntegrationCheck(false, error.Message);
            }
            if (run != _testRun) return;
            _testing = false;
            _result = ct.IsCancellationRequested ? null : check;
            Update();
        }
    }
}

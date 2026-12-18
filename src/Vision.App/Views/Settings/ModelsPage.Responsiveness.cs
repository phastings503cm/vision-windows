using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Settings;

// MARK: - Settings › AI Models, quieter and cheaper (Vision for macOS 0.22: 46e9917, 3484718, 90b6a9f)
//
// - The custom-terms box commits 500 ms after typing stops (and when the box loses focus or the page goes), and only when its
//   trimmed, non-empty lines differ from the stored ones. A commit re-seals the terms, rebuilds every chat's engine and
//   redraws the sensitive strip — once per pause, not per keystroke.
// - Sensitive data sits folded under the roster, its heading saying whether masking is on.
// - Each route row has Edit… and a "⋯" menu (Duplicate, Remove…); Test All has Test Primary Only beside it; the setup wizard
//   is in the Add menu.

public sealed partial class ModelsPage
{
    /// <summary>How long after the last keystroke the custom terms are committed.</summary>
    public static readonly TimeSpan TermsCommitDelay = TimeSpan.FromMilliseconds(500);

    private DispatcherTimer? _termsCommit;
    private TextBox? _termsBox;
    private TextBlock? _privacyState;

    /// <summary>The terms box commits after a pause in the typing, on leaving it, and when the page is unloaded.</summary>
    private void WatchTerms(TextBox terms)
    {
        _termsBox = terms;
        _termsCommit = new DispatcherTimer(DispatcherPriority.Background) { Interval = TermsCommitDelay };
        _termsCommit.Tick += (_, _) => CommitTerms();
        terms.TextChanged += (_, _) =>
        {
            _termsCommit.Stop();
            _termsCommit.Start();
        };
        terms.LostKeyboardFocus += (_, _) => CommitTerms();
        Unloaded += (_, _) => CommitTerms();
    }

    /// <summary>The box's lines into the shield's settings, when they differ from the stored ones.</summary>
    private void CommitTerms()
    {
        _termsCommit?.Stop();
        if (_termsBox is null || !_model.Config.CommitCustomTerms(_termsBox.Text)) return;
        UpdateTermProblems();
        UpdateTry();
    }

    /// <summary>The Sensitive data cards, folded away (not remembered) under a heading that says whether masking is on.</summary>
    private Expander SensitiveDataExpander()
    {
        _privacyState = Ui.Secondary("", 12);
        _privacyState.VerticalAlignment = VerticalAlignment.Center;
        _privacyState.Margin = new Thickness(10, 1, 0, 0);
        var icon = Ui.Glyph(Icons.Hide, 15);
        icon.Margin = new Thickness(0, 0, 8, 0);
        var title = Ui.Text("Sensitive data", 13.5, FontWeights.SemiBold, wrap: false);
        title.VerticalAlignment = VerticalAlignment.Center;
        var header = Ui.Stack(Orientation.Horizontal, icon, title, _privacyState);
        _privacy.Margin = new Thickness(0, 8, 0, 0);
        var expander = new Expander
        {
            Header = header,
            Content = _privacy,
            IsExpanded = false,
            Margin = new Thickness(0, 12, 0, 0),
        };
        AutomationProperties.SetName(expander, "Sensitive data");
        ShowPrivacyState();
        // The heading follows the master switch (and a restore); subscribed only while the page is showing.
        PropertyChangedEventHandler changed = (_, e) =>
        {
            if (e.PropertyName is nameof(AppConfig.Privacy)) Dispatcher.BeginInvoke(ShowPrivacyState);
        };
        Loaded += (_, _) =>
        {
            _model.Config.PropertyChanged -= changed;
            _model.Config.PropertyChanged += changed;
            ShowPrivacyState();
        };
        Unloaded += (_, _) => _model.Config.PropertyChanged -= changed;
        return expander;
    }

    private void ShowPrivacyState()
    {
        if (_privacyState is not null) _privacyState.Text = PrivacyStateText(_model.Config.Privacy);
    }

    /// <summary>The folded heading's status line.</summary>
    internal static string PrivacyStateText(PrivacySettings privacy) =>
        privacy.Mask ? "Masked for models that aren't private" : "Not masked";

    /// <summary>A fleet chip's words: the route and how many subagents it runs at once ("name ×N").</summary>
    internal static string FleetChipText(string label, int parallel) => $"{label} ×{parallel}";

    /// <summary>"⋯" beside Edit…: Duplicate (not for Claude Code, whose Edit opens its own page, so a copy couldn't be changed),
    /// then Remove…, which asks as before.</summary>
    private Button MoreActionsButton(ProviderProfile provider, Button remove)
    {
        var more = new Button
        {
            Content = Icons.More,
            ToolTip = ClaudeCodeRoutes.IsClaudeCode(provider) ? "Remove this model" : "Duplicate or remove this model",
            Margin = new Thickness(6, 0, 0, 0),
        };
        more.SetResourceReference(StyleProperty, "IconButton");
        AutomationProperties.SetName(more, $"More actions for {provider.DisplayName}");
        more.Click += (_, _) =>
        {
            var menu = new ContextMenu();
            if (!ClaudeCodeRoutes.IsClaudeCode(provider))
            {
                var duplicate = Menus.Item("Duplicate", () => Duplicate(provider), Icons.Copy);
                duplicate.ToolTip = DuplicateHelp;
                menu.Items.Add(duplicate);
                menu.Items.Add(new Separator());
            }
            menu.Items.Add(Menus.Item("Remove…", () => remove.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)),
                Icons.Delete));
            Menus.Open(menu, more);
        };
        return more;
    }

    /// <summary>Test All, and a "▾" beside it whose menu tests only the primary.</summary>
    private FrameworkElement TestAllSplitButton()
    {
        var all = Ui.Button("Test All", () => _ = TestAllAsync(),
            tooltip: "Check every model that's on answers, and show the result as a dot on each (the menu tests only the primary)");
        var arrow = new Button { Content = "▾", Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(2, 0, 0, 0), ToolTip = "More tests" };
        AutomationProperties.SetName(arrow, "More tests");
        arrow.Click += (_, _) =>
        {
            var menu = new ContextMenu();
            menu.Items.Add(Menus.Item("Test Primary Only", () => _ = TestAllAsync(primaryOnly: true), enabled: _model.Config.ActiveProvider is not null));
            Menus.Open(menu, arrow);
        };
        void Enable()
        {
            all.IsEnabled = arrow.IsEnabled = _model.Config.Providers.Count > 0;
        }
        Enable();
        _model.Config.Providers.CollectionChanged += (_, _) => Enable();
        return Ui.Stack(Orientation.Horizontal, all, arrow);
    }
}

using System.Windows;
using System.Windows.Controls;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Settings;

// MARK: - Settings › AI Models: allow subagents, per provider (Vision for macOS 0.26: d5ea9fa, dec3bda)
//
// - Every model has the Subagent switch, the primary included: ticked, subagents may run on it; for the primary, next to the
//   chat, under the same address and key. A model nobody decided about behaves as before: a chat's own model runs its
//   subagents, the others take none.
// - Under a model that allows them, on a line of its own: how many at a time, and which model they use (another one of the same
//   provider, or "Another Model…" in the editor). Amazon Bedrock's own buttons stay with the row's actions, never beside the
//   subagents' model, so "Change…" can't read as changing that one.
// - The card at the top says where subagents run for chats on the primary, or that they are off, with a button to allow them.
// - The route editor has a Subagents section: Allow subagents, at the same time, the subagents' model.

public sealed partial class ModelsPage
{
    /// <summary>What "Subagent" does on the primary.</summary>
    public const string PrimarySubagentHelp =
        "Allow subagents on the primary's own provider too: they work next to the chat, under the same address and key. Unticked, a chat on it does everything itself.";

    /// <summary>What "Subagent" does on any other model.</summary>
    public const string OtherSubagentHelp =
        "Allow subagents here: this model takes side tasks from chats on other models, in parallel. A chat never uses its own model's machine as a subagent server.";

    private bool _watchingSubagents;

    /// <summary>The page follows subagent settings changed anywhere (the model menu's ticks, a number picked here that the card
    /// counts): it is drawn again. Only while it is shown, so a closed Settings window isn't kept alive by the settings.</summary>
    private void WatchSubagentSettings()
    {
        Loaded += (_, _) =>
        {
            if (_watchingSubagents) return;
            _watchingSubagents = true;
            _model.Config.SubagentSettingsChanged += OnSubagentSettingsChanged;
        };
        Unloaded += (_, _) =>
        {
            if (!_watchingSubagents) return;
            _watchingSubagents = false;
            _model.Config.SubagentSettingsChanged -= OnSubagentSettingsChanged;
        };
    }

    // (After the control that changed it has finished with its own event.)
    private void OnSubagentSettingsChanged() => Dispatcher.BeginInvoke(Rebuild);

    /// <summary>The Subagent switch's words for a route: what ticking it does there, and — for a route nobody decided about — what
    /// it does until then.</summary>
    private string SubagentToolTip(ProviderProfile route, bool primary)
    {
        var text = ClaudeCodeRoutes.IsClaudeCode(route) ? ClaudeCodeSubagentHelp
            : GuardianRoutes.IsGuardian(route) ? GuardianSubagentHelp
            : primary ? PrimarySubagentHelp : OtherSubagentHelp;
        if (!primary && route.SubagentChoice() is null)
            text += " Until you choose, a chat on this model still runs its own subagents on it.";
        return text;
    }

    /// <summary>The Subagent switch for a route: what Settings shows (the user's choice, else on for the primary), stored as a
    /// choice when clicked.</summary>
    private CheckBox SubagentSwitch(ProviderProfile provider, bool primary, bool enabled)
    {
        var config = _model.Config;
        var worker = new CheckBox
        {
            Content = "Subagent",
            IsChecked = config.AllowsSubagents(provider),
            IsEnabled = enabled,
            Margin = new Thickness(0, 0, 6, 4),
            ToolTip = SubagentToolTip(provider, primary),
        };
        worker.Click += (_, _) =>
        {
            config.SetSubagentWorker(provider.RouteId, worker.IsChecked == true);
            Rebuild();
        };
        return worker;
    }

    /// <summary>How many subagents at once and which model they use: one line under a route that allows them (null otherwise),
    /// with what keeps it from getting any when something does.</summary>
    private FrameworkElement? SubagentLine(ProviderProfile provider, bool primary, bool enabled)
    {
        var config = _model.Config;
        if (!enabled || !config.AllowsSubagents(provider)) return null;
        var line = new WrapPanel();
        line.Children.Add(WithMargin(Ui.Secondary("Subagents:", 12), new Thickness(0, 4, 8, 4)));
        var limit = new ComboBox { MinWidth = 110, Margin = new Thickness(0, 0, 8, 4), ToolTip = LimitHelp(provider) };
        foreach (var count in ProviderSubagents.Choices(provider, primary))
            limit.Items.Add(new ComboBoxItem { Content = $"{count} at a time", Tag = count, IsSelected = count == config.SubagentLimit(provider) });
        limit.SelectionChanged += (_, _) =>
        {
            if (limit.SelectedItem is ComboBoxItem { Tag: int chosen } && chosen != config.SubagentLimit(provider))
                config.SetSubagentParallel(provider.RouteId, chosen);
        };
        line.Children.Add(limit);
        var served = _model.Host.KnownModels(provider);
        // A server of the user's own that serves one model has no other to offer (it is followed, whatever it serves).
        if (!ClaudeCodeRoutes.IsClaudeCode(provider) && (provider.OtherSubagentModel() is not null || !(provider.IsSelfHosted && served.Count == 1)))
        {
            line.Children.Add(WithMargin(Ui.Secondary("on", 12), new Thickness(0, 4, 8, 4)));
            line.Children.Add(ModelChoice(provider, primary, served));
        }
        var stack = new StackPanel();
        stack.Children.Add(line);
        if (SubagentNote(provider, primary) is { } note) stack.Children.Add(note);
        return stack;
    }

    private static string LimitHelp(ProviderProfile provider)
    {
        const string help = "How many subagents may work here at the same time.";
        return provider.IsMetered() ? help : help + " " + ProviderSubagents.OneSlotAdvice;
    }

    /// <summary>The model subagents use on this provider: the same one, another it serves, or "Another Model…" (the editor).</summary>
    private ComboBox ModelChoice(ProviderProfile provider, bool primary, IReadOnlyList<string> served)
    {
        var config = _model.Config;
        var current = provider.OtherSubagentModel();
        var same = primary ? "Same model as the chat" : "Same model";
        var box = new ComboBox
        {
            MinWidth = 200,
            MaxWidth = 280,
            Margin = new Thickness(0, 0, 8, 4),
            ToolTip = "The model subagents use on this provider, under the same key: a cheaper or faster one, say",
        };
        box.Items.Add(new ComboBoxItem { Content = same, Tag = "", IsSelected = current is null });
        foreach (var name in ProviderSubagents.ModelChoices(provider, served))
            box.Items.Add(new ComboBoxItem { Content = name, Tag = name, IsSelected = name == current });
        box.Items.Add(new Separator());
        var another = new ComboBoxItem { Content = "Another Model…", Tag = AnotherModel };
        box.Items.Add(another);
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is not ComboBoxItem { Tag: string chosen }) return;
            if (chosen == AnotherModel)
            {
                // Typed in the editor; the menu shows what holds now.
                Dispatcher.BeginInvoke(() =>
                {
                    Edit(provider);
                    Rebuild();
                });
                return;
            }
            if (chosen == (current ?? "")) return;
            config.SetSubagentModel(provider.RouteId, chosen.Length == 0 ? null : chosen);
            Dispatcher.BeginInvoke(Rebuild);
        };
        return box;
    }

    private const string AnotherModel = "\u0001another";

    /// <summary>Why a route that allows subagents may get none, or none of some work; or, for the primary nobody decided about,
    /// that chats on other models don't use it until it is chosen for them too.</summary>
    private FrameworkElement? SubagentNote(ProviderProfile provider, bool primary)
    {
        var config = _model.Config;
        var pool = _model.Host.PrimarySubagentPool();
        if (primary)
        {
            if (pool is { HasWorkers: true } && !config.SubagentsUsePrimary)
                return Note("Kept free for the chat: the other models take the subagents.", "Change that with the box at the top of this page.");
            if (provider.SubagentChoice() is null && config.Providers.Any(p => p.RouteId != provider.RouteId && p.IsEnabled))
            {
                var text = Ui.Secondary("Runs the subagents of chats on it. Chats on other models hand it side tasks once you choose that:", 12);
                text.ToolTip = "A model nobody chose for subagents runs its own chats' subagents and takes none from chats on other models.";
                var link = Ui.LinkButton("Take theirs too", () =>
                {
                    config.SetSubagentWorker(provider.RouteId, true);
                    Rebuild();
                });
                var row = Ui.Stack(Orientation.Horizontal, text, WithMargin(link, new Thickness(6, 0, 0, 0)));
                row.Margin = new Thickness(0, 2, 0, 0);
                return row;
            }
            return null;
        }
        // A second route on a machine already enlisted (a Spark serves one model at a time): a chat uses only the first.
        if (SameMachineAs(provider) is { } first)
            return Note($"· the same machine as {first}: a chat uses only the first of them",
                "A server you run yourself serves one model at a time; a second route on it would only queue behind the first.");
        if (provider.IsInteractiveOnly)
            return Note("Not for the queue or a goal: this plan is for interactive use only.",
                "Unattended work hands its side tasks to the other models that allow subagents. With none, it does everything itself.");
        return null;
    }

    private static TextBlock Note(string text, string help)
    {
        var note = Ui.Secondary(text, 12);
        note.ToolTip = help;
        note.Margin = new Thickness(0, 2, 0, 0);
        return note;
    }

    /// <summary>Where subagents run and how many at once, with a single model too: next to the chat on the primary's provider, on
    /// other models (drawn as a line of chips), or nowhere, with a button to allow them. Below it the one choice that applies to
    /// them all, and what more of them at once costs.</summary>
    private void RebuildSubagentCard()
    {
        _fleet.Children.Clear();
        var config = _model.Config;
        if (config.Providers.Count == 0 || config.Providers.FirstOrDefault(p => p.RouteId == config.ActiveRoute) is not { } primary) return;
        var host = _model.Host;
        if (host.PrimarySubagentSummary() is not { } summary || host.PrimarySubagentPool() is not { } pool) return;
        var text = new StackPanel();
        text.Children.Add(Ui.Text(summary.Headline, 13, FontWeights.SemiBold));
        if (summary.Detail is { } detail) text.Children.Add(WithMargin(Ui.Secondary(detail), new Thickness(0, 3, 0, 0)));
        if (summary.Offer is { } offer)
        {
            var allow = Ui.Button($"Allow on {AgentHost.RouteLabel(offer)}", () =>
            {
                config.SetSubagentWorker(offer.RouteId, true);
                Rebuild();
            }, tooltip: "Let subagents run on the primary's own provider, next to the chat");
            allow.HorizontalAlignment = HorizontalAlignment.Left;
            allow.Margin = new Thickness(0, 6, 0, 0);
            text.Children.Add(allow);
        }
        if (pool.HasWorkers)
        {
            // "name ×N", scrolling sideways rather than wrapping or cutting when there are many; the full words are the tooltip.
            var chips = new StackPanel { Orientation = Orientation.Horizontal };
            chips.Children.Add(Chip(AgentHost.RouteLabel(primary), $"{AgentHost.RouteLabel(primary)} leads chats on it", lead: true));
            chips.Children.Add(WithMargin(Ui.Glyph("\uE72A", 12), new Thickness(0, 0, 6, 6)));
            foreach (var entry in pool.Workers)
            {
                var route = config.Providers.FirstOrDefault(p => p.RouteId == entry.RouteId) ?? config.UsableRoute(entry.RouteId);
                var words = $"{entry.Label} · {entry.Parallel} {(entry.Parallel == 1 ? "subagent" : "subagents")} at a time · {(entry.IsPrivate ? "private" : "not private")} · {entry.Tier.Word()}";
                chips.Children.Add(Chip(FleetChipText(entry.Label, entry.Parallel), words + (route is null ? "" : "\n" + SubagentToolTip(route, primary: false)), lead: false));
            }
            text.Children.Add(new ScrollViewer
            {
                Content = chips,
                Margin = new Thickness(0, 6, 0, 0),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            });
            // Only a choice when the primary allows subagents too.
            if (primary.AllowsSubagents(leading: true))
            {
                var also = Ui.Check("When those are all busy, let subagents use the chat's own model too", config.SubagentsUsePrimary, on =>
                {
                    config.SubagentsUsePrimary = on;
                    _model.Host.RefreshFleet();
                    Rebuild();
                });
                also.Margin = new Thickness(0, 4, 0, 0);
                text.Children.Add(also);
            }
        }
        if (summary.Cost is { } cost) text.Children.Add(WithMargin(Ui.Secondary(cost), new Thickness(0, 6, 0, 0)));
        var each = Ui.Secondary("This is for chats on the primary. A chat on another model leads its own subagents the same way — the Subagents item in " +
                                "its model menu says where they run. A chat on Claude Code uses Claude Code's own subagents.");
        each.Margin = new Thickness(0, 6, 0, 0);
        text.Children.Add(each);
        var card = Ui.Card(text);
        card.Margin = new Thickness(0, 0, 0, 10);
        _fleet.Children.Add(card);
    }

    private static Border Chip(string text, string tooltip, bool lead)
    {
        var chip = new Border
        {
            Child = Ui.Text(text, 12, lead ? FontWeights.SemiBold : null, wrap: false),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 6, 6),
            CornerRadius = new CornerRadius(10),
            ToolTip = tooltip,
        };
        chip.SetResourceReference(Border.BackgroundProperty, lead ? "AccentFillColorSecondaryBrush" : "SubtleFillColorSecondaryBrush");
        return chip;
    }
}

// MARK: - The route editor's Subagents section

public sealed partial class ProviderEditorWindow
{
    private readonly CheckBox _allowSubagents = new() { Content = "Allow subagents" };
    private readonly ComboBox _subagentsAtOnce = new() { MinWidth = 120 };
    private readonly ComboBox _subagentModel = new() { IsEditable = true, MinWidth = 260 };
    private readonly StackPanel _subagentRows = new();
    private readonly TextBlock _subagentCost = Ui.Secondary("", 11.5);
    /// <summary>What the user chose here; null while they haven't touched it (nothing is written then).</summary>
    private bool? _subagentChoice;
    private int? _subagentLimit;

    /// <summary>Whether this route leads, which decides what "never chosen" means for subagents: it is the primary, or a new route
    /// (saving one makes it the primary).</summary>
    private bool Leads =>
        _original.RouteId == _model.Config.ActiveRoute || !_model.Config.Providers.Any(p => p.RouteId == _original.RouteId);

    /// <summary>Whether subagents may run here, how many at once, and which model they use.</summary>
    private UIElement SubagentsSection(ProviderProfile profile)
    {
        var leads = Leads;
        _allowSubagents.IsChecked = profile.AllowsSubagents(leads);
        _allowSubagents.Click += (_, _) =>
        {
            _subagentChoice = _allowSubagents.IsChecked == true;
            ShowSubagentRows();
        };
        foreach (var count in ProviderSubagents.Choices(profile, leads))
            _subagentsAtOnce.Items.Add(new ComboBoxItem { Content = count.ToString(System.Globalization.CultureInfo.InvariantCulture), Tag = count,
                IsSelected = count == profile.SubagentLimit(leads) });
        _subagentsAtOnce.SelectionChanged += (_, _) =>
        {
            if (_subagentsAtOnce.SelectedItem is ComboBoxItem { Tag: int chosen }) _subagentLimit = chosen;
        };
        _subagentModel.SetResourceReference(Control.FontFamilyProperty, "MonoFont");
        _subagentModel.Text = profile.OtherSubagentModel() ?? "";
        _subagentModel.ToolTip = "Blank: the same model as above";
        // What the server is known to serve (and what Discover found), offered when the list opens.
        _subagentModel.DropDownOpened += (_, _) =>
        {
            var typed = _subagentModel.Text;
            var served = _model.Host.KnownModels(_original).Concat(_modelName.Items.OfType<string>()).Distinct(StringComparer.Ordinal).ToList();
            _subagentModel.Items.Clear();
            var typedRoute = _original with { Model = _modelName.Text.Trim(), SubagentModel = typed.Trim() };
            foreach (var name in ProviderSubagents.ModelChoices(typedRoute, served)) _subagentModel.Items.Add(name);
            _subagentModel.Text = typed;
        };
        var explain = Ui.Secondary("The chat hands parts of a job to subagents, which run side by side. While a chat runs on this model they work next " +
                                   "to it, under the same address and key; otherwise this route takes them for whichever model leads the chat.", 11.5);
        explain.Margin = new Thickness(0, 4, 0, 0);
        _subagentRows.Children.Add(Labeled("At the same time", _subagentsAtOnce, profile.IsMetered() ? null : ProviderSubagents.OneSlotAdvice));
        _subagentRows.Children.Add(Labeled("Subagents' model", _subagentModel,
            "Leave blank for the model above. Another one the same server offers can be cheaper or faster; its context window is the server's figure, " +
            "not the one set above. A server of your own that serves a single model keeps using that one."));
        _subagentCost.Margin = new Thickness(0, 6, 0, 0);
        _subagentRows.Children.Add(_subagentCost);
        // What more at once costs follows the address, the kind and the plan's terms as they are changed.
        _url.TextChanged += (_, _) => ShowSubagentRows();
        _name.TextChanged += (_, _) => ShowSubagentRows();
        _kind.SelectionChanged += (_, _) => ShowSubagentRows();
        _interactiveOnly.Click += (_, _) => ShowSubagentRows();
        ShowSubagentRows();
        return Ui.Stack(_allowSubagents, explain, _subagentRows);
    }

    private void ShowSubagentRows()
    {
        var allowed = _allowSubagents.IsChecked == true;
        _subagentRows.Visibility = allowed ? Visibility.Visible : Visibility.Collapsed;
        // (Not the whole draft: what is half typed elsewhere, such as two headers of one name, mustn't matter here.)
        var cost = ProviderSubagents.Cost([_original with
        {
            Kind = SelectedKind, Name = _name.Text.Trim(), BaseUrl = _url.Text.Trim(), Model = _modelName.Text.Trim(),
            InteractiveOnly = _interactiveOnly.IsChecked == true ? true : null,
        }]);
        _subagentCost.Text = cost ?? "";
        _subagentCost.Visibility = cost is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The draft with what was chosen here for subagents, and nothing where nothing was: an answer only once the switch
    /// was clicked, a number only once one was picked, and a model for subagents only when it is another one than the route's own.</summary>
    private ProviderProfile WithSubagents(ProviderProfile draft)
    {
        if (_subagentChoice is { } allow) draft.ChooseSubagents(allow);
        if (_subagentLimit is { } count && count != _original.SubagentLimit(Leads)) draft.SubagentParallel = count;
        draft.SubagentModel = _subagentModel.Text.Trim();
        draft.SubagentModel = draft.OtherSubagentModel();
        return draft;
    }
}

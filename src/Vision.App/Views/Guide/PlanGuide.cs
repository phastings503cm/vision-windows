using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;
using static Vision.App.Views.Guide.GuideVisuals;

namespace Vision.App.Views.Guide;

/// <summary>The pages of "Connect a subscription plan".</summary>
public enum PlanPage { Choose, Key, Paste, Check, Model, Role, Done }

/// <summary>"Connect a subscription plan": GLM (Z.ai), Kimi (Kimi Code, Moonshot), DeepSeek, OpenAI, Qwen (Alibaba Cloud's
/// Coding Plan, Token Plan or Model Studio), Fireworks AI, DigitalOcean or Anthropic's API — which plan and region (and, for
/// Kimi Code, which membership), where to get a key and how, pasting it (kept in Windows Credential Manager), checking it,
/// picking the model, how Vision should use it, and a first hello through it.</summary>
public sealed class PlanGuide : IWizardGuide
{
    private readonly AppModel _model;
    private readonly IGuideHost _host;
    private readonly Dispatcher _dispatcher;
    private bool _disposed;
    private bool _demo;

    public PlanGuide(AppModel model, IGuideHost host, string? plan = null)
    {
        _model = model;
        _host = host;
        _dispatcher = host.Window.Dispatcher;
        _plan = SubscriptionPlans.Find(plan);
        _region = _plan?.DefaultRegion.Id ?? SubscriptionPlans.International;
        SuggestTier();
        _use = model.Config.ActiveProvider is null ? RouteUse.Primary : RouteUse.JustAdd;
    }

    public PlanPage Page { get; private set; } = PlanPage.Choose;
    object IWizardGuide.PageKey => Page;

    public void Activate() => OnShown();

    // MARK: - Header

    private static readonly string[] SectionTitles = ["Which plan?", "Get your key", "Paste your key", "Check it", "Pick the model", "How Vision uses it", "Done"];

    public int SectionCount => SectionTitles.Length;
    public int SectionIndex => (int)Page;
    public string Title => $"Connect a subscription plan · {SectionTitles[SectionIndex]}";
    public string StepText => $"Step {SectionIndex + 1} of {SectionCount}";

    public string NextLabel => Page switch
    {
        PlanPage.Key => "I have my key",
        PlanPage.Role => "Save and say hello",
        PlanPage.Done => "Start chatting",
        _ => "Next",
    };

    public bool CanAdvance => Page switch
    {
        PlanPage.Choose => _plan is { } plan && (!plan.HasTiers || Tier is not null),
        PlanPage.Paste => Key.Length > 0,
        PlanPage.Check => _checked && !_checking,
        PlanPage.Model => _chosen is { Length: > 0 },
        PlanPage.Done => _saved && !_saving,
        _ => true,
    };

    public string? SecondaryLabel => null;
    public void Secondary() { }

    public void Next()
    {
        if (!CanAdvance) return;
        try
        {
            if (Page == PlanPage.Done) _host.FinishGuide();
            else Go(Page + 1);
        }
        catch (Exception error)
        {
            App.WriteCrashLog(error, "plan guide");
        }
    }

    public void Back()
    {
        if (Page == PlanPage.Choose)
        {
            _host.LeaveGuide();
            return;
        }
        Go(Page - 1);
    }

    private void Go(PlanPage page)
    {
        Page = page;
        OnShown();
        _host.Render();
    }

    private void OnShown()
    {
        if (_demo) return;
        switch (Page)
        {
            case PlanPage.Check:
                if (!_checked && !_checking) _ = CheckAsync();
                break;
            case PlanPage.Done:
                if (!_saved && !_saving) _ = SaveAsync();
                break;
        }
    }

    private void RenderIf(PlanPage page)
    {
        if (_disposed) return;
        if (Page == page) _host.Render();
        else _host.RefreshChrome();
    }

    public UIElement Render() => Page switch
    {
        PlanPage.Choose => ChoosePage(),
        PlanPage.Key => KeyPage(),
        PlanPage.Paste => PastePage(),
        PlanPage.Check => CheckPage(),
        PlanPage.Model => ModelPage(),
        PlanPage.Role => RolePage(),
        _ => DonePage(),
    };

    public void Dispose()
    {
        _disposed = true;
        _work?.Cancel();
    }

    // MARK: - Which plan?

    private SubscriptionPlan? _plan;
    private string _region;

    /// <summary>The membership, for a plan that is sold in several (Kimi Code's Plus, Pro, Max and Ultra): picked here
    /// (<see cref="_tierPicked"/>), or the one a saved route of this account has.</summary>
    private string? _tier;
    private bool _tierPicked;

    private PlanRegion Region => _plan!.Region(_region);
    private PlanTier? Tier => _plan?.Tier(_tier);

    /// <summary>Until one is picked: the membership the user's saved routes with this plan and region have, if any.</summary>
    private void SuggestTier()
    {
        if (_tierPicked) return;
        _tier = _plan is { } plan ? SubscriptionPlans.SavedTier(plan, _region, _model.Config.Providers, _model.Config.ActiveRoute)?.Id : null;
    }

    private UIElement ChoosePage()
    {
        var panel = Ui.Stack(
            Heading("Which plan do you have?"),
            Lead("Pick the plan or API you pay for. Vision shows where to get its key next — and it never needs your account password."));
        foreach (var plan in SubscriptionPlans.All)
        {
            var chosen = plan;
            panel.Children.Add(Choice(plan.Id == SubscriptionPlans.OpenAi ? Icons.Cloud : Icons.Key, plan.Name, $"{plan.Provider} · {plan.Summary}",
                _plan?.Id == plan.Id, () =>
                {
                    if (_plan?.Id != chosen.Id)
                    {
                        _plan = chosen;
                        _region = chosen.DefaultRegion.Id;
                        _tierPicked = false;
                        SuggestTier();
                        Forget();
                    }
                    _host.Render();
                }));
            // Next waits for the membership, so it is asked right below the plan, not under the last of the cards.
            if (_plan?.Id == plan.Id && plan.HasTiers) panel.Children.Add(MembershipChoice(plan));
        }
        if (_plan is { HasRegions: true, HasTiers: false } withRegions)
        {
            // Z.ai's "regions" are its endpoints: which one decides which kind of key works (a Coding Plan key works only on the
            // Coding Plan endpoint), so each says what it is for.
            var endpoints = withRegions.RegionLabel == "Endpoint";
            panel.Children.Add(Subheading(endpoints ? "Which endpoint?" : "Where is your account?"));
            var regions = new StackPanel { Orientation = endpoints ? Orientation.Vertical : Orientation.Horizontal };
            foreach (var region in withRegions.Regions)
            {
                var id = region.Id;
                object content = region.Detail is { } detail && endpoints
                    ? Ui.Stack(Ui.Text(region.Label, 13, FontWeights.SemiBold), Paragraph(detail, 12, "TextFillColorSecondaryBrush"))
                    : region.Label;
                var radio = new RadioButton
                {
                    Content = content, GroupName = "plan-region", IsChecked = _region == id,
                    Margin = endpoints ? new Thickness(0, 2, 0, 6) : new Thickness(0, 0, 20, 0),
                };
                radio.Checked += (_, _) =>
                {
                    if (_region == id) return;
                    _region = id;
                    Forget();
                    _host.RefreshChrome();
                };
                regions.Children.Add(radio);
            }
            panel.Children.Add(regions);
            panel.Children.Add(Paragraph(endpoints && withRegions.Note is { } note ? note : "Keys only work in the region where you made them.",
                12.5, "TextFillColorSecondaryBrush"));
        }
        panel.Children.Add(Aside("Every plan here is an online service: your messages go to the provider's servers. Vision masks sensitive details — keys, emails, phone numbers, card numbers, your own custom terms — before anything is sent to a model that isn't private (Settings › AI Models › Sensitive data)."));
        return panel;
    }

    /// <summary>Which region, then which membership: what each costs and gives there. The prices follow the region in place, so
    /// the keyboard stays where it was.</summary>
    private UIElement MembershipChoice(SubscriptionPlan plan)
    {
        var terms = new List<(PlanTier Tier, RadioButton Radio, TextBlock Text)>();
        var tiers = new StackPanel();
        foreach (var tier in plan.Tiers)
        {
            var id = tier.Id;
            var text = Ui.Secondary(tier.TermsIn(_region), 12);
            var radio = new RadioButton
            {
                Content = Ui.Stack(Ui.Text(tier.Label, 13, FontWeights.SemiBold), text), GroupName = "plan-tier", IsChecked = Tier?.Id == id,
                Margin = new Thickness(0, 2, 0, 2),
            };
            AutomationProperties.SetName(radio, tier.Label);
            AutomationProperties.SetHelpText(radio, text.Text);
            radio.Checked += (_, _) =>
            {
                if (_tier == id) return;
                _tier = id;
                _tierPicked = true;
                TierChanged();
            };
            terms.Add((tier, radio, text));
            tiers.Children.Add(radio);
        }
        var panel = Ui.Stack();
        panel.Margin = new Thickness(14, 0, 0, 12);
        if (plan.HasRegions)
        {
            var regions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            foreach (var region in plan.Regions)
            {
                var id = region.Id;
                var radio = new RadioButton { Content = region.Label, GroupName = "plan-region", IsChecked = _region == id, Margin = new Thickness(0, 0, 20, 0) };
                radio.Checked += (_, _) =>
                {
                    if (_region == id) return;
                    _region = id;
                    SuggestTier();
                    Forget();
                    foreach (var (tier, choice, text) in terms)
                    {
                        text.Text = tier.TermsIn(_region);
                        AutomationProperties.SetHelpText(choice, text.Text);
                        choice.IsChecked = Tier == tier;
                    }
                    _host.RefreshChrome();
                };
                regions.Children.Add(radio);
            }
            panel.Children.Add(Subheading("Where is your account?"));
            panel.Children.Add(regions);
            panel.Children.Add(Paragraph("Keys only work in the region where you made them.", 12.5, "TextFillColorSecondaryBrush"));
        }
        panel.Children.Add(Subheading("Which membership do you have?"));
        panel.Children.Add(tiers);
        if (plan.TierNote is { } note) panel.Children.Add(Paragraph(note, 12.5, "TextFillColorSecondaryBrush"));
        return panel;
    }

    /// <summary>Another membership: the key is as good as it was, but the models offered — and what was saved — may not be.</summary>
    private void TierChanged()
    {
        _chosen = _checked ? Recommend() : null;
        _saved = false;
        _hello = null;
        _host.RefreshChrome();
    }

    /// <summary>A different plan or region: what was checked no longer applies.</summary>
    private void Forget()
    {
        _checked = false;
        _checkError = null;
        _listed = null;
        _only = null;
        _chosen = null;
        _saved = false;
        _hello = null;
    }

    // MARK: - Get your key

    private UIElement KeyPage()
    {
        var plan = _plan!;
        var region = Region;
        var panel = Ui.Stack(
            Heading($"Get your {plan.Provider} key"),
            Lead($"{plan.Name}{(plan.HasRegions ? $", {region.Label}" : "")}{(Tier is { } tier ? $", {tier.Label} membership" : "")}."));
        panel.Children.Add(Steps(plan.KeySteps.ToArray()));
        var buttons = Ui.Buttons(
            Ui.Button($"Open {new Uri(region.KeyPage).Host}", () => ShellIntegration.Open(region.KeyPage), accent: true),
            (region.SubscribePage ?? plan.SubscribeUrl) is { } subscribe && subscribe != region.KeyPage ? Ui.Button("Subscribe", () => ShellIntegration.Open(subscribe)) : null);
        panel.Children.Add(buttons);
        if (region.KeyPageLabel is { } where) panel.Children.Add(Paragraph($"There: {where}.", 12.5, "TextFillColorSecondaryBrush"));
        panel.Children.Add(Note(Tone.Info, plan.KeyHint, "What the key looks like"));
        if (plan.TermsNote is { } terms) panel.Children.Add(Note(Tone.Warning, terms, "The plan's terms"));
        if (plan.Note is { } note) panel.Children.Add(Paragraph(note, 12.5, "TextFillColorSecondaryBrush"));
        panel.Children.Add(Stuck("A key is shown only once. Lost it? Make a new one on the same page and delete the old one."));
        return panel;
    }

    // MARK: - Paste your key

    private readonly PasswordBox _keyBox = PasswordField();
    private bool _keyHooked;
    private string Key => _keyBox.Password.Trim();
    private readonly ContentControl _keyNote = new() { Focusable = false };

    private UIElement PastePage()
    {
        var plan = _plan!;
        if (!_keyHooked)
        {
            _keyHooked = true;
            _keyBox.PasswordChanged += (_, _) =>
            {
                Forget();
                UpdateKeyNote();
                _host.RefreshChrome();
            };
        }
        var panel = Ui.Stack(
            Heading("Paste your key"),
            Lead($"Your {plan.Name} key. Vision keeps it in Windows Credential Manager and sends it only to {new Uri(Region.BaseUrl).Host}."),
            Field("API key", Detach(_keyBox), plan.KeyHint));
        panel.Children.Add(Detach(_keyNote)); // reused from one rendering of the page to the next
        UpdateKeyNote();
        return panel;
    }

    private void UpdateKeyNote()
    {
        _keyNote.Content = _plan?.KeyMistake(_keyBox.Password) is { } mistake ? Note(Tone.Warning, mistake) : null;
    }

    // MARK: - Check it

    private bool _checking;
    private bool _checked;
    private string? _checkError;
    /// <summary>Z.ai: the endpoint the key answered on instead of the chosen one (offered as a switch).</summary>
    private string? _worksOn;
    /// <summary>What /models listed (null when it wasn't asked or didn't work).</summary>
    private IReadOnlyList<string>? _listed;
    /// <summary>The one model of the plan the membership has, when the check found it lacks the recommended one (Kimi's older
    /// Andante); null = all the membership picked here includes.</summary>
    private string? _only;
    private CancellationTokenSource? _work;

    private ProviderProfile Probe(string model)
    {
        var route = _plan!.Route(_region, model, _tier);
        route.ApiKey = Key;
        return route;
    }

    private async Task CheckAsync()
    {
        var plan = _plan!;
        var region = Region;
        _checking = true;
        _checkError = null;
        _worksOn = null;
        _listed = null;
        _only = null;
        RenderIf(PlanPage.Check);
        _work?.Cancel();
        _work = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = _work.Token;
        try
        {
            var client = ProviderClients.Create(Probe(plan.Recommended.Id));
            var listed = false;
            if (plan.ListsModels)
            {
                try
                {
                    _listed = await client.ListModelsAsync(ct);
                    listed = _listed.Count > 0;
                }
                catch (LlmException error) when (error.Kind == LlmErrorKind.Http && (error.StatusCode is 404 or 405 || plan.Id == SubscriptionPlans.Zai))
                {
                    // No model list here: a one-token reply proves the key instead. (Z.ai's check below says what a refused key
                    // means, and which endpoint it belongs to.)
                }
            }
            if (plan.Id == SubscriptionPlans.Zai && ZaiEndpoints.FromRaw(region.Id) is { } endpoint)
            {
                // Z.ai lists models for any valid key on any endpoint, while only the right endpoint can chat: a one-token
                // reply proves it — and when the key or account doesn't fit, the other endpoints say which one it belongs to.
                var result = await ZaiDiagnosis.RunAsync(endpoint, plan.Recommended.Id, (where, token) => PingAsync(plan, where.RawValue(), plan.Recommended.Id, token), ct);
                if (!result.Ok)
                {
                    _checkError = result.Message;
                    _worksOn = result.WorksOn?.RawValue();
                    return;
                }
            }
            else if (!listed || plan.ChecksWithChat)
            {
                _only = await SubscriptionPlans.CheckWithReplyAsync(plan, model => PingAsync(plan, region.Id, model, ct));
            }
            _checked = true;
            _chosen ??= Recommend();
        }
        catch (LlmException error) when (error.Kind == LlmErrorKind.Http)
        {
            _checkError = error.Message.Length > 0 && error.Message != LlmException.Http(error.StatusCode, error.Body).Message
                          // A plan's "slow down" or used-up quota in the generic words is explained like any refusal.
                          && error.Message != LlmException.Throttled(error.StatusCode, error.RetryAfter, error.Body).Message
                ? error.Message
                : SubscriptionPlans.ExplainError(plan, region, error.StatusCode, error.Body);
        }
        catch (LlmException error) when (error.Kind is LlmErrorKind.Connection or LlmErrorKind.Sse)
        {
            _checkError = $"Couldn't reach {region.BaseUrl}. Check this PC is online (and that nothing blocks the address), then try again.";
        }
        catch (OperationCanceledException) when (!_disposed)
        {
            _checkError = $"{region.BaseUrl} didn't answer within a minute. Try again.";
        }
        catch (Exception error)
        {
            _checkError = AgentHost.Describe(error);
        }
        finally
        {
            _checking = false;
            RenderIf(PlanPage.Check);
        }
    }

    /// <summary>A one-token reply from <paramref name="model"/> in <paramref name="region"/>: proves the key works there (throws
    /// what the server said).</summary>
    private async Task PingAsync(SubscriptionPlan plan, string region, string model, CancellationToken ct)
    {
        var route = plan.Route(region, model);
        route.ApiKey = Key;
        var request = new LlmRequest("", [LlmMessage.User("Reply with OK.")], [], model, MaxTokens: 1);
        await foreach (var _ in ProviderClients.Create(route).StreamAsync(request, ct)) { }
    }

    private UIElement CheckPage()
    {
        var plan = _plan!;
        var panel = Ui.Stack(
            Heading("Checking your key"),
            Lead(plan.ListsModels && !plan.ChecksWithChat ? "Vision asks the plan which models your key can use." : "Vision sends a one-word request to check the key works."));
        if (_checking) panel.Children.Add(Busy($"Asking {new Uri(Region.BaseUrl).Host}…"));
        else if (_checkError is { } error)
        {
            var switchTo = _worksOn is { } other && _plan!.Regions.FirstOrDefault(r => r.Id == other) is { } better
                ? Ui.Button($"Switch to {better.Label}", () =>
                {
                    _region = better.Id;
                    Forget();
                    _ = CheckAsync();
                }, accent: true)
                : null;
            panel.Children.Add(Note(Tone.Error, error, "The key didn't work",
                Ui.Buttons(switchTo, Ui.Button("Try again", () => _ = CheckAsync(), accent: switchTo is null))));
        }
        else if (_checked)
            panel.Children.Add(Note(Tone.Success, _listed is { Count: > 0 } ? $"Your key works — {Offered().Count} model(s) available."
                : _only is { } only ? $"Your key works. Your membership doesn't include {plan.Recommended.Id}, so Vision offers {only}."
                : "Your key works.", "It's accepted"));
        return panel;
    }

    // MARK: - Pick the model

    private string? _chosen;

    /// <summary>The models to offer: what /models listed (chat models only; the plan's own first), else the plan's presets —
    /// those the membership includes (<see cref="SubscriptionPlans.Offered"/>), or the only one the check found it has.</summary>
    private IReadOnlyList<string> Offered() => _only is { } only ? [only] : SubscriptionPlans.Offered(_plan!, _listed, _tier);

    private string Recommend()
    {
        var plan = _plan!;
        var offered = Offered();
        if (plan.Id == SubscriptionPlans.OpenAi && SubscriptionPlans.RecommendOpenAiModel(offered) is { } newest) return newest;
        return offered.FirstOrDefault(id => id == plan.Recommended.Id) ?? offered.FirstOrDefault() ?? plan.Recommended.Id;
    }

    /// <summary>"  · 1M context" for a preset with a known window — unless its note already says it ("V4 Pro · 1M context · text",
    /// "Fable 5.1 · the most capable · 1M").</summary>
    private static string WindowText(PlanModel? model)
    {
        if (model?.Context is not { } context) return "";
        var size = Fmt.Short(context);
        if (model.Note is { } note && (note.Contains("context", StringComparison.OrdinalIgnoreCase) || note.Contains(size, StringComparison.Ordinal))) return "";
        return $"  · {size} context";
    }

    private UIElement ModelPage()
    {
        var plan = _plan!;
        var recommended = Recommend();
        var panel = Ui.Stack(
            Heading("Pick the model"),
            Lead(_only is not null ? $"Your membership doesn't include {plan.Recommended.Id}. This is the model it has."
                : _listed is { Count: > 0 } ? "These are the models your key can use. The recommended one is chosen."
                : Tier is { } tier ? $"The models a {tier.Label} membership includes. The recommended one is chosen."
                : "The models this plan offers. The recommended one is chosen."));
        var list = new StackPanel();
        foreach (var id in Offered())
        {
            var known = plan.ModelsFor(_tier).FirstOrDefault(m => m.Id == id);
            var label = id + (id == recommended ? "  — recommended" : "") + (known?.Note is { } note ? $"  · {note}" : "") + WindowText(known);
            var radio = new RadioButton { Content = label, GroupName = "plan-model", IsChecked = _chosen == id, Margin = new Thickness(0, 3, 0, 3) };
            var value = id;
            radio.Checked += (_, _) =>
            {
                _chosen = value;
                _host.RefreshChrome();
            };
            list.Children.Add(radio);
        }
        panel.Children.Add(Ui.Card(new ScrollViewer { Content = list, MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }));
        if (_chosen is { } chosen && ModelRequestRules.For(Probe(chosen), chosen) is { AlwaysThinks: true } rules)
            panel.Children.Add(Paragraph(rules.ThinkingLevels.Count == 0
                ? "This model always thinks before it answers, and takes no thinking setting."
                : $"This model always thinks before it answers; the thinking setting picks how much ({string.Join(", ", rules.ThinkingLevels.Select(rules.Label))} — Off asks for the least).",
                12.5, "TextFillColorSecondaryBrush"));
        return panel;
    }

    // MARK: - How Vision uses it

    private RouteUse _use;
    private bool _private;

    private UIElement RolePage()
    {
        var plan = _plan!;
        var panel = Ui.Stack(
            Heading("How should Vision use it?"),
            Lead("You can change this any time in Settings › AI Models."));
        void Use(RouteUse use, string glyph, string title, string detail) =>
            panel.Children.Add(Choice(glyph, title, detail, _use == use, () =>
            {
                _use = use;
                _host.Render();
            }));
        Use(RouteUse.Primary, Icons.Chat, "Primary", "It answers you, and runs the main agent.");
        Use(RouteUse.Subagent, Icons.People, "Subagent", "It takes side tasks the primary hands out, in parallel.");
        Use(RouteUse.Backup, Icons.Sync, "Backup", "It takes over when the primary stops answering.");
        Use(RouteUse.JustAdd, Icons.Add, "Just add it", "It's there in the model menu when you want it.");
        if (plan.InteractiveOnly)
            panel.Children.Add(Note(Tone.Info, "Under this plan's terms Vision uses it only while you're there: as the primary, task lists won't run on it, and a /goal goes one round at a time.", "Interactive use only"));
        var isPrivate = Ui.Check("Private", _private, on => _private = on);
        isPrivate.Margin = new Thickness(0, 12, 0, 0);
        isPrivate.FontWeight = FontWeights.SemiBold;
        panel.Children.Add(isPrivate);
        panel.Children.Add(Paragraph("Not private — this is an online service. Vision masks sensitive details before sending (see Settings › AI Models › Sensitive data).", 12.5, "TextFillColorSecondaryBrush"));
        return panel;
    }

    // MARK: - Done

    private bool _saving;
    private bool _saved;
    private string? _saveError;
    private string? _hello;
    private ProviderProfile? _route;

    private async Task SaveAsync()
    {
        var plan = _plan!;
        var model = _chosen ?? plan.Recommended.Id;
        _saving = true;
        _saveError = null;
        _hello = null;
        RenderIf(PlanPage.Done);
        try
        {
            var config = _model.Config;
            var route = plan.Route(_region, model, _tier);
            route.IsPrivate = _private ? true : null; // not private is what its address says already
            if (_use == RouteUse.Subagent) route.ChooseSubagents(true);
            if (_use == RouteUse.Backup) route.Backup = true;
            // The same plan and model again (a new key, say) replaces the old route rather than adding a second.
            if (config.Providers.FirstOrDefault(p => p.RouteId == route.RouteId) is { } existing)
            {
                // Subagents as they were: allowed or not, how many at once, their model.
                route.KeepSubagentSettings(existing);
                route.Backup ??= existing.Backup;
                route.IsPrivate ??= existing.IsPrivate;
            }
            if (_use == RouteUse.Primary || config.ActiveRoute is null) config.Activate(route);
            else config.Store(route);
            config.SetApiKey(Key, route);
            _model.Host.ResetRouteCache();
            _route = route;
            _saved = true;
            RenderIf(PlanPage.Done);

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            _hello = await SparkSetup.SayHelloAsync(ProviderClients.Create(Probe(model)), model,
                $"Say hello to someone who just connected Vision to their {plan.Name}, in one short, friendly sentence.", timeout.Token);
        }
        catch (LlmException error) when (error.Kind == LlmErrorKind.Http)
        {
            _saveError = error.Message != LlmException.Http(error.StatusCode, error.Body).Message
                         && error.Message != LlmException.Throttled(error.StatusCode, error.RetryAfter, error.Body).Message
                ? error.Message
                : SubscriptionPlans.ExplainError(plan, Region, error.StatusCode, error.Body, model);
        }
        catch (OperationCanceledException)
        {
            _saveError = "No answer within 2 minutes. Try again in a moment.";
        }
        catch (Exception error)
        {
            _saveError = AgentHost.Describe(error);
        }
        finally
        {
            _saving = false;
            RenderIf(PlanPage.Done);
        }
    }

    private UIElement DonePage()
    {
        var plan = _plan!;
        var panel = Ui.Stack(Heading(_saved ? "You're connected" : "Saving the connection"));
        if (_saving && !_saved) panel.Children.Add(Busy("Saving…"));
        if (_saved)
        {
            var use = _use switch
            {
                RouteUse.Primary => "It's your primary model now: new messages go to it.",
                RouteUse.Subagent => "It takes subagents' side tasks.",
                RouteUse.Backup => "It stands by as a backup for the primary.",
                _ => "It's in the model menu under the message box.",
            };
            panel.Children.Add(Note(Tone.Success, use, $"{plan.Name} is set up"));
            if (_saving) panel.Children.Add(Busy("Saying hello…"));
            else if (_hello is { } hello) panel.Children.Add(Note(Tone.Info, hello, "It answered"));
        }
        if (_saveError is { } error)
            panel.Children.Add(Note(Tone.Warning, error, _saved ? "Saved, but the hello didn't go through" : "It didn't save",
                Ui.Buttons(Ui.Button("Try again", () => _ = SaveAsync()))));
        panel.Children.Add(Aside($"Vision saved a model route named \"{_route?.Name ?? plan.Name}\" at {Region.BaseUrl}, with your key in Windows Credential Manager. It isn't private, so Vision masks sensitive details before sending — change what is masked in Settings › AI Models › Sensitive data."));
        return panel;
    }

    // MARK: - Self-test

    /// <summary>Z.ai's endpoint picker, and a Coding Plan key checked on the General API (for the self-test; no network).</summary>
    internal void ShowZaiDemo(PlanPage page)
    {
        _demo = true;
        _plan = SubscriptionPlans.Find(SubscriptionPlans.Zai);
        _region = ZaiEndpoint.General.RawValue();
        _keyBox.Password = "0123456789abcdef.ZyXwVuTsRq";
        _checked = false;
        _checking = false;
        _checkError = page == PlanPage.Check ? ZaiDiagnosis.SwitchAdvice(ZaiEndpoint.General, ZaiEndpoint.Coding) : null;
        _worksOn = page == PlanPage.Check ? ZaiEndpoint.Coding.RawValue() : null;
        _chosen = _plan!.Recommended.Id;
        Page = page;
        _host.Render();
    }

    /// <summary>Plan <paramref name="planId"/> on <paramref name="page"/>, with <paramref name="key"/> pasted and, past the check,
    /// <paramref name="listed"/> as what the key can use (for the self-test; no network). A plan with memberships is on its
    /// largest (Kimi Code's Ultra).</summary>
    internal void ShowPlanDemo(string planId, PlanPage page, string key, IReadOnlyList<string>? listed = null)
    {
        _demo = true;
        _plan = SubscriptionPlans.Find(planId);
        _region = _plan!.DefaultRegion.Id;
        _tier = _plan.HasTiers ? _plan.Tiers[^1].Id : null;
        _keyBox.Password = key;
        _checked = page > PlanPage.Check || (page == PlanPage.Check && listed is not null);
        _checking = false;
        _checkError = null;
        _listed = listed;
        _chosen = _plan.Recommended.Id;
        _use = RouteUse.Primary;
        if (page == PlanPage.Done)
        {
            _saved = true;
            _route = _plan.Route(_region, _chosen, _tier);
            _hello = $"Hello from {_chosen} — ready when you are.";
        }
        Page = page;
        _host.Render();
    }

    internal void ShowDemo(PlanPage page)
    {
        _demo = true;
        _plan = SubscriptionPlans.Find(SubscriptionPlans.QwenCoding);
        _region = SubscriptionPlans.International;
        _keyBox.Password = page == PlanPage.Paste ? "sk-1234567890abcdef" : "sk-sp-1234567890abcdef";
        _checked = page > PlanPage.Check;
        _chosen = _plan!.Recommended.Id;
        _use = RouteUse.Primary;
        if (page == PlanPage.Done)
        {
            _saved = true;
            _route = _plan.Route(_region, _chosen);
            _hello = "Hi! Qwen here — ready when you are. What shall we build?";
        }
        Page = page;
        _host.Render();
    }
}

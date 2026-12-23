using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views.Guide;
using Vision.App.Views.Settings;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>Kimi Code's membership where it is chosen: the plan guide's first page, and the route editor for a route that is
/// already there. And the editor's Save for a route that is being added. Nothing is shown on screen, and secrets stay in
/// memory.</summary>
[Collection(GuardianSerial.Name)]
public sealed class PlanMembershipTests : RunControlHarness
{
    /// <summary>Route names of their own, so no entry another test left in the shared memory store can match.</summary>
    private readonly string _tag = Guid.NewGuid().ToString("N")[..8];

    private static SubscriptionPlan Kimi => SubscriptionPlans.Find(SubscriptionPlans.KimiCode)!;

    private void RunWithModel(Func<AgentHost, AppModel, Task> body)
    {
        var memoryOnly = SecretStore.UseMemoryOnly;
        SecretStore.UseMemoryOnly = true;
        try
        {
            Run(host => body(host, new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host)));
        }
        finally
        {
            SecretStore.UseMemoryOnly = memoryOnly;
        }
    }

    private sealed class GuideHost : IGuideHost
    {
        public Window Window { get; } = new();
        public void Render() { }
        public void RefreshChrome() { }
        public void LeaveGuide() { }
        public void FinishGuide() { }
    }

    private static List<RadioButton> Radios(DependencyObject root)
    {
        var found = new List<RadioButton>();
        if (root is RadioButton radio) found.Add(radio);
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()) found.AddRange(Radios(child));
        return found;
    }

    private static string NameOf(RadioButton radio) => radio.Content as string ?? AutomationProperties.GetName(radio);

    [Fact]
    public void TheGuideAsksForTheMembershipBeforeTheKey() => RunWithModel((_, model) =>
    {
        using var guide = new PlanGuide(model, new GuideHost(), SubscriptionPlans.KimiCode);
        Assert.False(guide.CanAdvance);
        var radios = Radios(guide.Render());
        Assert.Equal(["International", "China", "Plus", "Pro", "Max", "Ultra"], radios.Select(NameOf));
        Assert.Equal(["International"], radios.Where(r => r.IsChecked == true).Select(NameOf));

        var ultra = radios.Single(r => NameOf(r) == "Ultra");
        Assert.StartsWith("$199 a month", AutomationProperties.GetHelpText(ultra));
        ultra.IsChecked = true;
        Assert.True(guide.CanAdvance);

        // The prices follow the region, and what was picked stays picked.
        radios.Single(r => NameOf(r) == "China").IsChecked = true;
        Assert.StartsWith("¥1,399 a month", AutomationProperties.GetHelpText(ultra));
        Assert.True(ultra.IsChecked);
        guide.Next();
        Assert.Equal(PlanPage.Key, guide.Page);

        // A plan that isn't sold in memberships asks nothing more.
        using var other = new PlanGuide(model, new GuideHost(), SubscriptionPlans.DeepSeek);
        Assert.True(other.CanAdvance);
        Assert.Empty(Radios(other.Render()));
        return Task.CompletedTask;
    });

    [Fact]
    public void TheGuideStartsOnTheMembershipASavedRouteHas() => RunWithModel((host, model) =>
    {
        host.Config.Store(Kimi.Route("intl", "k3.1-pro", "max") with { Name = $"Kimi {_tag}" });
        using var guide = new PlanGuide(model, new GuideHost(), SubscriptionPlans.KimiCode);
        Assert.True(guide.CanAdvance);
        var radios = Radios(guide.Render());
        Assert.Equal(["International", "Max"], radios.Where(r => r.IsChecked == true).Select(NameOf));
        // The account in the other region is another one: nothing is known about it.
        radios.Single(r => NameOf(r) == "China").IsChecked = true;
        Assert.Equal(["China"], radios.Where(r => r.IsChecked == true).Select(NameOf));
        Assert.False(guide.CanAdvance);
        return Task.CompletedTask;
    });

    /// <summary>A route saved before Vision asked: opened and saved as it is, nothing changes; the membership can be set, and
    /// the window Vision had set follows it.</summary>
    [Fact]
    public void TheMembershipIsSetOnARouteThatIsAlreadyThere() => RunWithModel((host, model) =>
    {
        var route = Kimi.Route("intl", "k3.1-pro") with { Name = $"Kimi {_tag}" };
        host.Config.Store(route);
        var editor = new ProviderEditorWindow(model, host.Config.Providers.Single(p => p.RouteId == route.RouteId));
        try
        {
            var picker = editor.Membership;
            Assert.Equal(["Not set", "Plus", "Pro", "Max", "Ultra"], picker.Items.OfType<ComboBoxItem>().Select(i => (string)i.Content));
            void Expect(int pick, string? tier, int? window)
            {
                picker.SelectedIndex = pick;
                var draft = editor.Draft();
                Assert.Equal(tier, draft.PlanTier);
                Assert.Equal(window, draft.ContextWindow);
                Assert.Equal(route.RouteId, draft.RouteId);
            }
            Assert.Equal(0, picker.SelectedIndex);
            Expect(0, null, 1_048_576);
            Expect(1, "plus", 262_144);
            Expect(4, "ultra", 1_048_576);
            Expect(0, null, 1_048_576);
        }
        finally
        {
            editor.Close();
        }

        // Another server has none to choose, and keeps none.
        var box = new ProviderEditorWindow(model, new ProviderProfile(ProviderKind.OpenAICompat, "Box", "http://10.0.0.9:8000/v1", "k3.1-pro") { PlanTier = "ultra" });
        try
        {
            Assert.Empty(box.Membership.Items);
            Assert.Null(box.Draft().PlanTier);
        }
        finally
        {
            box.Close();
        }
        return Task.CompletedTask;
    });

    /// <summary>Add ▾, with the name and model of a route that is there: the editor says so and stays open, and nothing is
    /// saved — nor is the other route's key put in the box.</summary>
    [Fact]
    public void SavingANewRouteOverAnotherIsRefused() => RunWithModel((host, model) =>
    {
        var there = new ProviderProfile(ProviderKind.OpenAICompat, $"Spark {_tag}", "http://10.0.0.8:8000/v1", "glm-5.3") { Backup = true };
        host.Config.Store(there);
        host.Config.SetApiKey("sk-there", there);
        var (primary, count) = (host.Config.ActiveRoute, host.Config.Providers.Count);
        var editor = new ProviderEditorWindow(model, new ProviderProfile(ProviderKind.OpenAICompat, there.Name, "http://10.0.0.9:8000/v1", "glm-5.3"), isNew: true);
        try
        {
            Assert.Equal("", editor.ShownKey);
            editor.Save();
            Assert.StartsWith($"“{there.Name}” already serves glm-5.3.", editor.ShownStatus);
        }
        finally
        {
            editor.Close();
        }
        Assert.Equal(count, host.Config.Providers.Count);
        var kept = host.Config.Providers.Single(p => p.RouteId == there.RouteId);
        Assert.Equal("http://10.0.0.8:8000/v1", kept.BaseUrl);
        Assert.True(kept.IsBackup);
        Assert.Equal("sk-there", host.Config.ApiKey(kept));
        Assert.Equal(primary, host.Config.ActiveRoute);
        return Task.CompletedTask;
    });
}

using System.Windows.Controls;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views;

// MARK: - The model menu's Subagents (Vision for macOS 0.26)
//
// At the bottom of the model menu: where this chat's subagents run ("on Spark 2, Amazon Bedrock", or "off"), and a tick per model
// that is switched on — this chat's own model included — to allow them there or not. The menu stays open while ticking.

public static partial class Menus
{
    /// <summary>"Subagents — on Spark 2, Amazon Bedrock": a tick per model, this chat's model (else the primary) first-class.</summary>
    internal static MenuItem SubagentsItem(AppModel model, SessionVM? session)
    {
        var config = model.Config;
        var host = model.Host;
        var leading = session is null ? config.ActiveRoute : host.ChatRouteId(session);
        var item = new MenuItem { Header = SubagentsHeader(host.SubagentStatus(session)) };
        var routes = config.Providers.Where(p => p.IsEnabled).ToList();
        if (routes.Count == 0)
        {
            item.IsEnabled = false;
            return item;
        }
        var off = new MenuItem
        {
            Header = "Off: the chat does everything itself. Tick a model to let it hand out side tasks; " +
                     (session is null ? "the primary" : "this chat's model") + " can take them too.",
            IsEnabled = false,
        };
        item.Items.Add(off);
        var ticks = new List<(MenuItem Tick, ProviderProfile Route)>();
        void Refresh()
        {
            item.Header = SubagentsHeader(host.SubagentStatus(session));
            off.Visibility = host.SubagentStatus(session) == "off" ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            foreach (var (tick, route) in ticks) tick.IsChecked = route.AllowsSubagents(leading: route.RouteId == leading);
        }
        foreach (var route in routes)
        {
            var own = route.RouteId == leading;
            var name = (ClaudeCodeRoutes.IsClaudeCode(route) ? $"{route.Name} · {ClaudeCodeRoutes.ModelTitle(route.Model)}" : route.DisplayName).Replace("_", "__");
            var tick = new MenuItem
            {
                Header = name + (own ? session is null ? "  (primary)" : "  (this chat's model)" : ""),
                IsCheckable = true,
                StaysOpenOnClick = true,
                ToolTip = own
                    ? "Allow subagents on this model's own provider: they work next to the chat, under the same address and key."
                    : "Allow subagents here: this model takes side tasks from chats on other models, in parallel.",
            };
            tick.Click += (_, _) =>
            {
                config.SetSubagentWorker(route.RouteId, tick.IsChecked);
                Refresh();
            };
            ticks.Add((tick, route));
            item.Items.Add(tick);
        }
        item.Items.Add(new Separator());
        item.Items.Add(Item("Subagent Settings…", () => model.ShowSettings(SettingsTab.Models), Icons.Settings));
        Refresh();
        return item;
    }

    private static string SubagentsHeader(string status) => "Subagents — " + status;
}

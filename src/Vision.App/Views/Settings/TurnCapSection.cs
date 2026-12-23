using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Vision.App.Infrastructure;
using Vision.App.Model;

namespace Vision.App.Views.Settings;

/// <summary>Settings › General: how long one turn may run (no cap unless the user wants one), and whether a finished goal offers a
/// screenshot of its result (Vision for macOS: TurnCapSetting and "Offer a screenshot when a goal is done", 0.25; its "queue task"
/// is what Windows calls a task-list task).</summary>
internal static class TurnCapSection
{
    public const string CapTitle = "Cap how long a turn can run";
    public const string CapOff = "Off: a chat works until it's done, or you press Stop.";
    public const string CapOn =
        "From the next message, the chat pauses there and \u201Ccontinue\u201D carries on. The cap doesn't apply to a /goal or a task-list task.";
    public const string CapHelp =
        "A step is one reply from the model and the tools it asks for. A cap is worth having on a model you pay for by the token.";
    public const string OfferTitle = "Offer a screenshot when a goal is done";
    public const string OfferDetail =
        "When a /goal or a task-list task changed something you can see, the chat offers to take a picture of the result. Click the picture to enlarge it.";

    public static void AddTo(Panel page, AppConfig config)
    {
        // The cap: a switch, and while it is on, how many steps.
        var detail = Ui.Secondary(config.TurnStepCap is null ? CapOff : CapOn);
        var steps = Ui.Field(Plain(config.TurnStepCap ?? AppConfig.SuggestedTurnStepCap), width: 80);
        steps.HorizontalContentAlignment = HorizontalAlignment.Right;
        AutomationProperties.SetName(steps, "Steps per turn");
        var stepsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = config.TurnStepCap is null ? Visibility.Collapsed : Visibility.Visible,
            Children = { Ui.Secondary("Steps per turn"), steps, Ui.Secondary($"({AppConfig.TurnStepCapMin}–{Number(AppConfig.TurnStepCapMax)})") },
        };
        ((FrameworkElement)stepsRow.Children[0]).VerticalAlignment = VerticalAlignment.Center;
        ((FrameworkElement)stepsRow.Children[0]).Margin = new Thickness(0, 0, 8, 0);
        ((FrameworkElement)stepsRow.Children[2]).VerticalAlignment = VerticalAlignment.Center;
        ((FrameworkElement)stepsRow.Children[2]).Margin = new Thickness(8, 0, 0, 0);
        void Commit()
        {
            // (A number still being typed is committed as the field goes away: not after the cap was switched off.)
            if (config.TurnStepCap is null) return;
            const NumberStyles style = NumberStyles.Integer | NumberStyles.AllowThousands;
            if (int.TryParse(steps.Text.Trim(), style, CultureInfo.CurrentCulture, out var typed)
                || int.TryParse(steps.Text.Trim(), style, CultureInfo.InvariantCulture, out typed))
                config.TurnStepCap = AppConfig.ClampTurnStepCap(typed);
            steps.Text = Plain(config.TurnStepCap ?? AppConfig.SuggestedTurnStepCap);
        }
        steps.LostFocus += (_, _) => Commit();
        steps.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Commit();
            e.Handled = true;
        };
        var toggle = Ui.Toggle(config.TurnStepCap is not null, on =>
        {
            config.TurnStepCap = on ? AppConfig.SuggestedTurnStepCap : null;
            steps.Text = Plain(config.TurnStepCap ?? AppConfig.SuggestedTurnStepCap);
            stepsRow.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            detail.Text = on ? CapOn : CapOff;
        });
        AutomationProperties.SetName(toggle, CapTitle);
        page.Children.Add(Ui.Row(CapTitle, null, toggle, Icons.Stopwatch, below: Ui.Stack(detail, stepsRow)).WithHelp(CapHelp));

        // The offer after a goal.
        var offer = Ui.Toggle(config.OffersGoalScreenshots, on => config.OffersGoalScreenshots = on);
        AutomationProperties.SetName(offer, OfferTitle);
        page.Children.Add(Ui.Row(OfferTitle, OfferDetail, offer, Icons.Camera));
    }

    private static string Number(int value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private static string Plain(int value) => value.ToString(CultureInfo.CurrentCulture);
}

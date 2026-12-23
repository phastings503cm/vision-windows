using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Vision.Core;

namespace Vision.App.Views.Settings;

// MARK: - The route editor's Membership choice
//
// Kimi Code is sold as Plus, Pro, Max and Ultra, and which one the user has decides the models and how long a chat may get
// (SubscriptionPlans.Tiers.cs). The plan guide asks; here it can be set, or changed after an upgrade, on a route that is
// already there. It shows only for a route at such a plan's address. "Not set" is what every route had before Vision asked,
// and changes nothing.

public sealed partial class ProviderEditorWindow
{
    private readonly ComboBox _tier = new() { MinWidth = 260 };
    private readonly TextBlock _tierDetail = Ui.Secondary("", 11.5);
    private readonly TextBlock _tierCaution = Ui.Status("", "SystemFillColorCautionBrush");
    private readonly StackPanel _tierRow = new() { Margin = new Thickness(0, 4, 0, 8) };
    /// <summary>The membership as stored: one this version doesn't know (a newer one saved it) stays until another is picked.</summary>
    private string? _chosenTier;
    /// <summary>The plan whose memberships the picker lists.</summary>
    private string? _tierPlan;
    private bool _fillingTiers;

    /// <summary>The picker (tests).</summary>
    internal ComboBox Membership => _tier;

    /// <summary>The plan with memberships this address belongs to, and the region; null for any other server.</summary>
    private (SubscriptionPlan Plan, PlanRegion Region)? PlanWithTiers =>
        SubscriptionPlans.ForBaseUrl(_url.Text.Trim()) is { Plan.HasTiers: true } found ? found : null;

    /// <summary>What Save stores: nothing for a server that has no memberships.</summary>
    private string? TierToSave => PlanWithTiers is null ? null : _chosenTier;

    private int? TypedWindow =>
        int.TryParse(_context.Text.Replace(",", "").Replace("_", ""), out var typed) && typed > 0 ? typed : null;

    private void InitMembership(ProviderProfile profile)
    {
        _chosenTier = profile.PlanTier;
        var title = Ui.Text("Membership", 12.5, FontWeights.SemiBold);
        title.Margin = new Thickness(0, 0, 0, 4);
        _tierDetail.Margin = new Thickness(0, 4, 0, 0);
        _tierCaution.Margin = new Thickness(0, 4, 0, 0);
        _tierRow.Children.Add(title);
        _tierRow.Children.Add(_tier);
        _tierRow.Children.Add(_tierDetail);
        _tierRow.Children.Add(_tierCaution);
        _tier.SelectionChanged += (_, _) =>
        {
            if (_fillingTiers || _tier.SelectedItem is not ComboBoxItem { Tag: string id } || PlanWithTiers is not { } found) return;
            _chosenTier = id.Length == 0 ? null : id;
            // The window Vision had set follows the membership; a figure of the user's own stays.
            var window = found.Plan.WindowOnTier(_modelName.Text.Trim(), TypedWindow, _chosenTier);
            if (window != TypedWindow) _context.Text = window?.ToString(CultureInfo.InvariantCulture) ?? "";
            UpdateMembership();
        };
        _context.TextChanged += (_, _) => UpdateMembership();
    }

    /// <summary>Show the picker for the address as it is now, with what the membership costs and gives, and what doesn't fit it.</summary>
    private void UpdateMembership()
    {
        if (PlanWithTiers is not { } found)
        {
            _tierRow.Visibility = Visibility.Collapsed;
            return;
        }
        var (plan, region) = found;
        _tierRow.Visibility = Visibility.Visible;
        if (_tierPlan != plan.Id)
        {
            _tierPlan = plan.Id;
            _fillingTiers = true;
            try
            {
                var stored = plan.Tier(_chosenTier);
                _tier.Items.Clear();
                _tier.Items.Add(new ComboBoxItem { Content = "Not set", Tag = "", IsSelected = stored is null });
                foreach (var tier in plan.Tiers) _tier.Items.Add(new ComboBoxItem { Content = tier.Label, Tag = tier.Id, IsSelected = tier == stored });
            }
            finally
            {
                _fillingTiers = false;
            }
            if (_modelName.Items.Count == 0)
                foreach (var model in plan.Models) _modelName.Items.Add(model.Id);
        }
        _tierDetail.Text = plan.Tier(_chosenTier) is { } on
            ? on.TermsIn(region.Id)
            : "Pick the one you have, so Vision knows how long a chat may get before it has to be summarized.";
        _tierCaution.Text = plan.TierCaution(_modelName.Text.Trim(), TypedWindow, _chosenTier) ?? "";
        _tierCaution.Visibility = _tierCaution.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Self-test: a Kimi Code route as it was before Vision asked, with Ultra picked (no network).</summary>
    internal void ShowMembershipDemo()
    {
        _tier.SelectedItem = _tier.Items.OfType<ComboBoxItem>().First(item => item.Tag is "ultra");
    }
}

using System.Globalization;
using System.Windows;
using Microsoft.Win32;

namespace Vision.App;

// MARK: - A time-zone change takes effect at once
//
// .NET keeps the local time zone it read at launch, so after a flight (or a change in Settings › Time & language) every new
// timestamp would stay on the old zone until Vision restarted. Windows announces the change (WM_TIMECHANGE); the cached zone is
// dropped then, so new stamps follow the new one — Vision for macOS resets its system time zone the same way.

public partial class App
{
    private bool _followingTimeZone;

    private void StartFollowingTimeZone()
    {
        if (_followingTimeZone) return;
        _followingTimeZone = true;
        SystemEvents.TimeChanged += OnSystemTimeChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    private void StopFollowingTimeZone()
    {
        if (!_followingTimeZone) return;
        _followingTimeZone = false;
        // SystemEvents' handlers are static: they would outlive the app.
        SystemEvents.TimeChanged -= OnSystemTimeChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }

    private void OnSystemTimeChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        TimeZoneInfo.ClearCachedData();
        CultureInfo.CurrentCulture.ClearCachedData();
        // The "5m ago" labels follow at once rather than at their next tick.
        if (Model is { } model)
            foreach (var session in model.Host.Sessions) session.RefreshRelativeTime();
    });

    /// <summary>A regional-format change: dates and times are written the new way from now on.</summary>
    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.Locale) return;
        Dispatcher.BeginInvoke(() => CultureInfo.CurrentCulture.ClearCachedData());
    }
}

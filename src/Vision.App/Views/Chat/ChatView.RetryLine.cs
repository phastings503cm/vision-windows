using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Views.Chat;

// MARK: - The retry line wraps instead of being cut
//
// While a chat waits to try its model again, the working line says why, the countdown and the attempt ("Model unavailable
// (…) — retrying in 12s · attempt 3. Stop to give up."). A long reason pushed the countdown and the attempt off the right edge;
// that line now wraps, and every other headline stays one line, ellipsized. (Vision for macOS 0.22: ThinkingRow, 19efd83.)

public sealed partial class ThinkingFooter
{
    /// <summary>The headline is the retry line (it wraps).</summary>
    [ObservableProperty] private bool _isRetry;

    partial void OnHeadlineChanged(string value) => IsRetry = _session is { Retry: not null, Stopping: false };
}

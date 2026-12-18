using System.IO;
using Vision.Core;

namespace Vision.App.Views.Skills;

// MARK: - The Skills popup reads the catalog off the UI thread, once per open (Vision for macOS 3266bab)

public sealed partial class SkillPickerView
{
    private bool _readOnce;

    private async Task LoadAsync()
    {
        Rebuild(); // the spinner
        IReadOnlyList<Skill> skills;
        try
        {
            skills = await _model.Host.SkillsAsync(_session);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            skills = [];
        }
        _skills = skills;
        _readOnce = true;
        Rebuild();
    }

    /// <summary>Before the read lands: the spinner in the list's place, not "No skills yet". True when it showed.</summary>
    private bool ShowReading()
    {
        if (_readOnce) return false;
        _list.Children.Add(SkillReading.Row());
        return true;
    }
}

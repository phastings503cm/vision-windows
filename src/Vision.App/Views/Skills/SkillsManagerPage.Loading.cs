using System.IO;
using Vision.Core;

namespace Vision.App.Views.Skills;

// MARK: - Settings › Skills reads the catalog off the UI thread (Vision for macOS 3266bab)

public sealed partial class SkillsManagerPage
{
    /// <summary>Bumped by every read: an older read that lands late is dropped.</summary>
    private int _readGeneration;
    private bool _readOnce;

    private async Task ReloadAsync()
    {
        var generation = ++_readGeneration;
        if (!_readOnce) Rebuild(); // the spinner
        IReadOnlyList<Skill> skills;
        try
        {
            skills = await _model.Host.SkillsAsync(_model.SelectedSession);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            skills = [];
        }
        if (generation != _readGeneration) return;
        _skills = skills;
        _readOnce = true;
        Rebuild();
    }

    /// <summary>Before the first read lands: the spinner in the list's place. True when it showed.</summary>
    private bool ShowReading()
    {
        if (_readOnce) return false;
        _list.Children.Add(SkillReading.Row());
        return true;
    }
}

using System.IO;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - The "/" list's skills and the openers' skills, read off the UI thread
//
// Both come from the host's skill list cache (AgentHost.SkillLists.cs): a list from the last 30 s of this skills revision is
// used at once; otherwise the catalog is read off the UI thread and the hints (or the openers) show again when it lands. A bare
// "/" asks again (the cache answers at once while it is fresh), so a skill added since shows up; switching chats forgets the
// list, since the other chat may be in another project. (Vision for macOS 0.22: loadSlashSkills, SlashSkillCache.)

public partial class ChatView
{
    /// <summary>The "/" list's skills as last read for the chat on screen, and the skills revision they were read at.</summary>
    private IReadOnlyList<Skill> _slashSkills = [];
    private int _slashSkillsRevision = -1;

    /// <summary>The "/" list's skills for <paramref name="session"/>, as they are now: what was read for this chat (empty until
    /// the first read lands, which shows the hints again).</summary>
    private IReadOnlyList<Skill> SlashSkills(SessionVM session, string text)
    {
        var revision = _model.Host.SkillsRevision;
        var starting = text == "/";
        if (!starting && _slashSkillsRevision == revision && _slashSkills.Count > 0) return _slashSkills;
        if (_model.Host.CachedSkills(session) is { } cached)
        {
            _slashSkills = cached;
            _slashSkillsRevision = revision;
            return cached;
        }
        _ = ReadSlashSkillsAsync(session, text, revision);
        return _slashSkills;
    }

    private async Task ReadSlashSkillsAsync(SessionVM session, string text, int revision)
    {
        IReadOnlyList<Skill> read;
        try
        {
            read = await _model.Host.SkillsAsync(session);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return; // no skills to offer; the commands stand
        }
        if (!ReferenceEquals(_session, session)) return;
        _slashSkills = read;
        _slashSkillsRevision = revision;
        // Shown again if the box still says what it said when the read began.
        if (Composer.Text.Trim().ToLowerInvariant() == text) UpdateSlashHints();
    }

    /// <summary>Another chat is on screen: its skills are read for it.</summary>
    private void ForgetSlashSkills()
    {
        _slashSkills = [];
        _slashSkillsRevision = -1;
    }

    /// <summary>The skills an empty regular chat's openers may suggest: the cached list, or none until a read off the UI thread
    /// lands (the openers are then shown again).</summary>
    private IReadOnlyList<Skill> StarterSkills(SessionVM session)
    {
        if (_model.Host.CachedSkills(session) is { } cached) return cached;
        _ = ReadStarterSkillsAsync(session);
        return [];
    }

    private async Task ReadStarterSkillsAsync(SessionVM session)
    {
        IReadOnlyList<Skill> read;
        try
        {
            read = await _model.Host.SkillsAsync(session);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return;
        }
        // Only when the chat is still the empty one on screen; the openers read the list from the cache now.
        if (read.Count > 0 && ReferenceEquals(_session, session) && session is { Entries.Count: 0, IsPlain: true }) UpdateStarter();
    }
}

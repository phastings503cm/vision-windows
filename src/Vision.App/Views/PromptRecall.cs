using Vision.Core;

namespace Vision.App.Views;

// MARK: - Earlier prompts, on a key
//
// In the composer Ctrl+Up / Ctrl+Down (or Alt+Up / Alt+Down) walk the prompts sent before: this chat's first, then every
// other chat's, newest first, each text once. Past the newest, what was being typed comes back; typing over a recalled
// prompt ends the walk and keeps it. A line over the box says where you are ("Earlier prompt 3 of 41"). The same walk as
// Vision for macOS (0.21).

/// <summary>The recall walk over a list of earlier prompt texts.</summary>
public sealed class PromptRecall
{
    private readonly List<string> _prompts;
    private readonly string _draft;
    /// <summary>0 = the draft; 1 = the newest earlier prompt; up to Count.</summary>
    private int _position;

    public PromptRecall(IEnumerable<string> prompts, string draft)
    {
        // Each text once, newest first (the caller hands them in that order).
        _prompts = prompts.Where(p => p.Trim().Length > 0)
                          .Distinct(StringComparer.Ordinal)
                          .ToList();
        _draft = draft;
    }

    public int Count => _prompts.Count;
    public int Position => _position;
    public bool Walking => _position > 0;
    /// <summary>What is showing: the draft when the walk is at its start.</summary>
    public string Current => _position == 0 ? _draft : _prompts[_position - 1];

    /// <summary>The line over the box, or null when the walk is at the draft.</summary>
    public string? Label => _position == 0
        ? null
        : $"Earlier prompt {_position} of {_prompts.Count}" + (_position == _prompts.Count ? " · oldest" : "");

    /// <summary>Walk to an older prompt. False when there is none older (or none at all).</summary>
    public bool Older()
    {
        if (_position >= _prompts.Count) return false;
        _position++;
        return true;
    }

    /// <summary>Walk back towards what was being typed. False when already there.</summary>
    public bool Newer()
    {
        if (_position == 0) return false;
        _position--;
        return true;
    }

    /// <summary>The walk ends (the person typed, sent, or switched chats).</summary>
    public void Reset() => _position = 0;
}

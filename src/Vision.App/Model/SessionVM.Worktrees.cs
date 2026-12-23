using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - A chat's worktree, as the chat shows it
//
// Where a worktree chat works (stored with the chat), what its worktree holds now (read in the background), and — for a new code
// chat in a repository with Use worktree on — the worktree its first message is waiting for. The same state as Vision for
// macOS's SessionVM (worktree, worktreeStatus, worktreeSetup, worktreeOptOut, historyBucket).

/// <summary>The first message of a chat, held while its worktree is made, or after making one failed and the user hasn't said
/// what to do instead.</summary>
/// <param name="Text">What the transcript shows (linked files and folders already composed in).</param>
/// <param name="ModelText">What the model reads, when that differs (a skill invoked by name).</param>
/// <param name="Prompt">What the user typed (with the paths they linked), which names the branch.</param>
/// <param name="Goal">Set for a <c>/goal</c>: the turn keeps at it round after round.</param>
public sealed record PendingWorktreeSend(string Text, string? ModelText, IReadOnlyList<MessageAttachment> Attachments, string Prompt,
                                         string? Goal)
{
    /// <summary>The task on the chat's list that sent it, once its worktree couldn't be made: running that task again is another
    /// try at this message, not a second one.</summary>
    public string? TaskId { get; init; }

    /// <summary>What goes back in the composer when the message is taken back.</summary>
    public string Draft => Goal is not null ? "/goal " + Prompt : Prompt;

    /// <summary>What names the branch: the typed words, without the paths linked after them, so a message of only a linked
    /// folder gets the default name rather than one made of a local path (which would carry the user name).</summary>
    public string BranchPrompt => PromptPaths.Split(Prompt).Typed;
}

/// <summary>Where a chat's own worktree is, before its first message runs.</summary>
public abstract record WorktreeSetup
{
    /// <summary>Git is making it.</summary>
    public sealed record Creating : WorktreeSetup;

    /// <summary>It couldn't be made; the message waits for the user's choice.</summary>
    public sealed record Failed(string Reason, PendingWorktreeSend Pending) : WorktreeSetup;
}

public sealed partial class SessionVM
{
    /// <summary>The worktree this chat works in (null for an ordinary chat). Set by the host, which also stores it.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ProjectName), nameof(HasWorktree), nameof(WorktreeTooltip))]
    private WorktreeRef? _worktree;

    /// <summary>What the worktree holds that its base doesn't (null until read), for the worktree bar.</summary>
    [ObservableProperty] private WorktreeStatus? _worktreeStatus;

    /// <summary>The worktree a first message waits on (not stored): being made, or failed with the message held.</summary>
    [ObservableProperty] private WorktreeSetup? _worktreeSetup;

    /// <summary>A code chat (started in Code mode), not a conversation in Chat mode: only these get a worktree of their own.
    /// Stored as the chat's bucket.</summary>
    [ObservableProperty] private bool _isCodeChat;

    /// <summary>After a worktree couldn't be made, the user sent this chat's messages in the main checkout (not stored).</summary>
    public bool WorktreeOptOut { get; set; }

    public bool HasWorktree => Worktree is not null;

    /// <summary>The sidebar's branch glyph tooltip.</summary>
    public string? WorktreeTooltip => Worktree is { } reference
        ? $"Works in its own worktree on “{reference.Branch}”, cut from “{reference.BaseBranch}”\n{reference.WorktreePath}"
        : null;
}

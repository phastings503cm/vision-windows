using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

// MARK: - The turn footer's links (Vision for macOS 0.23)
//
// Under a finished turn, "4 files changed · Review · 12 prompts ›": Review opens the Changed Files panel (the right column's Files
// tab, Ctrl+Shift+G) and is left out while it is open; the prompts open the Prompts panel (Ctrl+Shift+H). The window does the
// opening (MainWindow.ConversationLook.cs) and says whether the Files tab shows.

public sealed partial class AppModel
{
    /// <summary>The right column shows the Changed Files panel (its Files tab).</summary>
    [ObservableProperty] private bool _changedFilesShown;

    /// <summary>Raised to open the Changed Files panel.</summary>
    public event Action? ChangedFilesRequested;

    /// <summary>Raised to open the Prompts panel on a chat (by id).</summary>
    public event Action<string>? PromptsRequested;

    /// <summary>Open the Changed Files panel (the turn footer's Review).</summary>
    public void ShowChangedFiles() => ChangedFilesRequested?.Invoke();

    /// <summary>Open the Prompts panel on <paramref name="session"/> (the turn footer's "12 prompts ›").</summary>
    public void ShowPrompts(SessionVM session) => PromptsRequested?.Invoke(session.Id);
}

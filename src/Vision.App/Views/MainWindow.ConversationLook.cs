namespace Vision.App.Views;

// MARK: - The turn footer's links (Vision for macOS 0.23)
//
// "Review" under a finished turn opens the Changed Files panel (the Files tab of the right column, Ctrl+Shift+G); "12 prompts ›"
// opens the Prompts tab on the chat. Whether the Files tab shows is kept on the model, so the footer leaves Review out while it is
// open.

public partial class MainWindow
{
    private void InitConversationLook()
    {
        Model.ChangedFilesRequested += () =>
        {
            if (!(QueueShown && _runPanel.Tab == RunTab.Files)) ToggleRunTab(RunTab.Files);
        };
        Model.PromptsRequested += chatId =>
        {
            if (Model.Host.SelectedId != chatId) Model.OpenSession(chatId);
            ShowPromptsPanel();
        };
        _runPanel.TabChanged += UpdateChangedFilesShown;
        _runPanel.IsVisibleChanged += (_, _) => UpdateChangedFilesShown();
        UpdateChangedFilesShown();
    }

    private void UpdateChangedFilesShown() => Model.ChangedFilesShown = QueueShown && _runPanel.Tab == RunTab.Files;
}

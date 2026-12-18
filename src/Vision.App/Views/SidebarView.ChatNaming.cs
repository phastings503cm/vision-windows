using System.Windows;
using Vision.App.Model;

namespace Vision.App.Views;

// MARK: - Rename with AI (a chat's right-click menu, under Rename…)

public partial class SidebarView
{
    /// <summary>The chat's own model names it from what it is about now; the title then keeps up with the chat again. It waits
    /// until the chat is idle, and says in the banner when it couldn't.</summary>
    private void RenameWithAI_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SessionVM session) _model.Host.RenameWithAI(session.Id);
    }
}

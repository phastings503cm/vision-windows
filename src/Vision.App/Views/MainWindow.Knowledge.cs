using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;

namespace Vision.App.Views;

// MARK: - Knowledge Packs (Ctrl+Shift+J)
//
// Vision for macOS's ⇧⌘J: Session › Knowledge Packs…, the top bar's More menu, /packs and Settings › General › Knowledge packs
// open the one window, where proposed facts are confirmed and "Make My Own Model…" starts the Model Workshop.

public partial class MainWindow
{
    private KnowledgePacksWindow? _knowledge;

    /// <summary>Show the Knowledge Packs window (bringing it forward when it is open already).</summary>
    public void ShowKnowledgePacks()
    {
        if (_knowledge is { IsLoaded: true })
        {
            _knowledge.Activate();
            return;
        }
        _knowledge = new KnowledgePacksWindow(Model) { Owner = this };
        _knowledge.Closed += (_, _) => _knowledge = null;
        _knowledge.Show();
    }

    /// <summary>Ctrl+Shift+J opens the window, and /packs (or Settings) can open it through the host.</summary>
    private void RegisterKnowledgeShortcut()
    {
        InputBindings.Add(new KeyBinding(new RelayCommand(ShowKnowledgePacks), Key.J, ModifierKeys.Control | ModifierKeys.Shift));
        Model.Host.OpenKnowledgePacks = () => Dispatcher.BeginInvoke(ShowKnowledgePacks);
    }

    private void KnowledgePacks_Click(object sender, RoutedEventArgs e) => ShowKnowledgePacks();
}

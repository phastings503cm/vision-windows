using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Vision.App.Model;

namespace Vision.App.Views.Chat;

/// <summary>Under a message you sent: the cards for what it carried (<see cref="SentCards"/>) — the same cards the composer
/// showed, a little more compact and without ×: pictures stay 64 px squares, file cards are 50 tall. They wrap onto as many
/// lines as they need, and come back when the chat is opened again (the badges are kept in its log).</summary>
public sealed class SentCardsView : WrapPanel
{
    private MessageEntryVM? _message;

    public SentCardsView()
    {
        Orientation = Orientation.Horizontal;
        Visibility = Visibility.Collapsed;
        DataContextChanged += (_, _) => Follow(DataContext as MessageEntryVM);
        Loaded += (_, _) => Follow(DataContext as MessageEntryVM, force: true);
        Unloaded += (_, _) => Follow(null);
    }

    private void Follow(MessageEntryVM? message, bool force = false)
    {
        if (ReferenceEquals(message, _message) && !force) return;
        if (_message is not null) _message.PropertyChanged -= OnMessageChanged;
        _message = message;
        if (_message is not null) _message.PropertyChanged += OnMessageChanged;
        Rebuild();
    }

    private void OnMessageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MessageEntryVM.Text) or nameof(MessageEntryVM.Attachments)) Rebuild();
    }

    private void Rebuild()
    {
        Children.Clear();
        if (_message is not { IsUser: true } message || Host() is not { } chat)
        {
            Visibility = Visibility.Collapsed;
            return;
        }
        foreach (var card in SentCards.Of(message, chat.SentKeptPath))
        {
            var element = chat.SentCardVisual(card);
            element.Margin = new Thickness(0, 0, 6, 6);
            Children.Add(element);
        }
        Visibility = Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The chat view the row is in (it knows where the chat keeps what was sent); null until the row is in the tree.</summary>
    private ChatView? Host()
    {
        DependencyObject? node = this;
        while (node is not null and not ChatView) node = VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node);
        return node as ChatView;
    }
}

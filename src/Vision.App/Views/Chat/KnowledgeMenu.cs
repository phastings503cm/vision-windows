using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Chat;

// MARK: - Teaching your models from a reply's right-click menu
//
// Vision for macOS 0.24: "Teach This Answer to My Models" puts the answer, with the question it answered, into the default
// knowledge pack; with Periscope capture on, "Periscope: This Was Right / This Was Wrong" marks the answer for Periscope (and an
// answer marked right is taught too). On a finished reply only: a prompt or a notice is nothing to teach.

public static class KnowledgeMenu
{
    public const string TeachHeader = "Teach This Answer to My Models";
    public const string RightHeader = "Periscope: This Was Right";
    public const string WrongHeader = "Periscope: This Was Wrong";

    /// <summary>The teaching items for <paramref name="row"/>, opened from <paramref name="source"/> in a chat; nothing for a
    /// row that isn't a finished reply, or a menu opened outside a chat.</summary>
    public static void AddTo(ContextMenu menu, object? row, DependencyObject source)
    {
        if (row is not MessageEntryVM { IsAssistant: true, IsStreaming: false } reply || string.IsNullOrWhiteSpace(reply.Text)) return;
        if (ChatOf(source) is not { Session: { } session } chat) return;
        AddTo(menu, reply.Text, session.Id, chat.KnowledgeHost);
    }

    /// <summary>The items for the reply <paramref name="answer"/> in the chat <paramref name="sessionId"/>.</summary>
    internal static void AddTo(ContextMenu menu, string answer, string sessionId, AgentHost host)
    {
        menu.Items.Add(new Separator());
        var teach = new MenuItem
        {
            Header = TeachHeader,
            ToolTip = "Adds this answer, with the question it answered, to your default knowledge pack (Knowledge Packs, Ctrl+Shift+J)",
        };
        teach.Click += (_, _) => _ = host.TeachAnswerAsync(answer, sessionId);
        menu.Items.Add(teach);
        // Periscope learns from the answers the person says were right (and the ones they say weren't).
        if (!host.Config.PeriscopeCapture) return;
        menu.Items.Add(new Separator());
        var right = new MenuItem { Header = RightHeader };
        right.Click += (_, _) => _ = host.PeriscopeMark(PeriscopeVerdict.Accepted, sessionId, response: answer);
        menu.Items.Add(right);
        var wrong = new MenuItem { Header = WrongHeader };
        wrong.Click += (_, _) => _ = host.PeriscopeMark(PeriscopeVerdict.Corrected, sessionId, response: answer);
        menu.Items.Add(wrong);
    }

    /// <summary>The chat view <paramref name="element"/> sits in, if any.</summary>
    private static ChatView? ChatOf(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is ChatView chat) return chat;
            element = element is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(element) ?? LogicalTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }
        return null;
    }
}

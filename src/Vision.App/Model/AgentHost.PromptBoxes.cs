using Vision.Core;

namespace Vision.App.Model;

// MARK: - The prompt boxes (Vision for macOS 0.26: PromptBox.swift)
//
// Each chat's composer goes through these (ChatView.Drafts.cs): each chat keeps what was typed in its box and not sent, and a new
// chat nobody has used keeps it for its mode and project instead, so it waits in the next new chat there — after a relaunch too,
// and never in another project (a worktree the app made counts as its repository). The store (PromptBoxStore) keeps the words in
// the drafts folder through the composer's writer (drafts\<chat id>.txt, and drafts\newchats-<mode>-<project>.txt for new chats),
// and a box's pictures and files in that box's own attachments folder, kept on the same writer so they land in order with the
// rest of the folder. While new chats stay (LetsUnusedChatsGo off: tests, the self-test) every chat keeps its own box, as before.

public sealed partial class AgentHost
{
    private PromptBoxStore? _promptBoxes;

    /// <summary>Every chat's prompt box, and the ones new chats share.</summary>
    public PromptBoxStore PromptBoxes
    {
        get
        {
            if (_promptBoxes is { } boxes) return boxes;
            boxes = new PromptBoxStore(ComposerDrafts, new BoxChats(this));
            // What was typed in the last moment reaches the writer before it is drained.
            ShuttingDown += boxes.SaveAll;
            return _promptBoxes = boxes;
        }
    }

    /// <summary>What the prompt boxes ask about the chats.</summary>
    private sealed class BoxChats(AgentHost host) : IPromptBoxChats
    {
        public bool Exists(string chatId) => host.Session(chatId) is not null;

        public string? NewChatKey(string chatId) =>
            host.LetsUnusedChatsGo && host.Session(chatId) is { } vm && host.IsUnused(vm) ? NewChatBoxKey(vm) : null;

        public string FilesFolder(string key) => host.AttachmentStoreFor(key).Directory;

        public void KeepFiles(string key, IReadOnlyList<MessageAttachment> attachments, Action<IReadOnlyList<string?>> done)
        {
            var store = host.AttachmentStoreFor(key);
            var dispatcher = host._dispatcher;
            // On the drafts folder's writer: a chat deleted meanwhile has its attachments removed after this, not before.
            host.ComposerDrafts.Enqueue(() =>
            {
                var paths = attachments.Select(a => KeptPathOf(store, KeepForBubble(store, a))).ToList();
                dispatcher.BeginInvoke(() => done(paths));
            });
        }
    }
}

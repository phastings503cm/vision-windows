using CommunityToolkit.Mvvm.ComponentModel;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Settings › General › Knowledge packs and Periscope
//
// Teaching your own models (Vision for macOS 0.24): the knowledge packs Vision and Periscope share, and Periscope capture of
// open-model chats. Vision for macOS's knowledge.* and periscope.* keys, kept together under "knowledge" in settings.json and
// written only where they differ from the defaults (an older build ignores the whole object). Capture is off until the user
// turns it on; using the packs in chats, and adding answers marked right to the default pack, are on.

public sealed partial class AppConfig
{
    /// <summary>"Record open-model chats for Periscope": each open-model answer saved with the conversation and how it was taken.</summary>
    [ObservableProperty] private bool _periscopeCapture;
    /// <summary>Where captures are written; "" is the default (periscope-captures in the data folder, where Periscope looks).</summary>
    [ObservableProperty] private string _periscopeFolder = "";
    /// <summary>Where packs live; "" is the default (%USERPROFILE%\KnowledgePacks, or the folders in KNOWLEDGE_PACKS).</summary>
    [ObservableProperty] private string _knowledgeFolder = "";
    /// <summary>The pack "Teach This Answer", /teach and the agent add to when no pack is named.</summary>
    [ObservableProperty] private string _knowledgeDefaultPack = DefaultKnowledgePack;
    /// <summary>"Use my knowledge packs in chats": each turn, the confirmed facts that match the message are put in front of it.</summary>
    [ObservableProperty] private bool _knowledgeInChats = true;
    /// <summary>"Add answers I mark right to the default pack" (a reply's menu, <c>/periscope accept</c>).</summary>
    [ObservableProperty] private bool _knowledgeFromAccepts = true;

    /// <summary>The default pack's name until the user names another.</summary>
    public const string DefaultKnowledgePack = "My Knowledge";

    /// <summary>The pack folders in force. Safe to read from any thread.</summary>
    public IReadOnlyList<string> KnowledgeRoots
    {
        get
        {
            var custom = KnowledgeFolder.Trim();
            return custom.Length == 0 ? KnowledgePacks.DefaultRoots() : [KnowledgePacks.ExpandPath(custom)];
        }
    }

    /// <summary>The default pack's name as used ("My Knowledge" when the setting is blank).</summary>
    public string DefaultPackName => KnowledgeDefaultPack.Trim().Length == 0 ? DefaultKnowledgePack : KnowledgeDefaultPack.Trim();

    /// <summary>Where Periscope captures are written: the setting's folder, or the default inside the data folder.</summary>
    public string PeriscopeCaptureFolder
    {
        get
        {
            var custom = PeriscopeFolder.Trim();
            return custom.Length == 0 ? Vision.Core.PeriscopeCapture.DefaultFolder : KnowledgePacks.ExpandPath(custom);
        }
    }

    /// <summary>Every route set up here that is switched on, each with its key from Credential Manager — what the local API
    /// server serves by name. Read from the server's threads: the list is copied in one step before it is looked through.</summary>
    public IReadOnlyList<ProviderProfile> KeyedRoutes => Providers.ToArray().Where(p => p.IsEnabled).Select(stored =>
    {
        var resolved = stored.DeepCopy();
        var key = ApiKey(stored);
        resolved.ApiKey = key.Length == 0 ? null : key;
        return resolved;
    }).ToList();

    /// <summary>The settings as stored: only what differs from the defaults. Older builds ignore it.</summary>
    internal sealed class StoredKnowledge
    {
        public bool? PeriscopeCapture { get; set; }
        public string? PeriscopeFolder { get; set; }
        public string? Folder { get; set; }
        public string? DefaultPack { get; set; }
        public bool? InChats { get; set; }
        public bool? FromAccepts { get; set; }
    }

    private void ReadKnowledge(StoredKnowledge? stored)
    {
        PeriscopeCapture = stored?.PeriscopeCapture ?? false;
        PeriscopeFolder = stored?.PeriscopeFolder ?? "";
        KnowledgeFolder = stored?.Folder ?? "";
        KnowledgeDefaultPack = stored?.DefaultPack is { Length: > 0 } pack ? pack : DefaultKnowledgePack;
        KnowledgeInChats = stored?.InChats ?? true;
        KnowledgeFromAccepts = stored?.FromAccepts ?? true;
    }

    /// <summary>The settings to store: null when every one is at its default.</summary>
    private StoredKnowledge? WriteKnowledge()
    {
        var stored = new StoredKnowledge
        {
            PeriscopeCapture = PeriscopeCapture ? true : null,
            PeriscopeFolder = PeriscopeFolder.Trim().Length == 0 ? null : PeriscopeFolder,
            Folder = KnowledgeFolder.Trim().Length == 0 ? null : KnowledgeFolder,
            DefaultPack = KnowledgeDefaultPack == DefaultKnowledgePack || KnowledgeDefaultPack.Trim().Length == 0 ? null : KnowledgeDefaultPack,
            InChats = KnowledgeInChats ? null : false,
            FromAccepts = KnowledgeFromAccepts ? null : false,
        };
        var empty = stored is { PeriscopeCapture: null, PeriscopeFolder: null, Folder: null, DefaultPack: null, InChats: null, FromAccepts: null };
        return empty ? null : stored;
    }
}

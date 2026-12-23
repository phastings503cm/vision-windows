using Vision.App.Model;

namespace Vision.App.Views.Chat;

// MARK: - Teaching your models from the chat (KnowledgeMenu.cs)

public partial class ChatView
{
    /// <summary>The host a reply's "Teach This Answer to My Models" and Periscope items act through.</summary>
    internal AgentHost KnowledgeHost => _model.Host;
}

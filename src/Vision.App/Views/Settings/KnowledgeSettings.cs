using System.Windows.Controls;
using Vision.App.Infrastructure;
using Vision.App.Model;
using Vision.Core;

namespace Vision.App.Views.Settings;

// MARK: - Settings › General › Knowledge packs and Periscope
//
// Vision for macOS 0.24's two sections, with Windows' words (Explorer, Ctrl+Shift+J): using the packs in chats, adding answers
// marked right to the default pack, the default pack and the packs' folder; and recording open-model chats for Periscope, with
// the folder the captures go to. A typed name or folder is saved when the field loses the keyboard.

internal static class KnowledgeSettings
{
    public static void AddTo(Panel page, AppModel model)
    {
        var config = model.Config;

        page.Children.Add(Ui.Section("Knowledge packs"));
        page.Children.Add(Ui.Row("Use my knowledge packs in chats",
            "Each message gets the confirmed facts from your packs that match it, so every model knows them now — before Periscope trains them in.",
            Ui.Toggle(config.KnowledgeInChats, on => config.KnowledgeInChats = on), Icons.Library));
        page.Children.Add(Ui.Row("Add answers I mark right to the default pack",
            "Periscope: This Was Right on a reply, or /periscope accept, also teaches the answer to your models.",
            Ui.Toggle(config.KnowledgeFromAccepts, on => config.KnowledgeFromAccepts = on)));
        var pack = Ui.Field(config.KnowledgeDefaultPack, placeholder: AppConfig.DefaultKnowledgePack, width: 240);
        pack.LostFocus += (_, _) =>
        {
            var name = pack.Text.Trim();
            config.KnowledgeDefaultPack = name.Length == 0 ? AppConfig.DefaultKnowledgePack : name;
            pack.Text = config.KnowledgeDefaultPack;
        };
        page.Children.Add(Ui.Row("Default pack", "What “Teach This Answer to My Models”, /teach and the agent add to when no pack is named.", pack));
        var folder = Ui.Field(config.KnowledgeFolder, placeholder: KnowledgePacks.DefaultRoots().FirstOrDefault() ?? @"%USERPROFILE%\KnowledgePacks", width: 300);
        folder.LostFocus += (_, _) => config.KnowledgeFolder = folder.Text.Trim();
        var open = Ui.Button("Open…", () => model.Host.OpenKnowledgePacks?.Invoke(),
            tooltip: "The Knowledge Packs window (Ctrl+Shift+J): confirm proposed facts, make packs, make your own model");
        open.Margin = new System.Windows.Thickness(8, 0, 0, 0);
        page.Children.Add(Ui.Row("Folder", "Periscope reads the same folder. To let Periscope use one of your models here as its teacher, turn on the " +
                                           "Local API server below: it serves every model you've set up, by name.",
            Ui.Stack(Orientation.Horizontal, folder, open)));

        page.Children.Add(Ui.Section("Periscope"));
        page.Children.Add(Ui.Row("Record open-model chats for Periscope",
            "Each answer from an open model (the Spark, a local server, Qwen, Gemma, Llama, GLM, Kimi, DeepSeek…) is saved with the conversation it " +
            "answered and the point you accepted or corrected it — your next message, a reply's right-click menu, or /periscope accept|reject. " +
            "Periscope › Strands turns these into weights. Hosted closed models are never recorded.",
            Ui.Toggle(config.PeriscopeCapture, on => config.PeriscopeCapture = on), Icons.Education));
        var captures = Ui.Field(config.PeriscopeFolder, placeholder: PeriscopeCapture.DefaultFolder, width: 300);
        captures.LostFocus += (_, _) => config.PeriscopeFolder = captures.Text.Trim();
        var show = Ui.Button("Show", () => ShellIntegration.OpenFolder(config.PeriscopeCaptureFolder), tooltip: "Open the captures folder in Explorer");
        show.Margin = new System.Windows.Thickness(8, 0, 0, 0);
        page.Children.Add(Ui.Row("Folder", "Where captures are written (blank: periscope-captures in Vision's data folder, where Periscope looks).",
            Ui.Stack(Orientation.Horizontal, captures, show)));
    }
}

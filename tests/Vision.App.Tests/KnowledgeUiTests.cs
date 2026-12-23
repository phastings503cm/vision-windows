using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.App.Views;
using Vision.App.Views.Chat;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>Teaching from the screen (Vision for macOS 0.24): a reply's right-click menu teaches the answer (and marks it for
/// Periscope while capture is on), and the Knowledge Packs window lists the packs, confirms proposed facts, adds facts and packs,
/// and starts the Model Workshop with the chosen model file. The window is shown off-screen so it lays out as it would.</summary>
public sealed class KnowledgeUiTests : RunControlHarness
{
    private void UsePacks(AppConfig config) => config.KnowledgeFolder = Path.Combine(Dir, "packs");

    private static List<string> Headers(ContextMenu menu) => menu.Items.OfType<MenuItem>().Select(i => (string)i.Header).ToList();

    [Fact]
    public void AReplysMenuTeachesTheAnswerAndMarksItWhileCaptureIsOn() => Run(async host =>
    {
        var vm = Chat(host);
        vm.AppendMessage(MessageRole.User, "how do I jump?");
        vm.AppendMessage(MessageRole.Assistant, "Set velocity.y, then move_and_slide().");

        var menu = new ContextMenu();
        KnowledgeMenu.AddTo(menu, "Set velocity.y, then move_and_slide().", vm.Id, host);
        Assert.Equal([KnowledgeMenu.TeachHeader], Headers(menu)); // Periscope's items only while capture is on

        var teach = menu.Items.OfType<MenuItem>().Single();
        teach.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await WaitUntil("the answer is taught", () => Texts(vm, MessageRole.Notice).Any(n => n.StartsWith("Taught", StringComparison.Ordinal)));
        var pack = KnowledgePacks.Find(AppConfig.DefaultKnowledgePack, host.Config.KnowledgeRoots);
        Assert.Single(pack!.Behaviours());

        host.Config.PeriscopeCapture = true;
        var withCapture = new ContextMenu();
        KnowledgeMenu.AddTo(withCapture, "Set velocity.y, then move_and_slide().", vm.Id, host);
        Assert.Equal([KnowledgeMenu.TeachHeader, KnowledgeMenu.RightHeader, KnowledgeMenu.WrongHeader], Headers(withCapture));
        // Nothing was recorded in this chat (the answer was put there by hand), so the mark says so.
        withCapture.Items.OfType<MenuItem>().Single(i => (string)i.Header == KnowledgeMenu.WrongHeader).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await WaitUntil("the mark is answered", () => Texts(vm, MessageRole.Notice).Any(n => n.StartsWith("Periscope has no recorded answer", StringComparison.Ordinal)));
    }, UsePacks);

    [Fact]
    public void OnlyAFinishedReplyHasTheItems() => UiThread.Run(() =>
    {
        var menu = new ContextMenu();
        var prompt = new MessageEntryVM(MessageRole.User, "a prompt", "p", DateTimeOffset.Now);
        KnowledgeMenu.AddTo(menu, prompt, new Border());
        KnowledgeMenu.AddTo(menu, "not a row", new Border());
        // A reply outside a chat (no chat view above it) has nothing to teach to.
        KnowledgeMenu.AddTo(menu, new MessageEntryVM(MessageRole.Assistant, "a reply", "r", DateTimeOffset.Now), new Border());
        Assert.Empty(menu.Items);
        return Task.CompletedTask;
    });

    [Fact]
    public void TheWindowListsThePacksAndConfirmsProposedFacts() => Run(async host =>
    {
        var godot = KnowledgePacks.Create("Godot 4", host.Config.KnowledgeRoots);
        godot.AddFacts([new JsonObject { ["statement"] = "Godot 4 uses await instead of yield.", ["source"] = new JsonObject { ["kind"] = "chat", ["span"] = "use await" } }], "teacher");
        KnowledgePacks.Create(AppConfig.DefaultKnowledgePack, host.Config.KnowledgeRoots);
        var window = new KnowledgePacksWindow(new AppModel(host.Config, host.Log, Dispatcher.CurrentDispatcher, host))
        {
            Left = -10_000, Top = -10_000, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
        };
        try
        {
            window.Show();
            window.UpdateLayout();
            await window.RefreshAsync();
            Assert.Equal(["Godot 4", AppConfig.DefaultKnowledgePack], window.ShownPacks);
            Assert.Equal(AppConfig.DefaultKnowledgePack, window.ShownPack); // the default pack is selected first

            // A new pack, and a fact added to it, confirmed (the user's own).
            await window.CreatePackAsync("  Moss  ");
            Assert.Equal("Moss", window.ShownPack);
            await window.AddFactAsync("The game is called Moss.");
            await window.ShowFiltered("confirmed");
            Assert.Equal(["The game is called Moss."], window.ShownFacts);

            // The teacher's fact waits in Godot 4 until it is confirmed.
            var godotWindowPack = KnowledgePacks.Find("Godot 4", host.Config.KnowledgeRoots)!;
            Assert.Empty(godotWindowPack.Facts());
            await SelectPack(window, "Godot 4");
            await window.ShowFiltered("proposed");
            Assert.Equal(["Godot 4 uses await instead of yield."], window.ShownFacts);
            await window.SetStatusAsync("confirmed", [.. window.ShownFactIds]);
            Assert.Empty(window.ShownFacts);
            Assert.Equal(["Godot 4 uses await instead of yield."], godotWindowPack.Facts().Select(f => KnowledgeJson.Str(f, "statement")));
            Assert.Null(window.ShownError);
        }
        finally
        {
            window.Close();
        }
    }, UsePacks);

    private static async Task SelectPack(KnowledgePacksWindow window, string name)
    {
        var list = FindList(window);
        var item = list.Items.OfType<ListBoxItem>().Single(i => ((i.Content as StackPanel)?.Children[0] as StackPanel)?.Children[0] is TextBlock t && t.Text == name);
        item.IsSelected = true;
        await Task.Delay(50);
        await WaitUntil("the pack is shown", () => window.ShownPack == name);
    }

    private static ListBox FindList(DependencyObject root)
    {
        var queue = new Queue<DependencyObject>([root]);
        while (queue.Count > 0)
        {
            var next = queue.Dequeue();
            if (next is ListBox list) return list;
            foreach (var child in LogicalTreeHelper.GetChildren(next).OfType<DependencyObject>()) queue.Enqueue(child);
        }
        throw new InvalidOperationException("no list");
    }

    [Fact]
    public void MakeMyOwnModelStartsTheWorkshopWithTheFileAndThePack()
    {
        Assert.Equal(@"/workshop C:\models\qwen.gguf using the pack “Godot 4”", KnowledgePacksWindow.WorkshopCommand(@"C:\models\qwen.gguf", "Godot 4"));
        Assert.Equal(@"/workshop ""C:\My Models\qwen 4.gguf"" using the pack “My Knowledge”",
            KnowledgePacksWindow.WorkshopCommand(@"C:\My Models\qwen 4.gguf", "My Knowledge"));
        Assert.Equal(@"""it's \""here\""""", KnowledgePacksWindow.Quoted(@"it's ""here"""));
    }

    [Fact]
    public void AFactSaysWhoAddedItAndWhereItCameFrom()
    {
        var fact = new JsonObject
        {
            ["statement"] = "x", ["added_by"] = "teacher", ["kind"] = "update",
            ["source"] = new JsonObject { ["kind"] = "chat", ["span"] = "we're on Godot 4.4" },
        };
        Assert.Equal("by teacher · chat · “we're on Godot 4.4” · update", KnowledgePacksWindow.FactMeta(fact));
        Assert.Equal("", KnowledgePacksWindow.FactMeta(new JsonObject { ["kind"] = "new" }));
    }
}

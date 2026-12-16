using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using Vision.App.Model;
using Vision.Core;
using MessageRole = Vision.App.Model.MessageRole;

namespace Vision.App.Tests;

/// <summary>"Use worktree" end to end, against real git and a fake model: a code chat's first message makes its own worktree and
/// runs there; when git can't, the message waits — kept across a quit — for the user's choice and comes back whole; Stop and
/// deleting the chat while git works; and with Auto-merge on, a finished turn merged back by the app. The same cases as Vision
/// for macOS's AutoWorktreeHostTests.</summary>
public sealed class AutoWorktreeHostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"vision-autoworktree-{Guid.NewGuid():N}");
    private readonly FakeModelServer _server = new();

    public AutoWorktreeHostTests()
    {
        Directory.CreateDirectory(_dir);
        _server.Reset((_, _) => new FakeReply.Text("Done."));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static int Git(string cwd, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }

    /// <summary>A repository with one commit on main (none with <paramref name="commit"/> false).</summary>
    private string Repo(string name = "app", bool commit = true)
    {
        var repo = Path.Combine(_dir, name);
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "config", "user.email", "t@example.com");
        Git(repo, "config", "user.name", "T");
        Git(repo, "config", "commit.gpgsign", "false");
        if (!commit) return repo;
        File.WriteAllText(Path.Combine(repo, "README.md"), "hello\n");
        Git(repo, "add", "-A");
        Git(repo, "commit", "-qm", "first");
        return repo;
    }

    private AgentHost MakeHost(string logName = "log")
    {
        var config = new AppConfig(Path.Combine(_dir, "settings.json"));
        config.Activate(new ProviderProfile(ProviderKind.OpenAICompat, "stub", "http://stub.test/v1", "stub-model"));
        config.Preset = PermissionPreset.WorkspaceWrite.RawValue();
        config.ComputerToolsEnabled = false;
        return new AgentHost(config, new ConversationLog(Path.Combine(_dir, logName)), Dispatcher.CurrentDispatcher,
            queueFile: Path.Combine(_dir, "task-queue.json"),
            skillLocations: new SkillLocations(_dir, Path.Combine(_dir, "support")),
            vault: new CredentialVault(Path.Combine(_dir, "vault"), new MemoryBlobStore()),
            memory: new MemoryStore(Path.Combine(_dir, "memory")))
        {
            HttpHandlerForTesting = _server,
            RetryPolicy = new RetryPolicy { Delay = _ => TimeSpan.FromMilliseconds(50) },
            AttachmentsRootForTesting = Path.Combine(_dir, "attachments"),
        };
    }

    private static async Task WaitUntil(string what, Func<bool> condition, double seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    private static List<string> Notes(SessionVM vm, MessageRole role = MessageRole.Notice) =>
        vm.Entries.OfType<MessageEntryVM>().Where(m => m.Role == role).Select(m => m.Text).ToList();

    private static void Run(Func<Task> body) => UiThread.Run(body, TimeSpan.FromSeconds(90));

    /// <summary>A host whose repository uses worktrees.</summary>
    private static async Task<string> UseWorktrees(AgentHost host, string repo)
    {
        var main = await host.ResolveRepositoryAsync(repo);
        Assert.NotNull(main);
        Assert.True(host.IsRepository(repo));
        host.SetUsesWorktrees(repo, true);
        Assert.True(host.UsesWorktrees(repo));
        return main!;
    }

    [Fact]
    public void TheFirstMessageOfACodeChatRunsInItsOwnWorktree() => Run(async () =>
    {
        var repo = Repo();
        var host = MakeHost();
        try
        {
            await UseWorktrees(host, repo);
            var vm = host.NewSession(repo);
            Assert.True(host.OffersWorktreeChoice(vm, codeChat: true));
            Assert.False(host.OffersWorktreeChoice(vm, codeChat: false)); // Chat mode: no box

            host.Send("Fix the login bug", vm.Id, codeChat: true);
            Assert.IsType<WorktreeSetup.Creating>(vm.WorktreeSetup);
            await WaitUntil("the turn in the worktree", () => !vm.Running && _server.Seen.Count == 1 && vm.WorktreeSetup is null);

            var reference = host.WorktreeFor(vm.Id);
            Assert.NotNull(reference);
            Assert.Equal("vision/fix-login-bug", reference!.Branch);
            Assert.Equal("main", reference.BaseBranch);
            Assert.Equal(reference.WorktreePath, vm.Cwd);
            Assert.True(File.Exists(Path.Combine(reference.WorktreePath, "README.md")));
            Assert.Contains("Fix the login bug", _server.Seen[0].LastUser, StringComparison.Ordinal);
            Assert.Contains(Notes(vm), n => n.StartsWith("🌿 This chat works in its own worktree", StringComparison.Ordinal));
            // Kept with the chat; nothing left waiting.
            Assert.Equal(reference, host.Log.Row(vm.Id)!.Worktree);
            Assert.Null(host.Log.Row(vm.Id)!.PendingSend);
            Assert.False(host.OffersWorktreeChoice(vm, codeChat: true));

            // A relaunch still knows the chat's worktree.
            var again = MakeHost();
            Assert.Equal(reference, again.WorktreeFor(vm.Id));
            again.StopAll();
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void ChatModeAStartedChatAndTheBoxOffStayInTheCheckout() => Run(async () =>
    {
        var repo = Repo();
        var host = MakeHost();
        try
        {
            await UseWorktrees(host, repo);
            // Chat mode.
            var chat = host.NewSession(repo);
            host.Send("explain the readme", chat.Id, codeChat: false);
            await WaitUntil("chat mode reply", () => !chat.Running && _server.Seen.Count == 1);
            Assert.Null(host.WorktreeFor(chat.Id));
            // Begun in the checkout: a code-mode message later doesn't move it.
            host.Send("now fix it", chat.Id, codeChat: true);
            await WaitUntil("second reply", () => !chat.Running && _server.Seen.Count == 2);
            Assert.Null(host.WorktreeFor(chat.Id));
            Assert.Equal(repo, chat.Cwd);
            // A setting command runs where the chat is.
            var settings = host.NewSession(repo);
            host.Send("/help", settings.Id, codeChat: true);
            Assert.Null(settings.WorktreeSetup);
            // The box off.
            host.SetUsesWorktrees(repo, false);
            var off = host.NewSession(repo);
            host.Send("fix the totals", off.Id, codeChat: true);
            await WaitUntil("checkout reply", () => !off.Running && _server.Seen.Count == 3);
            Assert.Null(host.WorktreeFor(off.Id));
            Assert.Equal(repo, off.Cwd);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void WhenGitCantTheMessageWaitsKeptAcrossAQuitAndComesBackWhole() => Run(async () =>
    {
        var repo = Repo(commit: false); // no commits: nothing to branch from
        var host = MakeHost();
        try
        {
            await UseWorktrees(host, repo);
            var vm = host.NewSession(repo);
            var file = new MessageAttachment(AttachmentKind.File, "notes.txt", Encoding.UTF8.GetBytes("remember this\n"));
            var sent = PromptPaths.Compose("Fix the login bug", [Path.Combine(repo, "src") + Path.DirectorySeparatorChar]);
            host.Send(sent, vm.Id, [file], codeChat: true);
            await WaitUntil("the failure", () => vm.WorktreeSetup is WorktreeSetup.Failed);

            var failed = (WorktreeSetup.Failed)vm.WorktreeSetup!;
            Assert.Contains("no commits", failed.Reason, StringComparison.Ordinal);
            Assert.Empty(_server.Seen); // it never ran anywhere unasked
            Assert.Null(host.WorktreeFor(vm.Id));
            // Sending again is held: the first message is still waiting.
            host.Send("another", vm.Id, codeChat: true);
            Assert.Contains(AgentHost.WorktreeHold(vm)!, Notes(vm));
            Assert.Empty(_server.Seen);

            // Kept across a quit: the next launch puts it back in the box, attachments and all.
            Assert.Equal(sent, host.Log.Row(vm.Id)!.PendingSend!.Text);
            var relaunched = MakeHost();
            var restored = relaunched.Session(vm.Id)!;
            Assert.Equal(sent, restored.ReturnedMessage!.Text);
            var taken = relaunched.TakeReturnedMessage(restored)!;
            Assert.Equal("notes.txt", Assert.Single(taken.Attachments).Name);
            Assert.Equal(file.Data, taken.Attachments[0].Data);
            Assert.Null(relaunched.Log.Row(vm.Id)!.PendingSend);
            relaunched.StopAll();

            // Edit Message: back to the box, whole.
            host.ReturnWorktreeSend(vm);
            Assert.Null(vm.WorktreeSetup);
            var back = host.TakeReturnedMessage(vm)!;
            Assert.Equal(sent, back.Text);
            Assert.Same(file, Assert.Single(back.Attachments));
            Assert.Null(vm.ReturnedMessage);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void SendInMyCheckoutRunsTheWaitingMessageWhereTheChatIs() => Run(async () =>
    {
        var repo = Repo(commit: false);
        var host = MakeHost();
        try
        {
            await UseWorktrees(host, repo);
            var vm = host.NewSession(repo);
            host.Send("Fix the login bug", vm.Id, codeChat: true);
            await WaitUntil("the failure", () => vm.WorktreeSetup is WorktreeSetup.Failed);
            // Try Again fails the same way.
            host.RetryWorktreeSend(vm);
            await WaitUntil("the second failure", () => vm.WorktreeSetup is WorktreeSetup.Failed);

            host.SendInMainCheckout(vm);
            await WaitUntil("the turn in the checkout", () => !vm.Running && _server.Seen.Count == 1);
            Assert.True(vm.WorktreeOptOut);
            Assert.Null(host.WorktreeFor(vm.Id));
            Assert.Equal(repo, vm.Cwd);
            Assert.Contains("Fix the login bug", _server.Seen[0].LastUser, StringComparison.Ordinal);
            Assert.Null(host.Log.Row(vm.Id)!.PendingSend);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void StopWhileGitWorksGivesTheMessageBackAndDeletingTheChatRemovesTheWorktree() => Run(async () =>
    {
        var repo = Repo();
        var host = MakeHost();
        try
        {
            await UseWorktrees(host, repo);
            var stopped = host.NewSession(repo);
            host.Send("Fix the login bug", stopped.Id, codeChat: true);
            host.StopSession(stopped.Id);
            await WaitUntil("the message back", () => stopped.ReturnedMessage is not null);
            Assert.Equal("Fix the login bug", stopped.ReturnedMessage!.Text);
            Assert.NotNull(host.WorktreeFor(stopped.Id)); // the worktree was made: the chat keeps it
            Assert.Empty(_server.Seen);

            // Deleted while git worked: the fresh worktree (and its branch) go too, and nothing runs.
            var deleted = host.NewSession(repo);
            host.Send("Add search", deleted.Id, codeChat: true);
            host.DeleteSession(deleted.Id);
            var folder = Path.Combine(GitWorktrees.Container(host.WorktreeFor(stopped.Id)!.RepoPath), "add-search");
            await WaitUntil("the unused worktree removed", () =>
                !Directory.Exists(folder) && Git(repo, "rev-parse", "--verify", "--quiet", "refs/heads/vision/add-search") != 0);
            await Task.Delay(200);
            Assert.False(Directory.Exists(folder));
            Assert.Empty(_server.Seen);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void WithAutoMergeOnAFinishedTurnIsMergedBackAndAFailedOneIsNot() => Run(async () =>
    {
        var repo = Repo();
        var host = MakeHost();
        var merges = new List<WorktreeAutoMergeResult>();
        host.AutoMerged += (_, result) => merges.Add(result);
        try
        {
            var main = await UseWorktrees(host, repo);
            host.Config.SetAutoMerge(main, true);
            _server.Reset((_, n) => n == 1
                ? new FakeReply.ToolCall("write_file", JsonSerializer.Serialize(new { file_path = "totals.txt", content = "42\n" }))
                : new FakeReply.Text("Added the totals file."));
            var vm = host.NewSession(repo);
            host.Send("Add the totals", vm.Id, codeChat: true);
            await WaitUntil("the merge", () => merges.Count == 1, seconds: 60);

            Assert.Equal(new WorktreeAutoMergeResult.FastForwarded(1), merges[0]);
            Assert.Equal(0, Git(repo, "cat-file", "-e", "main:totals.txt"));
            // The agent heard that Vision merges, not that it should.
            Assert.Contains(AutoMerge.WorktreePromptSection, _server.Seen[0].System, StringComparison.Ordinal);
            Assert.Equal(host.WorktreeFor(vm.Id)!.RepoPath, host.RepositoryFor(vm.Cwd!));
            await WaitUntil("the notice", () => Notes(vm).Any(n => n.StartsWith("🔀 Auto-merge: fast-forwarded “main”", StringComparison.Ordinal)));
            Assert.True(Directory.Exists(vm.Cwd)); // the chat carries on in its worktree

            // A turn that fails after changing a file isn't merged.
            _server.Reset((_, n) => n == 1
                ? new FakeReply.ToolCall("write_file", JsonSerializer.Serialize(new { file_path = "half.txt", content = "half\n" }))
                : new FakeReply.Http(400, """{"error":{"message":"bad request"}}"""));
            host.Send("Now the averages", vm.Id, codeChat: true);
            await WaitUntil("the failed turn", () => !vm.Running && _server.Seen.Count >= 2);
            await Task.Delay(500);
            Assert.Single(merges);
            Assert.NotEqual(0, Git(repo, "cat-file", "-e", "main:half.txt"));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void AChatNotInAWorktreeKeepsThePromptBehaviour() => Run(async () =>
    {
        var repo = Repo();
        var host = MakeHost();
        var merges = 0;
        host.AutoMerged += (_, _) => merges++;
        try
        {
            await host.ResolveRepositoryAsync(repo);
            host.Config.SetAutoMerge(repo, true); // the chat's own folder: it isn't in a worktree
            var vm = host.NewSession(repo);
            host.Send("fix the totals", vm.Id, codeChat: true);
            await WaitUntil("reply", () => !vm.Running && _server.Seen.Count == 1);
            Assert.Contains(AutoMerge.PromptSection, _server.Seen[0].System, StringComparison.Ordinal);
            await Task.Delay(200);
            Assert.Equal(0, merges);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });
}

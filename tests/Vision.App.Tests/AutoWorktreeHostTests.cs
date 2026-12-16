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
    /// <summary>Automatic merges so far, read from the fake server's thread.</summary>
    private int _mergesSeen;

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
            // Only once git is done: before it starts, there is no folder or branch to see yet.
            await WaitUntil("the unused worktree removed", () => !host.MakingWorktree(deleted.Id) &&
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
            // The switch as code mode turns it on, for the folder that is open: kept under the repository, as git names it.
            host.SetAutoMergeFor(repo, true);
            Assert.True(host.Config.AutoMerges(main));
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

    private static bool IsSubagent(SeenRequest request) =>
        request.System.StartsWith("You are a focused subagent", StringComparison.Ordinal);

    [Fact]
    public void ATurnCutOffByTheStepLimitIsNotMergedAndTheOneThatFinishesIs() => UiThread.Run(async () =>
    {
        var repo = Repo();
        var host = MakeHost();
        var merges = new List<WorktreeAutoMergeResult>();
        host.AutoMerged += (_, result) => merges.Add(result);
        try
        {
            await UseWorktrees(host, repo);
            host.SetAutoMergeFor(repo, true);
            // A file, then every step different (no repeat detector fires): only the step limit ends the turn. It says what it is
            // doing as it goes, so the turn has closing words and passes validation: only the step limit marks it unfinished.
            _server.Reset((_, n) => n == 1
                ? new FakeReply.ToolCall("write_file", JsonSerializer.Serialize(new { file_path = "half.txt", content = "half\n" }), "Starting with the totals.")
                : new FakeReply.ToolCall("todo_write", $$"""{"todos":[{"content":"step {{n}}","status":"in_progress"}]}""", $"On to step {n}."));
            var vm = host.NewSession(repo);
            host.Send("Refactor the totals", vm.Id, codeChat: true);
            await WaitUntil("the step limit", () => !vm.Running && Notes(vm).Any(n => n.Contains("Stopped after", StringComparison.Ordinal)), seconds: 120);
            await Task.Delay(500);
            // Mid-work, whatever it said: nothing committed, nothing merged (not even tried).
            Assert.Equal(PromptOutcome.Completed, vm.PromptHistory[^1].Outcome);
            Assert.Empty(merges);
            Assert.False(vm.AutoMerging);
            Assert.NotEqual(0, Git(repo, "cat-file", "-e", "main:half.txt"));

            // "Keep going" finishes the work, and that turn merges it.
            _server.Reset((_, _) => new FakeReply.Text("Carried on, and done."));
            host.Send("keep going", vm.Id, codeChat: true);
            await WaitUntil("the merge", () => merges.Count == 1, seconds: 60);
            Assert.True(merges[0].Merged);
            Assert.Equal(0, Git(repo, "cat-file", "-e", "main:half.txt"));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    }, TimeSpan.FromSeconds(240));

    [Fact]
    public void WhatTheChatQueuedWaitsForTheMergeAndNothingIsSentDuringIt() => Run(async () =>
    {
        var repo = Repo();
        var host = MakeHost();
        var merges = new List<WorktreeAutoMergeResult>();
        host.AutoMerged += (_, result) => merges.Add(result);
        try
        {
            await UseWorktrees(host, repo);
            host.SetAutoMergeFor(repo, true);
            var mergedFirst = new List<bool>();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _server.Reset((request, n) =>
            {
                if (n == 1) return new FakeReply.ToolCall("write_file", JsonSerializer.Serialize(new { file_path = "totals.txt", content = "42\n" }));
                if (n == 2) return new FakeReply.Gated(gate.Task, "Added the totals file.");
                // The queued task's first request: the merge must be done by now.
                lock (mergedFirst) mergedFirst.Add(Volatile.Read(ref _mergesSeen) > 0);
                return new FakeReply.Text("Tests added.");
            });
            host.AutoMerged += (_, _) => Interlocked.Increment(ref _mergesSeen);
            var vm = host.NewSession(repo);
            host.Send("Add the totals", vm.Id, codeChat: true);
            await WaitUntil("the turn waits on its reply", () => vm.Running && _server.Seen.Count == 2);
            // Queued while the turn works: it runs after the turn — and after the merge the turn sets off.
            Assert.NotNull(host.AddToTasks(vm.Id, "Now add tests"));
            gate.SetResult();
            await WaitUntil("the queued task ran", () => _server.Seen.Count == 3 && !vm.Running && !vm.AutoMerging, seconds: 60);
            Assert.True(Assert.Single(mergedFirst));
            // (The queued task's own turn changed nothing, so its merge found nothing to merge.)
            Assert.Single(merges, m => m.Merged);

            // While Vision merges, a message waits in the box with the reason.
            vm.AutoMerging = true;
            Assert.NotNull(AgentHost.WorktreeHold(vm));
            host.Send("one more thing", vm.Id, codeChat: true);
            Assert.Contains(AgentHost.WorktreeHold(vm)!, Notes(vm));
            Assert.False(vm.Running);
            vm.AutoMerging = false;
            Assert.Equal(3, _server.Seen.Count);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void AutoMergeWaitsForBackgroundAgentsAndTheTurnThatPicksThemUpMergesIt() => Run(async () =>
    {
        var repo = Repo();
        var host = MakeHost();
        var merges = new List<WorktreeAutoMergeResult>();
        host.AutoMerged += (_, result) => merges.Add(result);
        try
        {
            await UseWorktrees(host, repo);
            host.SetAutoMergeFor(repo, true);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _server.Reset((request, _) =>
            {
                if (IsSubagent(request)) return new FakeReply.Gated(release.Task, "Report: the tests are written.");
                if (request.Fresh && request.LastUser.Contains("Your background agents finished", StringComparison.Ordinal))
                    return new FakeReply.Text("The agent's tests are in; all done.");
                if (request.Fresh) return new FakeReply.ToolCall("write_file", JsonSerializer.Serialize(new { file_path = "totals.txt", content = "42\n" }));
                if (request.Messages.Count(m => m.Role == "tool") == 1)
                    return new FakeReply.ToolCall("agent", """{"description":"tests","prompt":"write the tests","run_in_background":true}""");
                return new FakeReply.Text("Added the totals; an agent is writing the tests.");
            });
            var vm = host.NewSession(repo);
            host.Send("Add the totals", vm.Id, codeChat: true);
            await WaitUntil("the turn ends with its agent still working", () =>
                !vm.Running && Notes(vm).Contains(WorktreeAutoMerge.WaitsForBackgroundAgents), seconds: 60);
            await Task.Delay(300);
            Assert.Empty(merges);
            Assert.NotEqual(0, Git(repo, "cat-file", "-e", "main:totals.txt"));

            // The agent reports; the turn that picks it up finishes, and merges it all.
            release.SetResult();
            await WaitUntil("the merge", () => merges.Count == 1, seconds: 60);
            Assert.True(merges[0].Merged);
            Assert.Equal(0, Git(repo, "cat-file", "-e", "main:totals.txt"));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void CtrlEnterOnAnEmptyCodeChatMakesItsWorktreeAndWhatIsQueuedRunsThere() => Run(async () =>
    {
        var repo = Repo();
        var host = MakeHost();
        try
        {
            await UseWorktrees(host, repo);
            var vm = host.NewSession(repo);
            // On a free, empty code chat, "Add to tasks" would run the first message at once in the checkout: it is sent instead.
            Assert.True(host.FirstTaskMakesWorktree(vm, "Fix the login bug", hasAttachments: false, codeChat: true));
            Assert.False(host.FirstTaskMakesWorktree(vm, "Fix the login bug", hasAttachments: false, codeChat: false)); // Chat mode
            Assert.False(host.FirstTaskMakesWorktree(vm, "/help", hasAttachments: false, codeChat: true));

            // (What the composer does then.)
            host.Send("Fix the login bug", vm.Id, codeChat: true);
            Assert.IsType<WorktreeSetup.Creating>(vm.WorktreeSetup);
            // Queued while git works: an ordinary task, held until the first message runs — there.
            Assert.False(host.FirstTaskMakesWorktree(vm, "Then add a test", hasAttachments: false, codeChat: true));
            Assert.NotNull(host.AddToTasks(vm.Id, "Then add a test"));
            await WaitUntil("both ran", () => _server.Seen.Count == 2 && !vm.Running, seconds: 60);

            var reference = host.WorktreeFor(vm.Id);
            Assert.NotNull(reference);
            Assert.All(_server.Seen, r => Assert.Contains("Project folder: " + reference!.WorktreePath, r.System, StringComparison.Ordinal));
            Assert.Contains("Fix the login bug", _server.Seen[0].LastUser, StringComparison.Ordinal);
            Assert.Contains("Then add a test", _server.Seen[1].LastUser, StringComparison.Ordinal);
            // Begun: no more first messages.
            Assert.False(host.FirstTaskMakesWorktree(vm, "And another", hasAttachments: false, codeChat: true));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void StopWhileGitWorksSaysSoUntilGitIsDone() => Run(async () =>
    {
        var repo = Repo();
        var host = MakeHost();
        try
        {
            await UseWorktrees(host, repo);
            var vm = host.NewSession(repo);
            host.Send("Fix the login bug", vm.Id, codeChat: true);
            host.StopSession(vm.Id);
            Assert.True(vm.WorktreeSetup is WorktreeSetup.Creating { Stopping: true });
            await WaitUntil("the message back", () => vm.ReturnedMessage is not null && vm.WorktreeSetup is null);
            Assert.Empty(_server.Seen);
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void TheAutoMergeSwitchIsTheRepositorysWhicheverOfItsFoldersIsOpen() => Run(async () =>
    {
        var repo = Repo();
        var web = Path.Combine(repo, "web");
        Directory.CreateDirectory(web);
        var host = MakeHost();
        try
        {
            // Before git has said, a folder stands for itself.
            Assert.Equal(web, host.RepositoryFor(web));
            var main = await host.ResolveRepositoryAsync(web);
            Assert.NotNull(main);
            Assert.Equal(main, host.RepositoryFor(web));
            Assert.Equal(main, await host.ResolveRepositoryAsync(repo));

            // Turned on with a subfolder open: the repository's chats (and its worktree chats, keyed by git's path) see it.
            host.SetAutoMergeFor(web, true);
            Assert.True(host.Config.AutoMerges(main));
            Assert.True(host.AutoMergesFolder(web));
            Assert.True(host.AutoMergesFolder(repo));
            Assert.True(host.AutoMergeOn(host.NewSession(web)));
            host.SetAutoMergeFor(web, false);
            Assert.False(host.AutoMergesFolder(repo));

            // One kept under the folder itself (an earlier build kept it per folder) still counts, and off clears it.
            host.Config.SetAutoMerge(web, true);
            Assert.True(host.AutoMergesFolder(web));
            host.SetAutoMergeFor(web, false);
            Assert.False(host.AutoMergesFolder(web));
            Assert.False(host.Config.AutoMerges(web));
        }
        finally
        {
            host.StopAll();
            await Task.Delay(50);
        }
    });

    [Fact]
    public void UseWorktreeIsKeptPerRepositoryInTheSettingsFile() => Run(() =>
    {
        var repo = Path.Combine(_dir, "app");
        var other = Path.Combine(_dir, "other");
        var settings = Path.Combine(_dir, "worktree-settings.json");
        var config = new AppConfig(settings);
        Assert.False(config.UsesWorktrees(repo));
        config.SetUsesWorktrees(repo + Path.DirectorySeparatorChar, true); // the same folder, however it is spelled
        config.SaveNow();
        var reloaded = new AppConfig(settings);
        Assert.True(reloaded.UsesWorktrees(repo));
        Assert.False(reloaded.UsesWorktrees(other));
        reloaded.SetUsesWorktrees(repo, false);
        reloaded.SaveNow();
        Assert.False(new AppConfig(settings).UsesWorktrees(repo));
        Assert.DoesNotContain("WorktreeProjects", File.ReadAllText(settings), StringComparison.Ordinal);
        return Task.CompletedTask;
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

using System.IO;
using Vision.App.Model;
using Vision.App.Views.Chat;
using Vision.Core;

namespace Vision.App.Tests;

/// <summary>The line under a working chat (Vision for macOS 0.22): "Syncing with origin…" while a turn waits on git, and the
/// retry line wraps while every other headline stays one line.</summary>
public sealed class WorkingLineTests : RunControlHarness
{
    [Fact]
    public void SyncingWithOriginShowsWhileATurnWaitsOnGit() => Run(async host =>
    {
        var project = Project();
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        var git = new TaskCompletionSource<GitSyncReport>();
        host.GitCheckForTesting = (_, _) => git.Task;
        var vm = host.NewSession(project);

        host.Send("hi", vm.Id);
        await WaitUntil("the sync line", () => vm.Activity == AgentHost.SyncingStatus);
        Assert.Empty(Server.Seen); // the model is asked only once git is done

        git.SetResult(new GitSyncReport { Result = new GitSyncReport.Outcome.UpToDate() });
        await WaitUntil("the reply", () => !vm.Running && vm.Entries.OfType<MessageEntryVM>().Any(m => m.IsAssistant));
        Assert.NotEqual(AgentHost.SyncingStatus, vm.Activity);
    }, config => config.GitSyncEnabled = true);

    [Fact]
    public void AnActivityLineAlreadyThereIsLeftAlone() => Run(async host =>
    {
        var project = Project();
        Directory.CreateDirectory(Path.Combine(project, ".git"));
        var vm = host.NewSession(project);
        string? seen = null;
        host.GitCheckForTesting = (_, _) =>
        {
            seen = vm.Activity;
            return Task.FromResult(new GitSyncReport { Result = new GitSyncReport.Outcome.NoRemote() });
        };
        vm.Activity = "Creating worktree…";
        await host.GitSyncBeforeTurnAsync(vm, "hi", CancellationToken.None);
        Assert.Equal("Creating worktree…", seen);
        await Task.Delay(50);
        Assert.Equal("Creating worktree…", vm.Activity);
    }, config => config.GitSyncEnabled = true);

    [Fact]
    public void TheRetryLineWrapsAndTheOthersStayOneLine() => UiThread.Run(() =>
    {
        var vm = new SessionVM("r", "T", null) { Running = true };
        var footer = new ThinkingFooter { Session = vm };
        Assert.False(footer.IsRetry);

        vm.Retry = new RetryState(2, new string('x', 120), DateTimeOffset.Now.AddSeconds(12));
        Assert.True(footer.IsRetry);
        Assert.Contains("attempt 3", footer.Headline);

        vm.Retry = null;
        Assert.False(footer.IsRetry);
        return Task.CompletedTask;
    });
}

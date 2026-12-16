namespace Vision.Core.Tests;

/// <summary>/goal-resume: the last unfinished goal and its progress, read back from a chat's stored timeline.</summary>
public sealed class GoalRecallTests
{
    private static List<LogItemRow> Rows(params (string Kind, string Text)[] rows) =>
        rows.Select((r, i) => new LogItemRow("chat", i, r.Kind, r.Text, null, null, null, r.Kind == "error", DateTimeOffset.Now)).ToList();

    private static LogItemRow TodoRow(string output) =>
        new("chat", 0, "tool", "Task list updated", TodoWriteTool.ToolName, "3 steps", output, false, DateTimeOffset.Now);

    [Fact]
    public void ParsesTheCommandAndItsAliases()
    {
        Assert.Equal(new SlashCommand.GoalResume(), SlashCommand.Parse("/goal-resume"));
        Assert.Equal(new SlashCommand.GoalResume(), SlashCommand.Parse("  /Goal-Resume  "));
        Assert.Equal(new SlashCommand.GoalResume(), SlashCommand.Parse("/resume-goal"));
        Assert.Equal(new SlashCommand.GoalResume(), SlashCommand.Parse("/goal resume"));
        // Anything longer is still a goal of its own.
        Assert.Equal(new SlashCommand.Goal("resume the upload after a failure"), SlashCommand.Parse("/goal resume the upload after a failure"));
        Assert.Contains(SlashCommand.Catalog, c => c.Usage == "/goal-resume");
    }

    [Fact]
    public void FindsAGoalThatWasStoppedWithItsRoundsAndTaskList()
    {
        var rows = Rows(
            ("user", "hello"),
            ("assistant", "Hi."),
            ("user", "🎯 /goal ship the release"),
            ("assistant", "Planning."));
        rows.Add(TodoRow("Task list updated:\n✓ bump the version\n◐ build the installer\n☐ tag the release"));
        rows.AddRange(Rows(
            ("user", "↻ round 2: keep going"),
            ("assistant", "<think>hm</think>Building the installer now."),
            ("notice", "Stopped. The goal was not finished — send `/goal-resume` to carry on from where it stopped.")));

        var progress = GoalRecall.Find(rows);

        Assert.NotNull(progress);
        Assert.Equal("ship the release", progress.Goal);
        Assert.Equal(2, progress.Rounds);
        Assert.Equal(GoalEnd.Stopped, progress.End);
        Assert.Equal(["bump the version", "build the installer", "tag the release"], progress.Steps.Select(s => s.Content));
        Assert.Equal([TodoStatus.Completed, TodoStatus.InProgress, TodoStatus.Pending], progress.Steps.Select(s => s.Status));
        Assert.Equal(1, progress.StepsDone);
        Assert.Equal("Building the installer now.", progress.LastReply);
    }

    [Fact]
    public void AGoalStoppedBeforeItsFirstReplyIsStillResumable()
    {
        // Stopped before the model answered: the app turns the kickoff into a "Not delivered" notice.
        var progress = GoalRecall.Find(Rows(
            ("user", "🎯 /goal do A"),
            ("notice", "✅ Goal complete after 1 round.\nA done."),
            ("notice", GoalRecall.UndeliveredPrefix + "🎯 /goal do B"),
            ("notice", "Stopped. The goal was not finished — send `/goal-resume` to carry on from where it stopped.")));

        Assert.NotNull(progress);
        Assert.Equal("do B", progress.Goal);
        Assert.Equal(1, progress.Rounds);
        Assert.Equal(GoalEnd.Stopped, progress.End);
        Assert.Empty(progress.Steps);
    }

    [Fact]
    public void OrdinaryChatAfterTheGoalStoppedIsNotItsProgress()
    {
        var progress = GoalRecall.Find(Rows(
            ("user", "🎯 /goal migrate the DB"),
            ("assistant", "Wrote the first migration."),
            ("notice", "Dropped the goal “migrate the DB”. What you send next is an ordinary message (`/goal-resume` brings the goal back)."),
            ("user", "what files did you touch?"),
            ("assistant", "Only db/001.sql."),
            ("notice", "Stopped.")));
        Assert.Equal(GoalEnd.Dropped, progress?.End);
        Assert.Equal(1, progress?.Rounds);
        Assert.Equal("Wrote the first migration.", progress?.LastReply);

        // A goal cut off with no notice, then a side question: still interrupted, and its own last words.
        progress = GoalRecall.Find(Rows(
            ("user", "🎯 /goal migrate the DB"),
            ("assistant", "Wrote the first migration."),
            ("user", "↻ round 2: keep going"),
            ("user", "what files did you touch?"),
            ("assistant", "Only db/001.sql."),
            ("user", "↻ round 2: keep going"), // a queue task's round, not the goal's
            ("notice", "Stopped.")));
        Assert.Equal(GoalEnd.Interrupted, progress?.End);
        Assert.Equal(2, progress?.Rounds);
        Assert.Equal("Wrote the first migration.", progress?.LastReply);
    }

    [Fact]
    public void TheAnswerToAPauseCountsAsARound()
    {
        var progress = GoalRecall.Find(Rows(
            ("user", "🎯 /goal merge the branch"),
            ("user", "↻ round 2: keep going"),
            ("user", "↻ round 3: keep going"),
            ("assistant", "Which branch?"),
            ("notice", "⏸ Goal paused — Which branch?"),
            ("user", "release"),
            ("assistant", "Merging release."),
            ("user", "↻ round 2: keep going"),
            ("notice", "Stopped. The goal was not finished — send `/goal-resume` to carry on from where it stopped.")));
        Assert.Equal(5, progress?.Rounds);
        Assert.Equal(GoalEnd.Stopped, progress?.End);
        Assert.Equal("Merging release.", progress?.LastReply);
    }

    [Fact]
    public void ADroppedGoalCanBeBroughtBack()
    {
        var progress = GoalRecall.Find(Rows(
            ("user", "🎯 /goal fix the flaky test"),
            ("assistant", "Looking."),
            ("notice", "Dropped the goal “fix the flaky test”. What you send next is an ordinary message (`/goal-resume` brings the goal back).")));
        Assert.Equal("fix the flaky test", progress?.Goal);
        Assert.Equal(GoalEnd.Dropped, progress?.End);
    }

    [Fact]
    public void AGoalCutOffByARestartReadsAsInterrupted()
    {
        var progress = GoalRecall.Find(Rows(("user", "🎯 /goal migrate the database"), ("assistant", "Step one done.")));
        Assert.Equal(GoalEnd.Interrupted, progress?.End);
        Assert.Equal(1, progress?.Rounds);
        Assert.Empty(progress!.Steps);
    }

    [Fact]
    public void APausedGoalIsResumable()
    {
        var progress = GoalRecall.Find(Rows(
            ("user", "🎯 /goal deploy"),
            ("notice", "⏸ Goal paused — the agent needs you: which region?")));
        Assert.Equal(GoalEnd.Paused, progress?.End);
    }

    [Fact]
    public void NothingToResumeAfterACompletedGoalOrWithoutOne()
    {
        Assert.Null(GoalRecall.Find(Rows(("user", "just chatting"), ("assistant", "Sure."))));
        Assert.Null(GoalRecall.Find([]));
        Assert.Null(GoalRecall.Find(Rows(
            ("user", "🎯 /goal ship it"),
            ("notice", "✅ Goal complete after 1 round."),
            ("user", "thanks"))));
    }

    [Fact]
    public void EarlierRunsOfAResumedGoalCountTowardItsProgress()
    {
        var rows = Rows(
            ("user", "🎯 /goal old goal"),
            ("notice", "✅ Goal complete after 1 round."),
            ("user", "🎯 /goal write the docs"),
            ("user", "↻ round 2: keep going"),
            ("user", "↻ validation: fix and check again (attempt 2)"),
            ("notice", "Stopped. The goal was not finished."),
            ("user", "🎯 /goal (resuming) write the docs"),
            ("user", "↻ round 5: keep going"));
        var progress = GoalRecall.Find(rows);
        Assert.Equal("write the docs", progress?.Goal);
        Assert.Equal(5, progress?.Rounds);
        // The latest run has no closing notice: it was cut off.
        Assert.Equal(GoalEnd.Interrupted, progress?.End);
    }

    [Fact]
    public void ANewGoalStartsItsOwnCount()
    {
        var progress = GoalRecall.Find(Rows(
            ("user", "🎯 /goal first"),
            ("user", "↻ round 2: keep going"),
            ("notice", "Stopped."),
            ("user", "🎯 /goal second"),
            ("notice", "Stopped.")));
        Assert.Equal("second", progress?.Goal);
        Assert.Equal(1, progress?.Rounds);
    }

    [Fact]
    public void ReadsTheTaskListFromTodoWriteResults()
    {
        Assert.Empty(GoalRecall.ParseTaskList("Task list cleared.")!);
        Assert.Null(GoalRecall.ParseTaskList("Error: 'todos' array required."));
        Assert.Null(GoalRecall.ParseTaskList("Todos have been modified successfully."));
        Assert.Null(GoalRecall.ParseTaskList(null));
        var steps = GoalRecall.ParseTaskList("Task list updated:\r\n✓ a\r\n☐ b\r\n\r\n[note from the harness]");
        Assert.Equal(["a", "b"], steps!.Select(s => s.Content));
        // The round-trip with the tool itself.
        var written = new TodoWriteTool().ExecuteAsync(
            """{"todos":[{"content":"one","status":"completed"},{"content":"two","status":"in_progress"}]}""", null!, default).Result;
        Assert.Equal(written.Todos!.Select(t => (t.Content, t.Status)), GoalRecall.ParseTaskList(written.Output)!.Select(t => (t.Content, t.Status)));
    }

    [Fact]
    public void TheResumeMessageCarriesTheProgressAndTheGoal()
    {
        var progress = new GoalProgress("ship the release", 3,
            [new("1", "bump the version", TodoStatus.Completed), new("2", "tag the release", TodoStatus.Pending)],
            "Building the installer now.", GoalEnd.Stopped);
        var message = GoalRecall.ResumeMessage(progress);
        Assert.StartsWith("[Resuming]", message);
        Assert.Contains("was stopped", message);
        Assert.Contains("3 rounds", message);
        Assert.Contains("✓ bump the version", message);
        Assert.Contains("☐ tag the release", message);
        Assert.Contains("1 of 2 done", message);
        Assert.Contains("<last_reply>\nBuilding the installer now.\n</last_reply>", message);
        Assert.Contains("Do not start over", message);
        Assert.EndsWith(GoalProtocol.Kickoff("ship the release"), message);
        // Echoed back, it never reads as a verdict.
        Assert.Equal(new GoalStatus.Working(), GoalProtocol.Status(message));

        Assert.Equal("↩ Resuming the goal “ship the release” where it was stopped — round 4, 1 of 2 steps done.", GoalRecall.Notice(progress));
        Assert.Equal("↩ Resuming the goal “x” where it was interrupted — round 2.",
            GoalRecall.Notice(new GoalProgress("x", 1, [], null, GoalEnd.Interrupted)));
    }

    [Fact]
    public void TheLastReplyIsCapped()
    {
        var progress = GoalRecall.Find(Rows(("user", "🎯 /goal long"), ("assistant", new string('a', 5000) + "END")));
        Assert.Equal(GoalRecall.LastReplyChars, progress?.LastReply?.Length);
        Assert.EndsWith("END", progress!.LastReply);
    }
}

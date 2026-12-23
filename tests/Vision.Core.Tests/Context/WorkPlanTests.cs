using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vision.Core.Tests;

/// <summary>The step list todo_write keeps: a step is ticked with a short call, a call that is only nearly right still does what was
/// meant, and none wipes the plan by accident. Ported from WorkPlanTests.swift (Vision for macOS 0.26).</summary>
public sealed class WorkPlanTests
{
    /// <summary>"✓ Read the code", "◐ Change it", "☐ Test it" as a list.</summary>
    private static List<TodoItem> Plan(params string[] lines) => lines.Select((line, i) =>
        new TodoItem((i + 1).ToString(), line[2..], line.StartsWith('✓') ? TodoStatus.Completed : line.StartsWith('◐') ? TodoStatus.InProgress : TodoStatus.Pending))
        .ToList();

    private static List<string>? Lines(IReadOnlyList<TodoItem>? items) => items?.Select(item => item.Status switch
    {
        TodoStatus.Completed => "✓ ",
        TodoStatus.InProgress => "◐ ",
        _ => "☐ ",
    } + item.Content).ToList();

    private static WorkPlan.Outcome Call(string json, IReadOnlyList<TodoItem> plan, bool isOurs = true, bool isAGuess = false) =>
        WorkPlan.Apply((JsonObject)JsonNode.Parse(json)!, plan, isOurs, isAGuess);

    private static readonly string[] FourSteps = ["✓ Read the code", "◐ Change it", "☐ Test it", "☐ Write it up"];

    // MARK: Writing and ticking

    [Fact]
    public void ANewPlanComesBackNumberedWithTheNextStepAndTheCallThatTicksIt()
    {
        var made = Call("""{"todos":[{"content":"Read the code","status":"in_progress"},{"content":"Change it","status":"pending"},{"content":"Test it","status":"pending"}]}""", []);
        Assert.Equal(["◐ Read the code", "☐ Change it", "☐ Test it"], Lines(made.Items));
        Assert.Equal(["1", "2", "3"], made.Items!.Select(i => i.Id));
        Assert.Equal("Task list updated: 0 of 3 done.\n1. ◐ Read the code\n2. ☐ Change it\n3. ☐ Test it\n" +
                     "Now step 1 of 3: Read the code. As soon as it is done and checked: {\"done\":[1],\"current\":2}.", made.Output);
    }

    [Fact]
    public void AShortCallTicksAStepAndStartsTheNext()
    {
        var made = Call("""{"done":[2],"current":3}""", Plan(FourSteps));
        Assert.Equal(["✓ Read the code", "✓ Change it", "◐ Test it", "☐ Write it up"], Lines(made.Items));
        Assert.StartsWith("Task list updated: 2 of 4 done.", made.Output);
        Assert.EndsWith("Now step 3 of 4: Test it. As soon as it is done and checked: {\"done\":[3],\"current\":4}.", made.Output);
    }

    [Fact]
    public void TheLastTickSaysThatEverythingIsDone()
    {
        var made = Call("""{"done":[2,3,4]}""", Plan(FourSteps));
        Assert.StartsWith("Task list updated: 4 of 4 done.", made.Output);
        Assert.EndsWith("Every step is done.", made.Output);
    }

    /// <summary>Everything a small model may send when it means "step 2 is done".</summary>
    [Theory]
    [InlineData("""{"done":[2]}""")]
    [InlineData("""{"done":2}""")]
    [InlineData("""{"done":"2"}""")]
    [InlineData("""{"done":"step 2"}""")]
    [InlineData("""{"done":["2"]}""")]
    [InlineData("""{"done":"Change it"}""")]
    [InlineData("""{"done":["change it."]}""")]
    [InlineData("""{"completed":[2]}""")]
    [InlineData("""{"done":true}""")]
    [InlineData("""{"done":[{"step":2}]}""")]
    [InlineData("""{"done":[{"content":"Change it"}]}""")]
    [InlineData("""{"done":[2],"current":0,"drop":[]}""")]
    [InlineData("""{"todos":[],"done":[2]}""")]
    [InlineData("""{"todos":null,"done":[2]}""")]
    [InlineData("""{"todos":[{"content":"Change it","status":"completed"}]}""")]
    [InlineData("""{"todos":[{"content":"Change it","status":"Done"}]}""")]
    [InlineData("""{"todos":[{"content":"Change it","done":true}]}""")]
    [InlineData("""{"todos":[{"content":"2. Change it","status":"completed"}]}""")]
    [InlineData("""{"todos":[{"id":"2","status":"completed"}]}""")]
    [InlineData("""{"todos":[{"content":"Step 2","status":"completed"}]}""")]
    [InlineData("""{"todos":["[x] Change it"]}""")]
    [InlineData("""{"todos":"2. ✓ Change it"}""")]
    [InlineData("""{"todos":"[{\"content\":\"Change it\",\"status\":\"completed\"}]"}""")]
    // As the question at the end names it, and in nearly its words.
    [InlineData("""{"todos":[{"content":"Step 2: Change it","status":"completed"}]}""")]
    [InlineData("""{"todos":[{"content":"Step 2 of 4 - Change it","status":"completed"}]}""")]
    [InlineData("""{"todos":["Step 2: ✓ Change it"]}""")]
    [InlineData("""{"done":"Step 2: Change it"}""")]
    [InlineData("""{"todos":[{"content":"Changed it","status":"completed"}]}""")]
    [InlineData("""{"done":"Changed it"}""")]
    [InlineData("""{"todos":[{"id":2,"content":"Change the code","status":"completed"}]}""")]
    public void ATickIsUnderstoodInManyWords(string way)
    {
        var made = Call(way, Plan(FourSteps));
        Assert.Equal(["✓ Read the code", "✓ Change it", "☐ Test it", "☐ Write it up"], Lines(made.Items));
        Assert.Contains("Next is step 3 of 4: Test it. When you start it: {\"current\":3}.", made.Output);
    }

    [Theory]
    [InlineData("""{"done":[2,3]}""")]
    [InlineData("""{"done":"2, 3"}""")]
    [InlineData("""{"done":"2 and 3"}""")]
    [InlineData("""{"done":"steps 2-3"}""")]
    [InlineData("""{"done":["2-3"]}""")]
    public void SeveralStepsAreTickedTogether(string way)
    {
        Assert.Equal(["✓ Read the code", "✓ Change it", "✓ Test it", "☐ Write it up"], Lines(Call(way, Plan(FourSteps)).Items));
        Assert.Empty(WorkPlan.Open(Call("""{"done":"all"}""", Plan(FourSteps)).Items!));
    }

    [Fact]
    public void AStepLeftStartedIsPointedOut()
    {
        var made = Call("""{"current":3}""", Plan(FourSteps));
        Assert.Equal(["✓ Read the code", "◐ Change it", "◐ Test it", "☐ Write it up"], Lines(made.Items));
        Assert.Contains("Now step 3 of 4: Test it.", made.Output);
        Assert.Contains("Step 2 is still marked as started. If it is done: {\"done\":[2]}.", made.Output);
        Assert.Equal("Step 3 of 4: Test it", WorkPlan.CurrentLine(made.Items!));
    }

    // MARK: Changing the plan

    [Fact]
    public void AListWithSomeOfTheStepsUpdatesThoseAndKeepsTheRest()
    {
        var made = Call("""{"todos":[{"content":"Change it","status":"completed"},{"content":"Test it","status":"in_progress"}]}""", Plan(FourSteps));
        Assert.Equal(["✓ Read the code", "✓ Change it", "◐ Test it", "☐ Write it up"], Lines(made.Items));
        Assert.Contains("Not in the list you sent, so still open: 4.", made.Output);
        Assert.Contains("{\"drop\":[4]}", made.Output);
    }

    [Fact]
    public void AStepFoundOnTheWayGoesInBehindTheOneItWasSentAfter()
    {
        var made = Call("""{"todos":[{"content":"Change it"},{"content":"Move the old data","status":"pending"}]}""", Plan(FourSteps));
        Assert.Equal(["✓ Read the code", "◐ Change it", "☐ Move the old data", "☐ Test it", "☐ Write it up"], Lines(made.Items));
        // By itself it goes to the end, and wipes nothing.
        const string alone = """{"todos":[{"content":"Move the old data","status":"pending"}]}""";
        Assert.Equal([.. FourSteps, "☐ Move the old data"], Lines(Call(alone, Plan(FourSteps)).Items));
        // Over a list from some earlier request it is a new one.
        Assert.Equal(["☐ Move the old data"], Lines(Call(alone, Plan(FourSteps), isOurs: false).Items));
    }

    /// <summary>A model that says the steps shorter than it wrote them means the same ones, and the user goes on reading the words that
    /// are on the screen.</summary>
    [Fact]
    public void StepsSaidShorterAreTheSameSteps()
    {
        string[] settings = ["✓ Read the code", "◐ Add the option to the settings", "☐ Test the settings page", "☐ Write it up"];
        string[] after = ["✓ Read the code", "✓ Add the option to the settings", "◐ Test the settings page", "☐ Write it up"];
        Assert.Equal(after, Lines(Call("""{"todos":[{"content":"Add option","status":"completed"},{"content":"Test settings page","status":"in_progress"}]}""", Plan(settings)).Items));
        Assert.Equal(after, Lines(Call("""{"todos":[{"content":"Read code","status":"completed"},{"content":"Add option","status":"completed"},{"content":"Test settings page","status":"in_progress"},{"content":"Write up","status":"pending"}]}""", Plan(settings)).Items));
        // The number alone doesn't make it the same step: a new list counts from one as well.
        const string other = """{"todos":[{"id":1,"content":"Change the footer","status":"in_progress"},{"id":2,"content":"Test the footer","status":"pending"}]}""";
        Assert.Equal(["◐ Change the footer", "☐ Test the footer"],
                     Lines(Call(other, Plan("✓ Change the header", "◐ Test the header", "☐ Ship it", "☐ Write it up")).Items));
    }

    /// <summary>Two jobs often have a step in common ("Test it"). The old list isn't mended with the new one.</summary>
    [Fact]
    public void ANewListOverSomeOlderRequestsPlanIsAPlanOfItsOwn()
    {
        var old = Plan("✓ Read the code", "◐ Change the header", "☐ Test it", "☐ Write it up");
        Assert.Equal(["◐ Change the footer", "☐ Test it"],
                     Lines(Call("""{"todos":[{"content":"Change the footer","status":"in_progress"},{"content":"Test it","status":"pending"}]}""", old, isOurs: false).Items));
        // One step by itself can still be a tick on it.
        Assert.Equal(["✓ Read the code", "◐ Change the header", "✓ Test it", "☐ Write it up"],
                     Lines(Call("""{"todos":[{"content":"Test it","status":"completed"}]}""", old, isOurs: false).Items));
    }

    /// <summary>Nobody has said whether the plan is what this is about: the list says so by the steps that are in it.</summary>
    [Fact]
    public void AListSaysWhetherAPlanThatMayBeMeantIs()
    {
        var waiting = Plan("☐ Build the page", "☐ Test it", "☐ Ship it");
        Assert.Equal(["✓ Build the page", "◐ Test it", "☐ Ship it"],
                     Lines(Call("""{"todos":[{"content":"Build the page","status":"completed"},{"content":"Test it","status":"in_progress"}]}""", waiting, isAGuess: true).Items));
        Assert.Equal(["◐ Find the bug", "☐ Test it"],
                     Lines(Call("""{"todos":[{"content":"Find the bug","status":"in_progress"},{"content":"Test it","status":"pending"}]}""", waiting, isAGuess: true).Items));
    }

    [Fact]
    public void ANewListReplacesTheOldOne()
    {
        Assert.Equal(["◐ Draw the icon", "☐ Export it"],
                     Lines(Call("""{"todos":[{"content":"Draw the icon","status":"in_progress"},{"content":"Export it","status":"pending"}]}""", Plan(FourSteps)).Items));
        // Every step in it: the plan as it is from now on, in the order it was sent (a step without a status keeps its own).
        Assert.Equal(["✓ Read the code", "☐ Test it", "◐ Change it", "☐ Write it up"],
                     Lines(Call("""{"todos":[{"content":"Read the code"},{"content":"Test it"},{"content":"Change it"},{"content":"Write it up"}]}""", Plan(FourSteps)).Items));
        // A finished plan isn't added to.
        Assert.Equal(["◐ Test it", "☐ Ship it"],
                     Lines(Call("""{"todos":[{"content":"Test it","status":"in_progress"},{"content":"Ship it","status":"pending"}]}""", Plan("✓ Change it", "✓ Test it", "✓ Write it up")).Items));
    }

    [Theory]
    [InlineData("""{"done":[2],"drop":[3]}""")]
    [InlineData("""{"done":[2],"drop":"Test it"}""")]
    [InlineData("""{"done":[2],"todos":[{"content":"Test it","status":"cancelled"}]}""")]
    public void AStepThatIsNotNeededIsTakenOut(string way)
    {
        var made = Call(way, Plan(FourSteps));
        Assert.Equal(["✓ Read the code", "✓ Change it", "☐ Write it up"], Lines(made.Items));
        Assert.Equal(["1", "2", "3"], made.Items!.Select(i => i.Id));
    }

    [Fact]
    public void OnlyAnEmptyListClearsThePlan()
    {
        var made = Call("""{"todos":[]}""", Plan(FourSteps));
        Assert.Empty(made.Items!);
        Assert.Equal("Task list cleared.", made.Output);
        foreach (var unreadable in new[] { """{"todos":[{"foo":1}]}""", """{"todos":""}""", """{"todos":7}""", "{}" })
        {
            var refused = Call(unreadable, Plan(FourSteps));
            Assert.Null(refused.Items);
            Assert.StartsWith("Error: say what changed", refused.Output);
        }
    }

    [Fact]
    public void StepsThatAreCalledByNumbersAreStillAPlan() =>
        Assert.Equal(["◐ Step 1", "☐ Step 2"], Lines(Call("""{"todos":[{"content":"Step 1","status":"in_progress"},{"content":"Step 2","status":"pending"}]}""", []).Items));

    // MARK: What can't be done

    [Fact]
    public void AStepThePlanDoesNotHaveIsNamed()
    {
        var refused = Call("""{"done":[9]}""", Plan(FourSteps));
        Assert.Null(refused.Items);
        Assert.StartsWith("Error: the plan has no step 9. It is:\n1. ✓ Read the code", refused.Output);
        var partly = Call("""{"done":[2,9]}""", Plan(FourSteps));
        Assert.Equal("✓ Change it", Lines(partly.Items)![1]);
        Assert.Contains("(No step 9 in the plan.)", partly.Output);
    }

    [Fact]
    public void ATickWithoutAPlanAsksForOne()
    {
        var refused = Call("""{"done":[1]}""", []);
        Assert.Null(refused.Items);
        Assert.StartsWith("Error: there is no plan yet.", refused.Output);
    }

    [Fact]
    public void TheToolsParametersAreJsonAndNothingInThemIsRequired()
    {
        var fields = (JsonObject)JsonNode.Parse(new TodoWriteTool().Spec.Parameters)!;
        Assert.False(fields.ContainsKey("required"), "a tick needs no list");
        Assert.Equal(["current", "done", "drop", "todos"], ((JsonObject)fields["properties"]!).Select(p => p.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheToolWorksOnThePlanItIsGiven()
    {
        var context = new ToolContext
        {
            Workspace = Path.GetTempPath(), Policy = new PermissionPolicy(PermissionPreset.WorkspaceWrite, Path.GetTempPath()),
            Client = null!, Registry = new ToolRegistry([]), Todos = Plan(FourSteps), TodosAreCurrent = true,
        };
        var result = await new TodoWriteTool().ExecuteAsync("""{"done":[2],"current":3}""", context, default);
        Assert.Equal(["✓ Read the code", "✓ Change it", "◐ Test it", "☐ Write it up"], Lines(result.Todos));
        // Some models send the list by itself.
        var bare = await new TodoWriteTool().ExecuteAsync("""[{"content":"One"},{"content":"Two"}]""", context with { Todos = [] }, default);
        Assert.Equal(["☐ One", "☐ Two"], Lines(bare.Todos));
    }

    // MARK: Saying where it stands

    [Fact]
    public void TheHeadlineTellsTheTruth()
    {
        var half = Plan(FourSteps);
        Assert.Equal("1 of 4 steps done", WorkPlan.Headline(half, live: true));
        Assert.Equal("Ended with 3 of 4 steps open", WorkPlan.Headline(half, live: false));
        Assert.Equal("All 2 steps done", WorkPlan.Headline(Plan("✓ A", "✓ B"), live: false));
        Assert.Equal("All 2 steps done", WorkPlan.Headline(Plan("✓ A", "✓ B"), live: true));
        Assert.Equal("The step is done", WorkPlan.Headline(Plan("✓ A"), live: false));
        Assert.Equal("2 steps, none ticked off", WorkPlan.Headline(Plan("☐ A", "☐ B"), live: false));
        Assert.Equal("Step 2 of 4: Change it", WorkPlan.CurrentLine(half));
        Assert.Null(WorkPlan.CurrentLine(Plan("✓ A")));
        Assert.True(WorkPlan.IsDone(Plan("✓ A")));
        Assert.False(WorkPlan.IsDone([]));
    }

    [Fact]
    public void AListIsKeptAndReadBack()
    {
        var kept = WorkPlan.Stored(Plan(FourSteps));
        Assert.Equal(FourSteps, Lines(WorkPlan.Read(kept)));
        // The same JSON as Vision for macOS keeps.
        Assert.Contains("\"content\":\"Change it\",\"status\":\"in_progress\"", kept);
        Assert.Null(WorkPlan.Read(null));
        Assert.Null(WorkPlan.Read("Read the code"));
    }

    // MARK: The line in the transcript

    [Fact]
    public void TicksNameTheStepsThatWereJustDone()
    {
        var before = Plan("◐ A", "☐ B", "☐ C", "☐ D");
        string? Line(params string[] after) => PlanTicks.Between(before, Plan(after))?.Line;
        Assert.Equal("Step 1 of 4: A", Line("✓ A", "◐ B", "☐ C", "☐ D"));
        Assert.Equal("Steps 1 and 2 of 4: A · B", Line("✓ A", "✓ B", "☐ C", "☐ D"));
        Assert.Equal("Steps 1–3 of 4: A · B · C", Line("✓ A", "✓ B", "✓ C", "☐ D"));
        Assert.Equal("Steps 1, 2 and 4 of 4: A · B · D", Line("✓ A", "✓ B", "☐ C", "✓ D"));
        Assert.Null(Line("◐ A", "◐ B", "☐ C", "☐ D"));
    }

    [Fact]
    public void AStepIsTickedOnlyOnce()
    {
        var before = Plan("✓ Read the code", "◐ Change it");
        Assert.Null(PlanTicks.Between(before, before));
        Assert.Null(PlanTicks.Between(before, Plan("✓ Read all of the code", "◐ Change it")));
        Assert.Null(PlanTicks.Between([], before));
        Assert.Null(PlanTicks.Between(before, Plan("✓ Draw", "☐ Export")));
        Assert.Equal("Step 3 of 3: Change it", PlanTicks.Between(before, Plan("✓ Read the code", "☐ Move the data", "✓ Change it"))?.Line);
    }

    [Fact]
    public void TicksAreKeptAndReadBack()
    {
        var ticks = new PlanTicks([new PlanTicks.Step(2, "Change it")], 4);
        var read = PlanTicks.FromStored(ticks.Stored);
        Assert.NotNull(read);
        Assert.Equal(ticks.Line, read.Line);
        Assert.Equal(4, read.Total);
        Assert.Equal("{\"steps\":[{\"number\":2,\"content\":\"Change it\"}],\"total\":4}", ticks.Stored);
        Assert.Null(PlanTicks.FromStored(null));
        Assert.Null(PlanTicks.FromStored("✓ Step 2 of 4"));
    }
}

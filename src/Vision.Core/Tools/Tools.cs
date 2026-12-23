namespace Vision.Core;

// MARK: - Tool context / results

/// <summary>Asks the user whether a flagged tool call may proceed: (id, tool name, detail) → approved.</summary>
public delegate Task<bool> PermissionGate(string id, string name, string detail);

/// <summary>What a tool may touch while executing. Tools report side effects through
/// <see cref="ToolResult"/> rather than callbacks.</summary>
public sealed record ToolContext
{
    /// <summary>The project folder (absolute path).</summary>
    public required string Workspace { get; init; }
    public required PermissionPolicy Policy { get; init; }
    /// <summary>The live model client, so the agent tool can spawn a subagent.</summary>
    public required ILlmClient Client { get; init; }
    /// <summary>The registry, so a subagent gets the same capabilities.</summary>
    public required ToolRegistry Registry { get; init; }
    /// <summary>0 = top-level session. Bounded to keep recursion sane.</summary>
    public int Depth { get; init; }
    /// <summary>Model id subagents should use (same as the parent session).</summary>
    public string Model { get; init; } = "";
    /// <summary>The parent's resolved context window, so a subagent budgets auto-compaction against
    /// the real window instead of running uncompacted until it hits a hard wall.</summary>
    public int? ContextWindow { get; init; }
    /// <summary>The parent's thinking level, so subagents think as hard as it does.</summary>
    public ThinkingLevel? Thinking { get; init; }
    /// <summary>The shell run_shell_command (and plugin tools) execute commands with.</summary>
    public AgentShell Shell { get; init; } = AgentShell.Default;
    /// <summary>Asks the user for permission; subagents inherit the parent's hook.</summary>
    public PermissionGate RequestPermission { get; init; } = static (_, _, _) => Task.FromResult(true);
    /// <summary>Background subagents this chat has launched (agent with run_in_background, agent_status,
    /// agent_stop). Null for subagents.</summary>
    public BackgroundAgents? BackgroundAgents { get; init; }
    /// <summary>The credential vault and this chat's "ask first" approvals, so a subagent can use
    /// {{vault:NAME}} exactly like its parent.</summary>
    public CredentialVault? Vault { get; init; }
    public VaultGrants VaultGrants { get; init; } = new();
    /// <summary>The model servers subagents run on (workers first, the primary as overflow). Null = a
    /// subagent uses this run's own client.</summary>
    public AgentFleet? Fleet { get; init; }
    /// <summary>This chat's own server, which stands in for the fleet's primary (see <see cref="AgentFleet.AcquireAsync(FleetRequest, CancellationToken)"/>).
    /// Null = the configured primary.</summary>
    public FleetServer? FleetHome { get; init; }
    /// <summary>This chat's subagent servers — the routes its model may hand side tasks to, and itself as "primary" (see
    /// <see cref="SubagentPool"/>). Null = every server the fleet has.</summary>
    public SubagentPool? FleetPool { get; init; }
    /// <summary>The chat is Sensitive: a subagent server that only sees it masked gets no pictures.</summary>
    public bool SensitiveChat { get; init; }
    /// <summary>The run is unattended (a chat's task list, a /goal carrying on by itself): its subagents never go to a server
    /// whose plan allows only interactive use.</summary>
    public bool Unattended { get; init; }
    /// <summary>Every subagent this chat has started, for the UI. Null = not tracked.</summary>
    public AgentRoster? Roster { get; init; }
    /// <summary>The kinds of subagent available (null = the built-in ones).</summary>
    public AgentCatalog? AgentTypes { get; init; }
    /// <summary>How the parent retries a model that doesn't answer; subagents follow it (null = the standard policy).</summary>
    public RetryPolicy? Retry { get; init; }
    /// <summary>The parent's model settings, which a subagent on the same server shares (a subagent on another server
    /// uses that server's — see <see cref="FleetTarget"/>).</summary>
    public bool VisionEnabled { get; init; } = true;
    /// <summary>The folder is a scratch area the app keeps (a chat without a project, or Agent mode's own folder), not a
    /// project the user opened — so nothing should record it as one (a scheduled task's folder, say).</summary>
    public bool WorkspaceIsScratch { get; init; }
    public double? Temperature { get; init; }
    public int? MaxOutputTokens { get; init; }
    /// <summary>The running turn's checkpoint: a tool that changes files keeps each one as it was before its first change in
    /// the turn, so the turn can be rewound (null = not recorded). Subagents write through their parent turn's.</summary>
    public TurnRecorder? Checkpoint { get; init; }
    /// <summary>The chat is marked Sensitive (see <see cref="SensitivityPolicy"/>): an MCP server on someone else's machine asks
    /// before each of its tools' first use, whatever its setting.</summary>
    public bool Sensitive { get; init; }
    /// <summary>A Sensitive chat with the shield off: every subagent task it starts counts as sensitive (it runs only on a
    /// private server).</summary>
    public bool PrivateSubagentsOnly { get; init; }
    /// <summary>The chat whose background processes these tools may see and start (its subagents share it). Another
    /// chat's processes read as unknown. Null = the chat of the run's async flow (<see cref="ChatProcesses.Current"/>).</summary>
    public string? ProcessOwner { get; init; }
    /// <summary>Where a tool that works for a long time (a subagent) notes the files it changes as it goes, for the engine to read
    /// when it stops waiting for the call (Stop, the time limit). Set for each call; null = nobody asks.</summary>
    public FilesSoFar? FilesSoFar { get; init; }
    /// <summary>Which files other agents are changing right now, in this chat and in the others: a tool that is about to change
    /// one asks first (see <see cref="ClaimGate"/>). Null = nobody keeps track.</summary>
    public WorkspaceClaims? Claims { get; init; }
    /// <summary>Who this run is to the claims: one subagent's task, or the chat's own agent.</summary>
    public Claimant? Claimant { get; init; }
    /// <summary>The files this run has read or written (a whole file written over one it never opened, that a subagent worked
    /// on, is refused). Null = not tracked.</summary>
    public SeenFiles? Seen { get; init; }
    /// <summary>The run's plan as it is now, for todo_write to change. (What comes of it goes back in <see cref="ToolResult.Todos"/>.)</summary>
    public IReadOnlyList<TodoItem> Todos { get; init; } = [];
    /// <summary>The run works on that plan, rather than finding one left over from an earlier request.</summary>
    public bool TodosAreCurrent { get; init; }
    /// <summary>…or so it seems: nobody has said so yet (see <see cref="PlanKeeper"/>).</summary>
    public bool TodosAreAGuess { get; init; }
    /// <summary>Where a clip is kept, for the chat to play (see <see cref="WorkFiles"/>). Null = this run's clips reach nobody (a
    /// subagent's).</summary>
    public ClipStore? Clips { get; init; }
}

public enum FileChangeKind { Created, Modified, Deleted }

/// <summary>A side effect the UI can observe (editor auto-reload, "files changed" chips).</summary>
public sealed record FileChange(string Path, FileChangeKind Kind);

public enum TodoStatus { Pending, InProgress, Completed }

/// <summary>One structured todo, as the todo_write tool manages them.</summary>
public sealed record TodoItem(string Id, string Content, TodoStatus Status = TodoStatus.Pending);

/// <summary>The outcome of executing one tool call.</summary>
public sealed record ToolResult(string Output)
{
    public IReadOnlyList<FileChange> Files { get; init; } = [];
    /// <summary>The files a command names that were looked at before and after it (full paths): one that isn't among
    /// <see cref="Files"/> too is one it left alone, whatever its command line says.</summary>
    public IReadOnlyList<string> Looked { get; init; } = [];
    /// <summary>The lines added and removed, from a tool that knows them better than its arguments do (a whole file written over
    /// another). Null = the arguments say.</summary>
    public (int Added, int Removed)? Lines { get; init; }
    /// <summary>null = this call did not manage todos.</summary>
    public IReadOnlyList<TodoItem>? Todos { get; init; }
    /// <summary>Images the tool produced. Chat-completion tool messages are text-only, so the engine
    /// hands these to the model on a follow-up user message.</summary>
    public IReadOnlyList<MessageAttachment> Images { get; init; } = [];
    /// <summary>The same pictures at the size they were captured, when <see cref="Images"/> holds smaller copies made for the
    /// model (one for one). Only the user is shown these (a picture of finished work stays sharp when enlarged).</summary>
    public IReadOnlyList<MessageAttachment> Originals { get; init; } = [];
    /// <summary>A verdict for the /goal loop (<c>goal_complete</c> / <c>goal_blocked</c>): the engine
    /// ends the run after this tool turn and hands the verdict to the harness, which stops looping.</summary>
    public GoalStatus? Goal { get; init; }
    /// <summary>The plan a planning run is proposing (exit_plan_mode); the UI shows it in the plan panel.</summary>
    public string? Plan { get; init; }
    /// <summary>The files the call did not change because another agent has them (the output says so): whoever started the
    /// agent that asked is told which, and can finish them.</summary>
    public IReadOnlyList<RefusedFile> Refused { get; init; } = [];
    /// <summary>Clips the tool made (record_video). Only the user is shown them: a model gets pictures from one, in
    /// <see cref="Images"/>, which the user is then not shown as well.</summary>
    public IReadOnlyList<RecordedClip> Clips { get; init; } = [];

    public static implicit operator ToolResult(string output) => new(output);
}

// MARK: - Executor contract

/// <summary>A concrete tool implementation. Names match the Qwen Code tool names.</summary>
public interface IToolExecutor
{
    string Name { get; }
    /// <summary>The OpenAI-shape tool spec sent to the model.</summary>
    ToolSpec Spec { get; }
    /// <summary>Run the call. <paramref name="arguments"/> is the model's raw JSON. Tools report
    /// failures as output starting with "Error:" rather than throwing.</summary>
    Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken);
}

// MARK: - Registry

public sealed class ToolRegistry
{
    private readonly IReadOnlyList<IToolExecutor> _tools;

    public ToolRegistry(IEnumerable<IToolExecutor> tools) => _tools = tools.ToList();

    public IReadOnlyList<IToolExecutor> Tools => _tools;
    public IReadOnlyList<ToolSpec> Specs => _tools.Select(t => t.Spec).ToList();
    public IReadOnlyList<string> Names => _tools.Select(t => t.Name).ToList();

    public IToolExecutor? Tool(string name) => _tools.FirstOrDefault(t => t.Name == name);

    /// <summary>A copy of this registry with extra tools appended (plugin contributions).</summary>
    public ToolRegistry Adding(IEnumerable<IToolExecutor> extra) => new(_tools.Concat(extra));

    /// <summary>A copy without the named tools (subagents lose agent).</summary>
    public ToolRegistry Removing(params string[] names) => new(_tools.Where(t => !names.Contains(t.Name)));

    /// <summary>A copy with only the named tools (an agent type's allowlist).</summary>
    public ToolRegistry Only(IEnumerable<string> names)
    {
        var keep = new HashSet<string>(names, StringComparer.Ordinal);
        return new ToolRegistry(_tools.Where(t => keep.Contains(t.Name)));
    }

    /// <summary>Tools for background subagents (the agent tool starts them with run_in_background).
    /// Added by the app next to a <see cref="Core.BackgroundAgents"/> pool.</summary>
    public static IReadOnlyList<IToolExecutor> BackgroundAgentTools() => [new AgentStatusTool(), new AgentStopTool()];

    /// <summary>The tools for the integrations whose key is saved (none without keys): elevenlabs_speech, meshy_generate_3d.</summary>
    public static IReadOnlyList<IToolExecutor> IntegrationTools(IntegrationKeys keys, Func<SpeechDefaults>? speechDefaults = null,
                                                                IReadOnlySet<Integration>? only = null) =>
        IntegrationRules.Tools(keys, speechDefaults, only);

    /// <summary>The browser_* tools for one chat, sent to <paramref name="backend"/> (see <see cref="BrowserTool"/>).</summary>
    public static IReadOnlyList<IToolExecutor> BrowserTools(IBrowserBackend backend, BrowserChat chat) => BrowserTool.All(backend, chat);

    /// <summary>The built-in tool set. The agent tool is only offered at the top level: subagents
    /// don't spawn subagents (keeps the permission surface and cost predictable). <paramref name="pool"/>
    /// is the chat's subagent servers, which the agent tool lists.</summary>
    public static ToolRegistry Standard(int depth = 0, AgentShell? shell = null, AgentCatalog? agents = null,
                                        SubagentPool? pool = null)
    {
        var tools = new List<IToolExecutor>
        {
            new ReadFileTool(), new WriteFileTool(), new EditTool(), new ListDirectoryTool(),
            new ReadManyFilesTool(), new GlobTool(), new GrepTool(),
            new RunShellCommandTool(shell), new WebFetchTool(), new TodoWriteTool(), new ExitPlanModeTool(),
        };
        if (depth == 0)
        {
            tools.Add(new AgentTool(agents, pool));
            tools.Add(new DelegateTool(agents));
        }
        return new ToolRegistry(tools);
    }
}

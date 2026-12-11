using System.Text;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - model_server: a Spark Swapper box from inside a chat
//
// With a Spark Swapper connected, the model can look at what each box serves and change it: switch models, install one it
// doesn't have yet, and read the box's recent activity — the same things Settings › Model servers and /swap do. Anything
// that changes a box asks the person first (unless the chat has full access), never runs in plan mode, and is the main
// agent's alone (a subagent doesn't get it). The same tool, the same actions and the same words as Vision for macOS
// (ModelServerTool.swift).

public sealed class ModelServerTool : IToolExecutor
{
    public const string ToolName = "model_server";
    private readonly SparkController _spark;

    public ModelServerTool(SparkController spark) => _spark = spark;

    public string Name => ToolName;

    public ToolSpec Spec { get; } = new(ToolName,
        "With a Spark Swapper box connected: what each box serves, its models with context and speed, and what is running. " +
        "action=list shows them; action=switch answers which model a box should serve (it asks the person first); " +
        "action=install downloads a model the box doesn't have yet; action=activity reads the box's recent activity. Anything " +
        "that changes a box asks first, and never runs in plan mode.",
        """
        {"type":"object","properties":{
            "action":{"type":"string","enum":["list","switch","install","activity"],"description":"list (default), switch, install or activity"},
            "box":{"type":"string","description":"A box's name or id (default: the box behind this chat's model, else the only box)"},
            "model":{"type":"string","description":"For switch: the model key or title to serve"},
            "key":{"type":"string","description":"For install: the catalog key of the model to download"}
        },"required":[]}
        """);

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var args = JsonArgs.Object(arguments);
        var action = (JsonArgs.String(args, "action") ?? "list").Trim().ToLowerInvariant();
        if (!_spark.IsConfigured)
            return "No Spark Swapper box is connected. Settings › Model servers adds one, with a connection code or an address and login.";
        var box = Resolve(JsonArgs.String(args, "box"));
        if (box is null)
            return $"No box matches “{JsonArgs.String(args, "box")}”. Boxes: " + string.Join(", ", _spark.Boxes.Select(b => b.Name));
        return action switch
        {
            "list" => await ListAsync(box, cancellationToken).ConfigureAwait(false),
            "switch" => await SwitchAsync(box, JsonArgs.String(args, "model"), context, cancellationToken).ConfigureAwait(false),
            "install" => await InstallAsync(box, JsonArgs.String(args, "key"), context, cancellationToken).ConfigureAwait(false),
            "activity" => Activity(box),
            _ => "Error: action must be list, switch, install or activity.",
        };
    }

    /// <summary>The box named, else the one behind this chat's model, else the only one there is.</summary>
    private SwapperBox? Resolve(string? name)
    {
        if (name is { Length: > 0 } wanted)
        {
            var lower = wanted.Trim().ToLowerInvariant();
            return _spark.Boxes.FirstOrDefault(b => b.Id.Equals(lower, StringComparison.OrdinalIgnoreCase))
                   ?? _spark.Boxes.FirstOrDefault(b => b.Name.Contains(lower, StringComparison.OrdinalIgnoreCase))
                   ?? _spark.Boxes.FirstOrDefault(b => b.Connection.Hostname is { } host && host.Contains(lower, StringComparison.OrdinalIgnoreCase));
        }
        return _spark.PrimaryBox ?? (_spark.Boxes.Count == 1 ? _spark.Boxes[0] : null);
    }

    private async Task<ToolResult> ListAsync(SwapperBox box, CancellationToken cancellationToken)
    {
        await _spark.RefreshAsync(box).ConfigureAwait(false);
        if (box.Status is not { } status) return $"{box.Name} isn't answering: {box.LastError ?? "no status"}. Try Again in Settings › Model servers.";

        var output = new StringBuilder($"{box.Name} ({box.Connection.Url}) — {box.PlatformLabel}, Swapper {status.Version ?? "?"}.\n");
        output.Append(status.ActiveModel is { } active
            ? $"Serving now: {active.Title} (`{active.ServedId}`), {active.EffectiveContext:N0}-token context.\n"
            : "Serving nothing right now.\n");
        if (status.Job is { IsRunning: true } job) output.Append($"A switch to {job.Target} is running.\n");
        foreach (var (key, model) in status.AllModels.OrderBy(kv => kv.Value.Title, StringComparer.OrdinalIgnoreCase))
        {
            var line = new StringBuilder($"- {model.Title} (`{key}`)");
            if (model.IsInstalled)
            {
                line.Append($", {model.EffectiveContext:N0} context");
                if (model.Speed() is { Length: > 0 } speed) line.Append(", ").Append(speed);
                if (key == status.Active) line.Append(" — serving now");
            }
            else
            {
                line.Append(" — not installed");
                if (model.InstallSummary is { } size) line.Append(", ").Append(size);
            }
            output.Append(line).Append('\n');
        }
        output.Append("Switch with model_server action=switch model=<key> (it asks the person first); install one with action=install.");
        return output.ToString();
    }

    private async Task<ToolResult> SwitchAsync(SwapperBox box, string? model, ToolContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(model)) return "Error: model is required for switch (the key or title list shows).";
        if (context.Policy.Preset == PermissionPreset.Plan) return "Not switching: this chat is in Plan only mode, which changes nothing.";
        await _spark.RefreshAsync(box).ConfigureAwait(false);
        if (box.Status is not { } status) return $"{box.Name} isn't answering: {box.LastError ?? "no status"}.";
        var key = Matching(status, model.Trim());
        if (key is null)
            return $"{box.Name} has no model called “{model}”. Its models: " +
                   string.Join(", ", status.AllModels.Select(kv => $"{kv.Value.Title} ({kv.Key})"));
        var target = status.AllModels[key];
        if (!target.IsInstalled) return SparkController.NotInstalledText(box) + " Use model_server action=install key=" + key + ".";
        if (key == status.Active) return $"{box.Name} already serves {target.Title}. Every chat at its address uses it.";
        // Changing a box asks the person first, unless the chat has full access (the engine's gate for this tool).
        var approved = context.Policy.Preset == PermissionPreset.FullAccess
                       || await context.RequestPermission("model-server", ToolName,
                               $"Switch {box.Name} to {target.Title}").ConfigureAwait(false);
        if (!approved) return "Permission denied: the person didn't switch the box. Do not retry; say what you wanted to switch it to and why.";
        var error = await _spark.SwapAsync(box, key).ConfigureAwait(false);
        return error ?? $"Switching {box.Name} to {target.Title} — every chat at its address follows what it serves when it's ready.";
    }

    private async Task<ToolResult> InstallAsync(SwapperBox box, string? key, ToolContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(key)) return "Error: key is required for install (the catalog key list shows).";
        if (context.Policy.Preset == PermissionPreset.Plan) return "Not installing: this chat is in Plan only mode, which changes nothing.";
        await _spark.RefreshAsync(box).ConfigureAwait(false);
        if (box.Status is not { } status) return $"{box.Name} isn't answering: {box.LastError ?? "no status"}.";
        if (Matching(status, key.Trim()) is not { } match) return $"{box.Name} has no model called “{key}”.";
        if (status.AllModels[match].IsInstalled) return $"{box.Name} already has {status.AllModels[match].Title}. Switch to it with action=switch model={match}.";
        var approved = context.Policy.Preset == PermissionPreset.FullAccess
                       || await context.RequestPermission("model-server", ToolName,
                               $"Download {status.AllModels[match].Title} onto {box.Name}").ConfigureAwait(false);
        if (!approved) return "Permission denied: the person didn't start the download.";
        var error = await _spark.InstallAsync(box, match).ConfigureAwait(false);
        if (error is not null) return "Error: " + error;
        await _spark.RefreshAsync(box).ConfigureAwait(false);
        return box.JustInstalled is { } installed
            ? $"{installed} is installed on {box.Name}. Switch to it with action=switch model={match}."
            : $"Install started on {box.Name} (key {match}); it shows in Settings › Model servers as it goes.";
    }

    private static string? Matching(SwapperStatus status, string wanted) =>
        status.AllModels.Keys.FirstOrDefault(k => k.Equals(wanted, StringComparison.OrdinalIgnoreCase))
        ?? status.AllModels.FirstOrDefault(kv => kv.Value.Title.Equals(wanted, StringComparison.OrdinalIgnoreCase)).Key
        ?? status.AllModels.FirstOrDefault(kv => kv.Value.Title.Contains(wanted, StringComparison.OrdinalIgnoreCase)).Key;

    private static ToolResult Activity(SwapperBox box) =>
        box.Status is { } status && status.Job is { } job
            ? $"Last job on {box.Name}: {job.State} — {job.Target}" + (job.Error is { Length: > 0 } error ? $" ({error})" : "") +
              (job.Note is { Length: > 0 } note ? " — " + note : "")
            : $"Nothing has run on {box.Name} since Vision connected.";
}

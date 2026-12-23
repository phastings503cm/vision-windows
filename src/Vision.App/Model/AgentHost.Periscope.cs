using System.IO;
using Vision.Core;

namespace Vision.App.Model;

// MARK: - Periscope capture: open-model turns, and the point the person accepted them
//
// Vision for macOS 0.24 (AppTransport's Periscope capture). With Settings › General › Periscope › Record open-model chats on
// (or /periscope on), every answer an open model gives — the Spark, a local or LAN server, or a hosted open family — is saved
// as periscope.trace/1 JSONL in the data folder's periscope-captures (PeriscopeCapture.cs): the conversation it answered, its
// tool steps, the answer, and how the person took it. Their next message reads as accepted, corrected or moved on; a reply's
// right-click menu and /periscope accept|reject mark answers explicitly; a /goal that completes accepts its last answer.
// Closed hosted models are never recorded. Each chat's capture is written in order, off the UI thread.

public sealed partial class AgentHost
{
    private readonly Dictionary<string, PeriscopeChatCapture> _periscopeCaptures = new(StringComparer.Ordinal);

    /// <summary>Shows a file in Explorer (/periscope export). Tests replace it.</summary>
    public Action<string> RevealFile { get; set; } = path => Infrastructure.ShellIntegration.RevealInExplorer(path);

    /// <summary>Where captures are written: the setting's folder, or the default inside the data folder (where Periscope looks).</summary>
    public string PeriscopeFolderPath => Config.PeriscopeCaptureFolder;

    /// <summary>This chat's capture, in the folder the setting names now (a new one when the folder changed).</summary>
    internal PeriscopeChatCapture PeriscopeCaptureFor(SessionVM vm)
    {
        var folder = PeriscopeFolderPath;
        if (_periscopeCaptures.TryGetValue(vm.Id, out var existing) && SameFolder(existing.Folder, folder)) return existing;
        var capture = new PeriscopeChatCapture(vm.Id, folder);
        _periscopeCaptures[vm.Id] = capture;
        return capture;
    }

    private static bool SameFolder(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Whether this chat's turns are recorded for Periscope: the setting is on and the chat runs on an open model.</summary>
    internal bool PeriscopeRecords(ProviderProfile? profile) =>
        Config.PeriscopeCapture && profile is not null && PeriscopeCapture.IsOpenModel(profile.Model, profile.IsPrivateRoute);

    /// <summary>A turn ended: record it for Periscope (unjudged until the person reacts).</summary>
    private void PeriscopeRecord(SessionVM vm, ProviderProfile profile, RunResult result)
    {
        if (!PeriscopeRecords(profile)) return;
        var capture = PeriscopeCaptureFor(vm);
        var (title, model, route) = (vm.Title, profile.Model, profile.DisplayName);
        var transcript = result.Messages.ToList();
        var answer = result.FinalText;
        capture.Enqueue(() => capture.Record(title, model, route, transcript, answer));
    }

    /// <summary>The person wrote again: their words judge the last answer (accepted, corrected, or moved on).</summary>
    private void PeriscopeHeard(string text, SessionVM vm)
    {
        if (!Config.PeriscopeCapture) return;
        var capture = PeriscopeCaptureFor(vm);
        capture.Enqueue(() => capture.Heard(text));
    }

    /// <summary>The person marked an answer themselves (the reply's menu, <c>/periscope accept|reject</c>): judges the answer whose
    /// text is <paramref name="response"/>, or the last one. An answer marked right also goes into the default knowledge pack as a
    /// behaviour (Settings › General › Knowledge packs can turn that off). Done when the mark is written and said.</summary>
    public Task PeriscopeMark(PeriscopeVerdict verdict, string sessionId, string? note = null, string? response = null)
    {
        if (Session(sessionId) is not { } vm) return Task.CompletedTask;
        Task teach = Task.CompletedTask;
        // An answer the person says was right is something worth keeping: into the default pack as a behaviour.
        if (verdict == PeriscopeVerdict.Accepted && Config.KnowledgeFromAccepts
            && (response ?? TranscriptFor(vm).LastOrDefault(m => m.Role == Vision.Core.MessageRole.Assistant && !string.IsNullOrEmpty(m.Content))?.Content) is { } answer)
            teach = TeachAnswerAsync(answer, sessionId, note);
        var capture = PeriscopeCaptureFor(vm);
        var marked = capture.Enqueue(() =>
        {
            var done = capture.Mark(verdict, note, response);
            _dispatcher.BeginInvoke(() => vm.Note(done
                ? $"Periscope: marked as {(verdict == PeriscopeVerdict.Accepted ? "right" : "wrong")}{(string.IsNullOrEmpty(note) ? "" : $" — “{note}”")}."
                : "Periscope has no recorded answer in this chat to mark yet (turn capture on with `/periscope on`)."));
        });
        return Task.WhenAll(teach, marked);
    }

    /// <summary>A /goal ended complete: its last answer is accepted, unless the person already said otherwise.</summary>
    private void PeriscopeGoalCompleted(SessionVM vm)
    {
        if (!Config.PeriscopeCapture || !_periscopeCaptures.TryGetValue(vm.Id, out var capture)) return;
        capture.Enqueue(() => capture.GoalCompleted());
    }

    /// <summary>The chat's model, for whether it is an open one: its own route, else the primary.</summary>
    private ProviderProfile? PeriscopeProfile(SessionVM vm) => ChatRoute(vm) ?? Config.ActiveProvider;

    /// <summary>/periscope on|off|accept [note]|reject [why]|export|folder &lt;path&gt;, or bare for the state.</summary>
    private Task? PeriscopeCommand(string? arg, SessionVM vm)
    {
        var raw = (arg ?? "").Trim();
        var parts = raw.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var word = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
        var rest = parts.Length > 1 ? parts[1] : null;
        var profile = PeriscopeProfile(vm);
        switch (word)
        {
            case "on" or "true" or "start":
                Config.PeriscopeCapture = true;
                vm.Note($"Periscope capture is on: chats with open models are recorded to {PeriscopeFolderPath}, with the point you accept or " +
                        "correct each answer. Open Periscope › Strands to learn from them."
                        + (PeriscopeRecords(profile) ? "" : " (This chat's model isn't an open one, so this chat isn't recorded.)"));
                return null;
            case "off" or "false" or "stop":
                Config.PeriscopeCapture = false;
                vm.Note($"Periscope capture is off. What was recorded stays in {PeriscopeFolderPath}.");
                return null;
            case "accept" or "right" or "good" or "yes" or "+":
                return PeriscopeMark(PeriscopeVerdict.Accepted, vm.Id, rest);
            case "reject" or "wrong" or "bad" or "no" or "-":
                return PeriscopeMark(PeriscopeVerdict.Corrected, vm.Id, rest);
            case "folder":
                if (!string.IsNullOrWhiteSpace(rest))
                {
                    Config.PeriscopeFolder = rest.Trim();
                    vm.Note($"Periscope captures now go to {PeriscopeFolderPath}. Add it in Periscope › Strands if it isn't one Periscope already scans.");
                }
                else vm.Note($"Periscope captures go to {PeriscopeFolderPath}.");
                return null;
            case "export" or "show" or "reveal":
            {
                var capture = PeriscopeCaptureFor(vm);
                return capture.Enqueue(() =>
                {
                    var count = capture.Episodes.Count;
                    var exists = File.Exists(capture.File);
                    _dispatcher.BeginInvoke(() =>
                    {
                        if (exists)
                        {
                            RevealFile(capture.File);
                            vm.Note($"This chat's Periscope capture: {capture.File} ({count} turn{(count == 1 ? "" : "s")}). Periscope › Strands lists it.");
                        }
                        else vm.Note("Nothing recorded in this chat yet. With `/periscope on`, turns answered by an open model are recorded.");
                    });
                });
            }
            case "":
            {
                var open = profile is not null && PeriscopeCapture.IsOpenModel(profile.Model, profile.IsPrivateRoute);
                vm.Note(Config.PeriscopeCapture
                    ? $"Periscope capture is on ({PeriscopeFolderPath}){(open ? "" : "; this chat's model isn't an open one, so it isn't recorded")}. " +
                      "`/periscope accept` or `/periscope reject <why>` marks the last answer; `/periscope off` stops."
                    : "Periscope capture is off. `/periscope on` records chats with open models — each answer and whether you accepted it — " +
                      "for Periscope to learn weights from.");
                return null;
            }
            default:
                vm.Note("Usage: `/periscope on|off|accept [note]|reject [why]|export|folder <path>`");
                return null;
        }
    }
}

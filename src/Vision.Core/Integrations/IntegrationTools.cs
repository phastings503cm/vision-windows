using System.Text.Json.Nodes;

namespace Vision.Core;

// MARK: - The integration tools
//
// elevenlabs_speech and meshy_generate_3d: offered only while the user has saved the integration's key (see
// IntegrationRules.Tools). The key is read from the secret store when a call runs; it is never in a tool's description,
// arguments or output. Both write into the project, so both go through the same rule as write_file: a file inside the
// project is written without asking, one outside asks, and Plan mode asks. Meshy spends credits on every model, so outside
// Full access each new model asks first and the question says what it costs. The engine's own gate lets tools it doesn't
// know through, so both ask for themselves. The same tools and words as Vision for macOS (IntegrationTools.swift).

/// <summary>The Read Aloud choices the speech tool falls back on when a call names no voice or model.</summary>
public sealed record SpeechDefaults(string? VoiceId = null, string? VoiceName = null, string? Model = null);

// MARK: elevenlabs_speech

public sealed class ElevenLabsSpeechTool(IntegrationKeys keys, Func<SpeechDefaults>? defaults = null, HttpMessageHandler? handler = null) : IToolExecutor
{
    public const string ToolName = "elevenlabs_speech";
    public string Name => ToolName;

    public ToolSpec Spec { get; } = new(ToolName,
        "Turn text into spoken audio with the user's ElevenLabs account and save it as an .mp3 in the project. Uses the user's ElevenLabs characters " +
        "(one per character of text). Returns the file's path. Leave voice out to use the user's chosen voice; pass a voice name or id to pick another " +
        "(voices: true lists them, free). Models: eleven_flash_v2_5 (fast, cheapest), eleven_v4 (best quality), eleven_v4_turbo, eleven_multilingual_v2, eleven_v3.",
        """{"type":"object","properties":{"text":{"type":"string","description":"What to say"},"voice":{"type":"string","description":"A voice name or voice id (default: the user's chosen voice)"},"model":{"type":"string","description":"ElevenLabs model id (default: the user's chosen model, else eleven_flash_v2_5)"},"path":{"type":"string","description":"Where to save the .mp3, relative to the project (default generated/audio/<words-of-the-text>.mp3). An existing file is never replaced."},"voices":{"type":"boolean","description":"List the account's voices instead of making speech"}},"required":[]}""");

    internal const string Declined = "Error: the user declined. Don't try again — ask what they would like instead.";

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        if (keys.Key(Integration.ElevenLabs) is not { } key)
            return "Error: no ElevenLabs key is saved. Ask the user to add one in Settings › Integrations.";
        var args = JsonArgs.Object(arguments);
        var client = new ElevenLabsClient(key, handler);
        try
        {
            if (JsonArgs.Bool(args, "voices", false))
            {
                var voices = await client.VoicesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                if (voices.Count == 0) return "The account has no voices it can use through the API.";
                var lines = voices.Take(100).Select(v => $"- {v.Name} (id {v.Id}{(v.Category is { } category ? ", " + category : "")})");
                return $"{voices.Count} voice{(voices.Count == 1 ? "" : "s")}:\n" + string.Join("\n", lines);
            }

            var text = (JsonArgs.String(args, "text") ?? "").Trim();
            if (text.Length == 0) return "Error: text is required (or voices: true to list voices).";
            var chosen = defaults?.Invoke() ?? new SpeechDefaults();
            var model = IntegrationHttp.NonEmpty(JsonArgs.String(args, "model")) ?? IntegrationHttp.NonEmpty(chosen.Model) ?? ElevenLabsClient.DefaultModel;
            var limit = ElevenLabsClient.CharacterLimit(model);
            if (text.Length > limit)
                return $"Error: {model} takes at most {Fmt.N(limit)} characters per request; this text has {Fmt.N(text.Length)}. Split it into parts and save each one.";

            // The voice: an id as given, a name looked up in the account's voices, else the user's choice.
            var chosenId = IntegrationHttp.NonEmpty(chosen.VoiceId);
            var voice = new ElevenLabsVoice(chosenId ?? ElevenLabsClient.FallbackVoice.Id,
                IntegrationHttp.NonEmpty(chosen.VoiceName) ?? (chosenId is null ? ElevenLabsClient.FallbackVoice.Name : "your chosen voice"));
            if (IntegrationHttp.NonEmpty(JsonArgs.String(args, "voice")) is { } asked)
            {
                if (LooksLikeVoiceId(asked))
                {
                    voice = new ElevenLabsVoice(asked, asked);
                }
                else
                {
                    var voices = await client.VoicesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                    var match = voices.FirstOrDefault(v => string.Equals(v.Name, asked, StringComparison.OrdinalIgnoreCase))
                                ?? voices.FirstOrDefault(v => v.Name.Contains(asked, StringComparison.CurrentCultureIgnoreCase));
                    if (match is null)
                    {
                        var names = string.Join(", ", voices.Take(20).Select(v => v.Name));
                        return $"Error: no voice called “{asked}”. Some of the account's voices: {(names.Length == 0 ? "none" : names)}.";
                    }
                    voice = match;
                }
            }

            var path = IntegrationFiles.Destination(JsonArgs.String(args, "path"), "generated/audio", IntegrationFiles.Slug(text), "mp3", context.Policy);
            var shown = IntegrationFiles.Shown(path, context.Policy);
            var decision = context.Policy.CheckWrite(path);
            if (decision.Verdict == PermissionVerdict.Deny) return $"Error: {decision.Reason ?? "denied"}";
            if (decision.Verdict == PermissionVerdict.Ask)
            {
                var detail = $"Make speech with ElevenLabs ({Fmt.N(text.Length)} characters of your ElevenLabs quota, voice {voice.Name}) and save it to {path}";
                if (!await context.RequestPermission($"elevenlabs-{Guid.NewGuid():N}", ToolName, detail).ConfigureAwait(false)) return Declined;
            }
            // Asked before anything is spent: another agent may be changing this file right now.
            if (await context.RefusalAsync([path], cancellationToken, "Nothing was made.").ConfigureAwait(false) is { } taken) return taken;

            var audio = await client.SpeechAsync(text, voice.Id, model, cancellationToken: cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            context.Checkpoint?.BeforeChange(path, ToolName);
            IntegrationFiles.Write(audio, path);
            return new ToolResult(
                $"Saved speech to {shown} ({AttachmentFormat.Bytes(audio.Length)}; {Fmt.N(text.Length)} characters, voice {voice.Name}, model {model}).")
            {
                Files = [new FileChange(path, FileChangeKind.Created)],
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return "Error: cancelled by user.";
        }
        catch (Exception ex) when (ex is IntegrationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "Error: " + ex.Message;
        }
    }

    /// <summary>ElevenLabs voice ids are 20 letters and digits ("6WwXjDDEMyNmFG95zycZ"); a name has spaces or is shorter.</summary>
    internal static bool LooksLikeVoiceId(string text) =>
        text.Length == 20 && text.All(char.IsAsciiLetterOrDigit) && text.Any(char.IsAsciiDigit) && text.Any(char.IsAsciiLetterUpper);
}

// MARK: meshy_generate_3d

public sealed class MeshyGenerate3DTool(IntegrationKeys keys, HttpMessageHandler? handler = null, Func<TimeSpan, CancellationToken, Task>? sleep = null,
                                        TimeProvider? time = null) : IToolExecutor
{
    public const string ToolName = "meshy_generate_3d";
    /// <summary>How long a call waits for Meshy by default, and at most (seconds). The engine's watchdog follows the call's own.</summary>
    public const int DefaultTimeoutSeconds = 600;
    public const int MaxTimeoutSeconds = 1_500;
    /// <summary>What the engine's watchdog gives a call beyond its own wait: room to download and save the model.</summary>
    public const int WatchdogMarginSeconds = 120;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string Name => ToolName;

    public ToolSpec Spec { get; } = new(ToolName,
        "Make a 3D model with the user's Meshy account and save it in the project. COSTS MESHY CREDITS: about 30 for a textured model, 20 without texture " +
        "(meshy-6-lite: 15 / 5). The user is asked first unless the chat has full access. mode text-to-3d takes a prompt (an object, at most 800 characters); " +
        "image-to-3d takes image (a project file path — jpg, png or webp, up to 20 MB — or a public https URL). Waits for Meshy (usually about 2 minutes), " +
        "then downloads the model (glb by default; fbx, obj, usdz, stl, 3mf) and returns its path. If the wait runs out, call again with task_id to pick the " +
        "same task up without paying again.",
        """{"type":"object","properties":{"mode":{"type":"string","enum":["text-to-3d","image-to-3d"],"description":"Default: image-to-3d when image is given, else text-to-3d"},"prompt":{"type":"string","description":"What to make (text-to-3d)"},"image":{"type":"string","description":"Picture to model (image-to-3d): a file path or a public https URL"},"texture":{"type":"boolean","description":"Paint the model (default true; false makes the bare mesh, which costs less)"},"texture_prompt":{"type":"string","description":"How to paint it, if different from the prompt"},"pbr":{"type":"boolean","description":"Also make metallic, roughness and normal maps (default false)"},"ai_model":{"type":"string","enum":["latest","meshy-7.1","meshy-6","meshy-6-lite"],"description":"Default latest"},"format":{"type":"string","enum":["glb","fbx","obj","usdz","stl","3mf"],"description":"File format to save (default glb, which carries its textures inside)"},"path":{"type":"string","description":"Where to save it, relative to the project (default generated/3d/<words-of-the-prompt>.<format>). An existing file is never replaced."},"timeout_seconds":{"type":"integer","description":"How long to wait for Meshy (default 600, at most 1500)"},"task_id":{"type":"string","description":"Pick up a task started earlier instead of starting (and paying for) a new one"}},"required":[]}""");

    /// <summary>The wait a call asked for, within bounds (seconds).</summary>
    public static int Timeout(string arguments) => Math.Clamp(JsonArgs.Int(arguments, "timeout_seconds", DefaultTimeoutSeconds), 60, MaxTimeoutSeconds);

    /// <summary>The engine's watchdog for a call: a Meshy model waits for Meshy as long as the call asked (up to 25 minutes),
    /// then downloads it, so the watchdog gives it that and room to save the file — the model the user paid for isn't
    /// dropped at the default limit. Other tools keep <paramref name="timeout"/>.</summary>
    public static TimeSpan Watchdog(string toolName, string arguments, TimeSpan timeout)
    {
        if (toolName != ToolName) return timeout;
        var own = TimeSpan.FromSeconds(Timeout(arguments) + WatchdogMarginSeconds);
        return own > timeout ? own : timeout;
    }

    public async Task<ToolResult> ExecuteAsync(string arguments, ToolContext context, CancellationToken cancellationToken)
    {
        // The engine's watchdog starts with the call, before the permission question: time the user spends answering comes
        // out of the wait, so the wait (not the watchdog) runs out first and the answer still names the task id.
        var began = _time.GetUtcNow();
        if (keys.Key(Integration.Meshy) is not { } key)
            return "Error: no Meshy key is saved. Ask the user to add one in Settings › Integrations.";
        var args = JsonArgs.Object(arguments);
        var client = new MeshyClient(key, handler, sleep, time: _time);
        var format = MeshyFormats.FromRaw(JsonArgs.String(args, "format") ?? "glb") ?? MeshyFormat.Glb;
        var resumeId = IntegrationHttp.NonEmpty(JsonArgs.String(args, "task_id"));
        var prompt = IntegrationHttp.NonEmpty(JsonArgs.String(args, "prompt"));
        var image = IntegrationHttp.NonEmpty(JsonArgs.String(args, "image"));
        var timeout = TimeSpan.FromSeconds(Timeout(arguments));

        // What to make, unless an earlier task is being picked up.
        MeshyJob? job = null;
        var imageNote = "";
        if (resumeId is null)
        {
            var mode = JsonArgs.String(args, "mode")?.Trim().ToLowerInvariant() ?? (image is not null ? "image-to-3d" : "text-to-3d");
            MeshySource source;
            switch (mode)
            {
                case "image-to-3d" or "image":
                    if (image is null) return "Error: image-to-3d needs image (a file path or an https URL).";
                    var picture = ImageSource(image, context.Policy);
                    if (picture.Error is { } error) return "Error: " + error;
                    source = new MeshySource.Image(picture.Value!);
                    imageNote = picture.Note ?? "";
                    break;
                case "text-to-3d" or "text":
                    if (prompt is null) return "Error: text-to-3d needs a prompt describing the object.";
                    source = new MeshySource.Text(prompt);
                    break;
                default:
                    return "Error: mode is text-to-3d or image-to-3d.";
            }
            var aiModel = (JsonArgs.String(args, "ai_model") ?? "latest").Trim().ToLowerInvariant();
            if (!MeshyJob.AiModels.Contains(aiModel)) aiModel = "latest";
            job = new MeshyJob(source, aiModel, JsonArgs.Bool(args, "texture", true), IntegrationHttp.NonEmpty(JsonArgs.String(args, "texture_prompt")),
                JsonArgs.Bool(args, "pbr", false), format);
        }

        // A picture sent as data has no name of its own.
        var nameSource = prompt ?? (image is not null && !image.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? NameOf(image) : null)
                         ?? resumeId ?? "model";
        string path;
        try
        {
            path = IntegrationFiles.Destination(JsonArgs.String(args, "path"), "generated/3d", IntegrationFiles.Slug(nameSource), format.Raw(), context.Policy);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return "Error: " + ex.Message;
        }
        if (await GateAsync(job, imageNote, path, context).ConfigureAwait(false) is { } refused) return refused;
        // Asked before anything is spent: another agent may be changing this file right now.
        if (await context.RefusalAsync([path], cancellationToken, "Nothing was made.").ConfigureAwait(false) is { } taken) return taken;

        var lines = new List<string>();
        string taskId;
        TimeSpan? firstWait = null;
        try
        {
            if (job is not null)
            {
                var started = await client.CreateAsync(job, cancellationToken).ConfigureAwait(false);
                taskId = started.Id;
                firstWait = started.RetryAfter;
                lines.Add($"Started Meshy task {taskId} ({Describe(job)}).");
            }
            else
            {
                taskId = resumeId!;
                lines.Add($"Picking up Meshy task {taskId}.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return "Error: cancelled by user.";
        }
        catch (IntegrationException ex)
        {
            return "Error: " + ex.Message;
        }

        var progress = new ProgressLog();
        MeshyTask finished;
        try
        {
            var remaining = timeout - (_time.GetUtcNow() - began);
            if (remaining < TimeSpan.FromSeconds(30)) remaining = TimeSpan.FromSeconds(30);
            finished = await client.WaitAsync(taskId, firstWait, remaining, progress.Add, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lines.Add($"Stopped waiting (cancelled). The task may still finish on Meshy's side: task_id {taskId}.");
            return string.Join("\n", lines);
        }
        catch (IntegrationException ex)
        {
            if (progress.Line is { } seen) lines.Add(seen);
            lines.Add("Error: " + ex.Message);
            return string.Join("\n", lines);
        }
        if (progress.Line is { } line) lines.Add(line);

        if (finished.Status != MeshyStatus.Succeeded)
        {
            var why = finished.Error is { Length: > 0 } reason
                ? ": " + reason.TrimEnd() + (reason.TrimEnd().EndsWith('.') || reason.TrimEnd().EndsWith('!') || reason.TrimEnd().EndsWith('?') ? "" : ".")
                : ".";
            lines.Add($"Error: the Meshy task ended {finished.Status.Raw().ToLowerInvariant()}{why} Meshy refunds the credits of a failed task.");
            return string.Join("\n", lines);
        }
        if (!finished.ModelUrls.TryGetValue(format.Raw(), out var modelUrl))
        {
            var have = string.Join(", ", finished.ModelUrls.Keys.Where(k => k != "mtl" && !k.StartsWith("pre_", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
            lines.Add($"Error: the task made no .{format.Raw()} file (it has: {(have.Length == 0 ? "none" : have)}). Call again with the same task_id and one of those formats.");
            return string.Join("\n", lines);
        }
        try
        {
            var files = new List<FileChange>();
            var data = await client.DownloadAsync(modelUrl, cancellationToken).ConfigureAwait(false);
            context.Checkpoint?.BeforeChange(path, ToolName);
            IntegrationFiles.Write(data, path);
            files.Add(new FileChange(path, FileChangeKind.Created));
            var saved = $"Saved the model to {IntegrationFiles.Shown(path, context.Policy)} ({AttachmentFormat.Bytes(data.Length)})";
            // An .obj names its materials in an .mtl beside it.
            if (format == MeshyFormat.Obj && finished.ModelUrls.TryGetValue("mtl", out var mtlUrl))
            {
                try
                {
                    var mtl = await client.DownloadAsync(mtlUrl, cancellationToken).ConfigureAwait(false);
                    var mtlPath = IntegrationFiles.Unused(Path.ChangeExtension(path, ".mtl"));
                    context.Checkpoint?.BeforeChange(mtlPath, ToolName);
                    IntegrationFiles.Write(mtl, mtlPath);
                    files.Add(new FileChange(mtlPath, FileChangeKind.Created));
                    saved += $" and its materials to {IntegrationFiles.Shown(mtlPath, context.Policy)}";
                }
                catch (Exception ex) when (ex is IntegrationException or IOException or UnauthorizedAccessException)
                {
                    // The model is what was asked for; its materials are a bonus.
                }
            }
            lines.Add(saved + ".");
            if (finished.ConsumedCredits is { } credits) lines.Add($"Meshy credits used: {credits}.");
            return new ToolResult(string.Join("\n", lines)) { Files = files };
        }
        catch (Exception ex) when (ex is IntegrationException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            var why = ex is OperationCanceledException ? "cancelled by user." : ex.Message;
            lines.Add($"Error: the model was made but couldn't be saved: {why} Call again with task_id {taskId} to download it without paying again (Meshy keeps it for 3 days).");
            return string.Join("\n", lines);
        }
    }

    /// <summary>Null when the call may go ahead; otherwise what to answer.</summary>
    internal async Task<string?> GateAsync(MeshyJob? job, string imageNote, string path, ToolContext context)
    {
        var preset = context.Policy.Preset;
        if (preset == PermissionPreset.FullAccess) return null;
        if (job is null)
        {
            // Picking up a task costs nothing more: only the write is checked.
            var decision = context.Policy.CheckWrite(path);
            if (decision.Verdict == PermissionVerdict.Proceed) return null;
            if (decision.Verdict == PermissionVerdict.Deny) return $"Error: {decision.Reason ?? "denied"}";
            var approved = await context.RequestPermission($"meshy-{Guid.NewGuid():N}", ToolName, $"Download a Meshy model and save it to {path}").ConfigureAwait(false);
            return approved ? null : ElevenLabsSpeechTool.Declined;
        }
        if (preset == PermissionPreset.Plan) return "Error: plan mode makes nothing and spends nothing. Put the 3D model in the plan instead.";
        var detail = $"Generate a 3D model with Meshy — this spends about {job.EstimatedCredits} Meshy credits — ";
        detail += job.Source switch
        {
            MeshySource.Text text => $"from “{TextUtil.Prefix(text.Prompt, 200)}”",
            _ => $"from {(imageNote.Length == 0 ? "a picture" : imageNote)} (sent to Meshy)",
        };
        detail += $", and save it to {path}";
        var allowed = await context.RequestPermission($"meshy-{Guid.NewGuid():N}", ToolName, detail).ConfigureAwait(false);
        return allowed ? null : ElevenLabsSpeechTool.Declined;
    }

    internal static string Describe(MeshyJob job)
    {
        var parts = new List<string> { job.AiModel, job.Texture ? "textured" : "no texture" };
        if (job.Pbr) parts.Add("PBR maps");
        parts.Add(job.Format.Raw());
        return string.Join(", ", parts);
    }

    /// <summary>A picture's name without its extension ("sketch" for sketch.png or https://…/sketch.png?x=1).</summary>
    private static string NameOf(string image)
    {
        var tail = image.Split('?', '#')[0].TrimEnd('/', '\\');
        var cut = tail.LastIndexOfAny(['/', '\\']);
        var name = cut >= 0 ? tail[(cut + 1)..] : tail;
        var dot = name.LastIndexOf('.');
        return dot > 0 ? name[..dot] : name;
    }

    private static readonly Dictionary<string, string> PictureTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jpg"] = "image/jpeg",
        ["jpeg"] = "image/jpeg",
        ["png"] = "image/png",
        ["webp"] = "image/webp",
    };

    /// <summary>The most a picture sent to Meshy may weigh.</summary>
    internal const long MaxPictureBytes = 20 * 1024 * 1024;

    /// <summary>What to send Meshy for <paramref name="raw"/>: an https URL as it is, or a file read into a data: URI. The
    /// note names it for the permission question.</summary>
    internal static (string? Value, string? Note, string? Error) ImageSource(string raw, PermissionPolicy policy)
    {
        if (raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return (raw, raw, null);
        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return (null, null, "Meshy needs an https URL for a picture; http isn't accepted.");
        if (raw.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return (raw, "a picture", null);
        string path;
        try
        {
            path = policy.Resolve(raw).Path;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (null, null, $"There's no file at {raw}.");
        }
        var name = Path.GetFileName(path);
        if (!PictureTypes.TryGetValue(Path.GetExtension(path).TrimStart('.'), out var type))
            return (null, null, $"Meshy takes jpg, png or webp pictures; {name} is none of those.");
        if (!File.Exists(path)) return (null, null, $"There's no file at {path}.");
        try
        {
            if (new FileInfo(path).Length > MaxPictureBytes) return (null, null, $"{name} is over Meshy's 20 MB limit for a picture.");
            var data = File.ReadAllBytes(path);
            if (data.Length == 0) return (null, null, $"{name} couldn't be read.");
            return ($"data:{type};base64,{Convert.ToBase64String(data)}", path, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, null, $"{name} couldn't be read.");
        }
    }

    /// <summary>The percentages a task went through, for the result ("Progress: 0% → 40% → 100%").</summary>
    internal sealed class ProgressLog
    {
        private readonly Lock _lock = new();
        private readonly List<int> _seen = [];

        public void Add(int value)
        {
            lock (_lock) _seen.Add(value);
        }

        public string? Line
        {
            get
            {
                List<int> values;
                lock (_lock) values = [.. _seen];
                if (values.Count == 0) return null;
                // A long wait reports many steps: keep the first, the last, and a handful between.
                var shown = values;
                if (values.Count > 8)
                {
                    var stride = (values.Count - 1) / 7.0;
                    shown = Enumerable.Range(0, 8).Select(i => values[(int)Math.Round(i * stride, MidpointRounding.AwayFromZero)]).ToList();
                }
                return "Progress: " + string.Join(" → ", shown.Select(v => $"{v}%"));
            }
        }
    }
}

// MARK: - Registering and describing them

public static class IntegrationRules
{
    /// <summary>The tools for the integrations whose key is saved (none without keys). <paramref name="only"/> is the set the
    /// caller already knows (the app keeps it), so the store isn't read again.</summary>
    public static IReadOnlyList<IToolExecutor> Tools(IntegrationKeys keys, Func<SpeechDefaults>? speechDefaults = null, IReadOnlySet<Integration>? only = null)
    {
        var have = only ?? keys.Configured;
        var tools = new List<IToolExecutor>();
        if (have.Contains(Integration.ElevenLabs)) tools.Add(new ElevenLabsSpeechTool(keys, speechDefaults));
        if (have.Contains(Integration.Meshy)) tools.Add(new MeshyGenerate3DTool(keys));
        return tools;
    }

    /// <summary>The system prompt's lines about the integration tools a chat has; null when it has none.</summary>
    public static string? Block(IReadOnlySet<Integration> configured)
    {
        if (configured.Count == 0) return null;
        var lines = new List<string>
        {
            "--- Integrations ---",
            "The user connected these services with their own accounts. Each call spends from that account, so use them when the user asks for audio or a 3D model, " +
            "not on your own initiative, and say what you made and where it is.",
        };
        if (configured.Contains(Integration.ElevenLabs))
            lines.Add("- elevenlabs_speech: text to an .mp3 in the project (ElevenLabs; one character of the user's quota per character). " +
                      "Leave voice out for the user's own choice; voices: true lists the voices.");
        if (configured.Contains(Integration.Meshy))
            lines.Add("- meshy_generate_3d: a 3D model (.glb by default) from a prompt or a picture, saved in the project. Costs Meshy credits " +
                      "(about 30 textured, 20 without) and takes a couple of minutes; make one model per request unless asked for more. " +
                      "If the wait runs out, call again with task_id rather than starting over.");
        return string.Join("\n", lines);
    }

    /// <summary>The interesting part of a call to one of these tools, for its row in the chat: the text spoken, the prompt or
    /// picture modelled, the task picked up. Null for other tools.</summary>
    public static string? Preview(string toolName, JsonObject args)
    {
        string? S(string key) => IntegrationHttp.NonEmpty(JsonArgs.String(args, key));
        return toolName switch
        {
            ElevenLabsSpeechTool.ToolName => JsonArgs.Bool(args, "voices", false) ? "list voices" : TextUtil.Prefix(S("text") ?? "speech", 80),
            MeshyGenerate3DTool.ToolName => S("task_id") is { } task ? "task " + task : TextUtil.Prefix(S("prompt") ?? S("image") ?? "3D model", 80),
            _ => null,
        };
    }
}

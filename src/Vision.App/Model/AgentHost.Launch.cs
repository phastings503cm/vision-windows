using Vision.Core;

namespace Vision.App.Model;

// MARK: - Agents started from outside the window
//
// The tray launcher, a vision:// link and the taskbar's Jump List start agents here, all the same way: in their own new chat, in
// the background (the chat on screen stays on screen), sent one prompt under the permissions new chats of that kind start with.
// Vision for macOS does the same (AgentLauncher.swift).

/// <summary>How a launch went: the chat it started, or why it didn't — with the chat it made, when that chat says why.</summary>
public sealed record AgentLaunchOutcome(SessionVM? Session, string? Problem)
{
    public bool Started => Session is not null && Problem is null;
}

public sealed partial class AgentHost
{
    /// <summary>The permissions a launched agent of <paramref name="mode"/> starts with (what a confirmation says).</summary>
    public PermissionPreset LaunchPreset(AgentLaunchMode mode) => mode switch
    {
        AgentLaunchMode.Agent => Config.PresetFor(PresetSection.Agent),
        AgentLaunchMode.Code => Config.PresetFor(PresetSection.Code),
        _ => Config.AsPreset,
    };

    /// <summary>Start an agent for <paramref name="request"/> in its own new chat and send it the prompt. The chat isn't
    /// selected: it works in the background, listed in the sidebar and the activity menu like any other.
    /// <paramref name="source"/> is the note the chat opens with ("Started from the tray launcher.").</summary>
    public AgentLaunchOutcome LaunchAgent(AgentLaunchRequest request, string? currentProject, string source)
    {
        var app = AppPaths.FolderName;
        if (!Config.IsConfigured) return new(null, $"{app} has no model set up yet — open it and finish setting up first.");
        // The agent's folder is only made when an Agent thread needs it.
        var plan = AgentLaunchPlan.Make(request, currentProject, PlainChat.AgentRoot);
        if (plan.Folder is { } folder && plan.Mode != AgentLaunchMode.Agent && !System.IO.Directory.Exists(folder))
            return new(null, $"The folder {folder} doesn't exist any more.");
        var vm = plan.Mode switch
        {
            AgentLaunchMode.Agent => NewAgentThread(select: false),
            AgentLaunchMode.Code => NewSession(plan.Folder, LaunchPreset(AgentLaunchMode.Code), select: false),
            _ => NewSession(plan.Folder, LaunchPreset(AgentLaunchMode.Chat), select: false),
        };
        // A chat with a project is listed with the code chats only when it was asked for in code mode (Vision for macOS's history
        // bucket): a chat about a project stays a conversation.
        if (plan.Mode != AgentLaunchMode.Agent) SetBucket(vm, code: plan.Mode == AgentLaunchMode.Code);
        vm.Note(source);
        Log.RecordItem(vm.Id, "notice", source);
        // Refused (the model server is switching models, …): the new chat has a note saying why, and is handed back so it can be
        // opened.
        if (Dispatch(vm, plan.Text, []) is null && !vm.Running)
            return new(vm, $"{app} couldn't start ‘{request.ShortPrompt}’ — its chat says why.");
        return new(vm, null);
    }
}

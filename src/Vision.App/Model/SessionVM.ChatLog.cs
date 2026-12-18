using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Vision.App.Model;

// MARK: - Whether the chat's timeline is in memory (AgentHost.ChatLog.cs loads and lets it go)

public sealed partial class SessionVM
{
    /// <summary>False while the stored timeline hasn't been read into <see cref="Entries"/>: a chat from an earlier launch, or one
    /// whose timeline was let go (opened long ago, a finished automation run, memory running low). <see cref="AgentHost.Hydrate"/>
    /// and <see cref="AgentHost.HydrateAsync"/> load it; nothing may write the chat's log from its timeline until it is loaded.
    /// A new chat starts loaded (it has nothing to read).</summary>
    [ObservableProperty] private bool _loaded = true;

    /// <summary>When the timeline last went out of memory (or the chat was listed at launch): anything shown in the chat after
    /// this and also recorded in its log is replayed from the log when it loads, not shown twice.</summary>
    public DateTimeOffset UnloadedAt { get; private set; } = DateTimeOffset.MinValue;

    partial void OnLoadedChanged(bool value)
    {
        if (!value) UnloadedAt = DateTimeOffset.Now;
    }

    /// <summary>Put a whole replayed timeline in place as one change (one Reset), rather than one change per row: a long chat
    /// told every view watching it about each of its thousands of rows as it opened.</summary>
    public void ReplaceEntries(IEnumerable<ChatEntryVM> entries)
    {
        if (Entries is ChatEntryList list) list.ReplaceAll(entries);
        else
        {
            Entries.Clear();
            foreach (var entry in entries) Entries.Add(entry);
        }
    }
}

/// <summary>A chat's timeline: an observable list that can also be replaced whole in a single change.</summary>
public sealed class ChatEntryList : ObservableCollection<ChatEntryVM>
{
    public void ReplaceAll(IEnumerable<ChatEntryVM> entries)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var entry in entries) Items.Add(entry);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

namespace Vision.Core;

/// <summary>Whether two answers from a Swapper say the same thing. A status read again is a fresh object whose lists (a job's
/// steps and log) never compare equal by reference, so every poll looked like a change and redrew the model menus, the swap
/// banner and Settings › Model servers. (Vision for macOS: SparkController assigns only what changed, 126b61a.)</summary>
public static class SwapperStatusComparison
{
    public static bool SameAs(this SwapperStatus? a, SwapperStatus? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.Active == b.Active && a.Loading == b.Loading && a.Busy == b.Busy && a.OpenclawPrimary == b.OpenclawPrimary
               && a.Version == b.Version && a.Platform == b.Platform && a.Hostname == b.Hostname
               && SameModels(a.Models, b.Models) && a.Job.SameAs(b.Job) && a.InstallJob.SameAs(b.InstallJob);
    }

    public static bool SameAs(this SwapperJob? a, SwapperJob? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.Id == b.Id && a.Target == b.Target && a.Source == b.Source && a.State == b.State && a.Error == b.Error
               && a.Note == b.Note && a.Started.Equals(b.Started) && Nullable.Equals(a.Finished, b.Finished) && a.LogTotal == b.LogTotal
               && SameList(a.Steps, b.Steps) && SameList(a.Log, b.Log);
    }

    private static bool SameModels(IReadOnlyDictionary<string, SwapperModel>? a, IReadOnlyDictionary<string, SwapperModel>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        foreach (var (key, model) in a)
        {
            // Every part of a model is a value (its speeds and install figures are records of numbers and strings).
            if (!b.TryGetValue(key, out var other) || model != other) return false;
        }
        return true;
    }

    private static bool SameList<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        return a.SequenceEqual(b);
    }
}

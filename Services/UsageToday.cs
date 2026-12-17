namespace Boo.Services;

/// <summary>
/// What has been done today with BooSight, in numbers and nothing more: how many projects were opened, how many times
/// something was saved and how many times the AI worked (chat messages and explanations arriving). No names, paths or
/// content. It tells «opened it» apart from «used it to code» in the usage count.
/// Resets by itself when the day changes (UTC, like the server).
/// </summary>
public static class UsageToday
{
    private static readonly object Gate = new();
    private static DateOnly _day = Today;
    private static readonly HashSet<string> Projects = new(StringComparer.OrdinalIgnoreCase);
    private static int _saves, _ai;

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    public static void ProjectOpened(string root)
    {
        lock (Gate) { Roll(); Projects.Add(root); }
    }

    public static void Saved(int files = 1)
    {
        lock (Gate) { Roll(); _saves += Math.Max(1, files); }
    }

    public static void AiWorked()
    {
        lock (Gate) { Roll(); _ai++; }
    }

    /// <summary>Today's (distinct projects, saves, AI jobs).</summary>
    public static (int Projects, int Saves, int Ai) Snapshot()
    {
        lock (Gate) { Roll(); return (Projects.Count, _saves, _ai); }
    }

    private static void Roll()
    {
        if (_day == Today) return;
        _day = Today;
        Projects.Clear();
        _saves = _ai = 0;
    }
}

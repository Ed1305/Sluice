namespace Sluice.Store;

public enum QueueKind
{
    /// <summary>Files leave the queue once they finish.</summary>
    Download,

    /// <summary>
    /// Files stay in the queue and are re-checked on a cycle; anything that changed on the
    /// server is fetched again.
    /// </summary>
    Synchronisation
}

// No "hang up the modem" action: IDM has one, but dial-up is gone and an action nobody
// can use is just a confusing checkbox.
public enum CompletionAction { None, Sleep, Shutdown, OpenFile }

public sealed class QueueSchedule
{
    public bool StartEnabled { get; set; }
    public TimeSpan StartTime { get; set; } = new(2, 0, 0);

    public bool StopEnabled { get; set; }
    public TimeSpan StopTime { get; set; } = new(6, 0, 0);

    /// <summary>Empty means every day.</summary>
    public List<DayOfWeek> Days { get; set; } = new();

    /// <summary>For a synchronisation queue: how often to run the whole cycle.</summary>
    public int PeriodMinutes { get; set; } = 1440;

    public CompletionAction OnComplete { get; set; } = CompletionAction.None;
    public string? OpenFilePath { get; set; }

    /// <summary>Null means retry indefinitely.</summary>
    public int? MaxRetries { get; set; }

    public bool RunsOn(DayOfWeek day) => Days.Count == 0 || Days.Contains(day);

    public bool IsWithinWindow(TimeSpan now)
    {
        if (!StartEnabled) return false;
        if (!StopEnabled) return now >= StartTime;

        // A window that crosses midnight (23:00 -> 06:00) is normal for overnight runs.
        return StopTime > StartTime
            ? now >= StartTime && now < StopTime
            : now >= StartTime || now < StopTime;
    }
}

public sealed class QueueRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public QueueKind Kind { get; set; } = QueueKind.Download;
    public bool IsBuiltIn { get; set; }

    public int MaxConcurrentFiles { get; set; } = 3;
    public QueueSchedule Schedule { get; set; } = new();

    /// <summary>Download ids, in the order they should run.</summary>
    public List<string> Items { get; set; } = new();

    public DateTimeOffset? LastRunAt { get; set; }
    public bool IsRunning { get; set; }

    public static QueueRecord MainDownload() => new()
    {
        Id = "queue-main",
        Name = "Main download queue",
        Kind = QueueKind.Download,
        IsBuiltIn = true
    };

    public static QueueRecord MainSync() => new()
    {
        Id = "queue-sync",
        Name = "Synchronisation queue",
        Kind = QueueKind.Synchronisation,
        IsBuiltIn = true,
        MaxConcurrentFiles = 1
    };
}

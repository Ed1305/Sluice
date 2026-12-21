using System.Diagnostics;
using Sluice.Store;
using System.IO;

namespace Sluice.App.Services;

/// <summary>
/// Runs queues on their schedules: start at a time, stop at a time, re-run a
/// synchronisation queue on a cycle, and act when a queue drains.
///
/// One rule carried over from how these are expected to behave: a completion action never
/// fires when the user stopped the queue by hand. Shutting someone's machine down because
/// they pressed Pause would be unforgivable.
/// </summary>
public sealed class QueueScheduler : IDisposable
{
    private readonly IDownloadStore _store;
    private readonly DownloadManager _manager;
    private readonly System.Threading.Timer _timer;
    private readonly HashSet<string> _startedByScheduler = new();
    private readonly object _sync = new();
    private int _ticking;

    public event EventHandler<QueueEventArgs>? QueueStarted;
    public event EventHandler<QueueEventArgs>? QueueFinished;

    /// <summary>Raised before a shutdown or sleep, so the UI can offer a way out.</summary>
    public event EventHandler<CompletionActionEventArgs>? CompletionActionPending;

    public QueueScheduler(IDownloadStore store, DownloadManager manager)
    {
        _store = store;
        _manager = manager;
        _timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20));
    }

    public void Tick()
    {
        // A completion prompt can block a tick for minutes; never let ticks pile up behind it.
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
        try { TickCore(); }
        catch { /* a scheduler that throws on a tick stops scheduling for good */ }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    private void TickCore()
    {
        var now = DateTimeOffset.Now;
        var timeOfDay = now.TimeOfDay;

        foreach (var queue in _store.GetQueues())
        {
            var schedule = queue.Schedule;
            bool shouldRun = schedule.RunsOn(now.DayOfWeek) && schedule.IsWithinWindow(timeOfDay);

            if (queue.Kind == QueueKind.Synchronisation && schedule.StartEnabled)
            {
                var due = queue.LastRunAt is null ||
                          now - queue.LastRunAt.Value >= TimeSpan.FromMinutes(
                              Math.Max(schedule.PeriodMinutes, 5));
                shouldRun = shouldRun && due;
            }
            else if (queue.Kind == QueueKind.Download && shouldRun)
            {
                // A download queue runs once per window. Once it has drained, starting it
                // again on the next tick would only repeat the completion action (a shutdown
                // prompt every tick until the window closes).
                var windowStart = now.Date + schedule.StartTime;
                if (timeOfDay < schedule.StartTime) windowStart = windowStart.AddDays(-1);
                bool ranThisWindow = queue.LastRunAt is { } last && last >= windowStart;
                bool nothingLeft = queue.Items.All(id =>
                    _store.GetDownload(id) is not { } d || d.Status == DownloadStatus.Complete);
                shouldRun = !ranThisWindow && !nothingLeft;
            }

            bool running = IsRunning(queue);

            if (shouldRun && !running && !WasStarted(queue.Id))
            {
                StartQueue(queue, scheduled: true);
            }
            else if (running && schedule.StopEnabled && !schedule.IsWithinWindow(timeOfDay))
            {
                // Out of the window: pause, and do NOT run the completion action.
                StopQueue(queue, manual: false, runCompletion: false);
            }
            else if (!running && WasStarted(queue.Id))
            {
                Finish(queue);
            }
        }
    }

    private bool WasStarted(string id)
    {
        lock (_sync) return _startedByScheduler.Contains(id);
    }

    public bool IsRunning(QueueRecord queue) =>
        queue.Items.Any(id => _manager.IsRunning(id));

    public void StartQueue(QueueRecord queue, bool scheduled = false)
    {
        lock (_sync) _startedByScheduler.Add(queue.Id);

        queue.LastRunAt = DateTimeOffset.Now;
        queue.IsRunning = true;
        _store.UpsertQueue(queue);

        foreach (var id in queue.Items.Take(Math.Max(queue.MaxConcurrentFiles, 1)))
        {
            var record = _store.GetDownload(id);
            if (record is null) continue;
            if (queue.Kind == QueueKind.Download && record.Status == DownloadStatus.Complete) continue;
            _manager.Start(id);
        }

        QueueStarted?.Invoke(this, new QueueEventArgs { Queue = queue, WasScheduled = scheduled });
    }

    public void StopQueue(QueueRecord queue, bool manual = true, bool runCompletion = false)
    {
        foreach (var id in queue.Items) _manager.Pause(id);

        lock (_sync) _startedByScheduler.Remove(queue.Id);
        queue.IsRunning = false;
        _store.UpsertQueue(queue);

        if (runCompletion && !manual) RunCompletionAction(queue);
    }

    private void Finish(QueueRecord queue)
    {
        lock (_sync) _startedByScheduler.Remove(queue.Id);
        queue.IsRunning = false;
        _store.UpsertQueue(queue);

        QueueFinished?.Invoke(this, new QueueEventArgs { Queue = queue });

        // Only when the queue genuinely drained, which is what "when done" means.
        bool drained = queue.Items.All(id =>
            _store.GetDownload(id) is not { } d || d.Status == DownloadStatus.Complete);

        if (drained) RunCompletionAction(queue);
    }

    private void RunCompletionAction(QueueRecord queue)
    {
        var action = queue.Schedule.OnComplete;
        if (action == CompletionAction.None) return;

        var args = new CompletionActionEventArgs { Queue = queue, Action = action };
        CompletionActionPending?.Invoke(this, args);
        if (args.Cancel) return;

        try
        {
            switch (action)
            {
                case CompletionAction.OpenFile when queue.Schedule.OpenFilePath is { Length: > 0 } path:
                    if (File.Exists(path))
                        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                    break;

                case CompletionAction.Shutdown:
                    // A minute's grace, and cancellable with "shutdown /a".
                    Process.Start(new ProcessStartInfo("shutdown", "/s /t 60 /c \"Sluice finished its queue\"")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    break;

                case CompletionAction.Sleep:
                    Process.Start(new ProcessStartInfo("rundll32.exe", "powrprof.dll,SetSuspendState 0,1,0")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    break;
            }
        }
        catch { /* a failed completion action must not take the app down with it */ }
    }

    public void Dispose() => _timer.Dispose();
}

public sealed class QueueEventArgs : EventArgs
{
    public required QueueRecord Queue { get; init; }
    public bool WasScheduled { get; init; }
}

public sealed class CompletionActionEventArgs : EventArgs
{
    public required QueueRecord Queue { get; init; }
    public CompletionAction Action { get; init; }

    /// <summary>Set to true to call the action off — the UI offers the user a way out.</summary>
    public bool Cancel { get; set; }
}

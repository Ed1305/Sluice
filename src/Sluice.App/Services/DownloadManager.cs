using Sluice.Store;
using Engine = Sluice.Engine;
using System.IO;

namespace Sluice.App.Services;

public sealed class DownloadProgressEventArgs : EventArgs
{
    public required string Id { get; init; }
    public required Engine.DownloadProgress Progress { get; init; }
}

public sealed class DownloadChangedEventArgs : EventArgs
{
    public required DownloadRecord Record { get; init; }
    public bool IsNew { get; init; }
}

/// <summary>
/// Ties the engine to the catalog: owns the running transfers, respects the concurrency
/// limit, and keeps the store in step. The engine itself stays ignorant of all of this.
/// </summary>
public sealed class DownloadManager : IDisposable
{
    private readonly IDownloadStore _store;
    private readonly Dictionary<string, CancellationTokenSource> _running = new();
    private readonly SemaphoreSlim _slots;
    private readonly object _sync = new();

    public Settings Settings { get; }

    public event EventHandler<DownloadProgressEventArgs>? ProgressChanged;
    public event EventHandler<DownloadChangedEventArgs>? DownloadChanged;

    public DownloadManager(IDownloadStore store, Settings settings)
    {
        _store = store;
        Settings = settings;
        _slots = new SemaphoreSlim(Math.Max(1, settings.MaxConcurrentDownloads));
    }

    public IReadOnlyList<DownloadRecord> All() => _store.GetDownloads();

    public IReadOnlyList<CategoryRecord> Categories() => _store.GetCategories();

    public IReadOnlyList<QueueRecord> Queues() => _store.GetQueues();

    public void UpsertQueue(QueueRecord queue)
    {
        _store.UpsertQueue(queue);
        _store.Flush();
    }

    public void RemoveQueue(string id)
    {
        _store.RemoveQueue(id);
        _store.Flush();
    }

    /// <summary>Put a download into a queue, removing it from any other.</summary>
    public void MoveToQueue(string downloadId, string? queueId)
    {
        foreach (var queue in _store.GetQueues())
        {
            if (queue.Items.Remove(downloadId)) _store.UpsertQueue(queue);
        }

        var record = _store.GetDownload(downloadId);
        if (record is not null)
        {
            record.QueueId = queueId;
            _store.Upsert(record);
        }

        if (queueId is not null && _store.GetQueue(queueId) is { } target)
        {
            target.Items.Add(downloadId);
            _store.UpsertQueue(target);
        }
        _store.Flush();
    }

    public bool IsRunning(string id)
    {
        lock (_sync) return _running.ContainsKey(id);
    }

    /// <summary>Create a record from a URL and begin, unless the caller wants it queued.</summary>
    public DownloadRecord Add(
        string url, string? fileName = null, string? referrer = null,
        string? userAgent = null, string? cookies = null,
        string? saveFolder = null, bool startNow = true)
    {
        string name = fileName is { Length: > 0 }
            ? Engine.FileNames.Sanitize(fileName)
            : Engine.FileNames.Sanitize(Engine.FileNames.FromUrl(url));

        var category = _store.CategoryFor(name);
        string folder = saveFolder
            ?? category?.DefaultFolder
            ?? Settings.DefaultSaveFolder;

        var record = new DownloadRecord
        {
            Url = url,
            FileName = name,
            SaveFolder = folder,
            Referrer = referrer,
            UserAgent = userAgent ?? Settings.UserAgent,
            Cookies = cookies,
            CategoryId = category?.Id,
            Status = DownloadStatus.Queued
        };

        _store.Upsert(record);
        _store.Flush();
        DownloadChanged?.Invoke(this, new DownloadChangedEventArgs { Record = record, IsNew = true });

        if (startNow) Start(record.Id);
        return record;
    }

    public void Start(string id)
    {
        var record = _store.GetDownload(id);
        if (record is null || record.Status == DownloadStatus.Complete) return;

        lock (_sync)
        {
            if (_running.ContainsKey(id)) return;
            var cts = new CancellationTokenSource();
            _running[id] = cts;
            _ = Task.Run(() => RunAsync(record, cts.Token));
        }
    }

    public void Pause(string id)
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            if (!_running.TryGetValue(id, out cts)) return;
            _running.Remove(id);
        }
        try { cts.Cancel(); } catch { }
    }

    public void PauseAll()
    {
        foreach (var id in RunningIds()) Pause(id);
    }

    public void StartAll()
    {
        foreach (var r in _store.GetDownloads())
            if (r.Status is DownloadStatus.Queued or DownloadStatus.Paused)
                Start(r.Id);
    }

    public IReadOnlyList<string> RunningIds()
    {
        lock (_sync) return _running.Keys.ToList();
    }

    public void Remove(string id, bool deleteFile)
    {
        Pause(id);
        var record = _store.GetDownload(id);
        _store.Remove(id);
        _store.Flush();

        if (record is null || !deleteFile) return;
        foreach (var path in new[] { record.FullPath, record.FullPath + ".part", record.FullPath + ".slpart" })
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
        }
    }

    private async Task RunAsync(DownloadRecord record, CancellationToken ct)
    {
        await _slots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            record.Status = DownloadStatus.Connecting;
            record.StartedAt ??= DateTimeOffset.Now;
            record.ErrorMessage = null;
            Persist(record);

            var options = new Engine.EngineOptions
            {
                MaxConnections = Settings.MaxConnections,
                SpeedLimitBytesPerSecond = Settings.SpeedLimitBytesPerSecond
            };

            using var engine = new Engine.DownloadEngine(options);

            var progress = new Progress<Engine.DownloadProgress>(p =>
            {
                record.ReceivedBytes = p.ReceivedBytes;
                record.TotalBytes = p.TotalBytes;
                record.SupportsResume = p.SupportsResume;
                if (p.State == Engine.DownloadState.Downloading)
                    record.Status = DownloadStatus.Downloading;

                ProgressChanged?.Invoke(this, new DownloadProgressEventArgs
                {
                    Id = record.Id,
                    Progress = p
                });
            });

            var result = await engine.DownloadAsync(new Engine.DownloadRequest
            {
                Url = record.Url,
                SaveFolder = record.SaveFolder,
                FileName = record.FileName,
                Referrer = record.Referrer,
                UserAgent = record.UserAgent,
                Cookies = record.Cookies
            }, progress, ct).ConfigureAwait(false);

            if (result.Success)
            {
                record.Status = DownloadStatus.Complete;
                record.CompletedAt = DateTimeOffset.Now;
                record.ReceivedBytes = result.ReceivedBytes;
                record.TotalBytes = result.TotalBytes ?? result.ReceivedBytes;
                if (result.FilePath is { } p) record.FileName = Path.GetFileName(p);
            }
            else
            {
                record.Status = DownloadStatus.Error;
                record.ErrorMessage = result.Error;
                record.RetryCount++;
            }
        }
        catch (OperationCanceledException)
        {
            // A pause, not a failure. The sidecar is on disk; Resume picks it up.
            record.Status = DownloadStatus.Paused;
        }
        catch (Exception ex)
        {
            record.Status = DownloadStatus.Error;
            record.ErrorMessage = ex.Message;
        }
        finally
        {
            _slots.Release();
            lock (_sync) _running.Remove(record.Id);
            Persist(record);
        }
    }

    private void Persist(DownloadRecord record)
    {
        _store.Upsert(record);
        DownloadChanged?.Invoke(this, new DownloadChangedEventArgs { Record = record });
    }

    public void Dispose()
    {
        PauseAll();
        _slots.Dispose();
    }
}

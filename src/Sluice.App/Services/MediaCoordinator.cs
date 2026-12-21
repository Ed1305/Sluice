using Sluice.Store;
using Media = Sluice.Media;
using System.IO;
using System.Net.Http;

namespace Sluice.App.Services;

/// <summary>
/// The app-side media path: inspect a stream URL, then run the chosen rendition through
/// <see cref="Media.MediaDownloadService"/> while reporting into the same progress stream
/// the ordinary downloads use, so the main list does not need to care which kind it is.
/// </summary>
public sealed class MediaCoordinator
{
    private readonly IDownloadStore _store;
    private readonly Settings _settings;
    private readonly HttpClient _http;

    public event EventHandler<DownloadChangedEventArgs>? DownloadChanged;
    public event EventHandler<MediaProgressEventArgs>? ProgressChanged;

    public MediaCoordinator(IDownloadStore store, Settings settings)
    {
        _store = store;
        _settings = settings;
        _http = new HttpClient();
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", settings.UserAgent);
    }

    /// <summary>Read the manifest so the user can be offered the qualities it carries.</summary>
    public Task<Media.MediaManifest> InspectAsync(
        string url, string? referrer, CancellationToken ct = default)
    {
        var service = new Media.MediaDownloadService(_http);
        return service.InspectAsync(url, referrer, ct);
    }

    public DownloadRecord Start(
        string url,
        Media.MediaVariant? quality,
        string? title,
        string? referrer,
        string? saveFolder,
        string container = "mp4")
    {
        string name = Sluice.Engine.FileNames.Sanitize(
            string.IsNullOrWhiteSpace(title) ? Sluice.Engine.FileNames.FromUrl(url) : title!);
        name = Path.GetFileNameWithoutExtension(name);
        if (name.Length == 0) name = "video";

        var folder = saveFolder
            ?? _store.CategoryFor($"x.{container}")?.DefaultFolder
            ?? _settings.DefaultSaveFolder;

        var record = new DownloadRecord
        {
            Url = url,
            FileName = $"{name}.{container}",
            SaveFolder = folder,
            PageUrl = referrer,
            IsMedia = true,
            MediaQuality = quality?.QualityLabel,
            Status = DownloadStatus.Connecting,
            SupportsResume = true,
            StartedAt = DateTimeOffset.Now,
            CategoryId = _store.CategoryFor($"x.{container}")?.Id
        };

        _store.Upsert(record);
        _store.Flush();
        DownloadChanged?.Invoke(this, new DownloadChangedEventArgs { Record = record, IsNew = true });

        var cts = new CancellationTokenSource();
        _running[record.Id] = cts;
        _ = Task.Run(() => RunAsync(record, quality, container, cts.Token));
        return record;
    }

    private readonly Dictionary<string, CancellationTokenSource> _running = new();

    public bool IsRunning(string id) => _running.ContainsKey(id);

    public void Cancel(string id)
    {
        if (!_running.TryGetValue(id, out var cts)) return;
        _running.Remove(id);
        try { cts.Cancel(); } catch { }
    }

    private async Task RunAsync(
        DownloadRecord record, Media.MediaVariant? quality, string container, CancellationToken ct)
    {
        try
        {
            var service = new Media.MediaDownloadService(_http, _settings.MaxConnections);

            var progress = new Progress<Media.SegmentProgress>(p =>
            {
                record.Status = DownloadStatus.Downloading;
                record.ReceivedBytes = p.BytesWritten;
                ProgressChanged?.Invoke(this, new MediaProgressEventArgs
                {
                    Id = record.Id,
                    Progress = p
                });
            });

            var result = await service.DownloadAsync(new Media.MediaDownloadRequest
            {
                Url = record.Url,
                SaveFolder = record.SaveFolder,
                FileName = Path.GetFileNameWithoutExtension(record.FileName),
                Referrer = record.PageUrl,
                Quality = quality,
                Container = container
            }, progress, ct).ConfigureAwait(false);

            if (result.Success)
            {
                record.Status = DownloadStatus.Complete;
                record.CompletedAt = DateTimeOffset.Now;
                record.ReceivedBytes = result.Bytes;
                record.TotalBytes = result.Bytes;
                record.MediaQuality = result.Quality ?? record.MediaQuality;
                if (result.FilePath is { } path) record.FileName = Path.GetFileName(path);
            }
            else
            {
                record.Status = DownloadStatus.Error;
                record.ErrorMessage = result.Error;
            }
        }
        catch (OperationCanceledException)
        {
            record.Status = DownloadStatus.Paused;
        }
        catch (Exception ex)
        {
            record.Status = DownloadStatus.Error;
            record.ErrorMessage = ex.Message;
        }
        finally
        {
            _running.Remove(record.Id);
            _store.Upsert(record);
            _store.Flush();
            DownloadChanged?.Invoke(this, new DownloadChangedEventArgs { Record = record });
        }
    }
}

public sealed class MediaProgressEventArgs : EventArgs
{
    public required string Id { get; init; }
    public required Media.SegmentProgress Progress { get; init; }
}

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

    /// <summary>
    /// Read the stream with the browser's headers and cookies, together with the other
    /// playlists its player loaded, so picture and sound are both found.
    /// </summary>
    public Task<Media.MediaManifest> InspectAsync(
        string url, Media.RequestContext context, IReadOnlyList<string>? companions,
        CancellationToken ct = default)
    {
        var service = new Media.MediaDownloadService(_http);
        return service.InspectAsync(url, context, companions, ct);
    }

    /// <summary>The browser's side of the request, as saved on the row, so a resume asks the same way.</summary>
    private static Media.RequestContext ContextFor(DownloadRecord record) =>
        Media.RequestContext.ForStream(
            record.Url, record.Referrer ?? record.PageUrl, record.UserAgent, record.Cookies, record.Headers);

    public DownloadRecord Start(
        string url,
        Media.MediaVariant? quality,
        string? title,
        string? referrer,
        string? saveFolder,
        string container = "mp4",
        Media.RequestContext? context = null,
        IReadOnlyList<string>? companions = null)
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
            Referrer = context?.Referrer ?? referrer,
            UserAgent = context?.UserAgent,
            Cookies = context?.Cookies,
            Headers = HeadersFor(context),
            MediaCompanions = companions is { Count: > 0 } ? companions.ToList() : null,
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

        Launch(record, quality, container);
        return record;
    }

    /// <summary>Carry on a paused or failed video row, in the quality it was started at.</summary>
    public void Resume(DownloadRecord record)
    {
        if (!record.IsMedia || record.Status == DownloadStatus.Complete || IsRunning(record.Id)) return;
        string container = Path.GetExtension(record.FileName).TrimStart('.');
        if (container.Length == 0) container = "mp4";

        record.Status = DownloadStatus.Connecting;
        record.ErrorMessage = null;
        _store.Upsert(record);
        DownloadChanged?.Invoke(this, new DownloadChangedEventArgs { Record = record });

        Launch(record, quality: null, container);
    }

    private void Launch(DownloadRecord record, Media.MediaVariant? quality, string container)
    {
        lock (_sync)
        {
            if (_running.ContainsKey(record.Id)) return;
            var cts = new CancellationTokenSource();
            _running[record.Id] = cts;
            _ = Task.Run(() => RunAsync(record, quality, container, cts));
        }
    }

    private static Dictionary<string, string>? HeadersFor(Media.RequestContext? context)
    {
        if (context is null) return null;
        var headers = context.Headers is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(context.Headers, StringComparer.OrdinalIgnoreCase);
        if (context.Origin is { Length: > 0 } origin) headers["Origin"] = origin;
        return headers.Count > 0 ? headers : null;
    }

    private readonly Dictionary<string, CancellationTokenSource> _running = new();
    private readonly object _sync = new();

    public bool IsRunning(string id)
    {
        lock (_sync) return _running.ContainsKey(id);
    }

    public IReadOnlyList<string> RunningIds()
    {
        lock (_sync) return _running.Keys.ToList();
    }

    public void Cancel(string id)
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            if (!_running.TryGetValue(id, out cts)) return;
            _running.Remove(id);
        }
        try { cts.Cancel(); } catch { }
    }

    private async Task RunAsync(
        DownloadRecord record, Media.MediaVariant? quality, string container, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            var service = new Media.MediaDownloadService(_http, _settings.MaxConnections);

            // A resumed row only remembers its quality label; find that rendition again.
            if (quality is null && record.MediaQuality is { Length: > 0 } label)
            {
                var manifest = await service
                    .InspectAsync(record.Url, ContextFor(record), record.MediaCompanions, ct).ConfigureAwait(false);
                quality = manifest.Video.FirstOrDefault(v => v.QualityLabel == label);
            }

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
                Context = ContextFor(record),
                Companions = record.MediaCompanions,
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
            lock (_sync)
            {
                if (_running.TryGetValue(record.Id, out var current) && ReferenceEquals(current, cts))
                    _running.Remove(record.Id);
            }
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

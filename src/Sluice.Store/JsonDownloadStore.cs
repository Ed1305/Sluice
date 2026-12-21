using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sluice.Store;

/// <summary>
/// The catalog as a single JSON document, written atomically (temp file then move over the
/// target) so a crash mid-write cannot leave a half-written catalog.
///
/// Deliberately chosen over SQLite for a single-user desktop app: a few thousand rows gain
/// nothing from a query planner that they do not gain from an atomic file write, and the
/// zero-dependency rule is worth more here. Writes are debounced because segment progress
/// updates arrive several times a second per download.
/// </summary>
public sealed class JsonDownloadStore : IDownloadStore, IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path;
    private readonly object _sync = new();
    private readonly Timer _debounce;
    private Catalog _catalog;
    private bool _dirty;

    public JsonDownloadStore(string? path = null)
    {
        _path = path ?? DefaultPath();
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _catalog = Load(_path);
        if (_catalog.Categories.Count == 0)
        {
            _catalog.Categories.AddRange(DefaultCategories());
            _dirty = true;
        }
        if (_catalog.Queues.Count == 0)
        {
            _catalog.Queues.Add(QueueRecord.MainDownload());
            _catalog.Queues.Add(QueueRecord.MainSync());
            _dirty = true;
        }
        _debounce = new Timer(_ => Flush(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Sluice", "catalog.json");

    private static Catalog Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new Catalog();
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return new Catalog();
            return JsonSerializer.Deserialize<Catalog>(text, Json) ?? new Catalog();
        }
        catch
        {
            // A corrupt catalog must not stop the app from starting. Keep the bad file for
            // inspection rather than silently destroying the user's history.
            try
            {
                if (File.Exists(path))
                    File.Move(path, path + $".corrupt-{DateTime.Now:yyyyMMddHHmmss}", overwrite: true);
            }
            catch { }
            return new Catalog();
        }
    }

    public static IEnumerable<CategoryRecord> DefaultCategories()
    {
        yield return new CategoryRecord
        {
            Name = "Video", IsBuiltIn = true,
            Extensions = { "mp4", "mkv", "avi", "mov", "webm", "wmv", "flv", "m4v", "mpg", "mpeg", "ts" }
        };
        yield return new CategoryRecord
        {
            Name = "Music", IsBuiltIn = true,
            Extensions = { "mp3", "flac", "wav", "aac", "m4a", "ogg", "opus", "wma" }
        };
        yield return new CategoryRecord
        {
            Name = "Programs", IsBuiltIn = true,
            Extensions = { "exe", "msi", "zip", "rar", "7z", "tar", "gz", "iso", "dmg", "appx" }
        };
        yield return new CategoryRecord
        {
            Name = "Documents", IsBuiltIn = true,
            Extensions = { "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "csv", "epub" }
        };
        yield return new CategoryRecord
        {
            Name = "Images", IsBuiltIn = true,
            Extensions = { "jpg", "jpeg", "png", "gif", "webp", "bmp", "svg", "tiff", "heic" }
        };
    }

    // ---- downloads ---------------------------------------------------------

    public IReadOnlyList<DownloadRecord> GetDownloads()
    {
        lock (_sync) return _catalog.Downloads.ToList();
    }

    public DownloadRecord? GetDownload(string id)
    {
        lock (_sync) return _catalog.Downloads.FirstOrDefault(d => d.Id == id);
    }

    public void Upsert(DownloadRecord record)
    {
        lock (_sync)
        {
            int i = _catalog.Downloads.FindIndex(d => d.Id == record.Id);
            if (i >= 0) _catalog.Downloads[i] = record;
            else _catalog.Downloads.Insert(0, record);
            _dirty = true;
        }
    }

    public void Remove(string id)
    {
        lock (_sync)
        {
            _catalog.Downloads.RemoveAll(d => d.Id == id);
            _dirty = true;
        }
    }

    // ---- categories --------------------------------------------------------

    public IReadOnlyList<CategoryRecord> GetCategories()
    {
        lock (_sync) return _catalog.Categories.ToList();
    }

    public void UpsertCategory(CategoryRecord category)
    {
        lock (_sync)
        {
            int i = _catalog.Categories.FindIndex(c => c.Id == category.Id);
            if (i >= 0) _catalog.Categories[i] = category;
            else _catalog.Categories.Add(category);
            _dirty = true;
        }
    }

    public void RemoveCategory(string id)
    {
        lock (_sync)
        {
            _catalog.Categories.RemoveAll(c => c.Id == id && !c.IsBuiltIn);
            foreach (var d in _catalog.Downloads.Where(d => d.CategoryId == id)) d.CategoryId = null;
            _dirty = true;
        }
    }

    public CategoryRecord? CategoryFor(string fileName)
    {
        lock (_sync) return _catalog.Categories.FirstOrDefault(c => c.Matches(fileName));
    }

    // ---- queues ------------------------------------------------------------

    public IReadOnlyList<QueueRecord> GetQueues()
    {
        lock (_sync) return _catalog.Queues.ToList();
    }

    public QueueRecord? GetQueue(string id)
    {
        lock (_sync) return _catalog.Queues.FirstOrDefault(q => q.Id == id);
    }

    public void UpsertQueue(QueueRecord queue)
    {
        lock (_sync)
        {
            int i = _catalog.Queues.FindIndex(q => q.Id == queue.Id);
            if (i >= 0) _catalog.Queues[i] = queue;
            else _catalog.Queues.Add(queue);
            _dirty = true;
        }
    }

    public void RemoveQueue(string id)
    {
        lock (_sync)
        {
            _catalog.Queues.RemoveAll(q => q.Id == id && !q.IsBuiltIn);
            foreach (var d in _catalog.Downloads.Where(d => d.QueueId == id)) d.QueueId = null;
            _dirty = true;
        }
    }

    // ---- settings ----------------------------------------------------------

    public string? GetSetting(string key)
    {
        lock (_sync) return _catalog.Settings.TryGetValue(key, out var v) ? v : null;
    }

    public void SetSetting(string key, string value)
    {
        lock (_sync)
        {
            _catalog.Settings[key] = value;
            _dirty = true;
        }
    }

    // ---- persistence -------------------------------------------------------

    public void Flush()
    {
        string payload;
        lock (_sync)
        {
            if (!_dirty) return;
            payload = JsonSerializer.Serialize(_catalog, Json);
            _dirty = false;
        }

        try
        {
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, payload);
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            lock (_sync) _dirty = true;     // try again on the next tick
        }
    }

    public void Dispose()
    {
        _debounce.Dispose();
        Flush();
    }
}

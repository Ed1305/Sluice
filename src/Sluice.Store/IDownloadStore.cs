namespace Sluice.Store;

/// <summary>
/// The catalog access path. Everything above it is storage-agnostic, which is what makes
/// swapping the JSON implementation for SQLite later a one-file change.
/// </summary>
public interface IDownloadStore
{
    IReadOnlyList<DownloadRecord> GetDownloads();
    DownloadRecord? GetDownload(string id);
    void Upsert(DownloadRecord record);
    void Remove(string id);

    IReadOnlyList<CategoryRecord> GetCategories();
    void UpsertCategory(CategoryRecord category);
    void RemoveCategory(string id);
    CategoryRecord? CategoryFor(string fileName);

    IReadOnlyList<QueueRecord> GetQueues();
    QueueRecord? GetQueue(string id);
    void UpsertQueue(QueueRecord queue);
    void RemoveQueue(string id);

    string? GetSetting(string key);
    void SetSetting(string key, string value);

    /// <summary>Persist now, regardless of any pending debounce.</summary>
    void Flush();
}

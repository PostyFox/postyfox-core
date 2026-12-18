namespace PostyFox.Application.Abstractions;

/// <summary>A stored object's key (within its container) and when it was last written.</summary>
public sealed record StoredObject(string Key, DateTimeOffset LastModified);

/// <summary>An object's size, content type and custom metadata, read without fetching its body.</summary>
public sealed record StoredObjectInfo(long Size, string? ContentType, IReadOnlyDictionary<string, string> Metadata);

/// <summary>
/// Cloud-agnostic blob/object storage (backed by any S3-compatible service or Azure Blob).
/// </summary>
public interface IObjectStore
{
    Task PutAsync(string container, string key, Stream content, string contentType, CancellationToken ct = default);

    /// <summary>As above, keeping custom metadata with the object. Stores without metadata support drop it.</summary>
    Task PutAsync(string container, string key, Stream content, string contentType, IReadOnlyDictionary<string, string> metadata, CancellationToken ct = default) =>
        PutAsync(container, key, content, contentType, ct);

    Task PutTextAsync(string container, string key, string content, string contentType = "text/plain", CancellationToken ct = default);
    Task<Stream> GetAsync(string container, string key, CancellationToken ct = default);
    Task<string> GetTextAsync(string container, string key, CancellationToken ct = default);
    Task<bool> ExistsAsync(string container, string key, CancellationToken ct = default);
    /// <summary>Every object in a container.</summary>
    IAsyncEnumerable<StoredObject> ListAsync(string container, CancellationToken ct = default);
    /// <summary>An object's size, content type and metadata, or null when it doesn't exist.</summary>
    async Task<StoredObjectInfo?> GetInfoAsync(string container, string key, CancellationToken ct = default)
    {
        if (!await ExistsAsync(container, key, ct)) return null;
        await using var stream = await GetAsync(container, key, ct);
        return new StoredObjectInfo(stream.Length, null, new Dictionary<string, string>());
    }

    Task DeleteAsync(string container, string key, CancellationToken ct = default);

    /// <summary>
    /// Opens an object for streaming without buffering it in memory, or null when it doesn't exist.
    /// The default buffers via <see cref="GetAsync"/>; stores that can stream should override it.
    /// </summary>
    async Task<Stream?> OpenReadAsync(string container, string key, CancellationToken ct = default) =>
        await ExistsAsync(container, key, ct) ? await GetAsync(container, key, ct) : null;
}

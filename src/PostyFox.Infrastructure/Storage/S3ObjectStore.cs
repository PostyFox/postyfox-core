using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using PostyFox.Application.Abstractions;

namespace PostyFox.Infrastructure.Storage;

/// <summary>S3-compatible object store (works against MinIO, AWS S3, GCS, Azure Blob via S3 API).</summary>
public sealed class S3ObjectStore : IObjectStore, IDisposable
{
    private const string MetadataPrefix = "x-amz-meta-";

    private readonly IAmazonS3 _client;
    private readonly string _bucket;
    private readonly string _telegramBucket;
    private readonly ConcurrentDictionary<string, byte> _bucketsReady = new();

    public S3ObjectStore(IOptions<S3Options> options)
    {
        var o = options.Value;
        _bucket = o.Bucket;
        _telegramBucket = string.IsNullOrEmpty(o.TelegramBucket) ? o.Bucket : o.TelegramBucket;
        var config = new AmazonS3Config { ServiceURL = o.ServiceUrl, ForcePathStyle = o.ForcePathStyle };
        _client = new AmazonS3Client(o.AccessKey, o.SecretKey, config);
    }

    private string BucketFor(string container) => container == "telegram" ? _telegramBucket : _bucket;

    private static string ObjectKey(string container, string key) => $"{container}/{key}";

    private async Task EnsureBucketAsync(string bucket, CancellationToken ct)
    {
        if (!_bucketsReady.TryAdd(bucket, 0)) return;
        try { await _client.PutBucketAsync(new PutBucketRequest { BucketName = bucket }, ct); }
        catch (AmazonS3Exception ex) when (ex.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists") { }
    }

    public Task PutAsync(string container, string key, Stream content, string contentType, CancellationToken ct = default) =>
        PutAsync(container, key, content, contentType, new Dictionary<string, string>(), ct);

    public async Task PutAsync(string container, string key, Stream content, string contentType, IReadOnlyDictionary<string, string> metadata, CancellationToken ct = default)
    {
        var bucket = BucketFor(container);
        await EnsureBucketAsync(bucket, ct);
        var request = new PutObjectRequest
        {
            BucketName = bucket,
            Key = ObjectKey(container, key),
            InputStream = content,
            ContentType = contentType,
            AutoCloseStream = false
        };
        foreach (var (name, value) in metadata)
            request.Metadata[name] = value;
        await _client.PutObjectAsync(request, ct);
    }

    public Task PutTextAsync(string container, string key, string content, string contentType = "text/plain", CancellationToken ct = default)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return PutAsync(container, key, stream, contentType, ct);
    }

    public async Task<Stream> GetAsync(string container, string key, CancellationToken ct = default)
    {
        var response = await _client.GetObjectAsync(BucketFor(container), ObjectKey(container, key), ct);
        var ms = new MemoryStream();
        await response.ResponseStream.CopyToAsync(ms, ct);
        ms.Position = 0;
        return ms;
    }

    public async Task<string> GetTextAsync(string container, string key, CancellationToken ct = default)
    {
        await using var stream = await GetAsync(container, key, ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(ct);
    }

    public async Task<bool> ExistsAsync(string container, string key, CancellationToken ct = default)
    {
        try
        {
            await _client.GetObjectMetadataAsync(BucketFor(container), ObjectKey(container, key), ct);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task<StoredObjectInfo?> GetInfoAsync(string container, string key, CancellationToken ct = default)
    {
        try
        {
            var response = await _client.GetObjectMetadataAsync(BucketFor(container), ObjectKey(container, key), ct);
            // The SDK reports custom metadata under its full header name.
            var metadata = response.Metadata.Keys.ToDictionary(
                k => k.StartsWith(MetadataPrefix, StringComparison.OrdinalIgnoreCase) ? k[MetadataPrefix.Length..] : k,
                k => response.Metadata[k],
                StringComparer.OrdinalIgnoreCase);
            return new StoredObjectInfo(response.ContentLength, response.Headers.ContentType, metadata);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<Stream?> OpenReadAsync(string container, string key, CancellationToken ct = default)
    {
        try
        {
            var response = await _client.GetObjectAsync(BucketFor(container), ObjectKey(container, key), ct);
            return new ResponseOwningStream(response);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async IAsyncEnumerable<StoredObject> ListAsync(
        string container, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var prefix = ObjectKey(container, string.Empty);
        var request = new ListObjectsV2Request { BucketName = BucketFor(container), Prefix = prefix };
        ListObjectsV2Response response;
        do
        {
            response = await _client.ListObjectsV2Async(request, ct);
            foreach (var item in response.S3Objects ?? [])
                if (item.LastModified is { } lastModified)
                    yield return new StoredObject(item.Key[prefix.Length..], lastModified.ToUniversalTime());
            request.ContinuationToken = response.NextContinuationToken;
        } while (response.IsTruncated == true);
    }

    public Task DeleteAsync(string container, string key, CancellationToken ct = default) =>
        _client.DeleteObjectAsync(BucketFor(container), ObjectKey(container, key), ct);

    public void Dispose() => _client.Dispose();

    /// <summary>Exposes a GetObject response body and disposes the response along with it.</summary>
    private sealed class ResponseOwningStream(GetObjectResponse response) : Stream
    {
        private readonly Stream _inner = response.ResponseStream;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => response.ContentLength;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) response.Dispose();
            base.Dispose(disposing);
        }
    }
}

using System.Net;
using System.Net.Sockets;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using TimeVault.Core.Scheduling;
using TimeVault.Core.Storage;

namespace TimeVault.Storage;

/// <summary>
/// Amazon S3 or an S3 compatible service (Backblaze B2, MinIO, Wasabi, Cloudflare R2, rclone serve s3…).
/// PUT is atomic, so no temp-file dance is needed. Directories don't exist, modification times aren't kept.
/// </summary>
public sealed class S3Storage : IBackupStorage
{
    private readonly AmazonS3Client _client;
    private readonly string _bucket;
    private readonly string _prefix;
    private readonly string _display;
    private readonly bool _custom;

    /// <summary>Files bigger than this are uploaded as multipart (parts of <see cref="PartSize"/>).</summary>
    public long MultipartThreshold { get; set; } = 64L << 20;
    public long PartSize { get; set; } = 16L << 20;

    /// <param name="endpoint">Null/empty = Amazon AWS; otherwise the service URL (https://s3.eu-central-003.backblazeb2.com, http://nas:9000, …).</param>
    public S3Storage(string? endpoint, string? region, string bucket, string? prefix, string accessKey, string secretKey)
    {
        if (string.IsNullOrWhiteSpace(bucket)) throw new ArgumentException("Není zadán bucket.", nameof(bucket));
        if (string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrEmpty(secretKey))
            throw new InvalidOperationException("Pro S3 je potřeba Access Key ID a Secret Access Key.");
        _bucket = bucket.Trim();
        _prefix = StorageExtensions.Norm(prefix);
        _custom = !string.IsNullOrWhiteSpace(endpoint);

        var cfg = new AmazonS3Config
        {
            Timeout = TimeSpan.FromMinutes(5),
            MaxErrorRetry = 3,
            // Non-AWS services often reject the new default CRC trailing checksums / chunked signing.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        if (_custom)
        {
            var url = endpoint!.Trim();
            if (!url.Contains("://")) url = "https://" + url;
            cfg.ServiceURL = url;
            cfg.ForcePathStyle = true;
            cfg.AuthenticationRegion = string.IsNullOrWhiteSpace(region) ? "us-east-1" : region.Trim();
            _display = $"s3://{_bucket}/{_prefix} ({url})";
        }
        else
        {
            cfg.RegionEndpoint = RegionEndpoint.GetBySystemName(string.IsNullOrWhiteSpace(region) ? "us-east-1" : region.Trim());
            _display = $"s3://{_bucket}/{_prefix}";
        }
        _client = new AmazonS3Client(new BasicAWSCredentials(accessKey.Trim(), secretKey), cfg);

        try
        {
            Sync.Run(() => _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _bucket, MaxKeys = 1, Prefix = _prefix.Length == 0 ? null : _prefix + "/" }));
        }
        catch (Exception ex)
        {
            _client.Dispose();
            throw Map(ex, connecting: true);
        }
    }

    public string Location => _display;
    public bool SupportsModifiedTime => false;

    private string Key(string path) => StorageExtensions.Combine(_prefix, path);

    private Exception Map(Exception ex, bool connecting = false)
    {
        if (ex is AggregateException { InnerException: { } inner }) ex = inner;
        if (ex is AmazonS3Exception s3)
        {
            switch (s3.ErrorCode)
            {
                case "NoSuchBucket":
                    return new InvalidOperationException($"Bucket „{_bucket}“ neexistuje – vytvoř ho v administraci úložiště nebo oprav název.", ex);
                case "InvalidAccessKeyId" or "SignatureDoesNotMatch" or "InvalidToken" or "ExpiredToken" or "AuthorizationHeaderMalformed" or "Unauthorized":
                    return new InvalidOperationException("Přihlášení k S3 selhalo – zkontroluj Access Key ID a Secret Access Key (a region).", ex);
                case "AccessDenied" or "AllAccessDisabled":
                    return new InvalidOperationException($"Přístup k bucketu „{_bucket}“ byl odepřen – klíč nemá potřebná oprávnění.", ex);
            }
            if (s3.StatusCode == HttpStatusCode.NotFound && connecting)
                return new InvalidOperationException($"Bucket „{_bucket}“ neexistuje – vytvoř ho v administraci úložiště nebo oprav název.", ex);
            if (s3.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new InvalidOperationException("Přihlášení k S3 selhalo – zkontroluj Access Key ID a Secret Access Key.", ex);
            if ((int)s3.StatusCode >= 500 || s3.StatusCode == 0 && IsNetwork(ex.InnerException))
                return new TargetUnavailableException($"S3 služba {_display} neodpovídá ({ex.Message}).", ex);
            return ex;
        }
        if (IsNetwork(ex)) return new TargetUnavailableException($"S3 služba {_display} neodpovídá ({ex.Message}).", ex);
        return ex;
    }

    private static bool IsNetwork(Exception? ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is HttpRequestException or SocketException or TaskCanceledException or TimeoutException or WebException)
                return true;
        return false;
    }

    private T Call<T>(Func<Task<T>> f)
    {
        try { return Sync.Run(f); }
        catch (Exception ex)
        {
            var mapped = Map(ex);
            if (ReferenceEquals(mapped, ex)) throw;
            throw mapped;
        }
    }

    private static bool IsNotFound(Exception ex) =>
        ex is AmazonS3Exception { StatusCode: HttpStatusCode.NotFound } || ex is AmazonS3Exception { ErrorCode: "NoSuchKey" };

    public bool Exists(string path)
    {
        try
        {
            Call(() => _client.GetObjectMetadataAsync(_bucket, Key(path)));
            return true;
        }
        catch (Exception ex) when (IsNotFound(ex)) { return false; }
    }

    public Stream OpenRead(string path)
    {
        try
        {
            var resp = Call(() => _client.GetObjectAsync(_bucket, Key(path)));
            return new OwnedStream(resp.ResponseStream, resp);
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            throw new FileNotFoundException($"Soubor {path} v S3 neexistuje.", path, ex);
        }
    }

    public void Write(string path, Stream data, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var key = Key(path);
        Stream src = data;
        FileStream? spool = null;
        try
        {
            if (!data.CanSeek)
            {
                // the SDK needs the length up front – spool to a temp file
                spool = new FileStream(Path.Combine(Path.GetTempPath(), "tv-s3-" + Guid.NewGuid().ToString("N") + ".tmp"),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
                data.CopyTo(spool);
                spool.Position = 0;
                src = spool;
            }
            var length = src.Length - src.Position;
            if (length <= MultipartThreshold)
            {
                Call(() => _client.PutObjectAsync(new PutObjectRequest
                {
                    BucketName = _bucket,
                    Key = key,
                    InputStream = src,
                    AutoCloseStream = false,
                    UseChunkEncoding = !_custom,
                    ContentType = "application/octet-stream",
                }, ct));
            }
            else
            {
                using var tu = new TransferUtility(_client, new TransferUtilityConfig { ConcurrentServiceRequests = 2, MinSizeBeforePartUpload = MultipartThreshold });
                Call(async () =>
                {
                    await tu.UploadAsync(new TransferUtilityUploadRequest
                    {
                        BucketName = _bucket,
                        Key = key,
                        InputStream = src,
                        AutoCloseStream = false,
                        PartSize = PartSize,
                        ContentType = "application/octet-stream",
                    }, ct).ConfigureAwait(false);
                    return true;
                });
            }
        }
        finally
        {
            spool?.Dispose();
        }
    }

    public void Delete(string path)
    {
        try { Call(() => _client.DeleteObjectAsync(_bucket, Key(path))); }
        catch (Exception ex) when (IsNotFound(ex)) { }
    }

    public IEnumerable<StorageItem> List(string prefix, bool recursive)
    {
        var folder = Key(prefix);
        var keyPrefix = folder.Length == 0 ? "" : folder + "/";
        var cut = _prefix.Length == 0 ? 0 : _prefix.Length + 1;
        string? token = null;
        do
        {
            var req = new ListObjectsV2Request
            {
                BucketName = _bucket,
                Prefix = keyPrefix.Length == 0 ? null : keyPrefix,
                Delimiter = recursive ? null : "/",
                ContinuationToken = token,
                MaxKeys = 1000,
            };
            var resp = Call(() => _client.ListObjectsV2Async(req));
            foreach (var o in resp.S3Objects ?? [])
            {
                var k = o.Key;
                if (k.EndsWith('/') || k.EndsWith(".tvtmp", StringComparison.Ordinal)) continue;
                if (!k.StartsWith(keyPrefix, StringComparison.Ordinal)) continue;
                if (!recursive && k.AsSpan(keyPrefix.Length).Contains('/')) continue;
                yield return new StorageItem(k[cut..], o.Size ?? 0, o.LastModified?.ToUniversalTime());
            }
            token = resp.IsTruncated == true ? resp.NextContinuationToken : null;
        } while (!string.IsNullOrEmpty(token));
    }

    private bool _serverCopyBroken;

    public void Move(string from, string to)
    {
        if (!_serverCopyBroken)
        {
            try
            {
                Call(() => _client.CopyObjectAsync(new CopyObjectRequest
                {
                    SourceBucket = _bucket, SourceKey = Key(from), DestinationBucket = _bucket, DestinationKey = Key(to),
                }));
                Delete(from);
                return;
            }
            catch (Exception ex) when (IsNotFound(ex))
            {
                throw new FileNotFoundException($"Soubor {from} v S3 neexistuje.", from, ex);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented)
            {
                // some S3 look-alikes don't understand the (URL-encoded) x-amz-copy-source header – copy through the client instead
                _serverCopyBroken = true;
            }
        }
        using (var src = OpenRead(from))
        {
            var tmp = new FileStream(Path.Combine(Path.GetTempPath(), "tv-s3-" + Guid.NewGuid().ToString("N") + ".tmp"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
            using (tmp)
            {
                src.CopyTo(tmp);
                tmp.Position = 0;
                Write(to, tmp);
            }
        }
        Delete(from);
    }

    public void SetModified(string path, DateTime utc) { }

    public StorageSpace? GetSpace() => null;

    public IDisposable Lock(string path) => HeartbeatLock.Acquire(this, path);

    public void Dispose() => _client.Dispose();
}

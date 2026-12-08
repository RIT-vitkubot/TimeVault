namespace TimeVault.Core.Storage;

public sealed record StorageItem(string Path, long Size, DateTime? ModifiedUtc);

public sealed record StorageSpace(long FreeBytes, long TotalBytes);

public sealed class StorageLockedException(string message) : IOException(message);

/// <summary>
/// Minimal object-store style interface every backup target implements (local/SMB folder, USB disk, SFTP, S3, WebDAV, rclone).
/// Paths are relative to the storage root and always use '/'. Directories are implicit: writing "a/b/c" creates "a/b".
/// </summary>
public interface IBackupStorage : IDisposable
{
    /// <summary>Human readable location, for logs and the UI.</summary>
    string Location { get; }

    /// <summary>Whether the backend keeps file modification times set by <see cref="SetModified"/> (filesystem, SFTP).</summary>
    bool SupportsModifiedTime { get; }

    bool Exists(string path);

    /// <summary>Opens a file for reading. Throws FileNotFoundException when missing.</summary>
    Stream OpenRead(string path);

    /// <summary>Writes (creates or replaces) a file. Implementations must not leave a half-written file under <paramref name="path"/> on failure.</summary>
    void Write(string path, Stream data, CancellationToken ct = default);

    /// <summary>Deletes a file. No error when it doesn't exist.</summary>
    void Delete(string path);

    /// <summary>Lists files under a folder prefix ("" = everything). Returned paths are full relative paths.</summary>
    IEnumerable<StorageItem> List(string prefix, bool recursive);

    /// <summary>Renames/moves a file (used for mirror archive). Default implementations may copy + delete.</summary>
    void Move(string from, string to);

    /// <summary>Best effort; only meaningful when <see cref="SupportsModifiedTime"/>.</summary>
    void SetModified(string path, DateTime utc);

    /// <summary>Free/total space when the backend can tell, otherwise null.</summary>
    StorageSpace? GetSpace();

    /// <summary>Exclusive lock for a repository. Throws <see cref="StorageLockedException"/> when someone else holds it.</summary>
    IDisposable Lock(string path);
}

public static class StorageExtensions
{
    public static byte[] ReadAllBytes(this IBackupStorage s, string path)
    {
        using var stream = s.OpenRead(path);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    public static void WriteAllBytes(this IBackupStorage s, string path, byte[] data, CancellationToken ct = default)
    {
        using var ms = new MemoryStream(data, writable: false);
        s.Write(path, ms, ct);
    }

    public static string Combine(string a, string b)
    {
        a = Norm(a); b = Norm(b);
        return a.Length == 0 ? b : b.Length == 0 ? a : a + "/" + b;
    }

    public static string Norm(string? p) => (p ?? "").Replace('\\', '/').Trim('/');

    /// <summary>Scopes a storage to a subfolder (each job gets its own folder on a target).</summary>
    public static IBackupStorage Sub(this IBackupStorage s, string folder) =>
        string.IsNullOrEmpty(Norm(folder)) ? s : new SubStorage(s, Norm(folder));
}

/// <summary>A view of a storage limited to a subfolder. Disposing it does not dispose the parent.</summary>
public sealed class SubStorage(IBackupStorage inner, string prefix) : IBackupStorage
{
    private string P(string path) => StorageExtensions.Combine(prefix, path);
    public string Location => inner.Location.TrimEnd('/', '\\') + "/" + prefix;
    public bool SupportsModifiedTime => inner.SupportsModifiedTime;
    public bool Exists(string path) => inner.Exists(P(path));
    public Stream OpenRead(string path) => inner.OpenRead(P(path));
    public void Write(string path, Stream data, CancellationToken ct = default) => inner.Write(P(path), data, ct);
    public void Delete(string path) => inner.Delete(P(path));
    public void Move(string from, string to) => inner.Move(P(from), P(to));
    public void SetModified(string path, DateTime utc) => inner.SetModified(P(path), utc);
    public StorageSpace? GetSpace() => inner.GetSpace();
    public IDisposable Lock(string path) => inner.Lock(P(path));
    public IEnumerable<StorageItem> List(string p, bool recursive)
    {
        var cut = prefix.Length + 1;
        foreach (var i in inner.List(P(p), recursive))
            if (i.Path.Length > cut && i.Path.StartsWith(prefix + "/", StringComparison.Ordinal))
                yield return i with { Path = i.Path[cut..] };
    }
    public void Dispose() { }
}

/// <summary>
/// Lock for backends without OS file locks: a small lock file with owner + heartbeat.
/// A lock whose heartbeat is older than <see cref="StaleAfter"/> is considered abandoned (crashed run) and taken over.
/// </summary>
public sealed class HeartbeatLock : IDisposable
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Beat = TimeSpan.FromMinutes(2);

    private readonly IBackupStorage _storage;
    private readonly string _path;
    private readonly string _owner;
    private readonly Timer _timer;
    private bool _disposed;

    private HeartbeatLock(IBackupStorage storage, string path, string owner)
    {
        _storage = storage; _path = path; _owner = owner;
        _timer = new Timer(_ => Touch(), null, Beat, Beat);
    }

    public static IDisposable Acquire(IBackupStorage storage, string path)
    {
        var owner = $"{Environment.MachineName}/{Environment.ProcessId}/{Guid.NewGuid():N}";
        if (storage.Exists(path))
        {
            var (who, when) = Read(storage, path);
            if (when != null && DateTime.UtcNow - when < StaleAfter)
                throw new StorageLockedException($"Záloha je právě používána ({who}, od {when.Value.ToLocalTime():HH:mm}).");
        }
        Write(storage, path, owner);
        Thread.Sleep(300);
        var (who2, _) = Read(storage, path);
        if (who2 != owner) throw new StorageLockedException($"Záloha je právě používána ({who2}).");
        return new HeartbeatLock(storage, path, owner);
    }

    private void Touch()
    {
        if (_disposed) return;
        try { Write(_storage, _path, _owner); } catch { }
    }

    private static void Write(IBackupStorage s, string path, string owner) =>
        s.WriteAllBytes(path, System.Text.Encoding.UTF8.GetBytes($"{owner}\n{DateTime.UtcNow:o}"));

    private static (string Who, DateTime? When) Read(IBackupStorage s, string path)
    {
        try
        {
            var lines = System.Text.Encoding.UTF8.GetString(s.ReadAllBytes(path)).Split('\n');
            DateTime? when = lines.Length > 1 && DateTime.TryParse(lines[1], null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : null;
            return (lines[0], when);
        }
        catch { return ("?", null); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
        try { _storage.Delete(_path); } catch { }
    }
}

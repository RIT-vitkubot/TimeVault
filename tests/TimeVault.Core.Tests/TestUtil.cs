using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Scheduling;
using TimeVault.Core.Storage;

namespace TimeVault.Core.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tvtest-" + Guid.NewGuid().ToString("N")[..8]);
    public TempDir() => Directory.CreateDirectory(Path);
    public string Sub(string name) { var p = System.IO.Path.Combine(Path, name); Directory.CreateDirectory(p); return p; }
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

public static class Files
{
    public static void Write(string root, string rel, string content, DateTime? mtime = null)
    {
        var p = System.IO.Path.Combine(root, rel);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        if (mtime != null) File.SetLastWriteTimeUtc(p, mtime.Value);
    }

    public static void WriteBytes(string root, string rel, byte[] content)
    {
        var p = System.IO.Path.Combine(root, rel);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, content);
    }

    public static byte[] Random(int size, int seed)
    {
        var b = new byte[size];
        new Random(seed).NextBytes(b);
        return b;
    }
}

public static class Run
{
    /// <summary>Runs a backup of <paramref name="job"/> into a local folder target (job subfolder applied).</summary>
    public static BackupOutcome Backup(BackupJob job, string targetRoot, DateTime? nowUtc = null, string? password = null, string? tag = null,
        IBackupStorage? storage = null)
    {
        storage ??= new FileSystemStorage(targetRoot);
        return BackupEngine.Run(new BackupContext
        {
            Job = job,
            Storage = storage.Sub(job.EffectiveSubfolder),
            RepoPassword = password,
            Tag = tag,
            NowUtc = nowUtc ?? DateTime.UtcNow,
        });
    }

    public static SnapshotRepository Repo(BackupJob job, string targetRoot, string? password = null) =>
        SnapshotRepository.Open(new FileSystemStorage(targetRoot).Sub(job.EffectiveSubfolder), password);
}

public sealed class LocalConnector : ITargetConnector
{
    public bool Available { get; set; } = true;
    public int Opened { get; private set; }
    public IBackupStorage Open(BackupTarget target)
    {
        if (!Available) throw new TargetUnavailableException("offline");
        Opened++;
        return new FileSystemStorage(target.Path);
    }
    public bool? QuickCheck(BackupTarget target) => Available;
}

public sealed class FakeProbe : ISystemProbe
{
    public PowerInfo Power { get; set; } = new(true, null);
    public HashSet<string> Processes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public TimeSpan? UserIdle { get; set; }
    public bool Metered { get; set; }
    public PowerInfo GetPower() => Power;
    public bool IsProcessRunning(string name) => Processes.Contains(name);
    public bool IsMeteredNetwork() => Metered;
}

public sealed class PlainSecrets : ISecretProtector
{
    public string Protect(string plain) => "enc:" + plain;
    public string Unprotect(string p) => p[4..];
}

/// <summary>In-memory object store that behaves like S3: no real directories, no modification times, no OS locks.</summary>
public sealed class MemoryStorage : IBackupStorage
{
    public readonly Dictionary<string, byte[]> Files = new(StringComparer.Ordinal);
    public string Location => "mem://";
    public bool SupportsModifiedTime => false;
    public bool Exists(string path) { lock (Files) return Files.ContainsKey(StorageExtensions.Norm(path)); }
    public Stream OpenRead(string path)
    {
        lock (Files) return Files.TryGetValue(StorageExtensions.Norm(path), out var d) ? new MemoryStream(d, false) : throw new FileNotFoundException(path);
    }
    public void Write(string path, Stream data, CancellationToken ct = default)
    {
        var ms = new MemoryStream(); data.CopyTo(ms);
        lock (Files) Files[StorageExtensions.Norm(path)] = ms.ToArray();
    }
    public void Delete(string path) { lock (Files) Files.Remove(StorageExtensions.Norm(path)); }
    public IEnumerable<StorageItem> List(string prefix, bool recursive)
    {
        prefix = StorageExtensions.Norm(prefix);
        var p = prefix.Length == 0 ? "" : prefix + "/";
        lock (Files)
            return Files.Where(kv => kv.Key.StartsWith(p, StringComparison.Ordinal) && (recursive || !kv.Key[p.Length..].Contains('/')))
                .Select(kv => new StorageItem(kv.Key, kv.Value.Length, null)).ToList();
    }
    public void Move(string from, string to) { lock (Files) { Files[StorageExtensions.Norm(to)] = Files[StorageExtensions.Norm(from)]; Files.Remove(StorageExtensions.Norm(from)); } }
    public void SetModified(string path, DateTime utc) { }
    public StorageSpace? GetSpace() => null;
    public IDisposable Lock(string path) => HeartbeatLock.Acquire(this, path);
    public void Dispose() { }
}

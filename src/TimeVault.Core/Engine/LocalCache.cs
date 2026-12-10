using System.IO.Compression;
using System.Text.Json;
using TimeVault.Core.Config;
using TimeVault.Core.Storage;

namespace TimeVault.Core.Engine;

/// <summary>
/// Local record (in ProgramData) of what is stored on a target, so a backup doesn't have to list
/// the whole target over the network every time.
///
/// Safety rules:
/// <list type="bullet">
/// <item>The cache is valid only while a random token stored on the target matches the cached one.
///       Another PC, a different path or a manual cleanup → mismatch → full check.</item>
/// <item>The local record is deleted when a run starts and written again only after the run finished,
///       so an interrupted run always leads to a full check.</item>
/// <item>A full check is forced every <see cref="BackupJob.FullCheckEveryDays"/> days.</item>
/// </list>
/// </summary>
public sealed class LocalCache
{
    public const string TokenFile = "cache-token";
    public string Dir { get; }
    public LocalCache(string dir) { Dir = dir; }

    public string ManifestDir => Path.Combine(Dir, "manifests");

    private string File(string name) => Path.Combine(Dir, name + ".json.gz");

    public T? Load<T>(string name) where T : class
    {
        try
        {
            var p = File(name);
            if (!System.IO.File.Exists(p)) return null;
            using var fs = System.IO.File.OpenRead(p);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            return JsonSerializer.Deserialize<T>(gz, Json.Compact);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    public void Save<T>(string name, T value)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var p = File(name);
            var tmp = p + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
                JsonSerializer.Serialize(gz, value, Json.Compact);
            System.IO.File.Move(tmp, p, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* cache is optional */ }
    }

    public void Invalidate(string name)
    {
        try { System.IO.File.Delete(File(name)); } catch { }
    }

    public static string? ReadToken(IBackupStorage storage, string path)
    {
        try { return storage.Exists(path) ? System.Text.Encoding.UTF8.GetString(storage.ReadAllBytes(path)).Trim() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static string WriteToken(IBackupStorage storage, string path)
    {
        var token = Guid.NewGuid().ToString("N");
        storage.WriteAllBytes(path, System.Text.Encoding.UTF8.GetBytes(token));
        return token;
    }

    /// <summary>True when a cached record may be used instead of listing the target.</summary>
    public static bool IsUsable(string? cachedToken, string? serverToken, DateTime lastFullCheckUtc, BackupJob job, DateTime nowUtc) =>
        job.FullCheckEveryDays > 0
        && cachedToken != null && serverToken != null && cachedToken == serverToken
        && nowUtc - lastFullCheckUtc < TimeSpan.FromDays(job.FullCheckEveryDays)
        && lastFullCheckUtc <= nowUtc.AddMinutes(5);
}

public sealed class TimelineCacheRecord
{
    public string Token { get; set; } = "";
    public DateTime LastFullCheckUtc { get; set; }
    /// <summary>Chunk id → stored size.</summary>
    public Dictionary<string, long> Objects { get; set; } = new();
}

public sealed class MirrorCacheItem
{
    public long Size { get; set; }
    public DateTime? ModifiedUtc { get; set; }
    /// <summary>Source file timestamp when written (change detection for targets without mtimes).</summary>
    public DateTime? SourceModifiedUtc { get; set; }
}

public sealed class MirrorCacheRecord
{
    public string Token { get; set; } = "";
    public DateTime LastFullCheckUtc { get; set; }
    public Dictionary<string, MirrorCacheItem> Files { get; set; } = new();
}

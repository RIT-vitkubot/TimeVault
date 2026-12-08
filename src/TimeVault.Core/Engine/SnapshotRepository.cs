using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using TimeVault.Core.Config;

namespace TimeVault.Core.Engine;

/// <summary>
/// On-disk layout of a timeline backup (inside target\subfolder):
/// <code>
/// timevault.json                  marker + format version
/// lock                            held open (FileShare.None) during a run
/// objects/ab/abcdef…              content chunks, named by SHA-256, Brotli-compressed when it helps
/// snapshots/20261208-193000.json.gz        full manifest (file list → chunks)
/// snapshots/20261208-193000.summary.json   small stats for the timeline list
/// </code>
/// Data is written before the manifest, so an interrupted backup never leaves a broken snapshot.
/// </summary>
public sealed class SnapshotRepository
{
    public const string MarkerFile = "timevault.json";
    private const byte FormatRaw = (byte)'R';
    private const byte FormatBrotli = (byte)'B';

    public string Root { get; }
    private string ObjectsDir => Path.Combine(Root, "objects");
    private string SnapshotsDir => Path.Combine(Root, "snapshots");

    public SnapshotRepository(string root) => Root = root;

    public bool Exists => File.Exists(Path.Combine(Root, MarkerFile));

    public void EnsureCreated(BackupJob job)
    {
        Directory.CreateDirectory(ObjectsDir);
        Directory.CreateDirectory(SnapshotsDir);
        var marker = Path.Combine(Root, MarkerFile);
        if (!File.Exists(marker))
            JsonFile.Save(marker, new RepoMarker { JobId = job.Id, JobName = job.Name, CreatedUtc = DateTime.UtcNow });
    }

    /// <summary>Exclusive lock for the duration of a backup/prune. Works across SMB (server enforces share mode).</summary>
    public IDisposable Lock()
    {
        Directory.CreateDirectory(Root);
        var path = Path.Combine(Root, "lock");
        try
        {
            var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            var info = System.Text.Encoding.UTF8.GetBytes($"{Environment.MachineName} {Environment.ProcessId} {DateTime.UtcNow:o}");
            fs.Write(info);
            fs.Flush();
            return fs;
        }
        catch (IOException ex)
        {
            throw new IOException("Záloha je právě používána jiným procesem (repozitář je zamčený).", ex);
        }
    }

    // ---------------- objects ----------------

    private string ObjectPath(string hash) => Path.Combine(ObjectsDir, hash[..2], hash);

    public HashSet<string> ListObjects()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(ObjectsDir)) return set;
        foreach (var f in Directory.EnumerateFiles(ObjectsDir, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(f);
            if (name.Length == 64 && !name.Contains('.')) set.Add(name);
        }
        return set;
    }

    public static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>Stores a chunk if missing. Returns bytes written (0 when it already existed).</summary>
    public long PutObject(string hash, ReadOnlySpan<byte> data)
    {
        var path = ObjectPath(hash);
        if (File.Exists(path)) return 0;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        byte[] payload;
        byte format;
        var compressed = new byte[BrotliEncoder.GetMaxCompressedLength(data.Length)];
        if (BrotliEncoder.TryCompress(data, compressed, out int written, quality: 3, window: 22) && written < data.Length * 0.95)
        {
            format = FormatBrotli;
            payload = compressed[..written];
        }
        else
        {
            format = FormatRaw;
            payload = data.ToArray();
        }

        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.WriteByte(format);
            fs.Write(payload);
        }
        try { File.Move(tmp, path, overwrite: false); }
        catch (IOException) when (File.Exists(path)) { File.Delete(tmp); return 0; }
        return payload.Length + 1;
    }

    public byte[] GetObject(string hash)
    {
        var raw = File.ReadAllBytes(ObjectPath(hash));
        if (raw.Length == 0) throw new InvalidDataException($"Poškozený blok {hash}");
        byte[] data;
        if (raw[0] == FormatRaw) data = raw[1..];
        else if (raw[0] == FormatBrotli)
        {
            using var input = new MemoryStream(raw, 1, raw.Length - 1);
            using var br = new BrotliStream(input, CompressionMode.Decompress);
            using var ms = new MemoryStream();
            br.CopyTo(ms);
            data = ms.ToArray();
        }
        else throw new InvalidDataException($"Neznámý formát bloku {hash}");
        if (Hash(data) != hash) throw new InvalidDataException($"Kontrolní součet bloku {hash} nesouhlasí – data na cíli jsou poškozená.");
        return data;
    }

    // ---------------- snapshots ----------------

    public string NewSnapshotId(DateTime utc)
    {
        var baseId = utc.ToString("yyyyMMdd-HHmmss");
        var id = baseId;
        for (int i = 2; File.Exists(ManifestPath(id)); i++) id = $"{baseId}-{i}";
        return id;
    }

    private string ManifestPath(string id) => Path.Combine(SnapshotsDir, id + ".json.gz");
    private string SummaryPath(string id) => Path.Combine(SnapshotsDir, id + ".summary.json");

    public void SaveSnapshot(SnapshotManifest m)
    {
        Directory.CreateDirectory(SnapshotsDir);
        var path = ManifestPath(m.Id);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
            JsonSerializer.Serialize(gz, m, Json.Compact);
        JsonFile.Save(SummaryPath(m.Id), new SnapshotSummary { Id = m.Id, CreatedUtc = m.CreatedUtc, Stats = m.Stats });
        File.Move(tmp, path, overwrite: true); // the manifest appearing = snapshot committed
    }

    public SnapshotManifest LoadSnapshot(string id)
    {
        var path = ManifestPath(id);
        if (!File.Exists(path)) throw new FileNotFoundException($"Záloha {id} neexistuje.");
        using var fs = File.OpenRead(path);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<SnapshotManifest>(gz, Json.Compact) ?? throw new InvalidDataException($"Záloha {id} je poškozená.");
    }

    /// <summary>Committed snapshot ids, oldest first.</summary>
    public List<string> ListSnapshotIds()
    {
        if (!Directory.Exists(SnapshotsDir)) return new();
        return Directory.EnumerateFiles(SnapshotsDir, "*.json.gz")
            .Select(f => Path.GetFileName(f)[..^".json.gz".Length])
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();
    }

    public List<SnapshotSummary> ListSnapshots()
    {
        var list = new List<SnapshotSummary>();
        foreach (var id in ListSnapshotIds())
        {
            SnapshotSummary? s = null;
            try { s = JsonFile.LoadOrDefault<SnapshotSummary?>(SummaryPath(id), () => null); } catch { }
            if (s == null)
            {
                var m = LoadSnapshot(id);
                s = new SnapshotSummary { Id = id, CreatedUtc = m.CreatedUtc, Stats = m.Stats };
            }
            list.Add(s);
        }
        return list;
    }

    public SnapshotManifest? LoadLatest()
    {
        var ids = ListSnapshotIds();
        return ids.Count == 0 ? null : LoadSnapshot(ids[^1]);
    }

    // ---------------- retention ----------------

    /// <summary>Applies retention and deletes chunks no longer referenced. Must be called under <see cref="Lock"/>.</summary>
    public PruneResult Prune(int keepLast, int keepDays, DateTime nowUtc, CancellationToken ct = default)
    {
        var result = new PruneResult();
        var ids = ListSnapshotIds();
        if (ids.Count == 0) return result;
        keepLast = Math.Max(1, keepLast);

        var toDelete = new List<string>();
        for (int i = 0; i < ids.Count - 1; i++) // the newest is always kept
        {
            bool tooMany = i < ids.Count - keepLast;
            bool tooOld = keepDays > 0 && ParseIdTime(ids[i]) is DateTime t && t < nowUtc.AddDays(-keepDays);
            if (tooMany || tooOld) toDelete.Add(ids[i]);
        }

        foreach (var id in toDelete)
        {
            File.Delete(ManifestPath(id));
            try { File.Delete(SummaryPath(id)); } catch { }
            result.SnapshotsDeleted++;
        }

        // Garbage collect. Also runs when nothing was deleted but leftover .tmp files exist.
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ListSnapshotIds())
        {
            ct.ThrowIfCancellationRequested();
            foreach (var f in LoadSnapshot(id).Files) foreach (var c in f.Chunks) referenced.Add(c);
        }
        if (Directory.Exists(ObjectsDir))
        {
            foreach (var file in Directory.EnumerateFiles(ObjectsDir, "*", SearchOption.AllDirectories).ToList())
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(file);
                bool isTmp = name.EndsWith(".tmp", StringComparison.Ordinal);
                if (isTmp || (result.SnapshotsDeleted > 0 && !referenced.Contains(name)))
                {
                    long len = 0;
                    try { len = new FileInfo(file).Length; File.Delete(file); } catch { continue; }
                    if (!isTmp) { result.ObjectsDeleted++; result.BytesFreed += len; }
                }
            }
        }
        foreach (var tmp in Directory.EnumerateFiles(SnapshotsDir, "*.tmp"))
            try { File.Delete(tmp); } catch { }
        return result;
    }

    public static DateTime? ParseIdTime(string id)
    {
        if (id.Length >= 15 && DateTime.TryParseExact(id[..15], "yyyyMMdd-HHmmss", null,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var t))
            return t;
        return null;
    }

    private sealed class RepoMarker
    {
        public string Format { get; set; } = "TimeVault";
        public int Version { get; set; } = 1;
        public string JobId { get; set; } = "";
        public string JobName { get; set; } = "";
        public DateTime CreatedUtc { get; set; }
    }
}

public sealed class PruneResult
{
    public int SnapshotsDeleted { get; set; }
    public int ObjectsDeleted { get; set; }
    public long BytesFreed { get; set; }
}

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using TimeVault.Core.Config;
using TimeVault.Core.Security;
using TimeVault.Core.Storage;

namespace TimeVault.Core.Engine;

/// <summary>
/// On-disk layout of a timeline backup (inside target/subfolder), identical on every storage backend:
/// <code>
/// timevault.json                         marker: format version, job, encryption header (if any)
/// lock                                   held during a run
/// objects/ab/abcdef…                     content chunks named by SHA-256 (or HMAC-SHA256 when encrypted)
/// snapshots/20261208-193000.json.gz      full manifest (file list → chunks)
/// snapshots/20261208-193000.summary.json small stats for the timeline list
/// </code>
/// Chunk format: 1 byte R (raw) | B (Brotli) | E (encrypted: AES-GCM of an inner R/B blob).
/// Data is written before the manifest, so an interrupted backup never leaves a broken snapshot.
/// </summary>
public sealed class SnapshotRepository
{
    public const string MarkerFile = "timevault.json";
    private const byte FormatRaw = (byte)'R', FormatBrotli = (byte)'B', FormatEncrypted = (byte)'E';

    public IBackupStorage Storage { get; }
    public RepoMarker Marker { get; private set; }
    private RepoCrypto? _crypto;
    public bool IsEncrypted => Marker.Encryption != null;

    private SnapshotRepository(IBackupStorage storage, RepoMarker marker, RepoCrypto? crypto)
    {
        Storage = storage; Marker = marker; _crypto = crypto;
    }

    public static bool Exists(IBackupStorage storage) => storage.Exists(MarkerFile);

    /// <summary>Opens an existing repository. <paramref name="password"/> is required for encrypted ones.</summary>
    public static SnapshotRepository Open(IBackupStorage storage, string? password)
    {
        if (!storage.Exists(MarkerFile)) throw new FileNotFoundException($"Na cíli {storage.Location} zatím není žádná záloha.");
        var marker = JsonSerializer.Deserialize<RepoMarker>(storage.ReadAllBytes(MarkerFile), Json.Compact)
                     ?? throw new InvalidDataException("Poškozený soubor timevault.json.");
        if (marker.Version > RepoMarker.CurrentVersion)
            throw new InvalidDataException("Zálohu vytvořila novější verze TimeVault – aktualizuj aplikaci.");
        RepoCrypto? crypto = null;
        if (marker.Encryption != null)
        {
            if (string.IsNullOrEmpty(password)) throw new WrongPasswordException();
            crypto = RepoCrypto.Open(marker.Encryption, password);
        }
        return new SnapshotRepository(storage, marker, crypto);
    }

    /// <summary>Opens the repository, creating it on first use. Encryption is decided at creation and can't be switched later.</summary>
    public static SnapshotRepository OpenOrCreate(IBackupStorage storage, BackupJob job, string? password)
    {
        if (Exists(storage))
        {
            var repo = Open(storage, password);
            if (job.Encryption.Enabled && !repo.IsEncrypted)
                throw new InvalidOperationException("Na cíli už je nešifrovaná záloha této úlohy. Šifrování jde zapnout jen pro novou zálohu – zvol jinou podsložku na cíli.");
            return repo;
        }
        var marker = new RepoMarker { JobId = job.Id, JobName = job.Name, CreatedUtc = DateTime.UtcNow };
        RepoCrypto? crypto = null;
        if (job.Encryption.Enabled)
        {
            if (string.IsNullOrEmpty(password)) throw new InvalidOperationException("Šifrování je zapnuté, ale není nastavené heslo.");
            (crypto, marker.Encryption) = RepoCrypto.Create(password);
        }
        storage.WriteAllBytes(MarkerFile, JsonSerializer.SerializeToUtf8Bytes(marker, Json.Options));
        return new SnapshotRepository(storage, marker, crypto);
    }

    /// <summary>Re-wraps the master key with a new password (data stays as is).</summary>
    public void ChangePassword(string oldPassword, string newPassword)
    {
        if (Marker.Encryption == null) throw new InvalidOperationException("Záloha není šifrovaná.");
        var master = RepoCrypto.UnwrapMaster(Marker.Encryption, oldPassword);
        Marker.Encryption = RepoCrypto.Wrap(master, newPassword);
        Storage.WriteAllBytes(MarkerFile, JsonSerializer.SerializeToUtf8Bytes(Marker, Json.Options));
    }

    /// <summary>Puts back the key header from before <see cref="ChangePassword"/>.</summary>
    public void RestoreHeader(EncryptionHeader header)
    {
        Marker.Encryption = header;
        Storage.WriteAllBytes(MarkerFile, JsonSerializer.SerializeToUtf8Bytes(Marker, Json.Options));
    }

    public IDisposable Lock() => Storage.Lock("lock");

    // ---------------- objects ----------------

    private static string ObjectPath(string id) => $"objects/{id[..2]}/{id}";

    public string ChunkId(ReadOnlySpan<byte> data) =>
        _crypto?.ChunkId(data) ?? Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>All stored chunks with their stored size.</summary>
    public Dictionary<string, long> ListObjects()
    {
        var d = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var i in Storage.List("objects", recursive: true))
        {
            var name = i.Path[(i.Path.LastIndexOf('/') + 1)..];
            if (name.Length == 64 && !name.Contains('.')) d[name] = i.Size;
        }
        return d;
    }

    /// <summary>Stores a chunk (caller checks existence). Returns bytes written.</summary>
    public long PutObject(string id, ReadOnlySpan<byte> data, CancellationToken ct = default)
    {
        byte[] blob;
        var compressed = new byte[BrotliEncoder.GetMaxCompressedLength(data.Length)];
        if (BrotliEncoder.TryCompress(data, compressed, out int written, quality: 3, window: 22) && written < data.Length * 0.95)
        {
            blob = new byte[written + 1];
            blob[0] = FormatBrotli;
            compressed.AsSpan(0, written).CopyTo(blob.AsSpan(1));
        }
        else
        {
            blob = new byte[data.Length + 1];
            blob[0] = FormatRaw;
            data.CopyTo(blob.AsSpan(1));
        }
        if (_crypto != null)
        {
            var enc = _crypto.Encrypt(blob);
            blob = new byte[enc.Length + 1];
            blob[0] = FormatEncrypted;
            enc.CopyTo(blob, 1);
        }
        Storage.WriteAllBytes(ObjectPath(id), blob, ct);
        return blob.Length;
    }

    public byte[] GetObject(string id)
    {
        byte[] raw;
        try { raw = Storage.ReadAllBytes(ObjectPath(id)); }
        catch (FileNotFoundException) { throw new InvalidDataException($"Chybí blok dat {id[..12]}… – záloha je neúplná."); }
        var data = DecodeObject(raw, id);
        if (ChunkId(data) != id) throw new InvalidDataException($"Kontrolní součet bloku {id[..12]}… nesouhlasí – data na cíli jsou poškozená.");
        return data;
    }

    private byte[] DecodeObject(byte[] raw, string id)
    {
        if (raw.Length == 0) throw new InvalidDataException($"Poškozený blok {id[..12]}…");
        if (raw[0] == FormatEncrypted)
        {
            if (_crypto == null) throw new InvalidDataException("Blok je šifrovaný, ale záloha nemá klíč.");
            raw = _crypto.Decrypt(raw.AsSpan(1));
            if (raw.Length == 0) throw new InvalidDataException($"Poškozený blok {id[..12]}…");
        }
        else if (_crypto != null) throw new InvalidDataException($"Blok {id[..12]}… není zašifrovaný – možné podvržení dat.");

        if (raw[0] == FormatRaw) return raw[1..];
        if (raw[0] == FormatBrotli)
        {
            using var input = new MemoryStream(raw, 1, raw.Length - 1);
            using var br = new BrotliStream(input, CompressionMode.Decompress);
            using var ms = new MemoryStream();
            br.CopyTo(ms);
            return ms.ToArray();
        }
        throw new InvalidDataException($"Neznámý formát bloku {id[..12]}…");
    }

    // ---------------- snapshots ----------------

    public string NewSnapshotId(DateTime utc)
    {
        var existing = ListSnapshotIds().ToHashSet();
        var baseId = utc.ToString("yyyyMMdd-HHmmss");
        var id = baseId;
        for (int i = 2; existing.Contains(id); i++) id = $"{baseId}-{i}";
        return id;
    }

    private static string ManifestPath(string id) => $"snapshots/{id}.json.gz";
    private static string SummaryPath(string id) => $"snapshots/{id}.summary.json";

    private byte[] Seal(byte[] data)
    {
        if (_crypto == null) return data;
        var enc = _crypto.Encrypt(data);
        var r = new byte[enc.Length + 1];
        r[0] = FormatEncrypted;
        enc.CopyTo(r, 1);
        return r;
    }

    private byte[] Unseal(byte[] data)
    {
        if (data.Length > 0 && data[0] == FormatEncrypted)
        {
            if (_crypto == null) throw new InvalidDataException("Záznam je šifrovaný.");
            return _crypto.Decrypt(data.AsSpan(1));
        }
        if (_crypto != null) throw new InvalidDataException("Záznam zálohy není zašifrovaný – možné podvržení dat.");
        return data;
    }

    public void SaveSnapshot(SnapshotManifest m)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            JsonSerializer.Serialize(gz, m, Json.Compact);
        var summary = new SnapshotSummary { Id = m.Id, CreatedUtc = m.CreatedUtc, Stats = m.Stats, Tag = m.Tag };
        Storage.WriteAllBytes(SummaryPath(m.Id), Seal(JsonSerializer.SerializeToUtf8Bytes(summary, Json.Compact)));
        Storage.WriteAllBytes(ManifestPath(m.Id), Seal(ms.ToArray())); // the manifest appearing = snapshot committed
    }

    /// <summary>Local folder caching snapshot records (they never change once written). Null = always read from the target.</summary>
    public string? ManifestCacheDir { get; set; }

    private string? LocalManifest(string id) => ManifestCacheDir == null ? null : Path.Combine(ManifestCacheDir, id + ".json.gz");

    private byte[] ReadManifestBytes(string id)
    {
        var local = LocalManifest(id);
        if (local != null && File.Exists(local))
        {
            try { return File.ReadAllBytes(local); } catch (IOException) { }
        }
        var raw = Storage.ReadAllBytes(ManifestPath(id));
        if (local != null)
        {
            try { Directory.CreateDirectory(ManifestCacheDir!); File.WriteAllBytes(local + ".tmp", raw); File.Move(local + ".tmp", local, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return raw;
    }

    /// <summary>Removes locally cached records of snapshots that no longer exist on the target.</summary>
    public void CleanManifestCache()
    {
        if (ManifestCacheDir == null || !Directory.Exists(ManifestCacheDir)) return;
        var ids = ListSnapshotIds().ToHashSet(StringComparer.Ordinal);
        foreach (var f in Directory.GetFiles(ManifestCacheDir))
        {
            var name = Path.GetFileName(f);
            if (!name.EndsWith(".json.gz", StringComparison.Ordinal) || !ids.Contains(name[..^".json.gz".Length]))
                try { File.Delete(f); } catch { }
        }
    }

    public SnapshotManifest LoadSnapshot(string id)
    {
        var local = LocalManifest(id);
        if (local != null && File.Exists(local))
        {
            try { return DecodeManifest(id); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException)
            {
                try { File.Delete(local); } catch { } // damaged local copy → read the original from the target
            }
        }
        return DecodeManifest(id);
    }

    private SnapshotManifest DecodeManifest(string id)
    {
        byte[] data;
        try { data = Unseal(ReadManifestBytes(id)); }
        catch (FileNotFoundException) { throw new FileNotFoundException($"Záloha {id} neexistuje."); }
        using var gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        return JsonSerializer.Deserialize<SnapshotManifest>(gz, Json.Compact) ?? throw new InvalidDataException($"Záloha {id} je poškozená.");
    }

    /// <summary>Committed snapshot ids, oldest first.</summary>
    public List<string> ListSnapshotIds() =>
        Storage.List("snapshots", recursive: false)
            .Select(i => i.Path[(i.Path.LastIndexOf('/') + 1)..])
            .Where(n => n.EndsWith(".json.gz", StringComparison.Ordinal))
            .Select(n => n[..^".json.gz".Length])
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

    public List<SnapshotSummary> ListSnapshots()
    {
        var list = new List<SnapshotSummary>();
        foreach (var id in ListSnapshotIds())
        {
            SnapshotSummary? s = null;
            try { s = JsonSerializer.Deserialize<SnapshotSummary>(Unseal(Storage.ReadAllBytes(SummaryPath(id))), Json.Compact); }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException) { }
            if (s == null)
            {
                var m = LoadSnapshot(id);
                s = new SnapshotSummary { Id = id, CreatedUtc = m.CreatedUtc, Stats = m.Stats, Tag = m.Tag };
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
    /// <param name="objects">Known chunk list (from the local record); updated in place. Null = list the target.</param>
    public PruneResult Prune(RetentionPolicy policy, DateTime nowUtc, CancellationToken ct = default, Dictionary<string, long>? objects = null)
    {
        var result = new PruneResult();
        var ids = ListSnapshotIds();
        foreach (var id in Retention.ToDelete(ids, policy, nowUtc))
        {
            Storage.Delete(ManifestPath(id));
            Storage.Delete(SummaryPath(id));
            result.SnapshotsDeleted++;
        }
        if (result.SnapshotsDeleted == 0) return result;

        var referenced = ReferencedChunks(ct);
        foreach (var (id, size) in (objects ?? ListObjects()).ToList())
        {
            ct.ThrowIfCancellationRequested();
            if (referenced.Contains(id)) continue;
            try { Storage.Delete(ObjectPath(id)); result.ObjectsDeleted++; result.BytesFreed += size; objects?.Remove(id); } catch { }
        }
        return result;
    }

    public HashSet<string> ReferencedChunks(CancellationToken ct = default)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ListSnapshotIds())
        {
            ct.ThrowIfCancellationRequested();
            foreach (var f in LoadSnapshot(id).Files) foreach (var c in f.Chunks) referenced.Add(c);
        }
        return referenced;
    }

    /// <summary>Total space used by the repository (chunks + snapshot records).</summary>
    public long StoredBytes() => Storage.List("", recursive: true).Sum(i => i.Size);

    // ---------------- verification ----------------

    private bool StillCorrupt(string id)
    {
        try { GetObject(id); return false; }
        catch (InvalidDataException) { return true; }
        catch (IOException) { return false; }
    }

    /// <summary>
    /// Checks that every snapshot can be read, every referenced chunk exists, and re-reads + checksums
    /// <paramref name="readPercent"/> % of the chunks (random sample). With <paramref name="quarantine"/> a damaged chunk
    /// is moved to corrupt/, so the next backup sees it as missing and uploads it again from the source.
    /// </summary>
    public VerifyResult Verify(int readPercent, IProgress<BackupProgress>? progress, CancellationToken ct, bool quarantine = false)
    {
        var r = new VerifyResult();
        var objects = ListObjects();
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        var ids = ListSnapshotIds();
        for (int i = 0; i < ids.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new BackupProgress(0.2 * i / Math.Max(1, ids.Count), $"Kontroluji záznam {ids[i]}"));
            try
            {
                foreach (var f in LoadSnapshot(ids[i]).Files)
                foreach (var c in f.Chunks)
                    if (referenced.Add(c) && !objects.ContainsKey(c)) r.Missing.Add($"{ids[i]}: {f.Path}");
                r.SnapshotsChecked++;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
            {
                r.Problems.Add($"Záznam {ids[i]} nejde přečíst: {ex.Message}");
            }
        }
        r.ChunksTotal = referenced.Count;
        r.Unreferenced = objects.Keys.Count(k => !referenced.Contains(k));

        if (readPercent > 0)
        {
            var sample = referenced.Where(objects.ContainsKey).OrderBy(_ => Random.Shared.Next())
                .Take((int)Math.Ceiling(referenced.Count * readPercent / 100.0)).ToList();
            for (int i = 0; i < sample.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (i % 16 == 0) progress?.Report(new BackupProgress(0.2 + 0.8 * i / sample.Count, $"Čtu data {i}/{sample.Count}"));
                try { GetObject(sample[i]); r.ChunksRead++; r.BytesRead += objects[sample[i]]; }
                catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException)
                {
                    r.Corrupt.Add(ex.Message);
                    if (quarantine && ex is InvalidDataException && StillCorrupt(sample[i]))
                        try { Storage.Move(ObjectPath(sample[i]), "corrupt/" + sample[i]); r.Quarantined++; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        return r;
    }
}

public sealed class RepoMarker
{
    public const int CurrentVersion = 2;
    public string Format { get; set; } = "TimeVault";
    public int Version { get; set; } = CurrentVersion;
    public string JobId { get; set; } = "";
    public string JobName { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public EncryptionHeader? Encryption { get; set; }
}

public sealed class PruneResult
{
    public int SnapshotsDeleted { get; set; }
    public int ObjectsDeleted { get; set; }
    public long BytesFreed { get; set; }
}

public sealed class VerifyResult
{
    public int SnapshotsChecked { get; set; }
    public int ChunksTotal { get; set; }
    public int ChunksRead { get; set; }
    public long BytesRead { get; set; }
    public int Unreferenced { get; set; }
    public int Quarantined { get; set; }
    public List<string> Missing { get; } = new();
    public List<string> Corrupt { get; } = new();
    public List<string> Problems { get; } = new();
    public bool Ok => Missing.Count == 0 && Corrupt.Count == 0 && Problems.Count == 0;

    public string Message => Ok
        ? $"Záloha je v pořádku: {SnapshotsChecked} záznamů, {ChunksTotal} bloků, přečteno a ověřeno {ChunksRead} ({Format.Bytes(BytesRead)})."
        : $"Nalezeny problémy: chybějící data {Missing.Count}, poškozené bloky {Corrupt.Count}, nečitelné záznamy {Problems.Count}."
          + (Quarantined > 0 ? " Poškozené bloky další záloha nahraje znovu, pokud jsou soubory pořád ve zdroji." : "");
}

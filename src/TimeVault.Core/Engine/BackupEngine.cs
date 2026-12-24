using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using TimeVault.Core.Config;
using TimeVault.Core.Scheduling;
using TimeVault.Core.Storage;

namespace TimeVault.Core.Engine;

public sealed record BackupProgress(double Fraction, string? CurrentItem, double? BytesPerSecond = null);

/// <summary>Everything one backup run of one job to one target needs.</summary>
public sealed class BackupContext
{
    public required BackupJob Job { get; init; }
    /// <summary>Storage already scoped to the job's subfolder on the target.</summary>
    public required IBackupStorage Storage { get; init; }
    /// <summary>Folder to read from – the job's source, or the same folder inside a VSS shadow copy.</summary>
    public string? SourceRoot { get; init; }
    public bool FromShadowCopy { get; init; }
    public string? RepoPassword { get; init; }
    public string? Tag { get; init; }
    public IProgress<BackupProgress>? Progress { get; init; }
    public CancellationToken Cancel { get; init; }
    public DateTime NowUtc { get; init; } = DateTime.UtcNow;
    /// <summary>Local folder with the record of this job's data on this target (null = always list the target).</summary>
    public string? CacheDir { get; init; }

    public string Source => SourceRoot ?? Job.SourcePath;
}

public sealed class BackupOutcome
{
    public RunResult Result { get; set; }
    public string Message { get; set; } = "";
    public SnapshotStats Stats { get; set; } = new();
    public string? SnapshotId { get; set; }
    public List<string> Warnings { get; } = new();
    /// <summary>Space used on the target by this job after the run.</summary>
    public long StoredBytesTotal { get; set; }
    public int SnapshotCount { get; set; }
    public StorageSpace? Space { get; set; }
    /// <summary>How the target content was determined: true = from the local record (fast), false = listed on the target.</summary>
    public bool UsedLocalCache { get; set; }
}

public static class BackupEngine
{
    private static readonly FileStreamOptions ReadShared = new()
    {
        Mode = FileMode.Open,
        Access = FileAccess.Read,
        Share = FileShare.ReadWrite | FileShare.Delete,
        Options = FileOptions.SequentialScan,
        BufferSize = 1 << 16,
    };

    public static BackupOutcome Run(BackupContext ctx) =>
        ctx.Job.Mode == BackupMode.Timeline ? RunTimeline(ctx) : RunMirror(ctx);

    private static ScanResult ScanSource(BackupContext ctx, BackupOutcome outcome)
    {
        ctx.Progress?.Report(new BackupProgress(0, "Prohledávám složku…"));
        var scan = FileScanner.Scan(ctx.Source, new ExcludeMatcher(ctx.Job.Excludes), ctx.Cancel);
        outcome.Warnings.AddRange(scan.Warnings);
        if (ctx.Job.MaxFileSizeMB > 0)
        {
            long max = ctx.Job.MaxFileSizeMB * 1024L * 1024L;
            foreach (var f in scan.Files.Where(f => f.Size > max)) scan.TooBig.Add(f.RelativePath);
            outcome.Stats.SkippedFiles += scan.Files.RemoveAll(f => f.Size > max);
        }
        outcome.Stats.SkippedFiles += scan.SkippedOnlineOnly;
        return scan;
    }

    /// <summary>Progress with a smoothed transfer speed.</summary>
    private sealed class Meter(BackupContext ctx, long total)
    {
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private long _done;
        private long _transferred;
        public void Done(long bytes) => _done += bytes;
        public void Transferred(long bytes) => _transferred += bytes;
        public void Report(string? item)
        {
            var secs = _sw.Elapsed.TotalSeconds;
            ctx.Progress?.Report(new BackupProgress(Math.Min(1, _done / (double)Math.Max(1, total)), item,
                secs > 2 ? _transferred / secs : null));
        }
    }

    // =====================================================================================
    // Timeline
    // =====================================================================================

    public static BackupOutcome RunTimeline(BackupContext ctx)
    {
        var sw = Stopwatch.StartNew();
        var job = ctx.Job;
        var ct = ctx.Cancel;
        var outcome = new BackupOutcome();
        var repo = SnapshotRepository.OpenOrCreate(ctx.Storage, job, ctx.RepoPassword);
        using var _ = repo.Lock();

        var cache = ctx.CacheDir == null ? null : new LocalCache(ctx.CacheDir);
        repo.ManifestCacheDir = cache?.ManifestDir;

        var scan = ScanSource(ctx, outcome);
        var previous = repo.LoadLatest();
        var prevByPath = previous?.Files.ToDictionary(f => f.Path, StringComparer.Ordinal) ?? new();

        // What is on the target: local record when still valid, otherwise list the target (slow over network).
        Dictionary<string, long> objects;
        DateTime lastFullCheck;
        var cached = cache?.Load<TimelineCacheRecord>("timeline");
        if (cached != null && LocalCache.IsUsable(cached.Token, LocalCache.ReadToken(repo.Storage, LocalCache.TokenFile), cached.LastFullCheckUtc, job, ctx.NowUtc))
        {
            objects = new Dictionary<string, long>(cached.Objects, StringComparer.Ordinal);
            lastFullCheck = cached.LastFullCheckUtc;
            outcome.UsedLocalCache = true;
        }
        else
        {
            ctx.Progress?.Report(new BackupProgress(0, "Kontroluji, co už je na cíli…"));
            objects = repo.ListObjects();
            lastFullCheck = ctx.NowUtc;
        }
        cache?.Invalidate("timeline"); // re-written only when this run finishes cleanly
        var known = objects.Keys.ToHashSet(StringComparer.Ordinal);

        var manifest = new SnapshotManifest
        {
            JobId = job.Id,
            JobName = job.Name,
            CreatedUtc = ctx.NowUtc,
            SourcePath = job.SourcePath,
            Directories = scan.Directories,
            Tag = ctx.Tag,
            ShadowCopy = ctx.FromShadowCopy,
        };
        var stats = manifest.Stats;
        stats.SkippedFiles = outcome.Stats.SkippedFiles;
        var meter = new Meter(ctx, scan.TotalBytes);
        var watch = new TargetWatch(repo.Storage, "alive");

        foreach (var file in scan.Files)
        {
            ct.ThrowIfCancellationRequested();
            prevByPath.TryGetValue(file.RelativePath, out var prev);

            // Fast path: unchanged size + timestamp and all chunks still present → reuse without reading.
            if (prev != null && prev.Size == file.Size && prev.ModifiedUtc == file.ModifiedUtc && prev.Chunks.All(known.Contains))
            {
                manifest.Files.Add(prev);
                meter.Done(file.Size);
                continue;
            }

            meter.Report(file.RelativePath);
            var entry = new SnapshotEntry { Path = file.RelativePath, Size = 0, ModifiedUtc = file.ModifiedUtc, Attributes = file.Attributes };
            try
            {
                using var fs = new FileStream(file.FullPath, ReadShared);
                Chunker.Split(fs, chunk =>
                {
                    var id = repo.ChunkId(chunk.Span);
                    if (!known.Contains(id))
                    {
                        long written = repo.PutObject(id, chunk.Span, ct);
                        known.Add(id);
                        objects[id] = written;
                        stats.StoredBytes += written;
                        stats.NewChunks++;
                        meter.Transferred(written);
                    }
                    entry.Chunks.Add(id);
                    entry.Size += chunk.Length;
                    meter.Done(chunk.Length);
                    meter.Report(file.RelativePath);
                }, ct);
                manifest.Files.Add(entry);
                watch.Ok();
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                if (!Directory.Exists(ctx.Source)) throw new DirectoryNotFoundException($"Zdrojová složka zmizela: {job.SourcePath}");
                watch.Failed(ex); // target gone → abort instead of thousands of warnings
                if (prev != null)
                {
                    manifest.Files.Add(prev); // keep the last good version rather than losing the file
                    outcome.Warnings.Add($"{file.RelativePath}: nelze přečíst ({ex.Message}) – ponechána předchozí verze.");
                }
                else outcome.Warnings.Add($"{file.RelativePath}: nelze přečíst ({ex.Message}) – přeskočeno.");
                meter.Done(file.Size);
            }
        }

        // Unreadable folders and cloud placeholders still exist → carry their last backed-up version over.
        if (previous != null && (scan.UnreadableDirs.Count > 0 || scan.OnlineOnly.Count > 0))
        {
            var have = manifest.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
            manifest.Files.AddRange(previous.Files.Where(f => !have.Contains(f.Path) && scan.StillInSource(f.Path)));
            manifest.Files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            manifest.Directories = manifest.Directories.Union(previous.Directories.Where(scan.StillInSource)).OrderBy(d => d, StringComparer.Ordinal).ToList();
        }

        // Change statistics vs previous snapshot
        var currentPaths = new HashSet<string>(manifest.Files.Select(f => f.Path), StringComparer.Ordinal);
        foreach (var f in manifest.Files)
        {
            if (!prevByPath.TryGetValue(f.Path, out var p)) stats.Added++;
            else if (!p.SameContentAs(f)) stats.Modified++;
        }
        stats.Deleted = prevByPath.Keys.Count(p => !currentPaths.Contains(p));
        stats.FileCount = manifest.Files.Count;
        stats.DirectoryCount = manifest.Directories.Count;
        stats.TotalBytes = manifest.Files.Sum(f => f.Size);
        stats.Warnings = outcome.Warnings.Count;

        bool dirsChanged = previous == null || !previous.Directories.SequenceEqual(manifest.Directories);
        bool noChanges = previous != null && stats.Added == 0 && stats.Modified == 0 && stats.Deleted == 0 && !dirsChanged;

        if (noChanges && job.Conditions.SkipIfNoChanges && ctx.Tag == null)
        {
            stats.DurationSeconds = sw.Elapsed.TotalSeconds;
            outcome.Stats = stats;
            outcome.Result = outcome.Warnings.Count > 0 ? RunResult.Warning : RunResult.NoChanges;
            outcome.Message = "Beze změn – nová záloha nebyla potřeba." + WarnSuffix(outcome);
            FinishTimeline(repo, cache, objects, lastFullCheck, outcome);
            return outcome;
        }

        ctx.Progress?.Report(new BackupProgress(1, "Ukládám záznam zálohy…"));
        manifest.Id = repo.NewSnapshotId(ctx.NowUtc);
        stats.DurationSeconds = sw.Elapsed.TotalSeconds;
        repo.SaveSnapshot(manifest);
        outcome.SnapshotId = manifest.Id;

        ctx.Progress?.Report(new BackupProgress(1, "Mažu staré zálohy…"));
        var prune = repo.Prune(job.Retention, ctx.NowUtc, ct, objects);

        outcome.Stats = stats;
        outcome.Result = outcome.Warnings.Count > 0 ? RunResult.Warning : RunResult.Success;
        outcome.Message = $"Záloha {manifest.Id}: +{stats.Added} ~{stats.Modified} −{stats.Deleted}, zapsáno {Format.Bytes(stats.StoredBytes)}"
                          + (prune.SnapshotsDeleted > 0 ? $", smazáno {prune.SnapshotsDeleted} starých záloh ({Format.Bytes(prune.BytesFreed)})" : "")
                          + WarnSuffix(outcome);
        FinishTimeline(repo, cache, objects, lastFullCheck, outcome);
        return outcome;
    }

    private static void FinishTimeline(SnapshotRepository repo, LocalCache? cache, Dictionary<string, long> objects, DateTime lastFullCheck, BackupOutcome o)
    {
        try
        {
            var snapshots = repo.Storage.List("snapshots", recursive: false).ToList();
            o.StoredBytesTotal = objects.Values.Sum() + snapshots.Sum(s => s.Size);
            o.SnapshotCount = snapshots.Count(s => s.Path.EndsWith(".json.gz", StringComparison.Ordinal));
            o.Space = repo.Storage.GetSpace();
            if (cache != null)
            {
                var token = LocalCache.WriteToken(repo.Storage, LocalCache.TokenFile);
                cache.Save("timeline", new TimelineCacheRecord { Token = token, LastFullCheckUtc = lastFullCheck, Objects = objects });
                repo.CleanManifestCache();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* statistics / cache are best effort */ }
    }

    // =====================================================================================
    // Mirror
    // =====================================================================================

    public const string MirrorMetaDir = ".timevault";
    private const string MirrorIndex = MirrorMetaDir + "/mirror-index.json.gz";
    private const string MirrorToken = MirrorMetaDir + "/" + LocalCache.TokenFile;

    private sealed class MirrorEntry
    {
        public long Size { get; set; }
        public DateTime ModifiedUtc { get; set; }
    }

    public static BackupOutcome RunMirror(BackupContext ctx)
    {
        var sw = Stopwatch.StartNew();
        var job = ctx.Job;
        var ct = ctx.Cancel;
        var storage = ctx.Storage;
        var outcome = new BackupOutcome();
        var stats = outcome.Stats;
        using var _ = storage.Lock(MirrorMetaDir + "/lock");

        var scan = ScanSource(ctx, outcome);
        var excludes = new ExcludeMatcher(job.Excludes);
        // A timeline lives here (the job was switched to mirror) – its data would look like "deleted files".
        if (storage.Exists(SnapshotRepository.MarkerFile) && !scan.Files.Any(f => f.RelativePath == SnapshotRepository.MarkerFile))
            throw new InvalidOperationException("Ve složce na cíli je časová linka. Zrcadlo by ji smazalo, proto se nespustilo – nastav záloze jinou podsložku na cíli.");

        var cache = ctx.CacheDir == null ? null : new LocalCache(ctx.CacheDir);
        var cached = cache?.Load<MirrorCacheRecord>("mirror");
        Dictionary<string, MirrorEntry> index;
        var remote = new Dictionary<string, StorageItem>(StringComparer.OrdinalIgnoreCase);
        DateTime lastFullCheck;
        if (cached != null && LocalCache.IsUsable(cached.Token, LocalCache.ReadToken(storage, MirrorToken), cached.LastFullCheckUtc, job, ctx.NowUtc))
        {
            index = new(StringComparer.OrdinalIgnoreCase);
            foreach (var (p, it) in cached.Files)
            {
                remote[p] = new StorageItem(p, it.Size, it.ModifiedUtc);
                if (it.SourceModifiedUtc is DateTime sm) index[p] = new MirrorEntry { Size = it.Size, ModifiedUtc = sm };
            }
            lastFullCheck = cached.LastFullCheckUtc;
            outcome.UsedLocalCache = true;
        }
        else
        {
            ctx.Progress?.Report(new BackupProgress(0, "Kontroluji, co už je na cíli…"));
            index = storage.SupportsModifiedTime ? new(StringComparer.OrdinalIgnoreCase) : LoadMirrorIndex(storage);
            foreach (var i in storage.List("", recursive: true))
                if (!i.Path.StartsWith(MirrorMetaDir + "/", StringComparison.Ordinal)) remote.TryAdd(i.Path, i);
            lastFullCheck = ctx.NowUtc;
        }
        cache?.Invalidate("mirror"); // re-written only when this run finishes cleanly

        bool Same(ScannedFile f)
        {
            if (!remote.TryGetValue(f.RelativePath, out var r) || r.Size != f.Size) return false;
            if (storage.SupportsModifiedTime && r.ModifiedUtc is DateTime m) return Math.Abs((m - f.ModifiedUtc).TotalSeconds) <= 2;
            return index.TryGetValue(f.RelativePath, out var e) && e.Size == f.Size && e.ModifiedUtc == f.ModifiedUtc;
        }

        var meter = new Meter(ctx, scan.TotalBytes);
        var lastSave = Stopwatch.StartNew();
        var watch = new TargetWatch(storage, MirrorMetaDir + "/alive");
        foreach (var file in scan.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!Same(file))
            {
                meter.Report(file.RelativePath);
                try
                {
                    using (var fs = new FileStream(file.FullPath, ReadShared))
                        storage.Write(file.RelativePath, fs, ct);
                    storage.SetModified(file.RelativePath, file.ModifiedUtc);
                    index[file.RelativePath] = new MirrorEntry { Size = file.Size, ModifiedUtc = file.ModifiedUtc };
                    stats.StoredBytes += file.Size;
                    meter.Transferred(file.Size);
                    if (remote.ContainsKey(file.RelativePath)) stats.Modified++; else stats.Added++;
                    remote[file.RelativePath] = new StorageItem(file.RelativePath, file.Size, storage.SupportsModifiedTime ? file.ModifiedUtc : null);
                    watch.Ok();
                }
                catch (Exception ex) when (IsFileError(ex))
                {
                    if (!Directory.Exists(ctx.Source)) throw new DirectoryNotFoundException($"Zdrojová složka zmizela: {job.SourcePath}");
                    watch.Failed(ex);
                    outcome.Warnings.Add($"{file.RelativePath}: nelze zkopírovat ({ex.Message}).");
                }
                if (!storage.SupportsModifiedTime && lastSave.Elapsed > TimeSpan.FromMinutes(2)) { SaveMirrorIndex(storage, index); lastSave.Restart(); }
            }
            else index[file.RelativePath] = new MirrorEntry { Size = file.Size, ModifiedUtc = file.ModifiedUtc };
            meter.Done(file.Size);
        }

        // Files deleted in the source
        var sourcePaths = new HashSet<string>(scan.Files.Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
        var gone = remote.Keys.Where(p => !sourcePaths.Contains(p) && !scan.StillInSource(p) && !scan.TooBig.Contains(p) && !excludes.IsExcludedWithParents(p)).ToList();
        if (scan.Files.Count == 0 && gone.Count > 0 && job.MirrorDeleteMode != MirrorDeleteMode.Keep)
        {
            // unmounted disk, failed sync, wrong folder… – never wipe the whole backup because of it
            outcome.Warnings.Add($"Zdrojová složka je prázdná – {gone.Count} souborů na cíli zůstalo beze změny.");
            gone.Clear();
        }
        if (job.MirrorDeleteMode != MirrorDeleteMode.Keep && gone.Count > 0)
        {
            ctx.Progress?.Report(new BackupProgress(1, "Zpracovávám smazané soubory…"));
            var archive = $"{MirrorMetaDir}/deleted/{ctx.NowUtc.ToLocalTime():yyyy-MM-dd}";
            foreach (var p in gone)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (job.MirrorDeleteMode == MirrorDeleteMode.Archive) storage.Move(p, archive + "/" + p);
                    else storage.Delete(p);
                    index.Remove(p);
                    remote.Remove(p);
                    stats.Deleted++;
                }
                catch (Exception ex) when (IsFileError(ex)) { watch.Failed(ex); outcome.Warnings.Add($"{p}: nelze odstranit z cíle ({ex.Message})."); }
            }
        }
        foreach (var p in index.Keys.Where(p => !remote.ContainsKey(p)).ToList()) index.Remove(p);

        // Clean the archive of deleted files
        if (job.MirrorArchiveDays > 0)
        {
            var limit = DateTime.Today.AddDays(-job.MirrorArchiveDays);
            foreach (var item in storage.List(MirrorMetaDir + "/deleted", recursive: true).ToList())
            {
                var parts = item.Path.Split('/');
                if (parts.Length > 3 && DateTime.TryParseExact(parts[2], "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var day) && day < limit)
                    try { storage.Delete(item.Path); } catch { }
            }
        }

        if (!storage.SupportsModifiedTime) SaveMirrorIndex(storage, index);

        stats.FileCount = scan.Files.Count;
        stats.DirectoryCount = scan.Directories.Count;
        stats.TotalBytes = scan.TotalBytes;
        stats.Warnings = outcome.Warnings.Count;
        stats.DurationSeconds = sw.Elapsed.TotalSeconds;

        bool changed = stats.Added + stats.Modified + stats.Deleted > 0;
        outcome.Result = outcome.Warnings.Count > 0 ? RunResult.Warning : changed ? RunResult.Success : RunResult.NoChanges;
        outcome.Message = (changed
            ? $"Zrcadlo: +{stats.Added} ~{stats.Modified} −{stats.Deleted}, přeneseno {Format.Bytes(stats.StoredBytes)}"
            : "Zrcadlo je aktuální – beze změn.") + WarnSuffix(outcome);
        try
        {
            outcome.StoredBytesTotal = remote.Values.Sum(i => i.Size);
            outcome.Space = storage.GetSpace();
            if (cache != null)
            {
                var token = LocalCache.WriteToken(storage, MirrorToken);
                var record = new MirrorCacheRecord { Token = token, LastFullCheckUtc = lastFullCheck };
                foreach (var (p, r) in remote)
                    record.Files[p] = new MirrorCacheItem
                    {
                        Size = r.Size,
                        ModifiedUtc = r.ModifiedUtc,
                        SourceModifiedUtc = index.TryGetValue(p, out var e) ? e.ModifiedUtc : null,
                    };
                cache.Save("mirror", record);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return outcome;
    }

    private static Dictionary<string, MirrorEntry> LoadMirrorIndex(IBackupStorage s)
    {
        try
        {
            if (!s.Exists(MirrorIndex)) return new(StringComparer.OrdinalIgnoreCase);
            using var gz = new GZipStream(new MemoryStream(s.ReadAllBytes(MirrorIndex)), CompressionMode.Decompress);
            var d = JsonSerializer.Deserialize<Dictionary<string, MirrorEntry>>(gz, Json.Compact);
            return d == null ? new(StringComparer.OrdinalIgnoreCase) : new(d, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException) { return new(StringComparer.OrdinalIgnoreCase); }
    }

    private static void SaveMirrorIndex(IBackupStorage s, Dictionary<string, MirrorEntry> index)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            JsonSerializer.Serialize(gz, index, Json.Compact);
        s.WriteAllBytes(MirrorIndex, ms.ToArray());
    }

    /// <summary>Lists what is in a mirror right now, as browse items (for restore from non-filesystem targets).</summary>
    public static List<BrowseItem> BrowseMirror(IBackupStorage storage, string? folder) =>
        BrowseMirror(storage.List(StorageExtensions.Norm(folder), recursive: true), folder);

    /// <summary>Mirror content from the local record when it is still valid, otherwise null.</summary>
    public static List<StorageItem>? CachedMirrorItems(IBackupStorage storage, string cacheDir)
    {
        var c = new LocalCache(cacheDir).Load<MirrorCacheRecord>("mirror");
        if (c == null || c.Token.Length == 0 || c.Token != LocalCache.ReadToken(storage, MirrorToken)) return null;
        return c.Files.Select(f => new StorageItem(f.Key, f.Value.Size, f.Value.ModifiedUtc ?? f.Value.SourceModifiedUtc)).ToList();
    }

    public static List<BrowseItem> BrowseMirror(IEnumerable<StorageItem> items, string? folder)
    {
        folder = StorageExtensions.Norm(folder);
        var prefix = folder.Length == 0 ? "" : folder + "/";
        var dirs = new SortedDictionary<string, BrowseItem>(StringComparer.OrdinalIgnoreCase);
        var files = new List<BrowseItem>();
        foreach (var i in items)
        {
            if (i.Path.StartsWith(MirrorMetaDir + "/", StringComparison.Ordinal) || !i.Path.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rest = i.Path[prefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash >= 0)
            {
                var name = rest[..slash];
                if (!dirs.TryGetValue(name, out var d)) dirs[name] = d = new BrowseItem { Name = name, Path = prefix + name, IsDirectory = true };
                d.Size += i.Size;
            }
            else files.Add(new BrowseItem { Name = rest, Path = i.Path, Size = i.Size, ModifiedUtc = i.ModifiedUtc });
        }
        return dirs.Values.Concat(files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    internal static bool IsFileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException && ex is not OperationCanceledException && ex is not StorageLockedException;

    private static string WarnSuffix(BackupOutcome o) => o.Warnings.Count > 0 ? $" ({o.Warnings.Count} upozornění)" : "";
}

public static class Format
{
    public static string Bytes(long b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{b} B" : $"{v:0.#} {u[i]}";
    }

    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} s" : $"{t.Seconds} s";
}

/// <summary>
/// Tells a problem with one file from a lost target (network dropped, VPN disconnected, disk unplugged).
/// On a network-looking error, or after many failures in a row, it probes the target; when the probe
/// fails the run is aborted with <see cref="TargetUnavailableException"/> so the service can reconnect
/// (possibly through another address) instead of logging every remaining file as a warning.
/// </summary>
internal sealed class TargetWatch(IBackupStorage storage, string probePath)
{
    private int _consecutive;
    public void Ok() => _consecutive = 0;

    public void Failed(Exception ex)
    {
        _consecutive++;
        if (!LooksLikeLostConnection(ex) && _consecutive % 20 != 0) return;
        if (!Alive()) throw new TargetUnavailableException($"Cíl se během zálohy odpojil ({ex.Message})", ex);
    }

    private bool Alive()
    {
        try { storage.WriteAllBytes(probePath, new byte[] { 1 }); return true; }
        catch (Exception e) when (e is not OperationCanceledException) { return false; }
    }

    // ERROR_BAD_NETPATH, ERROR_UNEXP_NET_ERR, ERROR_NETNAME_DELETED, ERROR_BAD_NET_NAME, ERROR_SEM_TIMEOUT,
    // ERROR_NETWORK_UNREACHABLE, ERROR_HOST_UNREACHABLE, ERROR_CONNECTION_ABORTED, ERROR_NOT_CONNECTED, ERROR_DEVICE_NOT_CONNECTED
    private static readonly HashSet<int> NetCodes = new() { 53, 59, 64, 67, 121, 1231, 1232, 1236, 2250, 1167 };

    internal static bool LooksLikeLostConnection(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is TargetUnavailableException or System.Net.Sockets.SocketException or System.Net.Http.HttpRequestException) return true;
            if (e is IOException && NetCodes.Contains(e.HResult & 0xFFFF)) return true;
        }
        return false;
    }
}

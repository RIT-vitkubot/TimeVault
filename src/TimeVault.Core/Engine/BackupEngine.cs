using System.Diagnostics;
using TimeVault.Core.Config;

namespace TimeVault.Core.Engine;

public sealed record BackupProgress(double Fraction, string? CurrentItem);

public sealed class BackupOutcome
{
    public RunResult Result { get; set; }
    public string Message { get; set; } = "";
    public SnapshotStats Stats { get; set; } = new();
    public string? SnapshotId { get; set; }
    public List<string> Warnings { get; } = new();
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

    public static BackupOutcome Run(BackupJob job, string targetRoot, IProgress<BackupProgress>? progress = null, CancellationToken ct = default, DateTime? nowUtc = null)
    {
        var destination = Path.Combine(targetRoot, job.EffectiveSubfolder);
        return job.Mode == BackupMode.Timeline
            ? RunTimeline(job, destination, progress, ct, nowUtc ?? DateTime.UtcNow)
            : RunMirror(job, destination, progress, ct);
    }

    // =====================================================================================
    // Timeline
    // =====================================================================================

    public static BackupOutcome RunTimeline(BackupJob job, string repoRoot, IProgress<BackupProgress>? progress, CancellationToken ct, DateTime nowUtc)
    {
        var sw = Stopwatch.StartNew();
        var outcome = new BackupOutcome();
        var repo = new SnapshotRepository(repoRoot);
        repo.EnsureCreated(job);
        using var _ = repo.Lock();

        progress?.Report(new BackupProgress(0, "Prohledávám složku…"));
        var scan = FileScanner.Scan(job.SourcePath, new ExcludeMatcher(job.Excludes), ct);
        outcome.Warnings.AddRange(scan.Warnings);

        var previous = repo.LoadLatest();
        var prevByPath = previous?.Files.ToDictionary(f => f.Path, StringComparer.Ordinal) ?? new();
        var known = repo.ListObjects();

        var manifest = new SnapshotManifest
        {
            JobId = job.Id,
            JobName = job.Name,
            CreatedUtc = nowUtc,
            SourcePath = job.SourcePath,
            Directories = scan.Directories,
        };
        var stats = manifest.Stats;
        long totalBytes = Math.Max(1, scan.TotalBytes), doneBytes = 0;

        foreach (var file in scan.Files)
        {
            ct.ThrowIfCancellationRequested();
            prevByPath.TryGetValue(file.RelativePath, out var prev);

            // Fast path: unchanged size + timestamp and all chunks still present → reuse without reading.
            if (prev != null && prev.Size == file.Size && prev.ModifiedUtc == file.ModifiedUtc && prev.Chunks.All(known.Contains))
            {
                manifest.Files.Add(prev);
                doneBytes += file.Size;
                continue;
            }

            progress?.Report(new BackupProgress(doneBytes / (double)totalBytes, file.RelativePath));
            var entry = new SnapshotEntry { Path = file.RelativePath, Size = 0, ModifiedUtc = file.ModifiedUtc, Attributes = file.Attributes };
            try
            {
                using var fs = new FileStream(file.FullPath, ReadShared);
                Chunker.Split(fs, chunk =>
                {
                    var hash = SnapshotRepository.Hash(chunk.Span);
                    if (known.Add(hash))
                    {
                        long written = repo.PutObject(hash, chunk.Span);
                        stats.StoredBytes += written;
                        if (written > 0) stats.NewChunks++;
                    }
                    entry.Chunks.Add(hash);
                    entry.Size += chunk.Length;
                    doneBytes += chunk.Length;
                    progress?.Report(new BackupProgress(Math.Min(1, doneBytes / (double)totalBytes), file.RelativePath));
                }, ct);
                manifest.Files.Add(entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not OperationCanceledException)
            {
                if (ex is DirectoryNotFoundException && !Directory.Exists(job.SourcePath)) throw;
                if (prev != null)
                {
                    manifest.Files.Add(prev); // keep the last good version rather than losing the file
                    outcome.Warnings.Add($"{file.RelativePath}: nelze přečíst ({ex.Message}) – ponechána předchozí verze.");
                }
                else outcome.Warnings.Add($"{file.RelativePath}: nelze přečíst ({ex.Message}) – přeskočeno.");
                doneBytes += file.Size;
            }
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

        if (noChanges && job.Conditions.SkipIfNoChanges)
        {
            stats.DurationSeconds = sw.Elapsed.TotalSeconds;
            outcome.Stats = stats;
            outcome.Result = outcome.Warnings.Count > 0 ? RunResult.Warning : RunResult.NoChanges;
            outcome.Message = "Beze změn – nová záloha nebyla potřeba." + WarnSuffix(outcome);
            return outcome;
        }

        progress?.Report(new BackupProgress(1, "Ukládám záznam zálohy…"));
        manifest.Id = repo.NewSnapshotId(nowUtc);
        stats.DurationSeconds = sw.Elapsed.TotalSeconds;
        repo.SaveSnapshot(manifest);
        outcome.SnapshotId = manifest.Id;

        progress?.Report(new BackupProgress(1, "Mažu staré zálohy…"));
        var prune = repo.Prune(job.KeepSnapshots, job.KeepDays, nowUtc, ct);

        outcome.Stats = stats;
        outcome.Result = outcome.Warnings.Count > 0 ? RunResult.Warning : RunResult.Success;
        outcome.Message = $"Záloha {manifest.Id}: +{stats.Added} ~{stats.Modified} −{stats.Deleted}, zapsáno {Format.Bytes(stats.StoredBytes)}"
                          + (prune.SnapshotsDeleted > 0 ? $", smazáno {prune.SnapshotsDeleted} starých záloh ({Format.Bytes(prune.BytesFreed)})" : "")
                          + WarnSuffix(outcome);
        return outcome;
    }

    // =====================================================================================
    // Mirror
    // =====================================================================================

    public static BackupOutcome RunMirror(BackupJob job, string destRoot, IProgress<BackupProgress>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var outcome = new BackupOutcome();
        var stats = outcome.Stats;
        Directory.CreateDirectory(destRoot);

        progress?.Report(new BackupProgress(0, "Prohledávám složku…"));
        var excludes = new ExcludeMatcher(job.Excludes);
        var scan = FileScanner.Scan(job.SourcePath, excludes, ct);
        outcome.Warnings.AddRange(scan.Warnings);

        foreach (var d in scan.Directories) Directory.CreateDirectory(FileScanner.ToNative(destRoot, d));

        long totalBytes = Math.Max(1, scan.TotalBytes), doneBytes = 0;
        foreach (var file in scan.Files)
        {
            ct.ThrowIfCancellationRequested();
            var dest = FileScanner.ToNative(destRoot, file.RelativePath);
            var di = new FileInfo(dest);
            bool existed = di.Exists;
            bool same = existed && di.Length == file.Size && Math.Abs((di.LastWriteTimeUtc - file.ModifiedUtc).TotalSeconds) <= 2;
            if (!same)
            {
                progress?.Report(new BackupProgress(doneBytes / (double)totalBytes, file.RelativePath));
                try
                {
                    CopyFile(file.FullPath, dest, file.ModifiedUtc, ct);
                    stats.StoredBytes += file.Size;
                    if (existed) stats.Modified++; else stats.Added++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not OperationCanceledException)
                {
                    outcome.Warnings.Add($"{file.RelativePath}: nelze zkopírovat ({ex.Message}).");
                }
            }
            doneBytes += file.Size;
        }

        if (job.MirrorDeletes)
        {
            progress?.Report(new BackupProgress(1, "Mažu soubory odstraněné ze zdroje…"));
            var keepFiles = new HashSet<string>(scan.Files.Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
            var keepDirs = new HashSet<string>(scan.Directories, StringComparer.OrdinalIgnoreCase);
            var destScan = FileScanner.Scan(destRoot, new ExcludeMatcher(null), ct);
            foreach (var f in destScan.Files)
            {
                if (keepFiles.Contains(f.RelativePath) || excludes.IsExcluded(f.RelativePath)) continue;
                try { File.Delete(f.FullPath); stats.Deleted++; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { outcome.Warnings.Add($"{f.RelativePath}: nelze smazat ({ex.Message})."); }
            }
            foreach (var d in destScan.Directories.OrderByDescending(d => d.Length))
            {
                if (keepDirs.Contains(d) || excludes.IsExcluded(d)) continue;
                try { Directory.Delete(FileScanner.ToNative(destRoot, d), recursive: false); } catch { }
            }
        }

        stats.FileCount = scan.Files.Count;
        stats.DirectoryCount = scan.Directories.Count;
        stats.TotalBytes = scan.TotalBytes;
        stats.Warnings = outcome.Warnings.Count;
        stats.DurationSeconds = sw.Elapsed.TotalSeconds;

        bool changed = stats.Added + stats.Modified + stats.Deleted > 0;
        outcome.Result = outcome.Warnings.Count > 0 ? RunResult.Warning : changed ? RunResult.Success : RunResult.NoChanges;
        outcome.Message = (changed
            ? $"Zrcadlo: +{stats.Added} ~{stats.Modified} −{stats.Deleted}, zkopírováno {Format.Bytes(stats.StoredBytes)}"
            : "Zrcadlo je aktuální – beze změn.") + WarnSuffix(outcome);
        return outcome;
    }

    private static void CopyFile(string source, string dest, DateTime modifiedUtc, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var tmp = dest + ".tvtmp";
        using (var src = new FileStream(source, ReadShared))
        using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            src.CopyTo(dst, 1 << 20);
        ct.ThrowIfCancellationRequested();
        File.SetLastWriteTimeUtc(tmp, modifiedUtc);
        if (File.Exists(dest)) File.SetAttributes(dest, FileAttributes.Normal);
        File.Move(tmp, dest, overwrite: true);
    }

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
}

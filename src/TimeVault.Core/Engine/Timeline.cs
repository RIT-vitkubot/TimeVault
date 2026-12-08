using TimeVault.Core.Config;
using TimeVault.Core.Storage;

namespace TimeVault.Core.Engine;

public sealed class RestoreRequest
{
    public string JobId { get; set; } = "";
    /// <summary>Which target to restore from (multi-target jobs). Null = first target.</summary>
    public string? TargetId { get; set; }
    /// <summary>Timeline snapshot id; for mirror jobs use <see cref="Timeline.MirrorSnapshotId"/>.</summary>
    public string SnapshotId { get; set; } = "";
    /// <summary>Relative paths of files or folders to restore ('/' separated). Empty = everything.</summary>
    public List<string> Paths { get; set; } = new();
    /// <summary>Destination folder. Null/empty = original source folder of the job.</summary>
    public string? Destination { get; set; }
    public RestoreConflict Conflict { get; set; } = RestoreConflict.KeepBoth;
}

public sealed class RestoreOutcome
{
    public int FilesRestored { get; set; }
    public int FilesSkipped { get; set; }
    public long Bytes { get; set; }
    public List<string> Errors { get; } = new();
    public string Message => $"Obnoveno {FilesRestored} souborů ({Format.Bytes(Bytes)})"
                             + (FilesSkipped > 0 ? $", přeskočeno {FilesSkipped}" : "")
                             + (Errors.Count > 0 ? $", chyb: {Errors.Count}" : "");
}

/// <summary>Read side of the timeline: browsing, diffs, file history and restore.</summary>
public static class Timeline
{
    /// <summary>Pseudo snapshot id for "the current content of a mirror".</summary>
    public const string MirrorSnapshotId = "mirror";

    public static List<BrowseItem> Browse(SnapshotManifest m, string? folder)
    {
        folder = StorageExtensions.Norm(folder);
        var prefix = folder.Length == 0 ? "" : folder + "/";
        var dirs = new SortedDictionary<string, BrowseItem>(StringComparer.OrdinalIgnoreCase);
        var files = new List<BrowseItem>();

        foreach (var d in m.Directories)
        {
            if (!d.StartsWith(prefix, StringComparison.Ordinal) || d.Length == prefix.Length) continue;
            var name = d[prefix.Length..].Split('/')[0];
            if (!dirs.ContainsKey(name)) dirs[name] = new BrowseItem { Name = name, Path = prefix + name, IsDirectory = true };
        }
        foreach (var f in m.Files)
        {
            if (!f.Path.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rest = f.Path[prefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash >= 0)
            {
                var name = rest[..slash];
                if (!dirs.TryGetValue(name, out var di)) dirs[name] = di = new BrowseItem { Name = name, Path = prefix + name, IsDirectory = true };
                di.Size += f.Size;
            }
            else files.Add(new BrowseItem { Name = rest, Path = f.Path, Size = f.Size, ModifiedUtc = f.ModifiedUtc });
        }
        return dirs.Values.Concat(files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>Full-text-ish search over a snapshot's paths (case-insensitive substring, or glob when it contains * or ?).</summary>
    public static List<BrowseItem> Search(SnapshotManifest m, string query, int limit = 500)
    {
        query = query.Trim();
        if (query.Length == 0) return new();
        Func<string, bool> match;
        if (query.Contains('*') || query.Contains('?'))
        {
            var em = new ExcludeMatcher(new[] { query });
            match = em.IsExcluded;
        }
        else match = p => p.Contains(query, StringComparison.OrdinalIgnoreCase);
        return m.Files.Where(f => match(f.Path)).Take(limit)
            .Select(f => new BrowseItem { Name = f.Path[(f.Path.LastIndexOf('/') + 1)..], Path = f.Path, Size = f.Size, ModifiedUtc = f.ModifiedUtc })
            .ToList();
    }

    public static List<FileChange> Diff(SnapshotManifest? older, SnapshotManifest newer)
    {
        var changes = new List<FileChange>();
        var old = older?.Files.ToDictionary(f => f.Path, StringComparer.Ordinal) ?? new();
        foreach (var f in newer.Files)
        {
            if (!old.TryGetValue(f.Path, out var o)) changes.Add(new FileChange { Path = f.Path, Kind = ChangeKind.Added, Size = f.Size });
            else if (!o.SameContentAs(f)) changes.Add(new FileChange { Path = f.Path, Kind = ChangeKind.Modified, Size = f.Size, PreviousSize = o.Size });
        }
        var now = new HashSet<string>(newer.Files.Select(f => f.Path), StringComparer.Ordinal);
        foreach (var o in old.Values)
            if (!now.Contains(o.Path)) changes.Add(new FileChange { Path = o.Path, Kind = ChangeKind.Deleted, Size = 0, PreviousSize = o.Size });
        return changes.OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>All snapshots containing the file, newest first; Changed marks where the content differs from the older one.</summary>
    public static List<FileVersion> History(SnapshotRepository repo, string path, Func<string, SnapshotManifest>? load = null)
    {
        load ??= repo.LoadSnapshot;
        path = StorageExtensions.Norm(path);
        var versions = new List<FileVersion>();
        SnapshotEntry? last = null;
        foreach (var id in repo.ListSnapshotIds())
        {
            var m = load(id);
            var e = m.Files.FirstOrDefault(f => f.Path == path);
            if (e == null) { last = null; continue; }
            versions.Add(new FileVersion { SnapshotId = id, SnapshotUtc = m.CreatedUtc, Size = e.Size, ModifiedUtc = e.ModifiedUtc, Changed = last == null || !last.SameContentAs(e) });
            last = e;
        }
        versions.Reverse();
        return versions;
    }

    private static Func<string, bool> Selector(RestoreRequest req)
    {
        var selection = req.Paths.Select(StorageExtensions.Norm).Where(p => p.Length > 0).ToList();
        return p => selection.Count == 0 || selection.Any(s => p == s || p.StartsWith(s + "/", StringComparison.Ordinal));
    }

    public static RestoreOutcome Restore(SnapshotRepository repo, SnapshotManifest m, RestoreRequest req, string destinationRoot,
        IProgress<BackupProgress>? progress = null, CancellationToken ct = default)
    {
        var selected = Selector(req);
        var files = m.Files.Where(f => selected(f.Path)).ToList();
        foreach (var d in m.Directories.Where(selected))
            Directory.CreateDirectory(FileScanner.ToNative(destinationRoot, d));

        return RestoreFiles(files.Select(f => (f.Path, f.Size, f.ModifiedUtc, (Action<Stream>)(output =>
        {
            foreach (var c in f.Chunks)
            {
                ct.ThrowIfCancellationRequested();
                output.Write(repo.GetObject(c));
            }
        }))).ToList(), req.Conflict, destinationRoot, progress, ct);
    }

    public static RestoreOutcome RestoreMirror(IBackupStorage storage, RestoreRequest req, string destinationRoot,
        IProgress<BackupProgress>? progress = null, CancellationToken ct = default)
    {
        var selected = Selector(req);
        var files = storage.List("", recursive: true)
            .Where(i => !i.Path.StartsWith(BackupEngine.MirrorMetaDir + "/", StringComparison.Ordinal) && selected(i.Path))
            .ToList();
        return RestoreFiles(files.Select(i => (i.Path, i.Size, i.ModifiedUtc ?? DateTime.UtcNow, (Action<Stream>)(output =>
        {
            using var input = storage.OpenRead(i.Path);
            input.CopyTo(output, 1 << 20);
        }))).ToList(), req.Conflict, destinationRoot, progress, ct);
    }

    private static RestoreOutcome RestoreFiles(List<(string Path, long Size, DateTime ModifiedUtc, Action<Stream> Write)> files,
        RestoreConflict conflict, string destinationRoot, IProgress<BackupProgress>? progress, CancellationToken ct)
    {
        var outcome = new RestoreOutcome();
        long total = Math.Max(1, files.Sum(f => f.Size)), done = 0;
        var stamp = DateTime.Now.ToString("yyyy-MM-dd HHmm");
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new BackupProgress(done / (double)total, f.Path));
            var dest = FileScanner.ToNative(destinationRoot, f.Path);
            try
            {
                if (File.Exists(dest))
                {
                    var cur = new FileInfo(dest);
                    if (cur.Length == f.Size && Math.Abs((cur.LastWriteTimeUtc - f.ModifiedUtc).TotalSeconds) < 2) { outcome.FilesSkipped++; done += f.Size; continue; } // identical
                    switch (conflict)
                    {
                        case RestoreConflict.Skip: outcome.FilesSkipped++; done += f.Size; continue;
                        case RestoreConflict.KeepBoth:
                            dest = Path.Combine(Path.GetDirectoryName(dest)!,
                                $"{Path.GetFileNameWithoutExtension(dest)} (TimeVault {stamp}){Path.GetExtension(dest)}");
                            break;
                    }
                }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                var tmp = dest + ".tvtmp";
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                    f.Write(fs);
                File.SetLastWriteTimeUtc(tmp, f.ModifiedUtc);
                if (File.Exists(dest)) File.SetAttributes(dest, FileAttributes.Normal);
                File.Move(tmp, dest, overwrite: true);
                outcome.FilesRestored++;
                outcome.Bytes += f.Size;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException && ex is not OperationCanceledException)
            {
                try { File.Delete(dest + ".tvtmp"); } catch { }
                outcome.Errors.Add($"{f.Path}: {ex.Message}");
            }
            done += f.Size;
        }
        progress?.Report(new BackupProgress(1, null));
        return outcome;
    }
}

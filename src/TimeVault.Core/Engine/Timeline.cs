using TimeVault.Core.Config;

namespace TimeVault.Core.Engine;

public sealed class RestoreRequest
{
    public string JobId { get; set; } = "";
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
    public static List<BrowseItem> Browse(SnapshotManifest m, string? folder)
    {
        folder = Normalize(folder);
        var prefix = folder.Length == 0 ? "" : folder + "/";
        var dirs = new SortedDictionary<string, BrowseItem>(StringComparer.OrdinalIgnoreCase);
        var files = new List<BrowseItem>();

        foreach (var d in m.Directories)
        {
            if (!d.StartsWith(prefix, StringComparison.Ordinal) || d.Length == prefix.Length) continue;
            var rest = d[prefix.Length..];
            var name = rest.Split('/')[0];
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
        path = Normalize(path);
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

    public static RestoreOutcome Restore(SnapshotRepository repo, SnapshotManifest m, RestoreRequest req, string destinationRoot,
        IProgress<BackupProgress>? progress = null, CancellationToken ct = default)
    {
        var outcome = new RestoreOutcome();
        var selection = req.Paths.Select(Normalize).Where(p => p.Length > 0).ToList();
        bool Selected(string p) => selection.Count == 0 || selection.Any(s => p == s || p.StartsWith(s + "/", StringComparison.Ordinal));

        var files = m.Files.Where(f => Selected(f.Path)).ToList();
        foreach (var d in m.Directories.Where(Selected))
            Directory.CreateDirectory(FileScanner.ToNative(destinationRoot, d));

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
                    if (cur.Length == f.Size && cur.LastWriteTimeUtc == f.ModifiedUtc) { outcome.FilesSkipped++; done += f.Size; continue; } // already identical
                    switch (req.Conflict)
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
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    foreach (var c in f.Chunks)
                    {
                        ct.ThrowIfCancellationRequested();
                        var data = repo.GetObject(c);
                        fs.Write(data);
                        done += data.Length;
                    }
                File.SetLastWriteTimeUtc(tmp, f.ModifiedUtc);
                if (File.Exists(dest)) File.SetAttributes(dest, FileAttributes.Normal);
                File.Move(tmp, dest, overwrite: true);
                outcome.FilesRestored++;
                outcome.Bytes += f.Size;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException && ex is not OperationCanceledException)
            {
                outcome.Errors.Add($"{f.Path}: {ex.Message}");
            }
        }
        progress?.Report(new BackupProgress(1, null));
        return outcome;
    }

    private static string Normalize(string? p) => (p ?? "").Replace('\\', '/').Trim('/');
}

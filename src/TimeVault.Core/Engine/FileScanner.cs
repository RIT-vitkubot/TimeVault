namespace TimeVault.Core.Engine;

public sealed record ScannedFile(string RelativePath, string FullPath, long Size, DateTime ModifiedUtc, int Attributes);

public sealed class ScanResult
{
    public List<ScannedFile> Files { get; } = new();
    public List<string> Directories { get; } = new();
    public List<string> Warnings { get; } = new();
    public int SkippedOnlineOnly => OnlineOnly.Count;
    /// <summary>Cloud placeholders that exist in the source but weren't read.</summary>
    public HashSet<string> OnlineOnly { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Files over the job's size limit.</summary>
    public HashSet<string> TooBig { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Folders that exist but couldn't be listed – their content is unknown, NOT deleted.</summary>
    public HashSet<string> UnreadableDirs { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The path isn't in <see cref="Files"/>, but it still exists (or may exist) in the source.</summary>
    public bool StillInSource(string path)
    {
        if (OnlineOnly.Contains(path)) return true;
        if (UnreadableDirs.Count == 0) return false;
        for (int i = path.Length; i > 0; i = path.LastIndexOf('/', i - 1))
            if (UnreadableDirs.Contains(path[..i])) return true;
        return false;
    }
    public long TotalBytes => Files.Sum(f => f.Size);
}

/// <summary>Walks the source folder, applies excludes, never follows junctions/symlinks.</summary>
public static class FileScanner
{
    private const int RecallOnOpen = 0x00040000;
    private const int RecallOnDataAccess = 0x00400000;

    public static ScanResult Scan(string root, ExcludeMatcher excludes, CancellationToken ct = default)
    {
        var result = new ScanResult();
        var rootInfo = new DirectoryInfo(root);
        if (!rootInfo.Exists) throw new DirectoryNotFoundException($"Zdrojová složka neexistuje: {root}");

        var stack = new Stack<(DirectoryInfo Dir, string Rel)>();
        stack.Push((rootInfo, ""));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, rel) = stack.Pop();
            IEnumerable<FileSystemInfo> children;
            try
            {
                children = dir.EnumerateFileSystemInfos("*", new EnumerationOptions
                {
                    RecurseSubdirectories = false,
                    IgnoreInaccessible = false,
                    AttributesToSkip = 0,
                    ReturnSpecialDirectories = false,
                }).ToList();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                if (rel.Length == 0) throw new IOException($"Zdrojovou složku {root} nejde přečíst: {ex.Message}", ex);
                result.UnreadableDirs.Add(rel);
                result.Warnings.Add($"Nelze číst složku {rel}: {ex.Message}");
                continue;
            }

            foreach (var child in children)
            {
                var childRel = rel.Length == 0 ? child.Name : rel + "/" + child.Name;
                if (excludes.IsExcluded(childRel)) continue;
                if (child is DirectoryInfo d)
                {
                    if (d.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; // junctions / symlinks – avoid loops and duplicates
                    result.Directories.Add(childRel);
                    stack.Push((d, childRel));
                }
                else if (child is FileInfo f)
                {
                    // Cloud placeholders (OneDrive "online only") – reading them would download the whole file.
                    if (((int)f.Attributes & (RecallOnDataAccess | RecallOnOpen)) != 0 || f.Attributes.HasFlag(FileAttributes.Offline))
                    {
                        result.OnlineOnly.Add(childRel);
                        continue;
                    }
                    result.Files.Add(new ScannedFile(childRel, f.FullName, f.Length, f.LastWriteTimeUtc, (int)f.Attributes));
                }
            }
        }
        result.Files.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        result.Directories.Sort(StringComparer.Ordinal);
        return result;
    }

    /// <summary>Converts a '/' relative path to a native path under root.</summary>
    public static string ToNative(string root, string relativePath) =>
        Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
}

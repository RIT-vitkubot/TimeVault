namespace TimeVault.Core.Engine;

public sealed record ScannedFile(string RelativePath, string FullPath, long Size, DateTime ModifiedUtc, int Attributes);

public sealed class ScanResult
{
    public List<ScannedFile> Files { get; } = new();
    public List<string> Directories { get; } = new();
    public List<string> Warnings { get; } = new();
    public int SkippedOnlineOnly { get; set; }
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
                result.Warnings.Add($"Nelze číst složku {(rel == "" ? "/" : rel)}: {ex.Message}");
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
                        result.SkippedOnlineOnly++;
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

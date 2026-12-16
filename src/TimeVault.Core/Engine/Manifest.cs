namespace TimeVault.Core.Engine;

public sealed class SnapshotManifest
{
    public int Version { get; set; } = 1;
    public string Id { get; set; } = "";
    public string JobId { get; set; } = "";
    public string JobName { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string SourcePath { get; set; } = "";
    public string Host { get; set; } = Environment.MachineName;
    /// <summary>Optional label (manual backups: "před přeinstalací" …).</summary>
    public string? Tag { get; set; }
    /// <summary>True when the data was read from a VSS shadow copy.</summary>
    public bool ShadowCopy { get; set; }
    public SnapshotStats Stats { get; set; } = new();
    public List<string> Directories { get; set; } = new();
    public List<SnapshotEntry> Files { get; set; } = new();
}

public sealed class SnapshotEntry
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public DateTime ModifiedUtc { get; set; }
    public int Attributes { get; set; }
    /// <summary>SHA-256 hashes of the content chunks, in order. Empty for empty files.</summary>
    public List<string> Chunks { get; set; } = new();

    public bool SameContentAs(SnapshotEntry o) => Size == o.Size && Chunks.SequenceEqual(o.Chunks);
}

public sealed class SnapshotStats
{
    public int FileCount { get; set; }
    public int DirectoryCount { get; set; }
    public long TotalBytes { get; set; }
    public int Added { get; set; }
    public int Modified { get; set; }
    public int Deleted { get; set; }
    /// <summary>Bytes actually written to the target in this backup (after dedup + compression).</summary>
    public long StoredBytes { get; set; }
    public int NewChunks { get; set; }
    public double DurationSeconds { get; set; }
    public int Warnings { get; set; }
    public int SkippedFiles { get; set; }
}

/// <summary>Lightweight info for the timeline list (no file list).</summary>
public sealed class SnapshotSummary
{
    public string Id { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public SnapshotStats Stats { get; set; } = new();
    public string? Tag { get; set; }
}

public enum ChangeKind { Added, Modified, Deleted }

public sealed class FileChange
{
    public string Path { get; set; } = "";
    public ChangeKind Kind { get; set; }
    public long Size { get; set; }
    public long? PreviousSize { get; set; }
}

public sealed class BrowseItem
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool IsDirectory { get; set; }
    public long Size { get; set; }
    public DateTime? ModifiedUtc { get; set; }
}

/// <summary>A file or folder found by searching through all versions of a timeline backup.</summary>
public sealed class HistoryHit
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsDirectory { get; set; }
    /// <summary>Size in the last version that contained it (folder = sum of its files).</summary>
    public long Size { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    /// <summary>Newest version that contains it – restore from here.</summary>
    public string LastSnapshotId { get; set; } = "";
    public bool ExistsInLatest { get; set; }
    /// <summary>Version in which it disappeared (null while it still exists).</summary>
    public DateTime? DeletedUtc { get; set; }
    public string? DeletedSnapshotId { get; set; }
    /// <summary>In how many versions it is.</summary>
    public int VersionCount { get; set; }
    /// <summary>Files: how many times the content changed between versions.</summary>
    public int ChangeCount { get; set; }
}

public sealed class FileVersion
{
    public string SnapshotId { get; set; } = "";
    public DateTime SnapshotUtc { get; set; }
    public long Size { get; set; }
    public DateTime ModifiedUtc { get; set; }
    /// <summary>True when the content differs from the previous listed version.</summary>
    public bool Changed { get; set; }
}

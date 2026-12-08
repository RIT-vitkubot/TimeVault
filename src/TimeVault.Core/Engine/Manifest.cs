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
}

/// <summary>Lightweight info for the timeline list (no file list).</summary>
public sealed class SnapshotSummary
{
    public string Id { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public SnapshotStats Stats { get; set; } = new();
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

public sealed class FileVersion
{
    public string SnapshotId { get; set; } = "";
    public DateTime SnapshotUtc { get; set; }
    public long Size { get; set; }
    public DateTime ModifiedUtc { get; set; }
    /// <summary>True when the content differs from the previous listed version.</summary>
    public bool Changed { get; set; }
}

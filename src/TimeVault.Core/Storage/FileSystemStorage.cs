namespace TimeVault.Core.Storage;

/// <summary>Local folder, SMB share or a mounted USB disk.</summary>
public sealed class FileSystemStorage : IBackupStorage
{
    public string Root { get; }
    public FileSystemStorage(string root)
    {
        Root = root;
        Directory.CreateDirectory(root);
    }

    public string Location => Root;
    public bool SupportsModifiedTime => true;

    private string Full(string path) => Path.Combine(Root, StorageExtensions.Norm(path).Replace('/', Path.DirectorySeparatorChar));

    public bool Exists(string path) => File.Exists(Full(path));

    public Stream OpenRead(string path)
    {
        try
        {
            return new FileStream(Full(path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        }
        catch (DirectoryNotFoundException ex)
        {
            // contract: a missing file is always FileNotFoundException, even when its folder is missing too
            throw new FileNotFoundException(ex.Message, path, ex);
        }
    }

    public void Write(string path, Stream data, CancellationToken ct = default)
    {
        var full = Full(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var tmp = full + "." + Guid.NewGuid().ToString("N")[..8] + ".tvtmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var buffer = new byte[1 << 20];
                int r;
                while ((r = data.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    fs.Write(buffer, 0, r);
                }
            }
            if (File.Exists(full)) File.SetAttributes(full, FileAttributes.Normal);
            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    public void Delete(string path)
    {
        var full = Full(path);
        if (!File.Exists(full)) return;
        File.SetAttributes(full, FileAttributes.Normal);
        File.Delete(full);
        // tidy up empty parent folders (not the root)
        var dir = Path.GetDirectoryName(full);
        try
        {
            while (dir != null && dir.Length > Root.TrimEnd('\\', '/').Length && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { }
    }

    public IEnumerable<StorageItem> List(string prefix, bool recursive)
    {
        var dir = Full(prefix);
        if (!Directory.Exists(dir)) yield break;
        var opts = new EnumerationOptions { RecurseSubdirectories = recursive, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var rootLen = Root.TrimEnd('\\', '/').Length + 1;
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", opts))
        {
            if (f.Name.EndsWith(".tvtmp", StringComparison.Ordinal)) continue;
            yield return new StorageItem(f.FullName[rootLen..].Replace('\\', '/'), f.Length, f.LastWriteTimeUtc);
        }
    }

    public void Move(string from, string to)
    {
        var dst = Full(to);
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Move(Full(from), dst, overwrite: true);
    }

    public void SetModified(string path, DateTime utc)
    {
        try { File.SetLastWriteTimeUtc(Full(path), utc); } catch { }
    }

    public StorageSpace? GetSpace()
    {
        try
        {
            if (OperatingSystem.IsWindows() && GetDiskFreeSpaceEx(Root, out var free, out var total, out _))
                return new StorageSpace((long)free, (long)total);
            var d = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Root))!);
            return new StorageSpace(d.AvailableFreeSpace, d.TotalSize);
        }
        catch { return null; }
    }

    /// <summary>OS lock: the file is held open with FileShare.None (enforced by SMB servers too) and vanishes when the process dies.</summary>
    public IDisposable Lock(string path)
    {
        var full = Full(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        try
        {
            var fs = new FileStream(full, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            fs.Write(System.Text.Encoding.UTF8.GetBytes($"{Environment.MachineName} {Environment.ProcessId} {DateTime.UtcNow:o}"));
            fs.Flush();
            return fs;
        }
        catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException)
        {
            throw new StorageLockedException("Záloha je právě používána jiným procesem (repozitář je zamčený).");
        }
    }

    public void Dispose() { }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);
}

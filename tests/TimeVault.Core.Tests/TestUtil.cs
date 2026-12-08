using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Scheduling;

namespace TimeVault.Core.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tvtest-" + Guid.NewGuid().ToString("N")[..8]);
    public TempDir() => Directory.CreateDirectory(Path);
    public string Sub(string name) { var p = System.IO.Path.Combine(Path, name); Directory.CreateDirectory(p); return p; }
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

public static class Files
{
    public static void Write(string root, string rel, string content, DateTime? mtime = null)
    {
        var p = System.IO.Path.Combine(root, rel);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        if (mtime != null) File.SetLastWriteTimeUtc(p, mtime.Value);
    }

    public static void WriteBytes(string root, string rel, byte[] content)
    {
        var p = System.IO.Path.Combine(root, rel);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, content);
    }

    public static byte[] Random(int size, int seed)
    {
        var b = new byte[size];
        new Random(seed).NextBytes(b);
        return b;
    }
}

public sealed class LocalConnector : ITargetConnector
{
    public bool Available { get; set; } = true;
    public string Connect(BackupTarget target)
    {
        if (!Available) throw new TargetUnavailableException("offline");
        Directory.CreateDirectory(target.Path);
        return target.Path;
    }
}

public sealed class FakeProbe : ISystemProbe
{
    public PowerInfo Power { get; set; } = new(true, null);
    public HashSet<string> Processes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public TimeSpan? UserIdle { get; set; }
    public PowerInfo GetPower() => Power;
    public bool IsProcessRunning(string name) => Processes.Contains(name);
}

public sealed class PlainSecrets : ISecretProtector
{
    public string Protect(string plain) => "enc:" + plain;
    public string Unprotect(string p) => p[4..];
}

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TimeVault.Storage.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tvst-" + Guid.NewGuid().ToString("N")[..8]);
    public TempDir() => Directory.CreateDirectory(Path);
    public string Sub(string name) { var p = System.IO.Path.Combine(Path, name); Directory.CreateDirectory(p); return p; }
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

public static class RcloneTool
{
    private static readonly Lazy<string?> _exe = new(Find);
    public static string? Exe => _exe.Value;
    public const string Missing = "rclone není k dispozici (PATH, ~/.local/bin nebo TIMEVAULT_RCLONE) – testy proti lokálním serverům přeskočeny.";

    private static string? Find()
    {
        var env = Environment.GetEnvironmentVariable("TIMEVAULT_RCLONE");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        var name = OperatingSystem.IsWindows() ? "rclone.exe" : "rclone";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator))
        {
            try
            {
                var p = System.IO.Path.Combine(dir.Trim('"'), name);
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = System.IO.Path.Combine(home, ".local", "bin", name);
        return File.Exists(local) ? local : null;
    }

    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

/// <summary>A local <c>rclone serve &lt;protocol&gt;</c> over a temp directory.</summary>
public sealed class RcloneServer : IDisposable
{
    public const string User = "tvuser";
    public const string Pass = "tajné heslo 1";
    public const string AccessKey = "TVACCESSKEY";
    public const string SecretKey = "tvsecretkey123";

    private readonly Process? _p;
    private readonly StringBuilder _log = new();
    public TempDir Dir { get; } = new();
    public string Data { get; }
    public string? SkipReason { get; }
    public int Port { get; }
    public string Protocol { get; }

    public RcloneServer(string protocol)
    {
        Protocol = protocol;
        Data = Dir.Sub("data");
        if (RcloneTool.Exe == null) { SkipReason = RcloneTool.Missing; return; }
        var conf = System.IO.Path.Combine(Dir.Path, "empty.conf");
        File.WriteAllText(conf, "");
        Port = RcloneTool.FreePort();
        var psi = new ProcessStartInfo(RcloneTool.Exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        var args = new List<string> { "serve", protocol, Data, "--addr", $"127.0.0.1:{Port}", "--config", conf };
        if (protocol == "s3")
        {
            Directory.CreateDirectory(System.IO.Path.Combine(Data, "bucket"));
            args.AddRange(["--auth-key", $"{AccessKey},{SecretKey}"]);
        }
        else args.AddRange(["--user", User, "--pass", Pass]);
        if (protocol == "sftp") args.AddRange(["--cache-dir", Dir.Sub("cache")]);
        foreach (var a in args) psi.ArgumentList.Add(a);
        _p = Process.Start(psi)!;
        _p.ErrorDataReceived += (_, e) => { lock (_log) _log.AppendLine(e.Data); };
        _p.OutputDataReceived += (_, e) => { lock (_log) _log.AppendLine(e.Data); };
        _p.BeginErrorReadLine(); _p.BeginOutputReadLine();
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (_p.HasExited) throw new InvalidOperationException($"rclone serve {protocol} skončil: {Log}");
            try { using var c = new TcpClient(); c.Connect(IPAddress.Loopback, Port); return; }
            catch (SocketException) { Thread.Sleep(100); }
        }
        throw new TimeoutException($"rclone serve {protocol} nenaběhl: {Log}");
    }

    public string Log { get { lock (_log) return _log.ToString(); } }

    public void Dispose()
    {
        try { if (_p is { HasExited: false }) { _p.Kill(true); _p.WaitForExit(5000); } } catch { }
        _p?.Dispose();
        Dir.Dispose();
    }
}

public sealed class SftpServer() : IDisposable { public RcloneServer S { get; } = new("sftp"); public void Dispose() => S.Dispose(); }
public sealed class WebDavServer() : IDisposable { public RcloneServer S { get; } = new("webdav"); public void Dispose() => S.Dispose(); }
public sealed class S3Server() : IDisposable { public RcloneServer S { get; } = new("s3"); public void Dispose() => S.Dispose(); }

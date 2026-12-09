using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TimeVault.Core.Scheduling;
using TimeVault.Core.Storage;

namespace TimeVault.Storage;

public sealed record RcloneOptions(string ExePath, string ConfigPath);

public sealed record RcloneProviderOption(string Name, string Help, bool Required, bool IsPassword, bool Advanced, string? Default,
    IReadOnlyList<KeyValuePair<string, string>> Examples);

public sealed record RcloneProvider(string Name, string Description, string Prefix, bool UsesOAuth, IReadOnlyList<RcloneProviderOption> Options);

/// <summary>Runs a private <c>rclone serve webdav</c> on 127.0.0.1 for one remote and exposes it as a <see cref="WebDavStorage"/>.</summary>
public sealed class RcloneHost : IDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _stderr = new();
    private readonly Action<string>? _log;
    private bool _disposed;

    public int Port { get; }
    public string Url { get; }
    public string RemotePath { get; }
    public WebDavStorage Storage { get; }

    /// <param name="remotePath">"remote:path" (path may be empty: "remote:").</param>
    public RcloneHost(string rcloneExe, string configPath, string remotePath, Action<string>? log = null, TimeSpan? startTimeout = null)
    {
        if (!File.Exists(rcloneExe)) throw new InvalidOperationException($"rclone nebyl nalezen ({rcloneExe}).");
        if (string.IsNullOrWhiteSpace(remotePath) || !remotePath.Contains(':'))
            throw new ArgumentException("Cesta pro rclone musí mít tvar remote:cesta.", nameof(remotePath));
        _log = log;
        RemotePath = remotePath;
        Port = FreePort();
        Url = $"http://127.0.0.1:{Port}";
        var pass = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

        var psi = new ProcessStartInfo(rcloneExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "serve", "webdav", remotePath, "--addr", $"127.0.0.1:{Port}", "--config", configPath, "--log-level", "NOTICE" })
            psi.ArgumentList.Add(a);
        // credentials via environment (= --user/--pass) so they don't show up in the process list
        psi.Environment["RCLONE_USER"] = "tv";
        psi.Environment["RCLONE_PASS"] = pass;

        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.ErrorDataReceived += (_, e) => OnLine(e.Data);
        _process.OutputDataReceived += (_, e) => OnLine(e.Data);
        try
        {
            _process.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"rclone nejde spustit: {ex.Message}", ex);
        }
        _process.BeginErrorReadLine();
        _process.BeginOutputReadLine();

        try
        {
            WaitUntilListening(startTimeout ?? TimeSpan.FromSeconds(30));
            Storage = new WebDavStorage(Url, "", "tv", pass);
        }
        catch
        {
            Kill();
            throw;
        }
    }

    private void OnLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_stderr)
        {
            if (_stderr.Length < 16_000) _stderr.AppendLine(line);
        }
        _log?.Invoke("rclone: " + line);
    }

    public string Output { get { lock (_stderr) return _stderr.ToString(); } }

    private void WaitUntilListening(TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (_process.HasExited)
            {
                _process.WaitForExit();
                var err = Output.Trim();
                throw ClassifyStartError(err, _process.ExitCode);
            }
            try
            {
                using var tcp = new TcpClient();
                tcp.Connect(IPAddress.Loopback, Port);
                return;
            }
            catch (SocketException) { Thread.Sleep(100); }
        }
        throw new TargetUnavailableException($"rclone pro {RemotePath} nenaběhl do {timeout.TotalSeconds:0} s. {Tail(Output)}");
    }

    private Exception ClassifyStartError(string err, int code)
    {
        var tail = Tail(err);
        if (Regex.IsMatch(err, "didn't find section in config file|not found in config|Failed to create file system.*couldn't find", RegexOptions.IgnoreCase))
            return new InvalidOperationException($"Remote „{RemotePath}“ v konfiguraci rclone neexistuje. {tail}");
        if (Regex.IsMatch(err, "token|oauth|unauthorized|invalid_grant|401|403|authentication", RegexOptions.IgnoreCase))
            return new InvalidOperationException($"Přihlášení ke cloudu přes rclone selhalo – remote je potřeba znovu autorizovat. {tail}");
        if (Regex.IsMatch(err, "no such host|dial tcp|timeout|connection refused|network is unreachable", RegexOptions.IgnoreCase))
            return new TargetUnavailableException($"Cloudové úložiště {RemotePath} není dostupné. {tail}");
        return new InvalidOperationException($"rclone skončil s chybou {code}. {tail}");
    }

    internal static string Tail(string s)
    {
        s = s.Trim();
        return s.Length <= 600 ? s : "…" + s[^600..];
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private void Kill()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Storage?.Dispose(); } catch { }
        Kill();
        _process.Dispose();
    }
}

/// <summary>Any rclone remote (Google Drive, OneDrive, Dropbox, …) – a WebDAV view served by a private rclone process.</summary>
public sealed class RcloneStorage : IBackupStorage
{
    private readonly RcloneHost _host;
    private readonly WebDavStorage _dav;

    public RcloneStorage(string rcloneExe, string configPath, string remote, string? path, Action<string>? log = null)
    {
        var r = (remote ?? "").Trim().TrimEnd(':');
        if (r.Length == 0) throw new ArgumentException("Není zadán rclone remote.", nameof(remote));
        _host = new RcloneHost(rcloneExe, configPath, r + ":" + (path ?? "").Replace('\\', '/').Trim('/'), log);
        _dav = _host.Storage;
    }

    public RcloneHost Host => _host;
    public string Location => "rclone " + _host.RemotePath;
    public bool SupportsModifiedTime => false;
    public bool Exists(string path) => _dav.Exists(path);
    public Stream OpenRead(string path) => _dav.OpenRead(path);
    public void Write(string path, Stream data, CancellationToken ct = default) => _dav.Write(path, data, ct);
    public void Delete(string path) => _dav.Delete(path);
    public IEnumerable<StorageItem> List(string prefix, bool recursive) => _dav.List(prefix, recursive);
    public void Move(string from, string to) => _dav.Move(from, to);
    public void SetModified(string path, DateTime utc) { }
    public StorageSpace? GetSpace() => _dav.GetSpace();
    public IDisposable Lock(string path) => HeartbeatLock.Acquire(this, path);
    public void Dispose() => _host.Dispose();
}

/// <summary>Helpers around TimeVault's own rclone.conf. Arguments are always passed as an argument list, never through a shell.</summary>
public static class RcloneConfig
{
    private static readonly Regex RemoteName = new(@"^[\p{L}\p{N}_.+@ -]+$", RegexOptions.Compiled);

    public sealed record Result(int ExitCode, string StdOut, string StdErr);

    /// <summary>Runs rclone with the given arguments (plus --config when <paramref name="config"/> is set).</summary>
    public static Result Run(string exe, string? config, IEnumerable<string> args, TimeSpan? timeout = null)
    {
        if (!File.Exists(exe)) throw new InvalidOperationException($"rclone nebyl nalezen ({exe}).");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (config != null) { psi.ArgumentList.Add("--config"); psi.ArgumentList.Add(config); }
        using var p = Process.Start(psi)!;
        p.StandardInput.Close(); // never wait for interactive input
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit((int)(timeout ?? TimeSpan.FromMinutes(1)).TotalMilliseconds))
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException("rclone neodpověděl včas.");
        }
        p.WaitForExit();
        return new Result(p.ExitCode, so.GetAwaiter().GetResult(), se.GetAwaiter().GetResult());
    }

    private static Result RunChecked(string exe, string? config, IEnumerable<string> args, string what, TimeSpan? timeout = null)
    {
        var r = Run(exe, config, args, timeout);
        if (r.ExitCode != 0)
            throw new InvalidOperationException($"rclone: {what} selhalo (kód {r.ExitCode}). {RcloneHost.Tail(r.StdErr)}");
        return r;
    }

    public static IReadOnlyList<string> ListRemotes(string exe, string config)
    {
        if (!File.Exists(config)) return [];
        var r = RunChecked(exe, config, ["listremotes"], "výpis remotů");
        return r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.TrimEnd(':')).Where(l => l.Length > 0).ToList();
    }

    public static IReadOnlyList<RcloneProvider> Providers(string exe)
    {
        var r = RunChecked(exe, null, ["config", "providers"], "výpis poskytovatelů");
        using var doc = JsonDocument.Parse(r.StdOut);
        var list = new List<RcloneProvider>();
        foreach (var p in doc.RootElement.EnumerateArray())
        {
            var opts = new List<RcloneProviderOption>();
            if (p.TryGetProperty("Options", out var oa) && oa.ValueKind == JsonValueKind.Array)
                foreach (var o in oa.EnumerateArray())
                {
                    var examples = new List<KeyValuePair<string, string>>();
                    if (o.TryGetProperty("Examples", out var ex) && ex.ValueKind == JsonValueKind.Array)
                        foreach (var e in ex.EnumerateArray())
                            examples.Add(new(Str(e, "Value"), Str(e, "Help")));
                    string? def = o.TryGetProperty("DefaultStr", out var ds) && ds.ValueKind == JsonValueKind.String ? ds.GetString()
                        : o.TryGetProperty("Default", out var d) && d.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object or JsonValueKind.Array) ? d.ToString() : null;
                    opts.Add(new RcloneProviderOption(Str(o, "Name"), Str(o, "Help"), Bool(o, "Required"), Bool(o, "IsPassword"), Bool(o, "Advanced"), def, examples));
                }
            var usesOAuth = opts.Any(o => o.Name == "token");
            list.Add(new RcloneProvider(Str(p, "Name"), Str(p, "Description"), Str(p, "Prefix"), usesOAuth, opts));
        }
        return list;
    }

    private static string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static bool Bool(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;

    public static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('-') || name.StartsWith(' ') || name.EndsWith(' ') || !RemoteName.IsMatch(name))
            throw new ArgumentException("Název remotu smí obsahovat jen písmena, číslice, mezeru a znaky _ . - + @ (a nesmí začínat pomlčkou).", nameof(name));
    }

    /// <summary>
    /// <c>rclone config create name type key=value … --non-interactive</c>. Password options are obscured by rclone automatically.
    /// OAuth providers need a "token" option (obtained via <c>rclone authorize</c>).
    /// </summary>
    public static void CreateRemote(string exe, string config, string name, string type, IReadOnlyDictionary<string, string> options)
    {
        ValidateName(name);
        if (string.IsNullOrWhiteSpace(type) || type.StartsWith('-') || !Regex.IsMatch(type, "^[a-z0-9_]+$"))
            throw new ArgumentException("Neplatný typ úložiště pro rclone.", nameof(type));
        var dir = Path.GetDirectoryName(Path.GetFullPath(config));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var args = new List<string> { "config", "create", name, type };
        foreach (var (k, v) in options)
        {
            if (string.IsNullOrWhiteSpace(k) || k.Contains('=') || k.StartsWith('-'))
                throw new ArgumentException($"Neplatný název volby rclone: {k}", nameof(options));
            args.Add($"{k}={v}");
        }
        args.Add("--non-interactive");
        RunChecked(exe, config, args, $"vytvoření remotu {name}");
    }

    public static void DeleteRemote(string exe, string config, string name)
    {
        ValidateName(name);
        RunChecked(exe, config, ["config", "delete", name], $"smazání remotu {name}");
    }

    /// <summary>Quick reachability/auth test of a remote (<c>rclone lsf remote: --max-depth 1</c>). Returns null when OK, else the error text.</summary>
    public static string? Test(string exe, string config, string remotePath, TimeSpan? timeout = null)
    {
        var r = Run(exe, config, ["lsf", remotePath, "--max-depth", "1", "--low-level-retries", "1", "--retries", "1"], timeout ?? TimeSpan.FromSeconds(60));
        return r.ExitCode == 0 ? null : RcloneHost.Tail(r.StdErr);
    }
}

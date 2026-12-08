using System.Net.Sockets;
using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;
using TimeVault.Core.Scheduling;
using TimeVault.Core.Storage;

namespace TimeVault.Storage;

/// <summary>
/// SFTP target (NAS, Linux server, hosting). One connection is kept open and transparently re-established once when it drops.
/// Host key: trust on first use, afterwards the SHA-256 fingerprint must match.
/// </summary>
public sealed class SftpStorage : IBackupStorage
{
    private const long MemoryReadLimit = 32L << 20;

    private readonly string _host;
    private readonly int _port;
    private readonly string _user;
    private readonly string? _password;
    private readonly string? _privateKeyPem;
    private readonly string? _privateKeyPassphrase;
    private readonly string _root;
    private readonly object _gate = new();
    private readonly HashSet<string> _dirs = new(StringComparer.Ordinal);
    private string? _expectedFingerprint;
    private readonly Action<string>? _onFirstFingerprint;
    private SftpClient? _client;
    private bool? _posixRename;
    private bool _disposed;

    /// <summary>SHA-256 host key fingerprint (base64, no padding) of the connected server.</summary>
    public string? HostKeyFingerprint { get; private set; }

    public SftpStorage(string host, int port, string user, string? password, string? privateKeyPem, string? privateKeyPassphrase,
        string rootPath, string? expectedHostKeyFingerprint, Action<string>? onFirstFingerprint)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("Není zadán SFTP server.", nameof(host));
        if (string.IsNullOrWhiteSpace(user)) throw new ArgumentException("Není zadáno uživatelské jméno pro SFTP.", nameof(user));
        if (string.IsNullOrEmpty(password) && string.IsNullOrEmpty(privateKeyPem))
            throw new InvalidOperationException("Pro SFTP je potřeba heslo nebo privátní klíč.");
        _host = host.Trim();
        _port = port <= 0 ? 22 : port;
        _user = user;
        _password = password;
        _privateKeyPem = privateKeyPem;
        _privateKeyPassphrase = privateKeyPassphrase;
        var r = (rootPath ?? "").Replace('\\', '/').Trim();
        _root = r.Length > 1 ? r.TrimEnd('/') : r;
        _expectedFingerprint = NormalizeFingerprint(expectedHostKeyFingerprint);
        _onFirstFingerprint = onFirstFingerprint;
        lock (_gate) Connect();
    }

    public string Location => $"sftp://{_user}@{_host}{(_port != 22 ? ":" + _port : "")}/{_root.TrimStart('/')}";
    public bool SupportsModifiedTime => true;

    internal static string? NormalizeFingerprint(string? fp)
    {
        if (string.IsNullOrWhiteSpace(fp)) return null;
        fp = fp.Trim();
        if (fp.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase)) fp = fp[7..];
        return fp.TrimEnd('=');
    }

    private string Remote(string path)
    {
        var rel = StorageExtensions.Norm(path);
        if (_root.Length == 0) return rel.Length == 0 ? "." : rel;
        if (rel.Length == 0) return _root;
        return _root == "/" ? "/" + rel : _root + "/" + rel;
    }

    private void Connect()
    {
        _client?.Dispose();
        _client = null;
        _dirs.Clear();

        var auth = new List<AuthenticationMethod>();
        PrivateKeyFile? key = null;
        if (!string.IsNullOrEmpty(_privateKeyPem))
        {
            try
            {
                using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(_privateKeyPem.Replace("\r\n", "\n").Trim() + "\n"));
                key = string.IsNullOrEmpty(_privateKeyPassphrase) ? new PrivateKeyFile(ms) : new PrivateKeyFile(ms, _privateKeyPassphrase);
            }
            catch (Exception ex) when (ex is SshException or ArgumentException or FormatException or InvalidOperationException or NotSupportedException or CryptographicException)
            {
                throw new InvalidOperationException("Privátní klíč pro SFTP nejde načíst – zkontroluj formát (OpenSSH/PEM) a heslo ke klíči.", ex);
            }
            auth.Add(new PrivateKeyAuthenticationMethod(_user, key));
        }
        if (!string.IsNullOrEmpty(_password))
        {
            auth.Add(new PasswordAuthenticationMethod(_user, _password));
            var ki = new KeyboardInteractiveAuthenticationMethod(_user);
            ki.AuthenticationPrompt += (_, e) => { foreach (var p in e.Prompts) p.Response = _password; };
            auth.Add(ki);
        }

        var info = new ConnectionInfo(_host, _port, _user, auth.ToArray()) { Timeout = TimeSpan.FromSeconds(20) };
        var client = new SftpClient(info) { OperationTimeout = TimeSpan.FromMinutes(5), KeepAliveInterval = TimeSpan.FromSeconds(30) };
        string? mismatch = null;
        client.HostKeyReceived += (_, e) =>
        {
            var fp = Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=');
            HostKeyFingerprint = fp;
            if (_expectedFingerprint != null && !string.Equals(fp, _expectedFingerprint, StringComparison.Ordinal))
            {
                mismatch = fp;
                e.CanTrust = false;
            }
            else e.CanTrust = true;
        };

        try
        {
            client.Connect();
        }
        catch (Exception ex)
        {
            client.Dispose();
            if (mismatch != null)
                throw new InvalidOperationException(
                    $"Otisk klíče serveru {_host} se změnil (čekáno SHA256:{_expectedFingerprint}, server poslal SHA256:{mismatch}). " +
                    "Může jít o útok (MITM), nebo byl server přeinstalován. Pokud změnu očekáváš, potvrď nový otisk v nastavení cíle.", ex);
            throw MapConnectError(ex);
        }

        _client = client;
        if (_expectedFingerprint == null && HostKeyFingerprint != null)
        {
            _expectedFingerprint = HostKeyFingerprint; // pin for reconnects within this session
            _onFirstFingerprint?.Invoke(HostKeyFingerprint);
        }
    }

    private Exception MapConnectError(Exception ex) => ex switch
    {
        SshAuthenticationException => new InvalidOperationException("Přihlášení k SFTP selhalo – zkontroluj jméno a heslo/klíč.", ex),
        SocketException se when se.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain =>
            new TargetUnavailableException($"SFTP server {_host} nebyl nalezen (DNS).", ex),
        SocketException or SshOperationTimeoutException or SshConnectionException or TimeoutException or IOException =>
            new TargetUnavailableException($"Server {_host}:{_port} neodpovídá ({ex.Message}).", ex),
        ProxyException => new TargetUnavailableException($"Server {_host}:{_port} neodpovídá ({ex.Message}).", ex),
        _ => ex,
    };

    private static bool IsConnectionError(Exception ex) =>
        ex is SshConnectionException or SocketException or ObjectDisposedException or SshOperationTimeoutException or IOException
        && ex is not FileNotFoundException;

    /// <summary>Runs an operation under the lock; when the connection dropped, reconnects once and retries.</summary>
    private T Op<T>(Func<SftpClient, T> f, bool canRetry = true)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_client is not { IsConnected: true }) Connect();
            try
            {
                return f(_client!);
            }
            catch (Exception ex) when (canRetry && (IsConnectionError(ex) || _client is not { IsConnected: true }) && ex is not SftpPathNotFoundException and not SftpPermissionDeniedException)
            {
                Connect();
                return f(_client!);
            }
        }
    }

    private void Op(Action<SftpClient> f, bool canRetry = true) => Op<object?>(c => { f(c); return null; }, canRetry);

    private static SftpFileAttributesLite? Stat(SftpClient c, string remote)
    {
        try
        {
            var a = c.GetAttributes(remote);
            return new SftpFileAttributesLite(a.IsRegularFile, a.IsDirectory, a.Size, a.LastWriteTimeUtc);
        }
        catch (SftpPathNotFoundException) { return null; }
    }

    private sealed record SftpFileAttributesLite(bool IsFile, bool IsDir, long Size, DateTime ModifiedUtc);

    public bool Exists(string path) => Op(c => Stat(c, Remote(path))?.IsFile == true);

    public Stream OpenRead(string path)
    {
        var remote = Remote(path);
        return Op<Stream>(c =>
        {
            var st = Stat(c, remote);
            if (st == null || !st.IsFile) throw new FileNotFoundException($"Soubor {path} na SFTP neexistuje.", path);
            Stream target = st.Size <= MemoryReadLimit
                ? new MemoryStream((int)Math.Max(st.Size, 0))
                : new FileStream(Path.Combine(Path.GetTempPath(), "tv-sftp-" + Guid.NewGuid().ToString("N") + ".tmp"),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
            try
            {
                c.DownloadFile(remote, target);
                target.Position = 0;
                return target;
            }
            catch (SftpPathNotFoundException ex)
            {
                target.Dispose();
                throw new FileNotFoundException($"Soubor {path} na SFTP neexistuje.", path, ex);
            }
            catch
            {
                target.Dispose();
                throw;
            }
        });
    }

    private void EnsureDir(SftpClient c, string relDir)
    {
        relDir = StorageExtensions.Norm(relDir);
        if (relDir.Length == 0) { EnsureRoot(c); return; }
        if (_dirs.Contains(relDir)) return;
        var parent = relDir.Contains('/') ? relDir[..relDir.LastIndexOf('/')] : "";
        EnsureDir(c, parent);
        var remote = Remote(relDir);
        var st = Stat(c, remote);
        if (st == null)
        {
            try { c.CreateDirectory(remote); }
            catch (SshException) when (Stat(c, remote)?.IsDir == true) { } // created concurrently
        }
        else if (!st.IsDir) throw new IOException($"Na SFTP existuje soubor {relDir}, ale je potřeba složka.");
        _dirs.Add(relDir);
    }

    private void EnsureRoot(SftpClient c)
    {
        if (_dirs.Contains("")) return;
        if (_root.Length > 0 && _root != "/" && Stat(c, _root) == null)
        {
            // create the root path component by component
            var parts = _root.Split('/');
            var acc = _root.StartsWith('/') ? "" : null;
            foreach (var p in parts)
            {
                if (p.Length == 0) continue;
                acc = acc == null ? p : acc + "/" + p;
                if (Stat(c, acc) == null)
                {
                    try { c.CreateDirectory(acc); }
                    catch (SshException) when (Stat(c, acc)?.IsDir == true) { }
                }
            }
        }
        _dirs.Add("");
    }

    private static string Parent(string rel)
    {
        rel = StorageExtensions.Norm(rel);
        var i = rel.LastIndexOf('/');
        return i < 0 ? "" : rel[..i];
    }

    private void Rename(SftpClient c, string from, string to)
    {
        if (_posixRename != false)
        {
            try
            {
                c.RenameFile(from, to, isPosix: true);
                _posixRename = true;
                return;
            }
            catch (NotSupportedException) { _posixRename = false; }
        }
        // plain SFTP rename fails when the target exists
        try { c.RenameFile(from, to); return; }
        catch (SshException) when (Stat(c, to) != null) { }
        c.DeleteFile(to);
        c.RenameFile(from, to);
    }

    public void Write(string path, Stream data, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var rel = StorageExtensions.Norm(path);
        var remote = Remote(rel);
        var tmp = remote + "." + Guid.NewGuid().ToString("N")[..8] + ".tvtmp";
        var start = data.CanSeek ? data.Position : -1;
        Op(c =>
        {
            if (start >= 0) data.Position = start;
            EnsureDir(c, Parent(rel));
            try
            {
                c.UploadFile(new CancellableStream(data, ct), tmp, canOverride: true);
                ct.ThrowIfCancellationRequested();
                Rename(c, tmp, remote);
            }
            catch
            {
                try { if (c.IsConnected) c.DeleteFile(tmp); } catch { }
                throw;
            }
        }, canRetry: start >= 0);
    }

    public void Delete(string path)
    {
        var remote = Remote(path);
        Op(c =>
        {
            try { c.DeleteFile(remote); }
            catch (SftpPathNotFoundException) { }
        });
    }

    public IEnumerable<StorageItem> List(string prefix, bool recursive)
    {
        var rel = StorageExtensions.Norm(prefix);
        return Op(c =>
        {
            var result = new List<StorageItem>();
            var st = Stat(c, Remote(rel));
            if (st == null || !st.IsDir) return result;
            var queue = new Queue<string>();
            queue.Enqueue(rel);
            while (queue.Count > 0)
            {
                var dir = queue.Dequeue();
                IEnumerable<Renci.SshNet.Sftp.ISftpFile> entries;
                try { entries = c.ListDirectory(Remote(dir)); }
                catch (SftpPathNotFoundException) { continue; }
                foreach (var e in entries)
                {
                    if (e.Name is "." or "..") continue;
                    var p = dir.Length == 0 ? e.Name : dir + "/" + e.Name;
                    if (e.IsDirectory)
                    {
                        if (recursive) queue.Enqueue(p);
                    }
                    else if (e.IsRegularFile && !e.Name.EndsWith(".tvtmp", StringComparison.Ordinal))
                        result.Add(new StorageItem(p, e.Length, e.LastWriteTimeUtc));
                }
            }
            return result;
        });
    }

    public void Move(string from, string to)
    {
        var src = Remote(from);
        var dstRel = StorageExtensions.Norm(to);
        Op(c =>
        {
            if (Stat(c, src) == null) throw new FileNotFoundException($"Soubor {from} na SFTP neexistuje.", from);
            EnsureDir(c, Parent(dstRel));
            Rename(c, src, Remote(dstRel));
        });
    }

    public void SetModified(string path, DateTime utc)
    {
        var remote = Remote(path);
        try { Op(c => c.SetLastWriteTimeUtc(remote, utc.ToUniversalTime())); }
        catch (Exception ex) when (ex is SshException or NotSupportedException) { }
    }

    public StorageSpace? GetSpace()
    {
        try
        {
            return Op(c =>
            {
                var s = c.GetStatus(_root.Length == 0 ? "." : _root);
                var unit = s.BlockSize != 0 ? s.BlockSize : s.FileSystemBlockSize;
                if (unit == 0 || s.TotalBlocks == 0) return null;
                return new StorageSpace((long)(s.AvailableBlocks * unit), (long)(s.TotalBlocks * unit));
            });
        }
        catch (Exception ex) when (ex is NotSupportedException or SshException) { return null; }
    }

    public IDisposable Lock(string path) => HeartbeatLock.Acquire(this, path);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _client?.Disconnect(); } catch { }
            _client?.Dispose();
            _client = null;
        }
    }
}

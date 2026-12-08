using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using TimeVault.Core.Scheduling;
using TimeVault.Core.Storage;

namespace TimeVault.Storage;

/// <summary>
/// WebDAV target (Nextcloud, ownCloud, Synology, Box, rclone serve webdav…) over plain HttpClient.
/// Uploads go to a temp name and are MOVEd over the final name. Listing uses PROPFIND Depth 1 (Depth infinity is often disabled).
/// </summary>
public sealed class WebDavStorage : IBackupStorage
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly HttpMethod Propfind = new("PROPFIND");
    private static readonly HttpMethod Mkcol = new("MKCOL");
    private static readonly HttpMethod MoveMethod = new("MOVE");

    private const string ListBody = """<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/><d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>""";
    private const string QuotaBody = """<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="DAV:"><d:prop><d:quota-available-bytes/><d:quota-used-bytes/></d:prop></d:propfind>""";

    private readonly HttpClient _http;
    private readonly string _base;   // e.g. https://cloud.example.com/remote.php/dav/files/jan (no trailing slash)
    private readonly string _path;   // normalized folder under base
    private readonly string _rootUrl; // base + encoded path + "/"
    private readonly string _display;
    private readonly HashSet<string> _dirs = new(StringComparer.Ordinal);
    private readonly object _dirsGate = new();

    public WebDavStorage(string baseUrl, string? path, string? user, string? password, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) throw new ArgumentException("Není zadána adresa WebDAV serveru.", nameof(baseUrl));
        var b = baseUrl.Trim();
        if (!b.Contains("://")) b = "https://" + b;
        if (!Uri.TryCreate(b, UriKind.Absolute, out var bu) || (bu.Scheme != Uri.UriSchemeHttp && bu.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException($"Neplatná adresa WebDAV serveru: {baseUrl}", nameof(baseUrl));
        _base = bu.AbsoluteUri.TrimEnd('/');
        _path = StorageExtensions.Norm(path);
        _rootUrl = _base + "/" + (_path.Length == 0 ? "" : Enc(_path) + "/");
        _display = _base + "/" + _path;

        if (handler != null) _http = new HttpClient(handler, disposeHandler: false);
        else _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.None,
        });
        _http.Timeout = TimeSpan.FromHours(2);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TimeVault/2");
        if (!string.IsNullOrEmpty(user))
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));

        try { InitRoot(); }
        catch { _http.Dispose(); throw; }
    }

    public string Location => _display;
    public bool SupportsModifiedTime => false;

    internal static string Enc(string rel) => string.Join('/', StorageExtensions.Norm(rel).Split('/').Select(Uri.EscapeDataString));

    private Uri FileUri(string rel) => new(_rootUrl + Enc(rel));
    private Uri DirUri(string rel)
    {
        rel = StorageExtensions.Norm(rel);
        return new Uri(rel.Length == 0 ? _rootUrl : _rootUrl + Enc(rel) + "/");
    }

    private void InitRoot()
    {
        using var r = Send(Propfind, new Uri(_rootUrl), req =>
        {
            req.Headers.Add("Depth", "0");
            req.Content = new StringContent(ListBody, Encoding.UTF8, "application/xml");
        });
        if (r.StatusCode == HttpStatusCode.NotFound)
        {
            // create the target folder chain under the base url
            var acc = "";
            foreach (var seg in _path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                acc = acc.Length == 0 ? seg : acc + "/" + seg;
                MakeCollection(new Uri(_base + "/" + Enc(acc) + "/"));
            }
        }
        else if (r.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
            throw new InvalidOperationException($"Server {_base} nepodporuje WebDAV (PROPFIND vrátil {(int)r.StatusCode}). Zkontroluj adresu.");
        else if ((int)r.StatusCode != 207 && !r.IsSuccessStatusCode)
            throw Fail(r, "otevření složky");
        lock (_dirsGate) _dirs.Add("");
    }

    private HttpResponseMessage Send(HttpMethod method, Uri uri, Action<HttpRequestMessage>? configure = null,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, CancellationToken ct = default)
    {
        var req = new HttpRequestMessage(method, uri);
        configure?.Invoke(req);
        HttpResponseMessage resp;
        try
        {
            resp = Sync.Run(() => _http.SendAsync(req, completion, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or SocketException or IOException)
        {
            var dns = ex.InnerException is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain };
            throw new TargetUnavailableException(dns
                ? $"WebDAV server {uri.Host} nebyl nalezen (DNS)."
                : $"Server {uri.Host}:{uri.Port} neodpovídá ({ex.Message}).", ex);
        }
        finally { req.Dispose(); }
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            resp.Dispose();
            throw new InvalidOperationException("Přihlášení k WebDAV selhalo – zkontroluj jméno a heslo (u Nextcloudu případně heslo aplikace).");
        }
        return resp;
    }

    private static Exception Fail(HttpResponseMessage r, string what)
    {
        var code = (int)r.StatusCode;
        var msg = $"WebDAV: {what} selhalo ({code} {r.ReasonPhrase}).";
        return code switch
        {
            403 => new UnauthorizedAccessException($"WebDAV: {what} – přístup odepřen (403)."),
            507 => new IOException($"WebDAV: na serveru došlo místo (507)."),
            502 or 503 or 504 => new TargetUnavailableException(msg),
            _ => new IOException(msg),
        };
    }

    public bool Exists(string path)
    {
        using var r = Send(HttpMethod.Head, FileUri(path));
        if (r.StatusCode == HttpStatusCode.NotFound) return false;
        if (r.IsSuccessStatusCode) return true;
        // some servers don't allow HEAD – fall back to PROPFIND
        var item = Stat(path);
        return item is { IsDir: false };
    }

    private (bool IsDir, long Size)? Stat(string path)
    {
        using var r = Send(Propfind, FileUri(path), req =>
        {
            req.Headers.Add("Depth", "0");
            req.Content = new StringContent(ListBody, Encoding.UTF8, "application/xml");
        });
        if (r.StatusCode == HttpStatusCode.NotFound) return null;
        if ((int)r.StatusCode != 207) throw Fail(r, "zjištění souboru");
        var e = ParseMultistatus(r).FirstOrDefault();
        return e == null ? null : (e.IsDir, e.Size);
    }

    public Stream OpenRead(string path)
    {
        var r = Send(HttpMethod.Get, FileUri(path), completion: HttpCompletionOption.ResponseHeadersRead);
        if (r.StatusCode == HttpStatusCode.NotFound)
        {
            r.Dispose();
            throw new FileNotFoundException($"Soubor {path} na WebDAV neexistuje.", path);
        }
        if (!r.IsSuccessStatusCode)
        {
            using (r) throw Fail(r, $"čtení {path}");
        }
        return new OwnedStream(Sync.Run(() => r.Content.ReadAsStreamAsync()), r);
    }

    private void MakeCollection(Uri uri)
    {
        using var r = Send(Mkcol, uri);
        // 201 created, 405 already exists (some servers: 301/409 when it exists as well)
        if (r.StatusCode is HttpStatusCode.Created or HttpStatusCode.MethodNotAllowed or HttpStatusCode.OK or HttpStatusCode.NoContent) return;
        if (r.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.MovedPermanently or HttpStatusCode.Forbidden)
        {
            // exists already?
            using var p = Send(Propfind, uri, req => { req.Headers.Add("Depth", "0"); req.Content = new StringContent(ListBody, Encoding.UTF8, "application/xml"); });
            if ((int)p.StatusCode == 207) return;
        }
        throw Fail(r, $"vytvoření složky {Uri.UnescapeDataString(uri.AbsolutePath)}");
    }

    private void EnsureDir(string rel)
    {
        rel = StorageExtensions.Norm(rel);
        lock (_dirsGate) if (_dirs.Contains(rel)) return;
        var parent = rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "";
        EnsureDir(parent);
        MakeCollection(DirUri(rel));
        lock (_dirsGate) _dirs.Add(rel);
    }

    private static string Parent(string rel)
    {
        rel = StorageExtensions.Norm(rel);
        var i = rel.LastIndexOf('/');
        return i < 0 ? "" : rel[..i];
    }

    private void MoveRaw(Uri from, Uri to, string what)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var r = Send(MoveMethod, from, req =>
            {
                req.Headers.Add("Destination", to.AbsoluteUri);
                req.Headers.Add("Overwrite", "T");
            });
            if (r.IsSuccessStatusCode) return;
            if (r.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException($"WebDAV: {what} – zdroj neexistuje.");
            if (attempt == 0 && r.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict or HttpStatusCode.Forbidden)
            {
                // server refuses to overwrite – delete the target and try again
                using var d = Send(HttpMethod.Delete, to);
                continue;
            }
            throw Fail(r, what);
        }
    }

    public void Write(string path, Stream data, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var rel = StorageExtensions.Norm(path);
        EnsureDir(Parent(rel));
        var tmpRel = rel + "." + Guid.NewGuid().ToString("N")[..8] + ".tvtmp";
        var tmp = FileUri(tmpRel);
        try
        {
            using (var r = Send(HttpMethod.Put, tmp, req =>
            {
                var content = new StreamContent(new CancellableStream(data, ct), 1 << 16);
                if (data.CanSeek) content.Headers.ContentLength = data.Length - data.Position;
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                req.Content = content;
            }, ct: ct))
            {
                if (r.StatusCode == HttpStatusCode.Conflict)
                {
                    lock (_dirsGate) _dirs.Clear(); // folder vanished behind our back
                    throw new IOException($"WebDAV: nahrání {rel} selhalo – cílová složka neexistuje (409).");
                }
                if (!r.IsSuccessStatusCode) throw Fail(r, $"nahrání {rel}");
            }
            ct.ThrowIfCancellationRequested();
            MoveRaw(tmp, FileUri(rel), $"přejmenování {rel}");
        }
        catch
        {
            try { using var _ = Send(HttpMethod.Delete, tmp); } catch { }
            throw;
        }
    }

    public void Delete(string path)
    {
        using var r = Send(HttpMethod.Delete, FileUri(path));
        if (r.IsSuccessStatusCode || r.StatusCode == HttpStatusCode.NotFound) return;
        throw Fail(r, $"smazání {path}");
    }

    private sealed record DavEntry(string Href, bool IsDir, long Size, DateTime? Modified);

    private static List<DavEntry> ParseMultistatus(HttpResponseMessage r)
    {
        var xml = Sync.Run(() => r.Content.ReadAsStringAsync());
        var doc = XDocument.Parse(xml);
        var list = new List<DavEntry>();
        foreach (var resp in doc.Descendants(Dav + "response"))
        {
            var href = resp.Element(Dav + "href")?.Value?.Trim();
            if (string.IsNullOrEmpty(href)) continue;
            var props = resp.Elements(Dav + "propstat")
                .Where(ps => (ps.Element(Dav + "status")?.Value ?? " 200 ").Contains(" 200"))
                .Select(ps => ps.Element(Dav + "prop")).Where(p => p != null).ToList();
            bool isDir = props.Any(p => p!.Element(Dav + "resourcetype")?.Element(Dav + "collection") != null);
            long size = 0;
            DateTime? mod = null;
            foreach (var p in props)
            {
                if (long.TryParse(p!.Element(Dav + "getcontentlength")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) size = s;
                if (DateTimeOffset.TryParse(p.Element(Dav + "getlastmodified")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var m))
                    mod = m.UtcDateTime;
            }
            list.Add(new DavEntry(href, isDir, size, mod));
        }
        return list;
    }

    /// <summary>Decoded, NFC-normalized path part of an href (absolute URL or absolute path), without trailing '/'.</summary>
    private static string HrefPath(string href)
    {
        var path = Uri.TryCreate(href, UriKind.Absolute, out var u) && u.Scheme.StartsWith("http") ? u.AbsolutePath : href;
        var q = path.IndexOfAny(['?', '#']);
        if (q >= 0) path = path[..q];
        return Uri.UnescapeDataString(path).TrimEnd('/').Normalize(NormalizationForm.FormC);
    }

    public IEnumerable<StorageItem> List(string prefix, bool recursive)
    {
        var result = new List<StorageItem>();
        var queue = new Queue<string>();
        queue.Enqueue(StorageExtensions.Norm(prefix));
        while (queue.Count > 0)
        {
            var dir = queue.Dequeue();
            var uri = DirUri(dir);
            List<DavEntry> entries;
            using (var r = Send(Propfind, uri, req =>
            {
                req.Headers.Add("Depth", "1");
                req.Content = new StringContent(ListBody, Encoding.UTF8, "application/xml");
            }))
            {
                if (r.StatusCode == HttpStatusCode.NotFound) continue;
                if ((int)r.StatusCode != 207) throw Fail(r, $"výpis složky {dir}");
                entries = ParseMultistatus(r);
            }
            var self = HrefPath(uri.AbsolutePath);
            foreach (var e in entries)
            {
                var hp = HrefPath(e.Href);
                if (hp == self) continue;
                var name = hp[(hp.LastIndexOf('/') + 1)..];
                if (name.Length == 0) continue;
                // keep the server's original form of the name (may be NFD) for later requests
                var raw = e.Href.TrimEnd('/');
                var rawName = Uri.UnescapeDataString(raw[(raw.LastIndexOf('/') + 1)..]);
                if (rawName.Normalize(NormalizationForm.FormC) == name) name = rawName;
                var p = dir.Length == 0 ? name : dir + "/" + name;
                if (e.IsDir)
                {
                    if (recursive) queue.Enqueue(p);
                }
                else if (!name.EndsWith(".tvtmp", StringComparison.Ordinal))
                    result.Add(new StorageItem(p, e.Size, e.Modified));
            }
        }
        return result;
    }

    public void Move(string from, string to)
    {
        var dst = StorageExtensions.Norm(to);
        EnsureDir(Parent(dst));
        MoveRaw(FileUri(from), FileUri(dst), $"přesun {from}");
    }

    public void SetModified(string path, DateTime utc) { }

    public StorageSpace? GetSpace()
    {
        try
        {
            using var r = Send(Propfind, new Uri(_rootUrl), req =>
            {
                req.Headers.Add("Depth", "0");
                req.Content = new StringContent(QuotaBody, Encoding.UTF8, "application/xml");
            });
            if ((int)r.StatusCode != 207) return null;
            var doc = XDocument.Parse(Sync.Run(() => r.Content.ReadAsStringAsync()));
            long? Get(string n) => doc.Descendants(Dav + n).Select(e => long.TryParse(e.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (long?)null).FirstOrDefault(v => v != null);
            var avail = Get("quota-available-bytes");
            var used = Get("quota-used-bytes");
            if (avail is null or < 0) return null; // -1/-2/-3 = unknown/unlimited (Nextcloud)
            return new StorageSpace(avail.Value, avail.Value + Math.Max(used ?? 0, 0));
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException or HttpRequestException) { return null; }
    }

    public IDisposable Lock(string path) => HeartbeatLock.Acquire(this, path);

    public void Dispose() => _http.Dispose();
}

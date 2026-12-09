using System.Net;
using System.Text;
using TimeVault.Core.Config;
using TimeVault.Core.Scheduling;
using TimeVault.Core.Storage;

namespace TimeVault.Storage.Tests;

public class UnreachableTests
{
    [Fact]
    public void Sftp_ClosedPort_Is_TargetUnavailable()
    {
        var ex = Assert.Throws<TargetUnavailableException>(() =>
            new SftpStorage("127.0.0.1", 1, "u", "p", null, null, "", null, null));
        Assert.Contains("127.0.0.1:1", ex.Message);
    }

    [Fact]
    public void WebDav_ClosedPort_Is_TargetUnavailable() =>
        Assert.Throws<TargetUnavailableException>(() => new WebDavStorage("http://127.0.0.1:1/dav", "x", "u", "p"));

    [Fact]
    public void WebDav_UnknownHost_Is_TargetUnavailable() =>
        Assert.Throws<TargetUnavailableException>(() => new WebDavStorage("http://neexistuje.invalid/dav", "x", "u", "p"));

    [Fact]
    public void S3_ClosedPort_Is_TargetUnavailable() =>
        Assert.Throws<TargetUnavailableException>(() => new S3Storage("http://127.0.0.1:1", null, "b", "", "ak", "sk"));

    [Fact]
    public void Factory_Rejects_Local_Kinds_And_Missing_Rclone()
    {
        Assert.Throws<NotSupportedException>(() => StorageFactory.Open(new BackupTarget { Kind = TargetKind.Folder, Path = "/tmp" }, s => s, null, _ => { }, null));
        Assert.Throws<NotSupportedException>(() => StorageFactory.Open(new BackupTarget { Kind = TargetKind.ExternalDrive }, s => s, null, _ => { }, null));
        Assert.Throws<InvalidOperationException>(() => StorageFactory.Open(new BackupTarget { Kind = TargetKind.Rclone, RcloneRemote = "x" }, s => s,
            new RcloneOptions("/nonexistent/rclone", "/nonexistent/rclone.conf"), _ => { }, null));
    }
}

/// <summary>WebDAV parsing against a scripted server: absolute-URL hrefs, encoded Czech names, quota.</summary>
public class WebDavParsingTests
{
    private sealed class Scripted(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        public List<string> Seen { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add($"{request.Method} {request.RequestUri!.AbsoluteUri}");
            return Task.FromResult(f(request));
        }
    }

    private static HttpResponseMessage Multi(string body) =>
        new((HttpStatusCode)207) { Content = new StringContent(body, Encoding.UTF8, "application/xml") };

    [Fact]
    public void Parses_Absolute_Hrefs_And_Quota()
    {
        const string dir = "/dav/z%C3%A1lohy/";
        var h = new Scripted(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var body = req.Content?.ReadAsStringAsync().Result ?? "";
            if (req.Method.Method == "PROPFIND" && body.Contains("quota"))
                return Multi("""<d:multistatus xmlns:d="DAV:"><d:response><d:href>/dav/z%C3%A1lohy/</d:href><d:propstat><d:prop><d:quota-available-bytes>1000</d:quota-available-bytes><d:quota-used-bytes>24</d:quota-used-bytes></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>""");
            if (req.Method.Method == "PROPFIND" && path == dir && req.Headers.GetValues("Depth").First() == "0")
                return Multi("""<d:multistatus xmlns:d="DAV:"><d:response><d:href>/dav/z%C3%A1lohy/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>""");
            if (req.Method.Method == "PROPFIND" && path == dir)
                return Multi("""
                    <D:multistatus xmlns:D="DAV:">
                      <D:response><D:href>https://cloud.example.com/dav/z%c3%a1lohy/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>
                      <D:response><D:href>https://cloud.example.com/dav/z%C3%A1lohy/%C3%9A%C4%8Dty%202026/</D:href><D:propstat><D:prop><D:resourcetype><D:collection/></D:resourcetype></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>
                      <D:response><D:href>/dav/z%C3%A1lohy/a%20b.txt</D:href><D:propstat><D:prop><D:resourcetype/><D:getcontentlength>5</D:getcontentlength><D:getlastmodified>Mon, 12 Jan 2026 10:00:00 GMT</D:getlastmodified></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>
                      <D:response><D:href>/dav/z%C3%A1lohy/x.bin.1234abcd.tvtmp</D:href><D:propstat><D:prop><D:resourcetype/><D:getcontentlength>5</D:getcontentlength></D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>
                    </D:multistatus>
                    """);
            if (req.Method.Method == "PROPFIND" && path == dir + "%C3%9A%C4%8Dty%202026/")
                return Multi("""<d:multistatus xmlns:d="DAV:"><d:response><d:href>/dav/z%C3%A1lohy/%C3%9A%C4%8Dty%202026/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response><d:response><d:href>/dav/z%C3%A1lohy/%C3%9A%C4%8Dty%202026/p%C5%99ehled.xlsx</d:href><d:propstat><d:prop><d:getcontentlength>7</d:getcontentlength></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat><d:propstat><d:prop><d:resourcetype/></d:prop><d:status>HTTP/1.1 404 Not Found</d:status></d:propstat></d:response></d:multistatus>""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var dav = new WebDavStorage("https://cloud.example.com/dav", "zálohy", "jan", "x", h);
        var items = dav.List("", true).OrderBy(i => i.Path, StringComparer.Ordinal).ToList();
        Assert.Equal(["a b.txt", "Účty 2026/přehled.xlsx"], items.Select(i => i.Path));
        Assert.Equal(5, items[0].Size);
        Assert.Equal(new DateTime(2026, 1, 12, 10, 0, 0, DateTimeKind.Utc), items[0].ModifiedUtc);
        Assert.Equal(7, items[1].Size);
        Assert.Equal(["a b.txt"], dav.List("", false).Select(i => i.Path));
        Assert.Equal(new StorageSpace(1000, 1024), dav.GetSpace());
        Assert.Contains("PROPFIND https://cloud.example.com/dav/z%C3%A1lohy/%C3%9A%C4%8Dty%202026/", h.Seen);
    }

    [Fact]
    public void Unauthorized_Is_InvalidOperation()
    {
        var h = new Scripted(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var ex = Assert.Throws<InvalidOperationException>(() => new WebDavStorage("https://cloud.example.com/dav", "", "jan", "spatne", h));
        Assert.Contains("Přihlášení", ex.Message);
    }
}

public class AuthAndHostKeyTests(SftpServer sftp, WebDavServer dav, S3Server s3) : IClassFixture<SftpServer>, IClassFixture<WebDavServer>, IClassFixture<S3Server>
{
    [SkippableFact]
    public void Sftp_WrongPassword_Is_InvalidOperation()
    {
        Skip.If(sftp.S.SkipReason != null, sftp.S.SkipReason);
        var ex = Assert.Throws<InvalidOperationException>(() => new SftpStorage("127.0.0.1", sftp.S.Port, RcloneServer.User, "špatně", null, null, "", null, null));
        Assert.Contains("Přihlášení k SFTP selhalo", ex.Message);
    }

    [SkippableFact]
    public void Sftp_HostKey_TrustOnFirstUse_Then_Pinned()
    {
        Skip.If(sftp.S.SkipReason != null, sftp.S.SkipReason);
        string? learned = null;
        using (var st = new SftpStorage("127.0.0.1", sftp.S.Port, RcloneServer.User, RcloneServer.Pass, null, null, "", null, fp => learned = fp))
            Assert.Equal(st.HostKeyFingerprint, learned);
        Assert.False(string.IsNullOrEmpty(learned));

        // same fingerprint (also in the "SHA256:…=" form) → OK, callback not called again
        var called = false;
        using (new SftpStorage("127.0.0.1", sftp.S.Port, RcloneServer.User, RcloneServer.Pass, null, null, "", "SHA256:" + learned + "=", _ => called = true)) { }
        Assert.False(called);

        // different fingerprint → refused (possible MITM), even with the right password
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new SftpStorage("127.0.0.1", sftp.S.Port, RcloneServer.User, RcloneServer.Pass, null, null, "", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", null));
        Assert.Contains("Otisk klíče serveru", ex.Message);
    }

    [SkippableFact]
    public void Sftp_Reconnects_After_Dropped_Connection()
    {
        Skip.If(sftp.S.SkipReason != null, sftp.S.SkipReason);
        using var st = new SftpStorage("127.0.0.1", sftp.S.Port, RcloneServer.User, RcloneServer.Pass, null, null, "reconnect", null, null);
        st.WriteAllBytes("a.txt", Encoding.UTF8.GetBytes("1"));
        // simulate a dropped session
        var f = typeof(SftpStorage).GetField("_client", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        ((Renci.SshNet.SftpClient)f.GetValue(st)!).Disconnect();
        Assert.Equal("1", Encoding.UTF8.GetString(st.ReadAllBytes("a.txt")));
    }

    [SkippableFact]
    public void WebDav_WrongPassword_Is_InvalidOperation()
    {
        Skip.If(dav.S.SkipReason != null, dav.S.SkipReason);
        var ex = Assert.Throws<InvalidOperationException>(() => new WebDavStorage($"http://127.0.0.1:{dav.S.Port}", "x", RcloneServer.User, "špatně"));
        Assert.Contains("Přihlášení k WebDAV selhalo", ex.Message);
    }

    [SkippableFact]
    public void S3_WrongSecret_And_MissingBucket_Are_InvalidOperation()
    {
        Skip.If(s3.S.SkipReason != null, s3.S.SkipReason);
        var url = $"http://127.0.0.1:{s3.S.Port}";
        var ex = Assert.Throws<InvalidOperationException>(() => new S3Storage(url, null, "bucket", "", RcloneServer.AccessKey, "spatne"));
        Assert.Contains("S3", ex.Message);
        var ex2 = Assert.Throws<InvalidOperationException>(() => new S3Storage(url, null, "neni-bucket", "", RcloneServer.AccessKey, RcloneServer.SecretKey));
        Assert.Contains("neexistuje", ex2.Message);
    }

    [SkippableFact]
    public void Factory_Opens_All_Network_Kinds()
    {
        Skip.If(RcloneTool.Exe == null, RcloneTool.Missing);
        using var t = new TempDir();
        string P(string s) => "enc:" + s;
        string Unprotect(string s) => s[4..];
        var logs = new List<string>();
        string? learned = null;
        var conf = Path.Combine(t.Path, "rclone.conf");
        RcloneConfig.CreateRemote(RcloneTool.Exe!, conf, "lokal", "local", new Dictionary<string, string>());
        var targets = new[]
        {
            new BackupTarget { Kind = TargetKind.Sftp, Host = "127.0.0.1", Port = sftp.S.Port, UserName = RcloneServer.User, ProtectedPassword = P(RcloneServer.Pass), Path = "factory" },
            new BackupTarget { Kind = TargetKind.WebDav, Url = $"http://127.0.0.1:{dav.S.Port}", UserName = RcloneServer.User, ProtectedPassword = P(RcloneServer.Pass), Path = "factory" },
            new BackupTarget { Kind = TargetKind.S3, Endpoint = $"http://127.0.0.1:{s3.S.Port}", Bucket = "bucket", UserName = RcloneServer.AccessKey, ProtectedPassword = P(RcloneServer.SecretKey), Path = "factory" },
            new BackupTarget { Kind = TargetKind.Rclone, RcloneRemote = "lokal", Path = t.Sub("rc").Replace('\\', '/') },
        };
        foreach (var target in targets)
        {
            using var st = StorageFactory.Open(target, Unprotect, new RcloneOptions(RcloneTool.Exe!, conf), logs.Add, fp => learned = fp);
            st.WriteAllBytes("job/x.txt", Encoding.UTF8.GetBytes(target.Kind.ToString()));
            Assert.Equal(target.Kind.ToString(), Encoding.UTF8.GetString(st.ReadAllBytes("job/x.txt")));
            Assert.Equal(["job/x.txt"], st.List("", true).Select(i => i.Path));
        }
        Assert.NotNull(learned);
        Assert.Contains(logs, l => l.Contains("otisk"));
    }
}

public class RcloneConfigTests
{
    [SkippableFact]
    public void Create_List_Delete_Remotes()
    {
        Skip.If(RcloneTool.Exe == null, RcloneTool.Missing);
        using var t = new TempDir();
        var conf = Path.Combine(t.Path, "sub", "rclone.conf");
        Assert.Empty(RcloneConfig.ListRemotes(RcloneTool.Exe!, conf));
        RcloneConfig.CreateRemote(RcloneTool.Exe!, conf, "disk", "local", new Dictionary<string, string>());
        // options with spaces / shell metacharacters are passed verbatim (no shell)
        RcloneConfig.CreateRemote(RcloneTool.Exe!, conf, "zalias", "alias", new Dictionary<string, string> { ["remote"] = "disk:/tmp/a b; echo pwned & \"x\"" });
        Assert.Equal(["disk", "zalias"], RcloneConfig.ListRemotes(RcloneTool.Exe!, conf).OrderBy(x => x));
        Assert.Contains("remote = disk:/tmp/a b; echo pwned & \"x\"", File.ReadAllText(conf));
        Assert.Null(RcloneConfig.Test(RcloneTool.Exe!, conf, "disk:" + t.Path.Replace('\\', '/')));
        RcloneConfig.DeleteRemote(RcloneTool.Exe!, conf, "zalias");
        Assert.Equal(["disk"], RcloneConfig.ListRemotes(RcloneTool.Exe!, conf));
        Assert.Throws<ArgumentException>(() => RcloneConfig.CreateRemote(RcloneTool.Exe!, conf, "--config", "local", new Dictionary<string, string>()));
        Assert.Throws<ArgumentException>(() => RcloneConfig.CreateRemote(RcloneTool.Exe!, conf, "ok", "local", new Dictionary<string, string> { ["--x"] = "1" }));
    }

    [SkippableFact]
    public void Password_Options_Are_Obscured()
    {
        Skip.If(RcloneTool.Exe == null, RcloneTool.Missing);
        using var t = new TempDir();
        var conf = Path.Combine(t.Path, "rclone.conf");
        RcloneConfig.CreateRemote(RcloneTool.Exe!, conf, "dav", "webdav", new Dictionary<string, string> { ["url"] = "https://x.example/dav", ["user"] = "jan", ["pass"] = "TajneHeslo123" });
        var text = File.ReadAllText(conf);
        Assert.Contains("url = https://x.example/dav", text);
        Assert.DoesNotContain("TajneHeslo123", text);
    }

    [SkippableFact]
    public void Providers_Detect_OAuth()
    {
        Skip.If(RcloneTool.Exe == null, RcloneTool.Missing);
        var p = RcloneConfig.Providers(RcloneTool.Exe!);
        Assert.True(p.Count > 30);
        Assert.True(p.Single(x => x.Name == "drive").UsesOAuth);
        Assert.True(p.Single(x => x.Name == "onedrive").UsesOAuth);
        Assert.False(p.Single(x => x.Name == "s3").UsesOAuth);
        Assert.False(p.Single(x => x.Name == "sftp").UsesOAuth);
        Assert.Contains(p.Single(x => x.Name == "sftp").Options, o => o.Name == "pass" && o.IsPassword);
    }

    [SkippableFact]
    public void Missing_Remote_Fails_Clearly()
    {
        Skip.If(RcloneTool.Exe == null, RcloneTool.Missing);
        using var t = new TempDir();
        var conf = Path.Combine(t.Path, "rclone.conf");
        File.WriteAllText(conf, "");
        var ex = Assert.ThrowsAny<Exception>(() => new RcloneStorage(RcloneTool.Exe!, conf, "neni", "x"));
        Assert.True(ex is InvalidOperationException, ex.ToString());
    }

    [SkippableFact]
    public void Dispose_Kills_Rclone()
    {
        Skip.If(RcloneTool.Exe == null, RcloneTool.Missing);
        using var t = new TempDir();
        var conf = Path.Combine(t.Path, "rclone.conf");
        RcloneConfig.CreateRemote(RcloneTool.Exe!, conf, "disk", "local", new Dictionary<string, string>());
        var st = new RcloneStorage(RcloneTool.Exe!, conf, "disk", t.Sub("d").Replace('\\', '/'));
        var port = st.Host.Port;
        st.WriteAllBytes("a", [1]);
        st.Dispose();
        Assert.Throws<TargetUnavailableException>(() => new WebDavStorage($"http://127.0.0.1:{port}", "", "tv", "x"));
    }
}

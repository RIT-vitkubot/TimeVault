using System.Text;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Storage;

namespace TimeVault.Storage.Tests;

/// <summary>Behaviour every backend must share (the engine relies on it). Each test gets a fresh, empty root.</summary>
public abstract class StorageContract
{
    /// <summary>Opens the backend at a fresh root folder; calls Skip when the backend isn't available.</summary>
    protected abstract IBackupStorage Open(string root);

    private IBackupStorage Fresh() => Open("t-" + Guid.NewGuid().ToString("N")[..8]);

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);
    private static string S(IBackupStorage st, string p) => Encoding.UTF8.GetString(st.ReadAllBytes(p));

    [SkippableFact]
    public void Write_Read_Overwrite()
    {
        using var st = Fresh();
        Assert.Empty(st.List("", true));
        st.WriteAllBytes("a/b/c.txt", B("první"));
        Assert.True(st.Exists("a/b/c.txt"));
        Assert.Equal("první", S(st, "a/b/c.txt"));
        st.WriteAllBytes("a/b/c.txt", B("druhá verze"));
        Assert.Equal("druhá verze", S(st, "a/b/c.txt"));
        st.WriteAllBytes("empty", []);
        Assert.Empty(st.ReadAllBytes("empty"));
        Assert.Equal(2, st.List("", true).Count());
    }

    [SkippableFact]
    public void Missing_File_Throws_FileNotFound_And_Delete_Is_Silent()
    {
        using var st = Fresh();
        Assert.False(st.Exists("nic.txt"));
        Assert.False(st.Exists("složka/nic.txt"));
        Assert.Throws<FileNotFoundException>(() => st.OpenRead("nic.txt"));
        Assert.Throws<FileNotFoundException>(() => st.OpenRead("neni/nic.txt"));
        st.Delete("nic.txt");
        st.Delete("neni/nic.txt");
        st.WriteAllBytes("x/y.bin", B("1"));
        st.Delete("x/y.bin");
        Assert.False(st.Exists("x/y.bin"));
        Assert.Empty(st.List("", true));
        Assert.Empty(st.List("neexistuje", true));
    }

    [SkippableFact]
    public void List_Recursive_And_Flat_Return_Full_Paths()
    {
        using var st = Fresh();
        st.WriteAllBytes("root.txt", B("r"));
        st.WriteAllBytes("data/1.bin", B("12"));
        st.WriteAllBytes("data/sub/2.bin", B("123"));
        st.WriteAllBytes("data/sub/deep/3.bin", B("1234"));
        st.WriteAllBytes("other/4.bin", B("12345"));

        Assert.Equal(["data/1.bin", "data/sub/2.bin", "data/sub/deep/3.bin", "other/4.bin", "root.txt"],
            st.List("", true).Select(i => i.Path).OrderBy(p => p, StringComparer.Ordinal));
        Assert.Equal(["root.txt"], st.List("", false).Select(i => i.Path));
        Assert.Equal(["data/1.bin"], st.List("data", false).Select(i => i.Path));
        Assert.Equal(["data/1.bin", "data/sub/2.bin", "data/sub/deep/3.bin"], st.List("data/", true).Select(i => i.Path).OrderBy(p => p, StringComparer.Ordinal));
        Assert.Equal(["data/sub/2.bin"], st.List("data/sub", false).Select(i => i.Path));
        var sizes = st.List("", true).ToDictionary(i => i.Path, i => i.Size);
        Assert.Equal(4, sizes["data/sub/deep/3.bin"]);
        Assert.Equal(1, sizes["root.txt"]);

        // scoped views see paths relative to their folder
        var sub = st.Sub("data");
        Assert.Equal(["1.bin", "sub/2.bin", "sub/deep/3.bin"], sub.List("", true).Select(i => i.Path).OrderBy(p => p, StringComparer.Ordinal));
    }

    [SkippableFact]
    public void Move_Renames_Into_New_Folder_And_Overwrites()
    {
        using var st = Fresh();
        st.WriteAllBytes("a.txt", B("A"));
        st.Move("a.txt", "archiv/2026-01-01/a.txt");
        Assert.False(st.Exists("a.txt"));
        Assert.Equal("A", S(st, "archiv/2026-01-01/a.txt"));
        st.WriteAllBytes("b.txt", B("B"));
        st.Move("b.txt", "archiv/2026-01-01/a.txt");
        Assert.Equal("B", S(st, "archiv/2026-01-01/a.txt"));
        Assert.Single(st.List("", true));
    }

    [SkippableFact]
    public void Czech_And_Space_Names_RoundTrip()
    {
        using var st = Fresh();
        var names = new[] { "Účty 2026/přehled.xlsx", "Dokumenty/Žluťoučký kůň/úpěl ďábelské ódy.txt", "a b/c+d&e=f #1 (kopie) 50%.txt", "ěščřžýáíé ŮÚ.bin" };
        foreach (var n in names) st.WriteAllBytes(n, B("obsah " + n));
        foreach (var n in names)
        {
            Assert.True(st.Exists(n), n);
            Assert.Equal("obsah " + n, S(st, n));
        }
        var listed = st.List("", true).Select(i => i.Path.Normalize(NormalizationForm.FormC)).OrderBy(p => p, StringComparer.Ordinal).ToList();
        Assert.Equal(names.OrderBy(p => p, StringComparer.Ordinal), listed);
        Assert.Equal(["Účty 2026/přehled.xlsx"], st.List("Účty 2026", false).Select(i => i.Path.Normalize(NormalizationForm.FormC)));
        // listed names must be usable for further requests
        foreach (var i in st.List("", true)) Assert.True(st.Exists(i.Path), i.Path);
        st.Move("Účty 2026/přehled.xlsx", "Účty 2026/archiv/přehled starý.xlsx");
        Assert.True(st.Exists("Účty 2026/archiv/přehled starý.xlsx"));
        st.Delete("ěščřžýáíé ŮÚ.bin");
        Assert.False(st.Exists("ěščřžýáíé ŮÚ.bin"));
    }

    [SkippableFact]
    public void Large_File_6MB()
    {
        using var st = Fresh();
        var data = new byte[6 * 1024 * 1024 + 123];
        new Random(42).NextBytes(data);
        st.WriteAllBytes("velký/soubor.bin", data);
        Assert.Equal(data.Length, st.List("", true).Single().Size);
        Assert.Equal(data, st.ReadAllBytes("velký/soubor.bin"));
        // non-seekable source stream
        using (var ns = new NonSeekable(new MemoryStream(data))) st.Write("velký/kopie.bin", ns);
        Assert.Equal(data, st.ReadAllBytes("velký/kopie.bin"));
    }

    [SkippableFact]
    public void Write_Cancelled_Leaves_No_File()
    {
        using var st = Fresh();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => st.WriteAllBytes("zrušeno.bin", new byte[1000], cts.Token));
        Assert.False(st.Exists("zrušeno.bin"));
        Assert.Empty(st.List("", true));
    }

    [SkippableFact]
    public void HeartbeatLock_Excludes_Second_Holder()
    {
        using var st = Fresh();
        using (st.Lock("repo/lock"))
        {
            Assert.True(st.Exists("repo/lock"));
            Assert.Throws<StorageLockedException>(() => st.Lock("repo/lock"));
        }
        Assert.False(st.Exists("repo/lock"));
        using (st.Lock("repo/lock")) { }
    }

    [SkippableFact]
    public void ModifiedTime_Kept_When_Supported()
    {
        using var st = Fresh();
        st.WriteAllBytes("m.txt", B("x"));
        var when = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        st.SetModified("m.txt", when);
        var item = st.List("", false).Single();
        if (st.SupportsModifiedTime)
        {
            Assert.NotNull(item.ModifiedUtc);
            Assert.InRange((item.ModifiedUtc!.Value - when).Duration().TotalSeconds, 0, 2);
        }
        _ = st.GetSpace(); // must not throw
    }

    [SkippableFact]
    public void Timeline_Backup_And_Restore_EndToEnd()
    {
        using var t = new TempDir();
        var src = t.Sub("src");
        File.WriteAllText(Path.Combine(src, "a.txt"), "jedna");
        Directory.CreateDirectory(Path.Combine(src, "Účty 2026"));
        File.WriteAllText(Path.Combine(src, "Účty 2026", "přehled.xlsx"), "tabulka");
        var big = new byte[1_500_000]; new Random(9).NextBytes(big);
        Directory.CreateDirectory(Path.Combine(src, "b"));
        File.WriteAllBytes(Path.Combine(src, "b", "big.bin"), big);

        using var st = Fresh();
        var job = new BackupJob { Name = "Moje data", SourcePath = src, Mode = BackupMode.Timeline };
        var now = DateTime.UtcNow;
        var r1 = BackupEngine.Run(new BackupContext { Job = job, Storage = st.Sub(job.EffectiveSubfolder), NowUtc = now, RepoPassword = "heslo" });
        Assert.True(r1.Result == RunResult.Success, r1.Message);
        File.WriteAllText(Path.Combine(src, "a.txt"), "dva");
        var r2 = BackupEngine.Run(new BackupContext { Job = job, Storage = st.Sub(job.EffectiveSubfolder), NowUtc = now.AddMinutes(1), RepoPassword = "heslo" });
        Assert.True(r2.Result == RunResult.Success, r2.Message);
        Assert.DoesNotContain(st.List("", true), i => i.Path.EndsWith("/lock"));

        var repo = SnapshotRepository.Open(st.Sub(job.EffectiveSubfolder), "heslo");
        var ids = repo.ListSnapshotIds();
        Assert.Equal(2, ids.Count);
        var first = repo.LoadSnapshot(ids.Min()!);
        var dest = t.Sub("restore");
        var outcome = Timeline.Restore(repo, first, new RestoreRequest(), dest);
        Assert.Empty(outcome.Errors);
        Assert.Equal("jedna", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.Equal("tabulka", File.ReadAllText(Path.Combine(dest, "Účty 2026", "přehled.xlsx")));
        Assert.Equal(big, File.ReadAllBytes(Path.Combine(dest, "b", "big.bin")));
        var dest2 = t.Sub("restore2");
        Timeline.Restore(repo, repo.LoadSnapshot(ids.Max()!), new RestoreRequest(), dest2);
        Assert.Equal("dva", File.ReadAllText(Path.Combine(dest2, "a.txt")));

        var v = repo.Verify(100, null, CancellationToken.None);
        Assert.NotNull(v);
    }

    [SkippableFact]
    public void Mirror_Backup_And_Restore_EndToEnd()
    {
        using var t = new TempDir();
        var src = t.Sub("src");
        File.WriteAllText(Path.Combine(src, "a.txt"), "A");
        Directory.CreateDirectory(Path.Combine(src, "Fotky léto"));
        File.WriteAllText(Path.Combine(src, "Fotky léto", "moře 1.jpg"), "jpg");
        using var st = Fresh();
        var job = new BackupJob { Name = "Zrcadlo", SourcePath = src, Mode = BackupMode.Mirror, MirrorDeleteMode = MirrorDeleteMode.Archive };
        BackupOutcome Run() => BackupEngine.Run(new BackupContext { Job = job, Storage = st.Sub(job.EffectiveSubfolder), NowUtc = DateTime.UtcNow });
        var r = Run();
        Assert.True(r.Result == RunResult.Success, r.Message);
        Assert.Equal(2, r.Stats.Added);
        Assert.Equal(RunResult.NoChanges, Run().Result);
        File.Delete(Path.Combine(src, "a.txt"));
        Assert.Equal(1, Run().Stats.Deleted);
        Assert.False(st.Exists("Zrcadlo/a.txt"));

        var dest = t.Sub("r");
        var res = Timeline.RestoreMirror(st.Sub("Zrcadlo"), new RestoreRequest(), dest);
        Assert.Equal(1, res.FilesRestored);
        Assert.Equal("jpg", File.ReadAllText(Path.Combine(dest, "Fotky léto", "moře 1.jpg")));
    }
}

internal sealed class NonSeekable(Stream inner) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}

/// <summary>Sanity check of the contract itself against the reference implementation.</summary>
public sealed class FileSystemContract : StorageContract, IDisposable
{
    private readonly TempDir _t = new();
    protected override IBackupStorage Open(string root) => new FileSystemStorage(Path.Combine(_t.Path, root));
    public void Dispose() => _t.Dispose();
}

public sealed class SftpContract(SftpServer fx) : StorageContract, IClassFixture<SftpServer>
{
    protected override IBackupStorage Open(string root)
    {
        Skip.If(fx.S.SkipReason != null, fx.S.SkipReason);
        return new SftpStorage("127.0.0.1", fx.S.Port, RcloneServer.User, RcloneServer.Pass, null, null, root, null, null);
    }
}

public sealed class WebDavContract(WebDavServer fx) : StorageContract, IClassFixture<WebDavServer>
{
    protected override IBackupStorage Open(string root)
    {
        Skip.If(fx.S.SkipReason != null, fx.S.SkipReason);
        return new WebDavStorage($"http://127.0.0.1:{fx.S.Port}/", "zálohy/" + root + " x", RcloneServer.User, RcloneServer.Pass);
    }
}

public sealed class S3Contract(S3Server fx) : StorageContract, IClassFixture<S3Server>
{
    protected override IBackupStorage Open(string root)
    {
        Skip.If(fx.S.SkipReason != null, fx.S.SkipReason);
        return new S3Storage($"http://127.0.0.1:{fx.S.Port}", null, "bucket", "prefix/" + root, RcloneServer.AccessKey, RcloneServer.SecretKey)
        {
            MultipartThreshold = 5L << 20, // exercise multipart upload with the 6 MB test file
            PartSize = 5L << 20,
        };
    }
}

public sealed class RcloneContract : StorageContract, IDisposable
{
    private readonly TempDir _t = new();
    private readonly string _conf;

    public RcloneContract()
    {
        _conf = Path.Combine(_t.Path, "rclone.conf");
        if (RcloneTool.Exe != null) RcloneConfig.CreateRemote(RcloneTool.Exe, _conf, "místní", "local", new Dictionary<string, string>());
    }

    protected override IBackupStorage Open(string root)
    {
        Skip.If(RcloneTool.Exe == null, RcloneTool.Missing);
        var dir = _t.Sub(root).Replace('\\', '/');
        return new RcloneStorage(RcloneTool.Exe!, _conf, "místní", dir);
    }

    public void Dispose() => _t.Dispose();
}

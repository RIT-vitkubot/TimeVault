using System.Diagnostics;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Ipc;
using TimeVault.Core.Scheduling;
using TimeVault.Core.Storage;

namespace TimeVault.Core.Tests;

/// <summary>Regression tests from the full audit: situations where backed-up data could get lost or a job got stuck.</summary>
public class AuditTests
{
    /// <summary>Makes a folder unreadable for the current user until disposed.</summary>
    private sealed class Unreadable : IDisposable
    {
        private readonly string _dir;
        public Unreadable(string dir)
        {
            _dir = dir;
            if (OperatingSystem.IsWindows()) Icacls($"\"{dir}\" /deny *S-1-1-0:(RD)");
            else File.SetUnixFileMode(dir, UnixFileMode.None);
        }
        public void Dispose()
        {
            if (OperatingSystem.IsWindows()) Icacls($"\"{_dir}\" /remove:d *S-1-1-0");
            else File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        private static void Icacls(string args)
        {
            using var p = Process.Start(new ProcessStartInfo("icacls", args) { UseShellExecute = false, CreateNoWindow = true })!;
            p.WaitForExit();
        }
    }

    [Theory]
    [InlineData(MirrorDeleteMode.Delete)]
    [InlineData(MirrorDeleteMode.Archive)]
    public void Mirror_UnreadableFolder_IsNotTreatedAsDeleted(MirrorDeleteMode mode)
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var nas = t.Sub("nas");
        Files.Write(src, "ok.txt", "1"); Files.Write(src, "tajne/a.txt", "dulezite");
        var job = new BackupJob { Name = "M", SourcePath = src, Mode = BackupMode.Mirror, MirrorDeleteMode = mode };
        Run.Backup(job, nas);
        using (new Unreadable(Path.Combine(src, "tajne")))
        {
            var o = Run.Backup(job, nas);
            Assert.Equal(RunResult.Warning, o.Result);
            Assert.Equal(0, o.Stats.Deleted);
        }
        Assert.True(File.Exists(Path.Combine(nas, "M", "tajne", "a.txt")));
    }

    [Fact]
    public void Timeline_UnreadableFolder_KeepsPreviousVersions()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var nas = t.Sub("nas");
        Files.Write(src, "ok.txt", "1"); Files.Write(src, "tajne/a.txt", "dulezite");
        var job = new BackupJob { Name = "T", SourcePath = src, Mode = BackupMode.Timeline };
        Run.Backup(job, nas, DateTime.UtcNow.AddHours(-1));
        Files.Write(src, "ok.txt", "nova verze");
        using (new Unreadable(Path.Combine(src, "tajne")))
            Assert.Equal(0, Run.Backup(job, nas).Stats.Deleted);
        Assert.Contains(Run.Repo(job, nas).LoadLatest()!.Files, f => f.Path == "tajne/a.txt");
    }

    [Fact]
    public void Mirror_UnreadableRoot_Fails_AndKeepsEverything()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var nas = t.Sub("nas");
        Files.Write(src, "a.txt", "1");
        var job = new BackupJob { Name = "M", SourcePath = src, Mode = BackupMode.Mirror, MirrorDeleteMode = MirrorDeleteMode.Delete };
        Run.Backup(job, nas);
        using (new Unreadable(src)) Assert.ThrowsAny<Exception>(() => Run.Backup(job, nas));
        Assert.True(File.Exists(Path.Combine(nas, "M", "a.txt")));
    }

    [Fact]
    public void Mirror_EmptySource_DoesNotWipeTheBackup()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var nas = t.Sub("nas");
        Files.Write(src, "a.txt", "1"); Files.Write(src, "b.txt", "2");
        var job = new BackupJob { Name = "M", SourcePath = src, Mode = BackupMode.Mirror, MirrorDeleteMode = MirrorDeleteMode.Delete };
        Run.Backup(job, nas);
        File.Delete(Path.Combine(src, "a.txt")); File.Delete(Path.Combine(src, "b.txt"));
        Assert.Equal(RunResult.Warning, Run.Backup(job, nas).Result);
        Assert.True(File.Exists(Path.Combine(nas, "M", "a.txt")));
    }

    [Fact]
    public void SwitchingTimelineToMirror_DoesNotDestroyHistory()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var nas = t.Sub("nas");
        Files.Write(src, "a.txt", "1");
        var job = new BackupJob { Name = "X", SourcePath = src, Mode = BackupMode.Timeline };
        Run.Backup(job, nas);
        job.Mode = BackupMode.Mirror; job.MirrorDeleteMode = MirrorDeleteMode.Delete;
        try { Run.Backup(job, nas); } catch (InvalidOperationException) { }
        Assert.Single(Run.Repo(job, nas).ListSnapshotIds());
        Assert.True(Run.Repo(job, nas).Verify(100, null, default).Ok);
    }

    [Fact]
    public void Mirror_NewlyExcludedFolder_StaysOnTarget()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var nas = t.Sub("nas");
        Files.Write(src, "a.txt", "1"); Files.Write(src, "cache/x/y.bin", "2");
        var job = new BackupJob { Name = "M", SourcePath = src, Mode = BackupMode.Mirror, MirrorDeleteMode = MirrorDeleteMode.Delete };
        Run.Backup(job, nas);
        job.Excludes.Add("cache");
        Run.Backup(job, nas);
        Assert.True(File.Exists(Path.Combine(nas, "M", "cache", "x", "y.bin")));
    }

    private sealed class Conn : ITargetConnector
    {
        public HashSet<string> Down { get; } = new();
        public Func<BackupTarget, IBackupStorage>? Factory;
        public int Opens;
        public IBackupStorage Open(BackupTarget t)
        {
            Opens++;
            if (Down.Contains(t.Id)) throw new TargetUnavailableException("nedostupné");
            return Factory?.Invoke(t) ?? new FileSystemStorage(t.Path);
        }
        public bool? QuickCheck(BackupTarget t) => !Down.Contains(t.Id);
    }

    private static (VaultEngine E, ConfigStore S, Conn C, string Src) Engine(TempDir t, Action<BackupJob> cfgJob, int targets = 1, Func<DateTime>? now = null)
    {
        var src = t.Sub("src"); Files.Write(src, "a.txt", "ahoj");
        var store = new ConfigStore(Path.Combine(t.Path, "config.json"));
        var cfg = new AppConfig();
        for (int i = 0; i < targets; i++) cfg.Targets.Add(new BackupTarget { Id = "t" + i, Name = "nas" + i, Path = Path.Combine(t.Path, "nas" + i) });
        var job = new BackupJob { Id = "j", Name = "Docs", SourcePath = src, TargetIds = cfg.Targets.Select(x => x.Id).ToList(), Mode = BackupMode.Timeline, Schedule = { Kind = ScheduleKind.Manual }, VerifyEveryDays = 0 };
        cfgJob(job); cfg.Jobs.Add(job); store.Save(cfg);
        var c = new Conn();
        return (new VaultEngine(store, Path.Combine(t.Path, "state.json"), c, new FakeProbe(), new PlainSecrets(), utcNow: now, commands: new FakeCommands()) { ReconnectDelay = TimeSpan.FromMilliseconds(20) }, store, c, src);
    }
    private static void Go(VaultEngine e) { e.RunNow("j"); e.WaitForIdle(TimeSpan.FromSeconds(60)); }

    [Fact]
    public void Verify_CorruptChunk_IsRepairedByNextBackup()
    {
        using var t = new TempDir();
        var (e, _, _, _) = Engine(t, j => { j.VerifyReadPercent = 100; });
        Go(e);
        var obj = Directory.GetFiles(Path.Combine(t.Path, "nas0", "Docs", "objects"), "*", SearchOption.AllDirectories).Single();
        File.WriteAllText(obj, "Rposkozeno");
        e.StartVerify("j"); e.WaitForIdle(TimeSpan.FromSeconds(30));
        Assert.Equal(RunResult.Failed, e.GetStatus().Jobs[0].Targets[0].LastVerifyResult);
        Go(e);
        var repo = SnapshotRepository.Open(new FileSystemStorage(Path.Combine(t.Path, "nas0", "Docs")), null);
        Assert.True(repo.Verify(100, null, default).Ok);
    }

    [Fact]
    public void ChangePassword_OneTargetOffline_LeavesEveryTargetUsable()
    {
        using var t = new TempDir();
        var (e, s, c, _) = Engine(t, j => { j.Encryption.Enabled = true; j.Encryption.ProtectedPassword = "enc:stare-heslo"; }, targets: 2);
        Go(e);
        c.Down.Add("t1");
        Assert.ThrowsAny<Exception>(() => e.ChangeRepoPassword(new RepoPasswordChange { JobId = "j", NewPassword = "nove-heslo" }));
        c.Down.Clear();
        var pw = s.Snapshot().Jobs[0].Encryption.ProtectedPassword![4..];
        foreach (var n in new[] { "nas0", "nas1" })
            Assert.Single(SnapshotRepository.Open(new FileSystemStorage(Path.Combine(t.Path, n, "Docs")), pw).ListSnapshotIds());
    }

    [Fact]
    public void RenamingJob_KeepsItsBackupFolder()
    {
        using var t = new TempDir();
        var (e, s, _, _) = Engine(t, _ => { });
        Go(e);
        var cfg = e.GetConfigForClient(); cfg.Jobs[0].Name = "Dokumenty";
        e.SaveConfigFromClient(cfg);
        Assert.Equal("Docs", s.Snapshot().Jobs[0].EffectiveSubfolder);
        Assert.Single(e.ListSnapshots(new SnapshotRef { JobId = "j" }));
    }

    [Fact]
    public void TwoJobsIntoSameFolder_AreRejected()
    {
        using var t = new TempDir();
        var (e, _, _, src) = Engine(t, _ => { });
        var cfg = e.GetConfigForClient();
        cfg.Jobs.Add(new BackupJob { Id = "k", Name = "Jina", TargetSubfolder = "docs", SourcePath = src, TargetIds = { "t0" }, Mode = BackupMode.Mirror });
        Assert.Throws<InvalidOperationException>(() => e.SaveConfigFromClient(cfg));
    }

    [Fact]
    public void UserCancel_DoesNotRestartImmediately()
    {
        using var t = new TempDir();
        var clock = DateTime.UtcNow;
        Conn conn; VaultEngine e;
        (e, _, conn, _) = Engine(t, j => { j.Schedule.Kind = ScheduleKind.Interval; j.Schedule.IntervalMinutes = 60; }, now: () => clock);
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        conn.Factory = tg => { started.Set(); release.Wait(10000); return new FileSystemStorage(tg.Path); };
        e.Tick(); Assert.True(started.Wait(10000));
        e.Cancel("j"); release.Set(); e.WaitForIdle(TimeSpan.FromSeconds(30));
        Assert.Equal(RunResult.Cancelled, e.GetStatus().Jobs[0].LastResult);
        int opens = conn.Opens;
        clock = clock.AddSeconds(20); e.Tick(); e.WaitForIdle(TimeSpan.FromSeconds(30));
        Assert.Equal(opens, conn.Opens);
        clock = clock.AddMinutes(61); e.Tick(); e.WaitForIdle(TimeSpan.FromSeconds(30));
        Assert.Equal(RunResult.Success, e.GetStatus().Jobs[0].LastResult);
    }

    [Fact]
    public void UnreachableTarget_IsInRunHistory()
    {
        using var t = new TempDir();
        var (e, _, c, _) = Engine(t, _ => { });
        c.Down.Add("t0"); Go(e);
        Assert.Contains(e.GetRunHistory(null, 10), r => r.Result == RunResult.Failed);
    }

    [Fact]
    public void Reconnect_KeepsTrying_WhenTargetIsStillDown()
    {
        using var t = new TempDir();
        var (e, _, c, _) = Engine(t, _ => { });
        int n = 0;
        c.Factory = tg => ++n switch
        {
            1 => new Dropped(new FileSystemStorage(tg.Path)),
            2 => throw new TargetUnavailableException("ještě ne"),
            _ => new FileSystemStorage(tg.Path),
        };
        Go(e);
        Assert.Equal(RunResult.Success, e.GetStatus().Jobs[0].LastResult);
    }

    private sealed class Dropped(IBackupStorage inner) : IBackupStorage
    {
        public string Location => inner.Location; public bool SupportsModifiedTime => true;
        public bool Exists(string p) => throw new TargetUnavailableException("spadlo");
        public Stream OpenRead(string p) => inner.OpenRead(p);
        public void Write(string p, Stream d, CancellationToken ct = default) => throw new TargetUnavailableException("spadlo");
        public void Delete(string p) { } public IEnumerable<StorageItem> List(string p, bool r) => inner.List(p, r);
        public void Move(string a, string b) { } public void SetModified(string p, DateTime u) { }
        public StorageSpace? GetSpace() => null; public IDisposable Lock(string p) => inner.Lock(p); public void Dispose() { }
    }

    [Fact]
    public void DamagedLocalManifestCache_IsIgnored()
    {
        using var t = new TempDir();
        var (e, _, _, src) = Engine(t, _ => { });
        Go(e); Files.Write(src, "b.txt", "b"); Go(e);
        var files = Directory.GetFiles(Path.Combine(t.Path, "cache"), "*.json.gz", SearchOption.AllDirectories).Where(f => f.Contains("manifests")).ToList();
        Assert.NotEmpty(files);
        foreach (var f in files) File.WriteAllBytes(f, new byte[100]);
        Assert.NotEmpty(e.SearchHistory(new SnapshotRef { JobId = "j", Query = "a.txt" }));
        Files.Write(src, "c.txt", "c"); Go(e);
        Assert.Equal(RunResult.Success, e.GetStatus().Jobs[0].LastResult);
    }

    [Fact]
    public void BrokenConfig_IsRestoredFromBackupCopy()
    {
        using var t = new TempDir();
        var p = Path.Combine(t.Path, "config.json");
        var s = new ConfigStore(p);
        var cfg = new AppConfig(); cfg.Targets.Add(new BackupTarget { Name = "nas" });
        s.Save(cfg); s.Save(cfg);
        File.WriteAllBytes(p, new byte[200]); // what a power loss leaves behind
        Assert.Single(new ConfigStore(p).Snapshot().Targets);
    }
}

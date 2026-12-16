using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Scheduling;
using TimeVault.Core.Security;
using TimeVault.Core.Storage;

namespace TimeVault.Core.Tests;

public class ExcludeTests
{
    [Theory]
    [InlineData("node_modules", "a/node_modules", true)]
    [InlineData("node_modules", "node_modules", true)]
    [InlineData("*.tmp", "x/y/file.TMP", true)]
    [InlineData("*.tmp", "x/file.tmpx", false)]
    [InlineData("~$*", "docs/~$report.docx", true)]
    [InlineData("Projekty/*/bin", "Projekty/A/bin", true)]
    [InlineData("Projekty/*/bin", "Projekty/A/B/bin", false)]
    [InlineData("**/cache", "a/b/cache", true)]
    [InlineData("**/cache", "cache", true)]
    [InlineData("/build", "build", true)]
    [InlineData("/build", "src/build", false)]
    public void Matches(string pattern, string path, bool expected) =>
        Assert.Equal(expected, new ExcludeMatcher(new[] { pattern }).IsExcluded(path));
}

public class ChunkerTests
{
    private static List<byte[]> Chunks(byte[] data)
    {
        var list = new List<byte[]>();
        Chunker.Split(new MemoryStream(data), c => list.Add(c.ToArray()));
        return list;
    }

    [Fact]
    public void ReassemblesExactly_AndRespectsBounds()
    {
        var data = Files.Random(13 * 1024 * 1024 + 123, 1);
        var chunks = Chunks(data);
        Assert.Equal(data, chunks.SelectMany(c => c).ToArray());
        Assert.True(chunks.Count >= 3);
        Assert.All(chunks.Take(chunks.Count - 1), c => Assert.InRange(c.Length, Chunker.MinSize, Chunker.MaxSize));
    }

    [Fact]
    public void InsertInMiddle_KeepsMostChunks()
    {
        var data = Files.Random(20 * 1024 * 1024, 2);
        var modified = data.Take(10_000_000).Concat(new byte[] { 1, 2, 3, 4, 5 }).Concat(data.Skip(10_000_000)).ToArray();
        var a = Chunks(data).Select(c => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(c))).ToHashSet();
        var b = Chunks(modified).Select(c => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(c))).ToList();
        var shared = b.Count(a.Contains);
        Assert.True(shared >= b.Count - 2, $"shared {shared} of {b.Count}");
    }

    [Fact]
    public void EmptyStream_NoChunks() => Assert.Empty(Chunks(Array.Empty<byte>()));
}

public class TimelineTests
{
    private static BackupJob Job(string src, int keep = 30) => new()
    {
        Name = "Dokumenty", SourcePath = src, Mode = BackupMode.Timeline, Retention = { KeepLast = keep },
        Excludes = new() { "*.tmp", "node_modules" },
    };

    [Fact]
    public void BackupModifyRestore_GoesBackInTime()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        Files.Write(src, "a.txt", "verze 1");
        Files.Write(src, "sub/b.txt", "béčko");
        Files.Write(src, "skip.tmp", "nic");
        Files.Write(src, "node_modules/x.js", "nic");
        Directory.CreateDirectory(Path.Combine(src, "prazdna"));
        var job = Job(src);

        var o1 = Run.Backup(job, target, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
        Assert.Equal(RunResult.Success, o1.Result);
        Assert.Equal(2, o1.Stats.FileCount);
        Assert.Equal(1, o1.SnapshotCount);
        Assert.True(o1.StoredBytesTotal > 0);

        Files.Write(src, "a.txt", "verze 2 – delší obsah");
        File.Delete(Path.Combine(src, "sub/b.txt"));
        Files.Write(src, "c.txt", "nový");
        var o2 = Run.Backup(job, target, new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc));
        Assert.Equal(1, o2.Stats.Added);
        Assert.Equal(1, o2.Stats.Modified);
        Assert.Equal(1, o2.Stats.Deleted);

        var repo = Run.Repo(job, target);
        var ids = repo.ListSnapshotIds();
        Assert.Equal(new[] { "20261201-100000", "20261202-100000" }, ids);

        var root = Timeline.Browse(repo.LoadSnapshot(ids[0]), "");
        Assert.Contains(root, i => i.IsDirectory && i.Name == "prazdna");
        Assert.Contains(root, i => i.IsDirectory && i.Name == "sub");
        Assert.Contains(root, i => !i.IsDirectory && i.Name == "a.txt");
        Assert.DoesNotContain(root, i => i.Name == "node_modules");

        Assert.Equal(3, Timeline.Diff(repo.LoadSnapshot(ids[0]), repo.LoadSnapshot(ids[1])).Count);
        Assert.Single(Timeline.Search(repo.LoadSnapshot(ids[0]), "B.TXT"));
        Assert.Single(Timeline.Search(repo.LoadSnapshot(ids[0]), "sub/*.txt"));

        var restoreTo = t.Sub("restore");
        var r = Timeline.Restore(repo, repo.LoadSnapshot(ids[0]), new RestoreRequest(), restoreTo);
        Assert.Empty(r.Errors);
        Assert.Equal("verze 1", File.ReadAllText(Path.Combine(restoreTo, "a.txt")));
        Assert.Equal("béčko", File.ReadAllText(Path.Combine(restoreTo, "sub/b.txt")));
        Assert.False(File.Exists(Path.Combine(restoreTo, "c.txt")));
        Assert.True(Directory.Exists(Path.Combine(restoreTo, "prazdna")));

        Timeline.Restore(repo, repo.LoadSnapshot(ids[0]), new RestoreRequest { Paths = { "a.txt" }, Conflict = RestoreConflict.KeepBoth }, src);
        Assert.Equal("verze 2 – delší obsah", File.ReadAllText(Path.Combine(src, "a.txt")));
        Assert.Single(Directory.GetFiles(src, "a (TimeVault *).txt"));
        Timeline.Restore(repo, repo.LoadSnapshot(ids[0]), new RestoreRequest { Paths = { "a.txt" }, Conflict = RestoreConflict.Overwrite }, src);
        Assert.Equal("verze 1", File.ReadAllText(Path.Combine(src, "a.txt")));

        var hist = Timeline.History(repo, "a.txt");
        Assert.Equal(2, hist.Count);
        Assert.All(hist, h => Assert.True(h.Changed));
    }

    [Fact]
    public void NoChanges_SkipsSnapshot_UnlessTagged_AndDedupStoresNothingNew()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        Files.WriteBytes(src, "big.bin", Files.Random(3_000_000, 5));
        var job = Job(src);
        Run.Backup(job, target, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(RunResult.NoChanges, Run.Backup(job, target, new DateTime(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc)).Result);

        // a manual backup with a label is always kept
        var tagged = Run.Backup(job, target, new DateTime(2026, 12, 1, 1, 30, 0, DateTimeKind.Utc), tag: "před přeinstalací");
        Assert.Equal(RunResult.Success, tagged.Result);
        Assert.Equal("před přeinstalací", Run.Repo(job, target).ListSnapshots()[^1].Tag);

        File.Copy(Path.Combine(src, "big.bin"), Path.Combine(src, "copy.bin"));
        var o3 = Run.Backup(job, target, new DateTime(2026, 12, 1, 2, 0, 0, DateTimeKind.Utc));
        Assert.Equal(RunResult.Success, o3.Result);
        Assert.Equal(0, o3.Stats.NewChunks);
        Assert.Equal(3, Run.Repo(job, target).ListSnapshotIds().Count);
    }

    [Fact]
    public void Retention_KeepsLastN_AndCollectsGarbage()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        var job = Job(src, keep: 3);
        for (int i = 0; i < 6; i++)
        {
            Files.WriteBytes(src, "data.bin", Files.Random(400_000, 100 + i));
            Run.Backup(job, target, new DateTime(2026, 12, 1, i, 0, 0, DateTimeKind.Utc));
        }
        var repo = Run.Repo(job, target);
        var ids = repo.ListSnapshotIds();
        Assert.Equal(3, ids.Count);
        Assert.Equal("20261201-050000", ids[^1]);
        Assert.Equal(repo.ReferencedChunks(), repo.ListObjects().Keys.ToHashSet());

        var dest = t.Sub("r");
        var res = Timeline.Restore(repo, repo.LoadSnapshot(ids[0]), new RestoreRequest(), dest);
        Assert.Empty(res.Errors);
        Assert.Equal(Files.Random(400_000, 103), File.ReadAllBytes(Path.Combine(dest, "data.bin")));
    }

    [Fact]
    public void MaxAge_DropsOldButNeverTheNewest()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        var job = Job(src, keep: 100);
        job.Retention.MaxAgeDays = 7;
        Files.Write(src, "a.txt", "1");
        Run.Backup(job, target, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Files.Write(src, "a.txt", "2");
        Run.Backup(job, target, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(new[] { "20260301-000000" }, Run.Repo(job, target).ListSnapshotIds());
    }

    [Fact]
    public void CorruptChunk_IsDetectedOnRestore_AndByVerify()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        Files.Write(src, "a.txt", new string('x', 5000));
        var job = Job(src);
        Run.Backup(job, target);
        var repo = Run.Repo(job, target);
        Assert.True(repo.Verify(100, null, default).Ok);
        var objFile = Directory.GetFiles(Path.Combine(target, job.EffectiveSubfolder, "objects"), "*", SearchOption.AllDirectories).Single();
        File.WriteAllBytes(objFile, new byte[] { (byte)'R', 1, 2, 3 });
        Assert.Single(Timeline.Restore(repo, repo.LoadLatest()!, new RestoreRequest(), t.Sub("r")).Errors);
        var v = repo.Verify(100, null, default);
        Assert.False(v.Ok);
        Assert.Single(v.Corrupt);
        File.Delete(objFile);
        Assert.Single(repo.Verify(0, null, default).Missing);
    }

    [Fact]
    public void V1Repository_IsStillReadable()
    {
        // A repository written by v0.1 (marker version 1, plain SHA-256 ids) must open and restore.
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        Files.Write(src, "a.txt", "stará data");
        var job = Job(src);
        Run.Backup(job, target);
        var marker = Path.Combine(target, job.EffectiveSubfolder, "timevault.json");
        File.WriteAllText(marker, File.ReadAllText(marker).Replace("\"version\": 2", "\"version\": 1"));
        var repo = Run.Repo(job, target);
        var dest = t.Sub("r");
        Assert.Empty(Timeline.Restore(repo, repo.LoadLatest()!, new RestoreRequest(), dest).Errors);
        Assert.Equal("stará data", File.ReadAllText(Path.Combine(dest, "a.txt")));
    }
}

public class EncryptionTests
{
    [Fact]
    public void EncryptedRepo_RoundTrip_HidesContent_AndNeedsPassword()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        var secret = "TAJNÝ OBSAH " + new string('z', 3000);
        Files.Write(src, "tajne.txt", secret);
        var job = new BackupJob { Name = "Sifra", SourcePath = src, Mode = BackupMode.Timeline, Encryption = { Enabled = true } };

        Assert.Equal(RunResult.Success, Run.Backup(job, target, password: "heslo123").Result);

        // nothing on the target contains the plain text or its file name
        foreach (var f in Directory.GetFiles(Path.Combine(target, "Sifra"), "*", SearchOption.AllDirectories))
        {
            var bytes = File.ReadAllBytes(f);
            Assert.DoesNotContain("TAJN", System.Text.Encoding.UTF8.GetString(bytes));
            Assert.DoesNotContain("tajne.txt", System.Text.Encoding.UTF8.GetString(bytes));
        }

        Assert.Throws<WrongPasswordException>(() => Run.Repo(job, target, "spatne"));
        Assert.Throws<WrongPasswordException>(() => Run.Repo(job, target, null));

        var repo = Run.Repo(job, target, "heslo123");
        var dest = t.Sub("r");
        Assert.Empty(Timeline.Restore(repo, repo.LoadLatest()!, new RestoreRequest(), dest).Errors);
        Assert.Equal(secret, File.ReadAllText(Path.Combine(dest, "tajne.txt")));
        Assert.True(repo.Verify(100, null, default).Ok);

        // change password: old one stops working, data stays readable
        repo.ChangePassword("heslo123", "nove-heslo");
        Assert.Throws<WrongPasswordException>(() => Run.Repo(job, target, "heslo123"));
        Assert.Single(Run.Repo(job, target, "nove-heslo").ListSnapshotIds());

        // a second backup with the new password dedups against the old data
        var o = Run.Backup(job, target, password: "nove-heslo", tag: "x");
        Assert.Equal(0, o.Stats.NewChunks);
    }

    [Fact]
    public void CannotTurnOnEncryption_ForExistingPlainRepo()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        Files.Write(src, "a.txt", "x");
        var job = new BackupJob { Name = "J", SourcePath = src, Mode = BackupMode.Timeline };
        Run.Backup(job, target);
        job.Encryption.Enabled = true;
        Assert.Throws<InvalidOperationException>(() => Run.Backup(job, target, password: "p"));
    }
}

public class StorageTests
{
    [Fact]
    public void Timeline_WorksOnObjectStore_WithoutDirectoriesOrMtimes()
    {
        using var t = new TempDir();
        var src = t.Sub("src");
        Files.Write(src, "a.txt", "jedna");
        Files.WriteBytes(src, "b/big.bin", Files.Random(1_500_000, 9));
        var store = new MemoryStorage();
        var job = new BackupJob { Name = "S3", SourcePath = src, Mode = BackupMode.Timeline };
        Assert.Equal(RunResult.Success, Run.Backup(job, "", storage: store).Result);
        Files.Write(src, "a.txt", "dva");
        Assert.Equal(RunResult.Success, Run.Backup(job, "", DateTime.UtcNow.AddMinutes(1), storage: store).Result);
        Assert.DoesNotContain(store.Files.Keys, k => k.EndsWith("lock")); // lock released

        var repo = SnapshotRepository.Open(store.Sub("S3"), null);
        Assert.Equal(2, repo.ListSnapshotIds().Count);
        var dest = t.Sub("r");
        Timeline.Restore(repo, repo.LoadSnapshot(repo.ListSnapshotIds()[0]), new RestoreRequest(), dest);
        Assert.Equal("jedna", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.Equal(Files.Random(1_500_000, 9), File.ReadAllBytes(Path.Combine(dest, "b/big.bin")));
    }

    [Fact]
    public void Mirror_OnObjectStore_UsesIndexForChangeDetection()
    {
        using var t = new TempDir();
        var src = t.Sub("src");
        Files.Write(src, "a.txt", "A");
        Files.Write(src, "d/b.txt", "B");
        var store = new MemoryStorage();
        var job = new BackupJob { Name = "M", SourcePath = src, Mode = BackupMode.Mirror, MirrorDeleteMode = MirrorDeleteMode.Delete };
        Assert.Equal(2, Run.Backup(job, "", storage: store).Stats.Added);
        Assert.Equal(RunResult.NoChanges, Run.Backup(job, "", storage: store).Result);
        Files.Write(src, "a.txt", "B", DateTime.UtcNow.AddMinutes(5)); // same size, new mtime
        Assert.Equal(1, Run.Backup(job, "", storage: store).Stats.Modified);
        Assert.Equal("B", System.Text.Encoding.UTF8.GetString(store.Files["M/a.txt"]));
        File.Delete(Path.Combine(src, "d/b.txt"));
        Assert.Equal(1, Run.Backup(job, "", storage: store).Stats.Deleted);
        Assert.False(store.Files.ContainsKey("M/d/b.txt"));

        // restore from the mirror
        var dest = t.Sub("r");
        var r = Timeline.RestoreMirror(store.Sub("M"), new RestoreRequest(), dest);
        Assert.Equal(1, r.FilesRestored);
        Assert.Equal("B", File.ReadAllText(Path.Combine(dest, "a.txt")));
    }

    [Fact]
    public void HeartbeatLock_BlocksSecondWriter_AndTakesOverStaleLock()
    {
        var store = new MemoryStorage();
        using (store.Lock("lock"))
            Assert.Throws<StorageLockedException>(() => store.Lock("lock"));
        Assert.False(store.Exists("lock"));

        store.WriteAllBytes("lock", System.Text.Encoding.UTF8.GetBytes($"crashed\n{DateTime.UtcNow.AddHours(-1):o}"));
        using (store.Lock("lock")) { } // stale → taken over
    }

    [Fact]
    public void Throttle_LimitsUploadSpeed()
    {
        var store = new ThrottledStorage(new MemoryStorage(), 512); // 512 KB/s
        var sw = System.Diagnostics.Stopwatch.StartNew();
        store.WriteAllBytes("x", new byte[1024 * 1024]); // 1 MB → ~2 s
        Assert.InRange(sw.Elapsed.TotalSeconds, 1.5, 6);
    }
}

public class MirrorTests
{
    [Fact]
    public void Mirror_CopiesChanges_ArchivesDeletes()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        Files.Write(src, "a.txt", "A");
        Files.Write(src, "d/b.txt", "B");
        var job = new BackupJob { Name = "Fotky", SourcePath = src, Mode = BackupMode.Mirror, MirrorDeleteMode = MirrorDeleteMode.Keep };
        Assert.Equal(2, Run.Backup(job, target).Stats.Added);
        var dest = Path.Combine(target, "Fotky");
        Assert.Equal("B", File.ReadAllText(Path.Combine(dest, "d/b.txt")));
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(src, "a.txt")), File.GetLastWriteTimeUtc(Path.Combine(dest, "a.txt")));
        Assert.Equal(RunResult.NoChanges, Run.Backup(job, target).Result);

        File.Delete(Path.Combine(src, "a.txt"));
        Run.Backup(job, target);
        Assert.True(File.Exists(Path.Combine(dest, "a.txt"))); // Keep

        job.MirrorDeleteMode = MirrorDeleteMode.Archive;
        Assert.Equal(1, Run.Backup(job, target).Stats.Deleted);
        Assert.False(File.Exists(Path.Combine(dest, "a.txt")));
        Assert.Single(Directory.GetFiles(Path.Combine(dest, ".timevault", "deleted"), "a.txt", SearchOption.AllDirectories));
        Assert.Equal(RunResult.NoChanges, Run.Backup(job, target).Result); // archive is not mirrored back
    }
}

public class RetentionTests
{
    private static List<string> Ids(params string[] times) => times.ToList();

    [Fact]
    public void KeepDailyWeekly_KeepsNewestPerBucket()
    {
        // 14 days, 3 snapshots per day
        var ids = new List<string>();
        for (int d = 1; d <= 14; d++) foreach (var h in new[] { 8, 12, 18 }) ids.Add(new DateTime(2026, 12, d, h, 0, 0, DateTimeKind.Utc).ToString("yyyyMMdd-HHmmss"));
        var p = new RetentionPolicy { KeepLast = 2, KeepDaily = 5 };
        var del = Retention.ToDelete(ids, p, new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc));
        var kept = ids.Except(del).ToList();
        // last 2 (both on day 14) + newest of days 14,13,12,11,10
        Assert.Equal(6, kept.Count);
        Assert.Contains("20261214-180000", kept);
        Assert.Contains("20261214-120000", kept);
        Assert.Contains("20261210-180000", kept);
        Assert.DoesNotContain("20261209-180000", kept);
    }

    [Fact]
    public void NeverDeletesTheOnlyOrNewest()
    {
        Assert.Empty(Retention.ToDelete(Ids("20200101-000000"), new RetentionPolicy { KeepLast = 1, MaxAgeDays = 1 }, DateTime.UtcNow));
        var del = Retention.ToDelete(Ids("20200101-000000", "20200102-000000"), new RetentionPolicy { KeepLast = 1, MaxAgeDays = 1 }, DateTime.UtcNow);
        Assert.Equal(new[] { "20200101-000000" }, del);
    }
}

public class ScheduleTests
{
    private static readonly GeneralSettings G = new();

    [Fact]
    public void Daily_NewJob_IsDueImmediately_WhenRunMissed()
    {
        var job = new BackupJob { Schedule = { Kind = ScheduleKind.Daily, TimeOfDay = "20:00" } };
        var now = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Local);
        Assert.True(ScheduleCalculator.NextDue(job, new JobState(), now, G) <= now);
    }

    [Fact]
    public void Daily_AfterSuccess_NextIsTonight_OrTomorrow()
    {
        var job = new BackupJob { Schedule = { Kind = ScheduleKind.Daily, TimeOfDay = "20:00" } };
        var now = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Local);
        var st = new JobState { LastSuccessUtc = new DateTime(2026, 12, 7, 20, 5, 0, DateTimeKind.Local).ToUniversalTime() };
        Assert.Equal(new DateTime(2026, 12, 8, 20, 0, 0), ScheduleCalculator.NextDue(job, st, now, G));
        st.LastSuccessUtc = new DateTime(2026, 12, 8, 20, 1, 0, DateTimeKind.Local).ToUniversalTime();
        Assert.Equal(new DateTime(2026, 12, 9, 20, 0, 0), ScheduleCalculator.NextDue(job, st, now, G));
    }

    [Fact]
    public void Daily_Missed_WithoutRunMissed_WaitsForNextSlot()
    {
        var job = new BackupJob { Schedule = { Kind = ScheduleKind.Daily, TimeOfDay = "20:00", RunMissed = false } };
        var now = new DateTime(2026, 12, 8, 23, 0, 0, DateTimeKind.Local);
        var st = new JobState { LastSuccessUtc = new DateTime(2026, 12, 6, 20, 0, 0, DateTimeKind.Local).ToUniversalTime() };
        Assert.Equal(new DateTime(2026, 12, 9, 20, 0, 0), ScheduleCalculator.NextDue(job, st, now, G));
    }

    [Fact]
    public void Weekly_OnlyOnSelectedDays()
    {
        var job = new BackupJob { Schedule = { Kind = ScheduleKind.Weekly, TimeOfDay = "18:30", Days = new() { DayOfWeek.Saturday } } };
        var now = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Local);
        var st = new JobState { LastSuccessUtc = new DateTime(2026, 12, 5, 18, 31, 0, DateTimeKind.Local).ToUniversalTime() };
        Assert.Equal(new DateTime(2026, 12, 12, 18, 30, 0), ScheduleCalculator.NextDue(job, st, now, G));
    }

    [Fact]
    public void Interval_AndRetryAfterFailure()
    {
        var job = new BackupJob { Schedule = { Kind = ScheduleKind.Interval, IntervalMinutes = 60 } };
        var now = new DateTime(2026, 12, 8, 12, 0, 0, DateTimeKind.Local);
        var st = new JobState { LastSuccessUtc = now.AddMinutes(-70).ToUniversalTime() };
        Assert.Equal(now.AddMinutes(-10), ScheduleCalculator.NextDue(job, st, now, G));
        st.LastAttemptUtc = now.AddMinutes(-5).ToUniversalTime();
        st.LastResult = RunResult.Failed;
        Assert.Equal(now.AddMinutes(25), ScheduleCalculator.NextDue(job, st, now, G));
    }

    [Fact]
    public void Manual_NeverDue() =>
        Assert.Null(ScheduleCalculator.NextDue(new BackupJob { Schedule = { Kind = ScheduleKind.Manual } }, new JobState(), DateTime.Now, G));

    [Theory]
    [InlineData("22:00", "06:00", 23, true)]
    [InlineData("22:00", "06:00", 3, true)]
    [InlineData("22:00", "06:00", 12, false)]
    [InlineData("08:00", "17:00", 12, true)]
    [InlineData("08:00", "17:00", 18, false)]
    public void TimeWindow(string from, string to, int hour, bool inside) =>
        Assert.Equal(inside, ScheduleCalculator.InWindow(from, to, new DateTime(2026, 1, 1, hour, 0, 0)));

    [Fact]
    public void Conditions_ReportReasons()
    {
        var probe = new FakeProbe { Power = new PowerInfo(false, 30) };
        var job = new BackupJob();
        var now = new DateTime(2026, 1, 1, 12, 0, 0);
        Assert.Null(ConditionEvaluator.WhyNot(job, probe, now));
        job.Conditions.MinBatteryPercent = 50;
        Assert.Contains("Baterie", ConditionEvaluator.WhyNot(job, probe, now));
        job.Conditions.MinBatteryPercent = 0;
        job.Conditions.OnlyOnAcPower = true;
        Assert.Contains("nabíječky", ConditionEvaluator.WhyNot(job, probe, now));
        probe.Power = new PowerInfo(true, 100);
        job.Conditions.BlockingProcesses.Add("Fusion360.exe");
        probe.Processes.Add("Fusion360");
        Assert.Contains("Fusion360", ConditionEvaluator.WhyNot(job, probe, now));
        probe.Processes.Clear();
        job.Conditions.MinIdleMinutes = 10;
        probe.UserIdle = TimeSpan.FromMinutes(2);
        Assert.NotNull(ConditionEvaluator.WhyNot(job, probe, now));
        probe.UserIdle = null;
        Assert.Null(ConditionEvaluator.WhyNot(job, probe, now));
        probe.Metered = true;
        Assert.Null(ConditionEvaluator.WhyNot(job, probe, now, usesNetworkTarget: false));
        Assert.Contains("mobilní data", ConditionEvaluator.WhyNot(job, probe, now, usesNetworkTarget: true));
    }
}

public class ConfigMigrationTests
{
    [Fact]
    public void V1Config_IsMigrated()
    {
        using var t = new TempDir();
        var path = Path.Combine(t.Path, "config.json");
        File.WriteAllText(path, """
        {
          "version": 1,
          "general": { "notifyOnSuccess": false, "retryAfterFailureMinutes": 30 },
          "targets": [ { "id": "t1", "name": "srac", "path": "\\\\srac\\zalohy", "userName": "vitek", "protectedPassword": "abc" } ],
          "jobs": [ { "id": "j1", "name": "Docs", "sourcePath": "C:\\Docs", "targetId": "t1", "mode": "Timeline",
                      "keepSnapshots": 12, "keepDays": 90, "mirrorDeletes": true,
                      "schedule": { "kind": "Daily", "timeOfDay": "20:00" } } ]
        }
        """);
        var cfg = new ConfigStore(path).Snapshot();
        var j = cfg.Jobs[0];
        Assert.Equal(new[] { "t1" }, j.TargetIds);
        Assert.Null(j.TargetId);
        Assert.Equal(12, j.Retention.KeepLast);
        Assert.Equal(90, j.Retention.MaxAgeDays);
        Assert.Equal(MirrorDeleteMode.Delete, j.MirrorDeleteMode);
        Assert.Equal(TargetKind.Folder, cfg.Targets[0].Kind);
        Assert.Equal("abc", cfg.Targets[0].ProtectedPassword);
        Assert.Equal(2, cfg.Version);
    }
}

public class LocalCacheTests
{
    /// <summary>Counts full listings of the target.</summary>
    private sealed class CountingStorage(IBackupStorage inner) : IBackupStorage
    {
        public int FullLists;
        public string Location => inner.Location;
        public bool SupportsModifiedTime => inner.SupportsModifiedTime;
        public bool Exists(string p) => inner.Exists(p);
        public Stream OpenRead(string p) => inner.OpenRead(p);
        public void Write(string p, Stream d, CancellationToken ct = default) => inner.Write(p, d, ct);
        public void Delete(string p) => inner.Delete(p);
        public IEnumerable<StorageItem> List(string prefix, bool recursive)
        {
            var n = StorageExtensions.Norm(prefix);
            if (recursive && (n.Length == 0 || n.EndsWith("objects") || n == "M")) FullLists++;
            return inner.List(prefix, recursive);
        }
        public void Move(string a, string b) => inner.Move(a, b);
        public void SetModified(string p, DateTime u) => inner.SetModified(p, u);
        public StorageSpace? GetSpace() => inner.GetSpace();
        public IDisposable Lock(string p) => inner.Lock(p);
        public void Dispose() { }
    }

    private static BackupOutcome Run(BackupJob job, IBackupStorage s, string cache, DateTime now) =>
        BackupEngine.Run(new BackupContext { Job = job, Storage = s.Sub(job.EffectiveSubfolder), CacheDir = cache, NowUtc = now });

    [Theory]
    [InlineData(BackupMode.Timeline, true)]
    [InlineData(BackupMode.Timeline, false)]
    [InlineData(BackupMode.Mirror, true)]
    [InlineData(BackupMode.Mirror, false)]
    public void SecondRun_UsesLocalRecord_AndStaysCorrect(BackupMode mode, bool fsTarget)
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var cache = Path.Combine(t.Path, "cache");
        Files.Write(src, "a.txt", "jedna");
        Files.WriteBytes(src, "b.bin", Files.Random(600_000, 3));
        var store = new CountingStorage(fsTarget ? new FileSystemStorage(t.Sub("nas")) : new MemoryStorage());
        var job = new BackupJob { Name = "M", SourcePath = src, Mode = mode, MirrorDeleteMode = MirrorDeleteMode.Delete, Retention = { KeepLast = 2 } };
        var now = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);

        var o1 = Run(job, store, cache, now);
        Assert.False(o1.UsedLocalCache);
        int listsAfterFirst = store.FullLists;

        Files.Write(src, "a.txt", "dva", now.AddMinutes(1));
        File.Delete(Path.Combine(src, "b.bin"));
        Files.Write(src, "c.txt", "tri");
        var o2 = Run(job, store, cache, now.AddHours(1));
        Assert.True(o2.UsedLocalCache);
        Assert.Equal(listsAfterFirst, store.FullLists); // no full listing of the target
        Assert.Equal(RunResult.Success, o2.Result);
        Assert.Equal(1, o2.Stats.Added); Assert.Equal(1, o2.Stats.Modified); Assert.Equal(1, o2.Stats.Deleted);

        var o3 = Run(job, store, cache, now.AddHours(2));
        Assert.True(o3.UsedLocalCache);
        Assert.Equal(RunResult.NoChanges, o3.Result);
        Assert.True(o3.StoredBytesTotal > 0);

        // after FullCheckEveryDays the target is listed again
        var o4 = Run(job, store, cache, now.AddDays(8));
        Assert.False(o4.UsedLocalCache);

        // restore still correct
        var dest = t.Sub("r");
        if (mode == BackupMode.Timeline)
        {
            var repo = SnapshotRepository.Open(store.Sub("M"), null);
            Timeline.Restore(repo, repo.LoadLatest()!, new RestoreRequest(), dest);
        }
        else Timeline.RestoreMirror(store.Sub("M"), new RestoreRequest(), dest);
        Assert.Equal("dva", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.Equal("tri", File.ReadAllText(Path.Combine(dest, "c.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "b.bin")));
    }

    [Fact]
    public void ChangedTarget_TokenMismatch_ForcesFullCheck_AndDoesNotLoseData()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var cache = Path.Combine(t.Path, "cache"); var nas = t.Sub("nas");
        Files.WriteBytes(src, "big.bin", Files.Random(700_000, 4));
        var job = new BackupJob { Name = "T", SourcePath = src, Mode = BackupMode.Timeline };
        var store = new FileSystemStorage(nas);
        Run(job, store, cache, DateTime.UtcNow);

        // someone wipes the repository on the server (or another PC writes into it)
        Directory.Delete(Path.Combine(nas, "T"), true);
        Files.Write(src, "x.txt", "novy");
        var o = Run(job, store, cache, DateTime.UtcNow.AddMinutes(5));
        Assert.False(o.UsedLocalCache);
        var repo = SnapshotRepository.Open(store.Sub("T"), null);
        Assert.True(repo.Verify(100, null, default).Ok); // big.bin was uploaded again, nothing missing
    }

    [Fact]
    public void InterruptedRun_DiscardsLocalRecord()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var cache = Path.Combine(t.Path, "cache");
        Files.Write(src, "a.txt", "x");
        var job = new BackupJob { Name = "T", SourcePath = src, Mode = BackupMode.Mirror };
        var store = new FileSystemStorage(t.Sub("nas"));
        Run(job, store, cache, DateTime.UtcNow);
        Assert.True(File.Exists(Path.Combine(cache, "mirror.json.gz")));
        // cancel in the middle of copying a changed file
        Files.WriteBytes(src, "a.txt", Files.Random(3_000_000, 7));
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p.CurrentItem == "a.txt") cts.Cancel(); });
        Assert.ThrowsAny<OperationCanceledException>(() =>
            BackupEngine.Run(new BackupContext { Job = job, Storage = store.Sub("T"), CacheDir = cache, Cancel = cts.Token, Progress = progress }));
        Assert.False(File.Exists(Path.Combine(cache, "mirror.json.gz")));
        var o = Run(job, store, cache, DateTime.UtcNow);
        Assert.False(o.UsedLocalCache);
    }

    [Fact]
    public void ZeroDays_DisablesLocalRecord()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var cache = Path.Combine(t.Path, "cache");
        Files.Write(src, "a.txt", "x");
        var job = new BackupJob { Name = "T", SourcePath = src, Mode = BackupMode.Timeline, FullCheckEveryDays = 0 };
        var store = new FileSystemStorage(t.Sub("nas"));
        Run(job, store, cache, DateTime.UtcNow);
        Assert.False(Run(job, store, cache, DateTime.UtcNow.AddMinutes(1)).UsedLocalCache);
    }
}

internal sealed class SyncProgress(Action<BackupProgress> a) : IProgress<BackupProgress> { public void Report(BackupProgress v) => a(v); }

public class HistorySearchTests
{
    [Fact]
    public void FindsDeletedFolder_WithWhenItWasDeleted_AndLastVersionContainingIt()
    {
        using var t = new TempDir();
        var src = t.Sub("src");
        var store = new MemoryStorage();
        var job = new BackupJob { Name = "MOE", SourcePath = src, Mode = BackupMode.Timeline };
        var t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        BackupOutcome Run(int h) => BackupEngine.Run(new BackupContext { Job = job, Storage = store, NowUtc = t0.AddHours(h) });

        Files.Write(src, "TEST/a.txt", "a");
        Files.Write(src, "TEST/sub/b.txt", "bb");
        Files.Write(src, "docs/test-plan.md", "plan");
        Files.Write(src, "other.txt", "1");
        var v1 = Run(0).SnapshotId!;
        Files.Write(src, "other.txt", "22", t0.AddHours(1));
        Files.Write(src, "docs/test-plan.md", "plan 2", t0.AddHours(1));
        var v2 = Run(1).SnapshotId!;
        Directory.Delete(Path.Combine(src, "TEST"), true);
        var v3 = Run(2).SnapshotId!;
        Files.Write(src, "x.txt", "x");
        Run(3);

        var repo = SnapshotRepository.Open(store, null);
        var hits = Timeline.SearchHistory(repo, "test");
        Assert.Equal(2, hits.Count); // folder TEST + test-plan.md (files inside TEST don't match by name)

        var dir = hits[0]; // deleted first
        Assert.Equal("TEST", dir.Path);
        Assert.True(dir.IsDirectory);
        Assert.False(dir.ExistsInLatest);
        Assert.Equal(v2, dir.LastSnapshotId);
        Assert.Equal(v3, dir.DeletedSnapshotId);
        Assert.Equal(t0.AddHours(2), dir.DeletedUtc);
        Assert.Equal(3, dir.Size); // a + bb
        Assert.Equal(2, dir.VersionCount);

        var plan = hits[1];
        Assert.Equal("docs/test-plan.md", plan.Path);
        Assert.True(plan.ExistsInLatest);
        Assert.Null(plan.DeletedUtc);
        Assert.Equal(4, plan.VersionCount);
        Assert.Equal(1, plan.ChangeCount);

        // the last version containing it really has it → restore works from there
        var dest = t.Sub("restore");
        Timeline.Restore(repo, repo.LoadSnapshot(dir.LastSnapshotId), new RestoreRequest { Paths = { "TEST" } }, dest);
        Assert.Equal("bb", File.ReadAllText(Path.Combine(dest, "TEST", "sub", "b.txt")));
    }

    [Fact]
    public void Glob_PathQuery_AndReappearingFile()
    {
        using var t = new TempDir();
        var src = t.Sub("src");
        var store = new MemoryStorage();
        var job = new BackupJob { Name = "D", SourcePath = src, Mode = BackupMode.Timeline };
        var t0 = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        void Run(int h) => BackupEngine.Run(new BackupContext { Job = job, Storage = store, NowUtc = t0.AddHours(h) });

        Files.Write(src, "Škola/práce.docx", "v1");
        Files.Write(src, "Škola/obr.png", "p");
        Run(0);
        File.Delete(Path.Combine(src, "Škola", "práce.docx"));
        Run(1);
        Files.Write(src, "Škola/práce.docx", "v2");
        Run(2);

        var repo = SnapshotRepository.Open(store, null);
        var docx = Assert.Single(Timeline.SearchHistory(repo, "*.docx"));
        Assert.True(docx.ExistsInLatest);          // came back → not deleted
        Assert.Null(docx.DeletedSnapshotId);
        Assert.Equal(2, docx.VersionCount);

        Assert.Single(Timeline.SearchHistory(repo, "škola/obr"));   // path search, case-insensitive
        Assert.Empty(Timeline.SearchHistory(repo, "   "));
        Assert.Equal("Škola", Timeline.SearchHistory(repo, "ŠKOLA")[0].Path);
    }
}

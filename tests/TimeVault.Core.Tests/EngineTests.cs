using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Scheduling;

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
        var a = Chunks(data).Select(c => SnapshotRepository.Hash(c)).ToHashSet();
        var b = Chunks(modified).Select(c => SnapshotRepository.Hash(c)).ToList();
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
        Name = "Dokumenty", SourcePath = src, Mode = BackupMode.Timeline, KeepSnapshots = keep,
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

        var o1 = BackupEngine.Run(job, target, nowUtc: new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
        Assert.Equal(RunResult.Success, o1.Result);
        Assert.Equal(2, o1.Stats.FileCount);

        Files.Write(src, "a.txt", "verze 2 – delší obsah");
        File.Delete(Path.Combine(src, "sub/b.txt"));
        Files.Write(src, "c.txt", "nový");
        var o2 = BackupEngine.Run(job, target, nowUtc: new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc));
        Assert.Equal(1, o2.Stats.Added);
        Assert.Equal(1, o2.Stats.Modified);
        Assert.Equal(1, o2.Stats.Deleted);

        var repo = new SnapshotRepository(Path.Combine(target, job.EffectiveSubfolder));
        var ids = repo.ListSnapshotIds();
        Assert.Equal(new[] { "20261201-100000", "20261202-100000" }, ids);

        // Browse the old snapshot
        var root = Timeline.Browse(repo.LoadSnapshot(ids[0]), "");
        Assert.Contains(root, i => i.IsDirectory && i.Name == "prazdna");
        Assert.Contains(root, i => i.IsDirectory && i.Name == "sub");
        Assert.Contains(root, i => !i.IsDirectory && i.Name == "a.txt");
        Assert.DoesNotContain(root, i => i.Name == "node_modules");

        // Diff
        var diff = Timeline.Diff(repo.LoadSnapshot(ids[0]), repo.LoadSnapshot(ids[1]));
        Assert.Equal(3, diff.Count);

        // Restore snapshot 1 into a new folder
        var restoreTo = t.Sub("restore");
        var r = Timeline.Restore(repo, repo.LoadSnapshot(ids[0]), new RestoreRequest(), restoreTo);
        Assert.Empty(r.Errors);
        Assert.Equal("verze 1", File.ReadAllText(Path.Combine(restoreTo, "a.txt")));
        Assert.Equal("béčko", File.ReadAllText(Path.Combine(restoreTo, "sub/b.txt")));
        Assert.False(File.Exists(Path.Combine(restoreTo, "c.txt")));
        Assert.True(Directory.Exists(Path.Combine(restoreTo, "prazdna")));

        // Restore over the original: KeepBoth creates a copy, Overwrite replaces
        Timeline.Restore(repo, repo.LoadSnapshot(ids[0]), new RestoreRequest { Paths = { "a.txt" }, Conflict = RestoreConflict.KeepBoth }, src);
        Assert.Equal("verze 2 – delší obsah", File.ReadAllText(Path.Combine(src, "a.txt")));
        Assert.Single(Directory.GetFiles(src, "a (TimeVault *).txt"));
        Timeline.Restore(repo, repo.LoadSnapshot(ids[0]), new RestoreRequest { Paths = { "a.txt" }, Conflict = RestoreConflict.Overwrite }, src);
        Assert.Equal("verze 1", File.ReadAllText(Path.Combine(src, "a.txt")));

        // History of a.txt
        var hist = Timeline.History(repo, "a.txt");
        Assert.Equal(2, hist.Count);
        Assert.All(hist, h => Assert.True(h.Changed));
    }

    [Fact]
    public void NoChanges_SkipsSnapshot_AndDedupStoresNothingNew()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        Files.WriteBytes(src, "big.bin", Files.Random(3_000_000, 5));
        var job = Job(src);
        BackupEngine.Run(job, target, nowUtc: new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        var o = BackupEngine.Run(job, target, nowUtc: new DateTime(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc));
        Assert.Equal(RunResult.NoChanges, o.Result);

        // Copy of the same file under another name → no new data
        File.Copy(Path.Combine(src, "big.bin"), Path.Combine(src, "copy.bin"));
        var o3 = BackupEngine.Run(job, target, nowUtc: new DateTime(2026, 12, 1, 2, 0, 0, DateTimeKind.Utc));
        Assert.Equal(RunResult.Success, o3.Result);
        Assert.Equal(0, o3.Stats.NewChunks);
        Assert.Equal(2, new SnapshotRepository(Path.Combine(target, job.EffectiveSubfolder)).ListSnapshotIds().Count);
    }

    [Fact]
    public void Retention_KeepsLastN_AndCollectsGarbage()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        var job = Job(src, keep: 3);
        for (int i = 0; i < 6; i++)
        {
            Files.WriteBytes(src, "data.bin", Files.Random(400_000, 100 + i)); // fully new content each time
            BackupEngine.Run(job, target, nowUtc: new DateTime(2026, 12, 1, i, 0, 0, DateTimeKind.Utc));
        }
        var repo = new SnapshotRepository(Path.Combine(target, job.EffectiveSubfolder));
        var ids = repo.ListSnapshotIds();
        Assert.Equal(3, ids.Count);
        Assert.Equal("20261201-050000", ids[^1]);
        var referenced = ids.SelectMany(id => repo.LoadSnapshot(id).Files.SelectMany(f => f.Chunks)).ToHashSet();
        Assert.Equal(referenced, repo.ListObjects());

        // the oldest kept snapshot still restores correctly
        var dest = t.Sub("r");
        var res = Timeline.Restore(repo, repo.LoadSnapshot(ids[0]), new RestoreRequest(), dest);
        Assert.Empty(res.Errors);
        Assert.Equal(Files.Random(400_000, 103), File.ReadAllBytes(Path.Combine(dest, "data.bin")));
    }

    [Fact]
    public void KeepDays_DropsOldButNeverTheNewest()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        var job = Job(src, keep: 100);
        job.KeepDays = 7;
        Files.Write(src, "a.txt", "1");
        BackupEngine.Run(job, target, nowUtc: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Files.Write(src, "a.txt", "2");
        BackupEngine.Run(job, target, nowUtc: new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc));
        var repo = new SnapshotRepository(Path.Combine(target, job.EffectiveSubfolder));
        Assert.Equal(new[] { "20260301-000000" }, repo.ListSnapshotIds());
    }

    [Fact]
    public void CorruptChunk_IsDetectedOnRestore()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        Files.Write(src, "a.txt", new string('x', 5000));
        var job = Job(src);
        BackupEngine.Run(job, target);
        var repo = new SnapshotRepository(Path.Combine(target, job.EffectiveSubfolder));
        var objFile = Directory.GetFiles(Path.Combine(repo.Root, "objects"), "*", SearchOption.AllDirectories).Single();
        File.WriteAllBytes(objFile, new byte[] { (byte)'R', 1, 2, 3 });
        var res = Timeline.Restore(repo, repo.LoadLatest()!, new RestoreRequest(), t.Sub("r"));
        Assert.Single(res.Errors);
    }
}

public class MirrorTests
{
    [Fact]
    public void Mirror_CopiesChanges_AndOptionallyDeletes()
    {
        using var t = new TempDir();
        var src = t.Sub("src"); var target = t.Sub("target");
        Files.Write(src, "a.txt", "A");
        Files.Write(src, "d/b.txt", "B");
        var job = new BackupJob { Name = "Fotky", SourcePath = src, Mode = BackupMode.Mirror };
        var o1 = BackupEngine.Run(job, target);
        Assert.Equal(2, o1.Stats.Added);
        var dest = Path.Combine(target, "Fotky");
        Assert.Equal("B", File.ReadAllText(Path.Combine(dest, "d/b.txt")));

        Assert.Equal(RunResult.NoChanges, BackupEngine.Run(job, target).Result);

        File.Delete(Path.Combine(src, "a.txt"));
        BackupEngine.Run(job, target);
        Assert.True(File.Exists(Path.Combine(dest, "a.txt"))); // deletes off by default

        job.MirrorDeletes = true;
        var o = BackupEngine.Run(job, target);
        Assert.Equal(1, o.Stats.Deleted);
        Assert.False(File.Exists(Path.Combine(dest, "a.txt")));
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
        var now = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Local); // Tuesday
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
        probe.UserIdle = null; // nobody logged in → treated as idle
        Assert.Null(ConditionEvaluator.WhyNot(job, probe, now));
    }
}

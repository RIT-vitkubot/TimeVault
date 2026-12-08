using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Ipc;
using TimeVault.Core.Scheduling;

namespace TimeVault.Core.Tests;

public class VaultEngineTests
{
    private static (VaultEngine Engine, ConfigStore Store, string Src, LocalConnector Conn, FakeProbe Probe) Setup(TempDir t, BackupMode mode = BackupMode.Timeline)
    {
        var src = t.Sub("src");
        Files.Write(src, "doc.txt", "ahoj");
        var store = new ConfigStore(Path.Combine(t.Path, "config.json"));
        var cfg = new AppConfig();
        var target = new BackupTarget { Name = "srac", Path = Path.Combine(t.Path, "nas") };
        cfg.Targets.Add(target);
        cfg.Jobs.Add(new BackupJob { Name = "Docs", SourcePath = src, TargetId = target.Id, Mode = mode, Schedule = { Kind = ScheduleKind.Manual } });
        store.Save(cfg);
        var conn = new LocalConnector();
        var probe = new FakeProbe();
        var engine = new VaultEngine(store, Path.Combine(t.Path, "state.json"), conn, probe, new PlainSecrets());
        return (engine, store, src, conn, probe);
    }

    [Fact]
    public void RunNow_BacksUp_AndTimelineIsQueryable()
    {
        using var t = new TempDir();
        var (engine, store, src, _, _) = Setup(t);
        var jobId = store.Snapshot().Jobs[0].Id;

        engine.RunNow(jobId);
        engine.WaitForIdle(TimeSpan.FromSeconds(30));
        var st = engine.GetStatus();
        Assert.Equal(RunResult.Success, st.Jobs[0].LastResult);
        Assert.Contains(st.Events, e => e.Result == RunResult.Success);

        var snaps = engine.ListSnapshots(jobId);
        Assert.Single(snaps);
        var items = engine.Browse(new SnapshotRef { JobId = jobId, SnapshotId = snaps[0].Id });
        Assert.Contains(items, i => i.Name == "doc.txt");

        // restore through the engine
        File.WriteAllText(Path.Combine(src, "doc.txt"), "rozbito");
        engine.StartRestore(new RestoreRequest { JobId = jobId, SnapshotId = snaps[0].Id, Conflict = RestoreConflict.Overwrite });
        engine.WaitForIdle(TimeSpan.FromSeconds(30));
        Assert.Equal("ahoj", File.ReadAllText(Path.Combine(src, "doc.txt")));
    }

    [Fact]
    public void ScheduledJob_WaitsForConditions_ThenRuns()
    {
        using var t = new TempDir();
        var (engine, store, _, _, probe) = Setup(t);
        var cfg = store.Snapshot();
        cfg.Jobs[0].Schedule.Kind = ScheduleKind.Interval;
        cfg.Jobs[0].Conditions.OnlyOnAcPower = true;
        store.Save(cfg);
        probe.Power = new PowerInfo(false, 80);

        engine.Tick();
        engine.WaitForIdle(TimeSpan.FromSeconds(5));
        var st = engine.GetStatus().Jobs[0];
        Assert.Equal(RunResult.None, st.LastResult);
        Assert.Contains("nabíječky", st.WaitingReason);

        probe.Power = new PowerInfo(true, 80);
        engine.Tick();
        engine.WaitForIdle(TimeSpan.FromSeconds(30));
        Assert.Equal(RunResult.Success, engine.GetStatus().Jobs[0].LastResult);
    }

    [Fact]
    public void UnreachableTarget_IsReported()
    {
        using var t = new TempDir();
        var (engine, store, _, conn, _) = Setup(t);
        conn.Available = false;
        engine.RunNow(store.Snapshot().Jobs[0].Id);
        engine.WaitForIdle(TimeSpan.FromSeconds(10));
        var st = engine.GetStatus().Jobs[0];
        Assert.Equal(RunResult.Failed, st.LastResult);
        Assert.Contains("nedostupný", st.WaitingReason);
    }

    [Fact]
    public void Passwords_AreNeverReturned_AndPreservedOnSave()
    {
        using var t = new TempDir();
        var (engine, store, _, _, _) = Setup(t);
        var cfg = engine.GetConfigForClient();
        cfg.Targets[0].NewPassword = "tajne";
        engine.SaveConfigFromClient(cfg);
        Assert.Equal("enc:tajne", store.Snapshot().Targets[0].ProtectedPassword);

        var forUi = engine.GetConfigForClient();
        Assert.Equal("***", forUi.Targets[0].ProtectedPassword);
        forUi.Jobs[0].Name = "Přejmenováno";
        engine.SaveConfigFromClient(forUi); // no NewPassword → keep the old one
        Assert.Equal("enc:tajne", store.Snapshot().Targets[0].ProtectedPassword);
        Assert.Null(store.Snapshot().Targets[0].NewPassword);
    }

    [Fact]
    public async Task Ipc_RoundTrip()
    {
        using var t = new TempDir();
        var (engine, store, _, _, _) = Setup(t);
        using var cts = new CancellationTokenSource();
        var server = new PipeServer(PipeServer.DefaultFactory, engine.HandleAsync);
        var run = server.RunAsync(cts.Token);
        try
        {
            var client = new PipeClient(5000);
            var status = await client.CallAsync<StatusInfo>(Commands.GetStatus);
            Assert.NotNull(status);
            Assert.Single(status!.Jobs);
            var cfg = await client.CallAsync<AppConfig>(Commands.GetConfig);
            Assert.Equal("Docs", cfg!.Jobs[0].Name);
            await Assert.ThrowsAsync<IpcException>(() => client.CallAsync(Commands.RunNow, new JobRef { JobId = "nope" }));
        }
        finally { cts.Cancel(); try { await run; } catch { } }
    }
}

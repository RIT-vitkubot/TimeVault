using TimeVault.Core.Storage;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Ipc;
using TimeVault.Core.Scheduling;

namespace TimeVault.Core.Tests;

public sealed class FakeCommands : ICommandRunner
{
    public List<(string Cmd, IDictionary<string, string> Env)> Calls { get; } = new();
    public int ExitCode { get; set; }
    public (int ExitCode, string Output) Run(string command, IDictionary<string, string> env, TimeSpan timeout, CancellationToken ct)
    {
        Calls.Add((command, env));
        return (ExitCode, "ok");
    }
}

public class VaultEngineTests
{
    private sealed record Env(VaultEngine Engine, ConfigStore Store, string Src, LocalConnector Conn, FakeProbe Probe, FakeCommands Cmds, TempDir T);

    private static Env Setup(TempDir t, BackupMode mode = BackupMode.Timeline, int targets = 1)
    {
        var src = t.Sub("src");
        Files.Write(src, "doc.txt", "ahoj");
        var store = new ConfigStore(Path.Combine(t.Path, "config.json"));
        var cfg = new AppConfig();
        for (int i = 0; i < targets; i++) cfg.Targets.Add(new BackupTarget { Name = "nas" + i, Path = Path.Combine(t.Path, "nas" + i) });
        cfg.Jobs.Add(new BackupJob { Name = "Docs", SourcePath = src, TargetIds = cfg.Targets.Select(x => x.Id).ToList(), Mode = mode, Schedule = { Kind = ScheduleKind.Manual }, VerifyEveryDays = 1 });
        store.Save(cfg);
        var conn = new LocalConnector();
        var probe = new FakeProbe();
        var cmds = new FakeCommands();
        var engine = new VaultEngine(store, Path.Combine(t.Path, "state.json"), conn, probe, new PlainSecrets(), commands: cmds);
        return new Env(engine, store, src, conn, probe, cmds, t);
    }

    private static string JobId(Env e) => e.Store.Snapshot().Jobs[0].Id;

    [Fact]
    public void RunNow_BacksUp_Verifies_AndTimelineIsQueryable()
    {
        using var t = new TempDir();
        var e = Setup(t);
        e.Engine.RunNow(JobId(e));
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(30));
        var st = e.Engine.GetStatus().Jobs[0];
        Assert.Equal(RunResult.Success, st.LastResult);
        var ts = Assert.Single(st.Targets);
        Assert.Equal(1, ts.SnapshotCount);
        Assert.True(ts.StoredBytes > 0);
        Assert.Equal(RunResult.Success, ts.LastVerifyResult); // first run triggers verification

        var history = e.Engine.GetRunHistory(null, 100);
        Assert.Contains(history, h => h.Kind == RunKind.Backup && h.Result == RunResult.Success);
        Assert.Contains(history, h => h.Kind == RunKind.Verify);

        var snaps = e.Engine.ListSnapshots(new SnapshotRef { JobId = JobId(e) });
        Assert.Single(snaps);
        var items = e.Engine.Browse(new SnapshotRef { JobId = JobId(e), SnapshotId = snaps[0].Id });
        Assert.Contains(items, i => i.Name == "doc.txt");
        Assert.Single(e.Engine.Search(new SnapshotRef { JobId = JobId(e), SnapshotId = snaps[0].Id, Query = "doc" }));

        File.WriteAllText(Path.Combine(e.Src, "doc.txt"), "rozbito");
        e.Engine.StartRestore(new RestoreRequest { JobId = JobId(e), SnapshotId = snaps[0].Id, Conflict = RestoreConflict.Overwrite });
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(30));
        Assert.Equal("ahoj", File.ReadAllText(Path.Combine(e.Src, "doc.txt")));
    }

    [Fact]
    public void MultipleTargets_AllGetTheBackup_PartialFailureIsWarning()
    {
        using var t = new TempDir();
        var e = Setup(t, targets: 2);
        e.Engine.RunNow(JobId(e));
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(30));
        var st = e.Engine.GetStatus().Jobs[0];
        Assert.Equal(RunResult.Success, st.LastResult);
        Assert.Equal(2, st.Targets.Count);
        Assert.True(Directory.Exists(Path.Combine(t.Path, "nas0", "Docs", "snapshots")));
        Assert.True(Directory.Exists(Path.Combine(t.Path, "nas1", "Docs", "snapshots")));

        // second target broken → warning, first still succeeds
        var cfg = e.Store.Snapshot();
        var blocker = Path.Combine(t.Path, "soubor-misto-slozky");
        File.WriteAllText(blocker, "x");
        cfg.Targets[1].Path = Path.Combine(blocker, "pod"); // a file in the way → the target can't be created on any OS
        e.Store.Save(cfg);
        File.WriteAllText(Path.Combine(e.Src, "doc.txt"), "změna");
        e.Engine.RunNow(JobId(e));
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(30));
        st = e.Engine.GetStatus().Jobs[0];
        Assert.Equal(RunResult.Warning, st.LastResult);
        Assert.Contains("nas1", st.LastMessage);
    }

    [Fact]
    public void ScheduledJob_WaitsForConditions_ThenRuns()
    {
        using var t = new TempDir();
        var e = Setup(t);
        var cfg = e.Store.Snapshot();
        cfg.Jobs[0].Schedule.Kind = ScheduleKind.Interval;
        cfg.Jobs[0].Conditions.OnlyOnAcPower = true;
        e.Store.Save(cfg);
        e.Probe.Power = new PowerInfo(false, 80);

        e.Engine.Tick();
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(5));
        var st = e.Engine.GetStatus().Jobs[0];
        Assert.Equal(RunResult.None, st.LastResult);
        Assert.Contains("nabíječky", st.WaitingReason);

        e.Probe.Power = new PowerInfo(true, 80);
        e.Engine.Tick();
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(30));
        Assert.Equal(RunResult.Success, e.Engine.GetStatus().Jobs[0].LastResult);
    }

    [Fact]
    public void Pause_BlocksScheduled_ButNotManualRuns()
    {
        using var t = new TempDir();
        var e = Setup(t);
        var cfg = e.Store.Snapshot();
        cfg.Jobs[0].Schedule.Kind = ScheduleKind.Interval;
        e.Store.Save(cfg);
        e.Engine.SetPause(DateTime.MaxValue);
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(5));
        Assert.Equal(RunResult.None, e.Engine.GetStatus().Jobs[0].LastResult);
        Assert.Contains("pozastaven", e.Engine.GetStatus().Jobs[0].WaitingReason);

        e.Engine.RunNow(JobId(e));
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(30));
        Assert.Equal(RunResult.Success, e.Engine.GetStatus().Jobs[0].LastResult);
        Assert.NotNull(e.Engine.GetStatus().PausedUntilUtc);
        e.Engine.SetPause(null);
        Assert.Null(e.Engine.GetStatus().PausedUntilUtc);
    }

    [Fact]
    public void OnTargetConnected_RunsOnlyWhenTargetAppears()
    {
        using var t = new TempDir();
        var e = Setup(t);
        var cfg = e.Store.Snapshot();
        cfg.Jobs[0].Schedule.Kind = ScheduleKind.OnTargetConnected;
        cfg.Jobs[0].Schedule.IntervalMinutes = 60;
        e.Store.Save(cfg);
        e.Conn.Available = false;
        e.Engine.SaveConfigFromClient(e.Engine.GetConfigForClient()); // forces an availability refresh
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(5));
        Assert.Equal("Čeká na připojení cíle", e.Engine.GetStatus().Jobs[0].WaitingReason);

        e.Conn.Available = true;
        e.Engine.SaveConfigFromClient(e.Engine.GetConfigForClient());
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(30));
        Assert.Equal(RunResult.Success, e.Engine.GetStatus().Jobs[0].LastResult);
    }

    [Fact]
    public void PreAndPostCommands_Run_AndFailingPreCancelsBackup()
    {
        using var t = new TempDir();
        var e = Setup(t);
        var cfg = e.Engine.GetConfigForClient();
        cfg.Jobs[0].PreCommand = "echo pred";
        cfg.Jobs[0].PostCommand = "echo po";
        e.Engine.SaveConfigFromClient(cfg);
        e.Engine.RunNow(JobId(e));
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(30));
        Assert.Equal(2, e.Cmds.Calls.Count);
        Assert.Equal("Success", e.Cmds.Calls[1].Env["TIMEVAULT_RESULT"]);

        e.Cmds.ExitCode = 1;
        e.Engine.RunNow(JobId(e));
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(30));
        Assert.Equal(RunResult.Failed, e.Engine.GetStatus().Jobs[0].LastResult);
        Assert.Contains("před zálohou", e.Engine.GetStatus().Jobs[0].LastMessage);
    }

    [Fact]
    public void UnreachableTarget_IsReported()
    {
        using var t = new TempDir();
        var e = Setup(t);
        e.Conn.Available = false;
        e.Engine.RunNow(JobId(e));
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(10));
        var st = e.Engine.GetStatus().Jobs[0];
        Assert.Equal(RunResult.Failed, st.LastResult);
        Assert.Contains("nedostupný", st.WaitingReason);
    }

    [Fact]
    public void Secrets_AreNeverReturned_AndPreservedOnSave()
    {
        using var t = new TempDir();
        var e = Setup(t);
        var cfg = e.Engine.GetConfigForClient();
        cfg.Targets[0].NewPassword = "tajne";
        cfg.Jobs[0].Encryption = new EncryptionSettings { Enabled = true, NewPassword = "repo-heslo" };
        e.Engine.SaveConfigFromClient(cfg);
        Assert.Equal("enc:tajne", e.Store.Snapshot().Targets[0].ProtectedPassword);
        Assert.Equal("enc:repo-heslo", e.Store.Snapshot().Jobs[0].Encryption.ProtectedPassword);

        var forUi = e.Engine.GetConfigForClient();
        Assert.Equal("***", forUi.Targets[0].ProtectedPassword);
        Assert.Equal("***", forUi.Jobs[0].Encryption.ProtectedPassword);
        forUi.Jobs[0].Name = "Přejmenováno";
        e.Engine.SaveConfigFromClient(forUi);
        Assert.Equal("enc:tajne", e.Store.Snapshot().Targets[0].ProtectedPassword);
        Assert.Equal("enc:repo-heslo", e.Store.Snapshot().Jobs[0].Encryption.ProtectedPassword);

        // encryption without password is rejected
        var bad = e.Engine.GetConfigForClient();
        bad.Jobs.Add(new BackupJob { Name = "X", SourcePath = e.Src, TargetIds = { bad.Targets[0].Id }, Encryption = { Enabled = true } });
        Assert.Throws<InvalidOperationException>(() => e.Engine.SaveConfigFromClient(bad));
    }

    [Fact]
    public void EncryptedJob_EndToEnd_WithPasswordChange()
    {
        using var t = new TempDir();
        var e = Setup(t);
        var cfg = e.Engine.GetConfigForClient();
        cfg.Jobs[0].Encryption = new EncryptionSettings { Enabled = true, NewPassword = "p1" };
        e.Engine.SaveConfigFromClient(cfg);
        e.Engine.RunNow(JobId(e));
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(60));
        Assert.Equal(RunResult.Success, e.Engine.GetStatus().Jobs[0].LastResult);

        e.Engine.ChangeRepoPassword(new RepoPasswordChange { JobId = JobId(e), NewPassword = "p2" });
        Assert.Single(e.Engine.ListSnapshots(new SnapshotRef { JobId = JobId(e) }));
        Assert.Equal("enc:p2", e.Store.Snapshot().Jobs[0].Encryption.ProtectedPassword);
    }

    [Fact]
    public void MirrorJob_ExposesCurrentStateAsPseudoSnapshot()
    {
        using var t = new TempDir();
        var e = Setup(t, BackupMode.Mirror);
        e.Engine.RunNow(JobId(e));
        e.Engine.WaitForIdle(TimeSpan.FromSeconds(30));
        var snaps = e.Engine.ListSnapshots(new SnapshotRef { JobId = JobId(e) });
        Assert.Equal(Timeline.MirrorSnapshotId, Assert.Single(snaps).Id);
        Assert.Contains(e.Engine.Browse(new SnapshotRef { JobId = JobId(e), SnapshotId = Timeline.MirrorSnapshotId }), i => i.Name == "doc.txt");
    }

    [Fact]
    public async Task Ipc_RoundTrip()
    {
        using var t = new TempDir();
        var e = Setup(t);
        e.Engine.ExtraHandler = (req, _) => Task.FromResult(req.Command == Commands.ListDrives ? IpcResponse.Success(new List<DriveInfoDto> { new() { VolumeId = "v1" } }) : null);
        using var cts = new CancellationTokenSource();
        var server = new PipeServer(PipeServer.DefaultFactory, e.Engine.HandleAsync);
        var run = server.RunAsync(cts.Token);
        try
        {
            var client = new PipeClient(5000);
            var status = await client.CallAsync<StatusInfo>(Commands.GetStatus);
            Assert.Single(status!.Jobs);
            var cfg = await client.CallAsync<AppConfig>(Commands.GetConfig);
            Assert.Equal("Docs", cfg!.Jobs[0].Name);
            var drives = await client.CallAsync<List<DriveInfoDto>>(Commands.ListDrives);
            Assert.Equal("v1", drives![0].VolumeId);
            await client.CallAsync(Commands.SetPause, new PauseRequest { UntilUtc = DateTime.UtcNow.AddHours(1) });
            Assert.NotNull((await client.CallAsync<StatusInfo>(Commands.GetStatus))!.PausedUntilUtc);
            await Assert.ThrowsAsync<IpcException>(() => client.CallAsync(Commands.RunNow, new JobRef { JobId = "nope" }));
            await Assert.ThrowsAsync<IpcException>(() => client.CallAsync("bogus"));
        }
        finally { cts.Cancel(); try { await run; } catch { } }
    }

    private sealed class PathConnector : ITargetConnector
    {
        public HashSet<string> Down { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IBackupStorage Open(BackupTarget t)
        {
            if (Down.Contains(t.Path)) throw new TargetUnavailableException("nedostupné");
            return new TimeVault.Core.Storage.FileSystemStorage(t.Path);
        }
        public bool? QuickCheck(BackupTarget t) => !Down.Contains(t.Path);
    }

    [Fact]
    public void AlternateAddress_IsUsed_WhenMainIsDown()
    {
        using var t = new TempDir();
        var src = t.Sub("src");
        Files.Write(src, "a.txt", "data");
        var main = Path.Combine(t.Path, "lan");
        var wg = Path.Combine(t.Path, "wg");
        var store = new ConfigStore(Path.Combine(t.Path, "config.json"));
        var cfg = new AppConfig();
        cfg.Targets.Add(new BackupTarget { Name = "SRAC", Path = main, AlternateAddresses = { wg, "  ", wg } });
        cfg.Jobs.Add(new BackupJob { Name = "Docs", SourcePath = src, TargetIds = { cfg.Targets[0].Id }, Mode = BackupMode.Timeline, Schedule = { Kind = ScheduleKind.Manual }, VerifyEveryDays = 0 });
        store.Save(cfg);
        Assert.Equal(new[] { wg }, store.Snapshot().Targets[0].AlternateAddresses); // normalized

        var conn = new PathConnector();
        var engine = new VaultEngine(store, Path.Combine(t.Path, "state.json"), conn, new FakeProbe(), new PlainSecrets(), commands: new FakeCommands());
        var jobId = store.Snapshot().Jobs[0].Id;

        // home: main address
        engine.RunNow(jobId); engine.WaitForIdle(TimeSpan.FromSeconds(30));
        Assert.Equal(RunResult.Success, engine.GetStatus().Jobs[0].LastResult);
        Assert.Null(engine.GetStatus().Jobs[0].Targets[0].LastAddressUsed);
        Assert.True(Directory.Exists(Path.Combine(main, "Docs", "snapshots")));

        // away: main down → WireGuard address
        conn.Down.Add(main);
        File.WriteAllText(Path.Combine(src, "a.txt"), "zmena");
        engine.RunNow(jobId); engine.WaitForIdle(TimeSpan.FromSeconds(30));
        var st = engine.GetStatus().Jobs[0];
        Assert.Equal(RunResult.Success, st.LastResult);
        Assert.Equal(wg, st.Targets[0].LastAddressUsed);
        Assert.True(Directory.Exists(Path.Combine(wg, "Docs", "snapshots")));

        // connection test reports every address
        var msg = engine.TestTarget(store.Snapshot().Targets[0]);
        Assert.Contains("✘ Hlavní adresa", msg);
        Assert.Contains("✔ Záložní adresa 1", msg);

        // everything down → unreachable, message lists both
        conn.Down.Add(wg);
        engine.RunNow(jobId); engine.WaitForIdle(TimeSpan.FromSeconds(30));
        st = engine.GetStatus().Jobs[0];
        Assert.Equal(RunResult.Failed, st.LastResult);
        Assert.Contains("Žádná adresa", st.LastMessage);
        Assert.Throws<TargetUnavailableException>(() => engine.TestTarget(store.Snapshot().Targets[0]));
    }

    [Theory]
    [InlineData("10.8.0.2", "10.8.0.2", 22)]
    [InlineData("vps.cz:2222", "vps.cz", 2222)]
    public void Sftp_AlternateHost_ParsesPort(string alt, string host, int port)
    {
        var t = new BackupTarget { Kind = TargetKind.Sftp, Host = "lan", Port = 22, AlternateAddresses = { alt } };
        var v = t.WithAddress(1);
        Assert.Equal(host, v.Host);
        Assert.Equal(port, v.Port);
        Assert.Equal("lan", t.WithAddress(0).Host);
    }

    /// <summary>Storage whose connection drops after a number of writes (like a VPN going down).</summary>
    private sealed class DroppingStorage(IBackupStorage inner, Func<bool> dead) : IBackupStorage
    {
        private static IOException Lost() => new("Cesta v síti nebyla nalezena.") { HResult = unchecked((int)0x80070035) };
        public string Location => inner.Location;
        public bool SupportsModifiedTime => inner.SupportsModifiedTime;
        public bool Exists(string p) => dead() ? throw Lost() : inner.Exists(p);
        public Stream OpenRead(string p) => dead() ? throw Lost() : inner.OpenRead(p);
        public void Write(string p, Stream d, CancellationToken ct = default) { if (dead()) throw Lost(); inner.Write(p, d, ct); }
        public void Delete(string p) { if (dead()) throw Lost(); inner.Delete(p); }
        public IEnumerable<StorageItem> List(string prefix, bool recursive) => dead() ? throw Lost() : inner.List(prefix, recursive);
        public void Move(string a, string b) { if (dead()) throw Lost(); inner.Move(a, b); }
        public void SetModified(string p, DateTime u) { if (dead()) throw Lost(); inner.SetModified(p, u); }
        public StorageSpace? GetSpace() => inner.GetSpace();
        public IDisposable Lock(string p) => inner.Lock(p);
        public void Dispose() { }
    }

    private sealed class DroppingConnector : ITargetConnector
    {
        public HashSet<string> Down { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Writes;
        public int DropMainAfter = int.MaxValue;
        public string? Main;
        public IBackupStorage Open(BackupTarget t)
        {
            if (Down.Contains(t.Path)) throw new TargetUnavailableException("nedostupné");
            var path = t.Path;
            return new DroppingStorage(new CountingFs(path, this), () => Down.Contains(path));
        }
        public bool? QuickCheck(BackupTarget t) => !Down.Contains(t.Path);

        private sealed class CountingFs(string root, DroppingConnector c) : IBackupStorage
        {
            private readonly FileSystemStorage _fs = new(root);
            public string Location => _fs.Location;
            public bool SupportsModifiedTime => _fs.SupportsModifiedTime;
            public bool Exists(string p) => _fs.Exists(p);
            public Stream OpenRead(string p) => _fs.OpenRead(p);
            public void Write(string p, Stream d, CancellationToken ct = default)
            {
                _fs.Write(p, d, ct);
                if (root == c.Main && !p.Contains("/alive") && ++c.Writes >= c.DropMainAfter) c.Down.Add(root); // VPN drops
            }
            public void Delete(string p) => _fs.Delete(p);
            public IEnumerable<StorageItem> List(string prefix, bool recursive) => _fs.List(prefix, recursive);
            public void Move(string a, string b) => _fs.Move(a, b);
            public void SetModified(string p, DateTime u) => _fs.SetModified(p, u);
            public StorageSpace? GetSpace() => _fs.GetSpace();
            public IDisposable Lock(string p) => _fs.Lock(p);
            public void Dispose() { }
        }
    }

    [Theory]
    [InlineData(BackupMode.Mirror)]
    [InlineData(BackupMode.Timeline)]
    public void ConnectionDropsMidRun_ReconnectsThroughOtherAddress_NoWarningFlood(BackupMode mode)
    {
        using var t = new TempDir();
        var src = t.Sub("src");
        for (int i = 0; i < 60; i++) Files.Write(src, $"d{i % 6}/f{i}.txt", "obsah " + i);
        var main = Path.Combine(t.Path, "wg"); var home = Path.Combine(t.Path, "lan");
        var store = new ConfigStore(Path.Combine(t.Path, "config.json"));
        var cfg = new AppConfig();
        cfg.Targets.Add(new BackupTarget { Name = "SRAC", Path = main, AlternateAddresses = { home } });
        cfg.Jobs.Add(new BackupJob { Name = "PF", SourcePath = src, TargetIds = { cfg.Targets[0].Id }, Mode = mode, Schedule = { Kind = ScheduleKind.Manual }, VerifyEveryDays = 0 });
        store.Save(cfg);
        var conn = new DroppingConnector { Main = main, DropMainAfter = 15 };
        var logs = new List<string>();
        var engine = new VaultEngine(store, Path.Combine(t.Path, "state.json"), conn, new FakeProbe(), new PlainSecrets(), log: m => { lock (logs) logs.Add(m); }, commands: new FakeCommands())
            { ReconnectDelay = TimeSpan.FromMilliseconds(50) };
        engine.RunNow(store.Snapshot().Jobs[0].Id); engine.WaitForIdle(TimeSpan.FromSeconds(60));

        var st = engine.GetStatus().Jobs[0];
        Assert.Equal(RunResult.Success, st.LastResult);
        Assert.Equal(home, st.Targets[0].LastAddressUsed);
        Assert.DoesNotContain(logs, l => l.Contains("nelze"));
        Assert.Contains(logs, l => l.Contains("odpojil") && l.Contains("znovu připojit"));
        Assert.True(Directory.Exists(Path.Combine(home, "PF")));
    }

    [Fact]
    public void ConnectionDropsMidRun_AllAddressesGone_FailsWithoutWarningFlood()
    {
        using var t = new TempDir();
        var src = t.Sub("src");
        for (int i = 0; i < 60; i++) Files.Write(src, $"f{i}.txt", "x" + i);
        var main = Path.Combine(t.Path, "wg");
        var store = new ConfigStore(Path.Combine(t.Path, "config.json"));
        var cfg = new AppConfig();
        cfg.Targets.Add(new BackupTarget { Name = "SRAC", Path = main });
        cfg.Jobs.Add(new BackupJob { Name = "PF", SourcePath = src, TargetIds = { cfg.Targets[0].Id }, Mode = BackupMode.Mirror, Schedule = { Kind = ScheduleKind.Manual } });
        store.Save(cfg);
        var conn = new DroppingConnector { Main = main, DropMainAfter = 10 };
        var logs = new List<string>();
        var engine = new VaultEngine(store, Path.Combine(t.Path, "state.json"), conn, new FakeProbe(), new PlainSecrets(), log: m => { lock (logs) logs.Add(m); }, commands: new FakeCommands())
            { ReconnectDelay = TimeSpan.FromMilliseconds(50) };
        engine.RunNow(store.Snapshot().Jobs[0].Id); engine.WaitForIdle(TimeSpan.FromSeconds(60));
        var st = engine.GetStatus().Jobs[0];
        Assert.Equal(RunResult.Failed, st.LastResult);
        Assert.Contains("odpojil", st.LastMessage + string.Join("|", logs));
        Assert.DoesNotContain(logs, l => l.Contains("nelze zkopírovat"));
    }
}

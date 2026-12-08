using System.Collections.Concurrent;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Ipc;

namespace TimeVault.Core.Scheduling;

/// <summary>Makes a target reachable (e.g. logs in to an SMB share) and returns the root path to write to.</summary>
public interface ITargetConnector
{
    /// <exception cref="TargetUnavailableException">When the target can't be reached right now.</exception>
    string Connect(BackupTarget target);
}

public sealed class TargetUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public interface ISecretProtector
{
    string Protect(string plain);
    string Unprotect(string protectedValue);
}

/// <summary>
/// Heart of the service: decides when jobs run, checks conditions, runs one operation at a time,
/// keeps state + an event feed for the tray app, and answers IPC requests.
/// </summary>
public sealed class VaultEngine : IDisposable
{
    private readonly ConfigStore _config;
    private readonly string _statePath;
    private readonly ITargetConnector _connector;
    private readonly ISystemProbe _probe;
    private readonly ISecretProtector _secrets;
    private readonly Action<string> _log;
    private readonly Func<DateTime> _utcNow;

    private readonly object _gate = new();
    private readonly ServiceState _state;
    private readonly LinkedList<ServiceEvent> _events = new();
    private long _seq;
    private readonly HashSet<string> _forced = new();
    private Task? _current;
    private string? _currentJobId;
    private CancellationTokenSource? _currentCts;
    private string? _operation;
    private double _operationProgress;
    private readonly ConcurrentDictionary<string, (DateTime Loaded, SnapshotManifest M)> _manifestCache = new();
    private readonly DateTime _started;

    public string Version { get; set; } = "0.0.0";

    public VaultEngine(ConfigStore config, string statePath, ITargetConnector connector, ISystemProbe probe, ISecretProtector secrets,
        Action<string>? log = null, Func<DateTime>? utcNow = null)
    {
        _config = config; _statePath = statePath; _connector = connector; _probe = probe; _secrets = secrets;
        _log = log ?? (_ => { });
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _started = _utcNow();
        _state = JsonFile.LoadOrDefault(statePath, () => new ServiceState());
        foreach (var s in _state.Jobs.Values) { s.Running = false; s.Progress = 0; s.CurrentItem = null; s.WaitingReason = null; }
    }

    public bool IsBusy { get { lock (_gate) return _current is { IsCompleted: false }; } }

    // =================================================================== scheduling

    /// <summary>Called periodically (every ~20 s). Starts at most one job.</summary>
    public void Tick()
    {
        var cfg = _config.Snapshot();
        var nowUtc = _utcNow();
        var nowLocal = nowUtc.ToLocalTime();

        lock (_gate)
        {
            // forget state of deleted jobs
            foreach (var id in _state.Jobs.Keys.Where(id => cfg.FindJob(id) == null).ToList()) _state.Jobs.Remove(id);

            var candidates = new List<(BackupJob Job, DateTime Due, bool Forced)>();
            foreach (var job in cfg.Jobs)
            {
                var st = _state.For(job.Id);
                if (!job.Enabled && !_forced.Contains(job.Id)) { st.NextRunUtc = null; st.WaitingReason = null; continue; }
                var due = ScheduleCalculator.NextDue(job, st, nowLocal, cfg.General);
                st.NextRunUtc = due?.ToUniversalTime();
                bool forced = _forced.Contains(job.Id);
                if (forced) candidates.Add((job, DateTime.MinValue, true));
                else if (due is DateTime d && d <= nowLocal) candidates.Add((job, d, false));
                else st.WaitingReason = null;
            }

            if (_current is { IsCompleted: false }) return;

            foreach (var (job, _, forced) in candidates.OrderBy(c => c.Due))
            {
                var st = _state.For(job.Id);
                var why = forced ? null : ConditionEvaluator.WhyNot(job, _probe, nowLocal);
                if (why == null && !Directory.Exists(job.SourcePath)) why = "Zdrojová složka není dostupná";
                if (why != null)
                {
                    if (st.WaitingReason != why)
                    {
                        st.WaitingReason = why;
                        if (cfg.General.NotifyOnWaiting) AddEvent(job, "Záloha čeká", why, RunResult.None);
                    }
                    continue;
                }
                _forced.Remove(job.Id);
                StartJob(job, cfg);
                return;
            }
        }
    }

    public void RunNow(string jobId)
    {
        var job = _config.Snapshot().FindJob(jobId) ?? throw new InvalidOperationException("Úloha neexistuje.");
        lock (_gate) _forced.Add(job.Id);
        Tick();
    }

    public void RunAll()
    {
        lock (_gate) foreach (var j in _config.Snapshot().Jobs.Where(j => j.Enabled)) _forced.Add(j.Id);
        Tick();
    }

    public void Cancel(string? jobId)
    {
        lock (_gate)
        {
            if (jobId != null) _forced.Remove(jobId); else _forced.Clear();
            if (jobId == null || _currentJobId == jobId) _currentCts?.Cancel();
        }
    }

    private void StartJob(BackupJob job, AppConfig cfg)
    {
        var st = _state.For(job.Id);
        st.Running = true; st.Progress = 0; st.CurrentItem = "Připojuji cíl…"; st.WaitingReason = null;
        var cts = new CancellationTokenSource();
        _currentCts = cts; _currentJobId = job.Id;
        _current = Task.Run(() => ExecuteJob(job, cfg, cts.Token));
    }

    private void ExecuteJob(BackupJob job, AppConfig cfg, CancellationToken ct)
    {
        var st = _state.For(job.Id);
        _log($"Start zálohy '{job.Name}' ({job.Mode})");
        BackupOutcome? outcome = null;
        RunResult result;
        string message;
        try
        {
            var target = cfg.FindTarget(job.TargetId) ?? throw new InvalidOperationException("Úloha nemá nastavený cíl.");
            string root;
            try { root = _connector.Connect(target); }
            catch (TargetUnavailableException ex)
            {
                // Not a failure of the backup itself – wait and retry soon.
                lock (_gate)
                {
                    st.Running = false; st.CurrentItem = null; st.WaitingReason = "Cíl nedostupný: " + ex.Message;
                    st.LastAttemptUtc = _utcNow(); st.LastResult = RunResult.Failed; st.LastMessage = ex.Message;
                    _currentCts = null; _currentJobId = null;
                }
                _log($"'{job.Name}': cíl nedostupný – {ex.Message}");
                AddEventLocked(job, "Cíl zálohy není dostupný", ex.Message, RunResult.Failed, cfg);
                SaveState();
                return;
            }
            var syncProgress = new SyncProgress(p => { lock (_gate) { st.Progress = p.Fraction; st.CurrentItem = p.CurrentItem; } });
            outcome = BackupEngine.Run(job, root, syncProgress, ct, _utcNow());
            result = outcome.Result; message = outcome.Message;
            foreach (var w in outcome.Warnings.Take(50)) _log($"  ! {w}");
            InvalidateCache(job.Id);
        }
        catch (OperationCanceledException) { result = RunResult.Cancelled; message = "Záloha byla zrušena."; }
        catch (Exception ex) { result = RunResult.Failed; message = ex.Message; _log($"Chyba zálohy '{job.Name}': {ex}"); }

        lock (_gate)
        {
            var now = _utcNow();
            st.Running = false; st.Progress = 0; st.CurrentItem = null;
            st.LastAttemptUtc = now;
            st.LastResult = result;
            st.LastMessage = message;
            if (result is RunResult.Success or RunResult.NoChanges or RunResult.Warning) st.LastSuccessUtc = now;
            _currentCts = null; _currentJobId = null;
        }
        _log($"Konec zálohy '{job.Name}': {result} – {message}");
        var title = result switch
        {
            RunResult.Success => $"Záloha „{job.Name}“ hotová",
            RunResult.NoChanges => $"Záloha „{job.Name}“ – beze změn",
            RunResult.Warning => $"Záloha „{job.Name}“ hotová s upozorněním",
            RunResult.Cancelled => $"Záloha „{job.Name}“ zrušena",
            _ => $"Záloha „{job.Name}“ selhala",
        };
        AddEventLocked(job, title, message, result, cfg);
        SaveState();
    }

    private sealed class SyncProgress(Action<BackupProgress> a) : IProgress<BackupProgress> { public void Report(BackupProgress v) => a(v); }

    // =================================================================== events / state

    private void AddEventLocked(BackupJob job, string title, string message, RunResult result, AppConfig cfg)
    {
        lock (_gate) AddEvent(job, title, message, result);
    }

    private void AddEvent(BackupJob job, string title, string message, RunResult result)
    {
        _events.AddLast(new ServiceEvent { Seq = ++_seq, TimeUtc = _utcNow(), JobId = job.Id, Title = title, Message = message, Result = result });
        while (_events.Count > 100) _events.RemoveFirst();
    }

    private void SaveState()
    {
        try { lock (_gate) JsonFile.Save(_statePath, _state); }
        catch (Exception ex) { _log("Nelze uložit stav: " + ex.Message); }
    }

    public StatusInfo GetStatus()
    {
        lock (_gate)
        {
            var cfg = _config.Snapshot();
            foreach (var j in cfg.Jobs) _state.For(j.Id);
            return new StatusInfo
            {
                Version = Version,
                ServiceStartedUtc = _started,
                Jobs = cfg.Jobs.Select(j => Json.Clone(_state.For(j.Id))).ToList(),
                Events = _events.ToList(),
                Operation = _operation,
                OperationProgress = _operationProgress,
            };
        }
    }

    // =================================================================== config

    /// <summary>Config for the UI – passwords are never sent back.</summary>
    public AppConfig GetConfigForClient()
    {
        var cfg = _config.Snapshot();
        foreach (var t in cfg.Targets) t.ProtectedPassword = t.HasPassword ? "***" : null;
        return cfg;
    }

    public void SaveConfigFromClient(AppConfig incoming)
    {
        var current = _config.Snapshot();
        foreach (var t in incoming.Targets) ApplyPassword(t, current.FindTarget(t.Id));
        _config.Save(incoming);
        Tick();
    }

    private void ApplyPassword(BackupTarget t, BackupTarget? existing)
    {
        if (t.NewPassword != null)
            t.ProtectedPassword = t.NewPassword.Length == 0 ? null : _secrets.Protect(t.NewPassword);
        else
            t.ProtectedPassword = existing?.ProtectedPassword;
        t.NewPassword = null;
    }

    public string TestTarget(BackupTarget t)
    {
        var existing = _config.Snapshot().FindTarget(t.Id);
        var copy = Json.Clone(t);
        copy.NewPassword = t.NewPassword;
        ApplyPassword(copy, existing);
        var root = _connector.Connect(copy);
        var probe = Path.Combine(root, ".timevault-test-" + Guid.NewGuid().ToString("N")[..6]);
        File.WriteAllText(probe, "ok");
        File.Delete(probe);
        return $"Připojení funguje, do {root} lze zapisovat.";
    }

    // =================================================================== timeline queries

    private SnapshotRepository OpenRepo(string jobId, out BackupJob job)
    {
        var cfg = _config.Snapshot();
        job = cfg.FindJob(jobId) ?? throw new InvalidOperationException("Úloha neexistuje.");
        if (job.Mode != BackupMode.Timeline) throw new InvalidOperationException("Úloha nemá zapnutou časovou linku.");
        var target = cfg.FindTarget(job.TargetId) ?? throw new InvalidOperationException("Úloha nemá cíl.");
        var root = _connector.Connect(target);
        return new SnapshotRepository(Path.Combine(root, job.EffectiveSubfolder));
    }

    private SnapshotManifest LoadCached(string jobId, SnapshotRepository repo, string snapshotId)
    {
        var key = jobId + "|" + snapshotId;
        if (_manifestCache.TryGetValue(key, out var hit)) return hit.M;
        var m = repo.LoadSnapshot(snapshotId);
        _manifestCache[key] = (DateTime.UtcNow, m);
        if (_manifestCache.Count > 8)
            foreach (var old in _manifestCache.OrderBy(kv => kv.Value.Loaded).Take(_manifestCache.Count - 8).ToList())
                _manifestCache.TryRemove(old.Key, out _);
        return m;
    }

    private void InvalidateCache(string jobId)
    {
        foreach (var k in _manifestCache.Keys.Where(k => k.StartsWith(jobId + "|")).ToList()) _manifestCache.TryRemove(k, out _);
    }

    public List<SnapshotSummary> ListSnapshots(string jobId)
    {
        var repo = OpenRepo(jobId, out _);
        var list = repo.ListSnapshots();
        list.Reverse(); // newest first
        return list;
    }

    public List<BrowseItem> Browse(SnapshotRef r)
    {
        var repo = OpenRepo(r.JobId, out _);
        return Timeline.Browse(LoadCached(r.JobId, repo, r.SnapshotId), r.Path);
    }

    public List<FileChange> Changes(SnapshotRef r)
    {
        var repo = OpenRepo(r.JobId, out _);
        var ids = repo.ListSnapshotIds();
        var idx = ids.IndexOf(r.SnapshotId);
        if (idx < 0) throw new InvalidOperationException("Záloha neexistuje.");
        var newer = LoadCached(r.JobId, repo, r.SnapshotId);
        var older = idx > 0 ? LoadCached(r.JobId, repo, ids[idx - 1]) : null;
        return Timeline.Diff(older, newer);
    }

    public List<FileVersion> History(SnapshotRef r)
    {
        var repo = OpenRepo(r.JobId, out _);
        return Timeline.History(repo, r.Path ?? "", id => LoadCached(r.JobId, repo, id));
    }

    /// <summary>Starts a restore in the background (shares the single worker slot with backups).</summary>
    public void StartRestore(RestoreRequest req)
    {
        var repo = OpenRepo(req.JobId, out var job);
        var dest = string.IsNullOrWhiteSpace(req.Destination) ? job.SourcePath : req.Destination!;
        lock (_gate)
        {
            if (_current is { IsCompleted: false }) throw new InvalidOperationException("Právě probíhá jiná záloha nebo obnova, zkus to za chvíli.");
            var cts = new CancellationTokenSource();
            _currentCts = cts; _currentJobId = job.Id;
            _operation = $"Obnova „{job.Name}“ ze zálohy {req.SnapshotId}";
            _operationProgress = 0;
            _current = Task.Run(() =>
            {
                RunResult result; string msg;
                try
                {
                    var m = repo.LoadSnapshot(req.SnapshotId);
                    var o = Timeline.Restore(repo, m, req, dest, new SyncProgress(p => { lock (_gate) _operationProgress = p.Fraction; }), cts.Token);
                    foreach (var e in o.Errors.Take(50)) _log("  ! " + e);
                    result = o.Errors.Count > 0 ? RunResult.Warning : RunResult.Success; msg = o.Message + $" → {dest}";
                }
                catch (OperationCanceledException) { result = RunResult.Cancelled; msg = "Obnova zrušena."; }
                catch (Exception ex) { result = RunResult.Failed; msg = ex.Message; _log("Chyba obnovy: " + ex); }
                _log($"Obnova '{job.Name}' {req.SnapshotId}: {result} – {msg}");
                lock (_gate)
                {
                    _operation = null; _operationProgress = 0; _currentCts = null; _currentJobId = null;
                    AddEvent(job, result == RunResult.Success ? "Obnova dokončena" : "Obnova skončila s chybou", msg, result);
                }
            });
        }
    }

    // =================================================================== IPC

    public async Task<IpcResponse> HandleAsync(IpcRequest req, CancellationToken ct)
    {
        await Task.Yield();
        switch (req.Command)
        {
            case Commands.GetStatus: return IpcResponse.Success(GetStatus());
            case Commands.GetConfig: return IpcResponse.Success(GetConfigForClient());
            case Commands.SaveConfig: SaveConfigFromClient(req.Get<AppConfig>()); return IpcResponse.Success();
            case Commands.RunNow: RunNow(req.Get<JobRef>().JobId); return IpcResponse.Success();
            case Commands.RunAll: RunAll(); return IpcResponse.Success();
            case Commands.Cancel: Cancel(req.Payload is null ? null : req.Get<JobRef>().JobId); return IpcResponse.Success();
            case Commands.TestTarget: return IpcResponse.Success(TestTarget(req.Get<TargetTestRequest>().Target));
            case Commands.ListSnapshots: return IpcResponse.Success(ListSnapshots(req.Get<JobRef>().JobId));
            case Commands.Browse: return IpcResponse.Success(Browse(req.Get<SnapshotRef>()));
            case Commands.Changes: return IpcResponse.Success(Changes(req.Get<SnapshotRef>()));
            case Commands.History: return IpcResponse.Success(History(req.Get<SnapshotRef>()));
            case Commands.Restore: StartRestore(req.Get<RestoreRequest>()); return IpcResponse.Success();
            case Commands.ReportIdle: IdleReported?.Invoke(TimeSpan.FromSeconds(req.Get<IdleReport>().IdleSeconds)); return IpcResponse.Success();
            case Commands.GetLog: return IpcResponse.Success(LogProvider?.Invoke() ?? "");
            default: return IpcResponse.Fail("Neznámý příkaz: " + req.Command);
        }
    }

    public event Action<TimeSpan>? IdleReported;
    public Func<string>? LogProvider { get; set; }

    public void Dispose()
    {
        Cancel(null);
        try { _current?.Wait(TimeSpan.FromSeconds(15)); } catch { }
        SaveState();
    }

    public void WaitForIdle(TimeSpan timeout)
    {
        Task? t; lock (_gate) t = _current;
        t?.Wait(timeout);
    }
}

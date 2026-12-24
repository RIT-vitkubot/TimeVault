using System.Diagnostics;
using System.Text.Json;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Ipc;
using TimeVault.Core.Storage;

namespace TimeVault.Core.Scheduling;

/// <summary>Opens a target as storage (logs in to SMB, finds the USB disk, connects SFTP/S3/WebDAV/rclone…).</summary>
public interface ITargetConnector
{
    /// <exception cref="TargetUnavailableException">When the target can't be reached right now.</exception>
    IBackupStorage Open(BackupTarget target);

    /// <summary>Cheap availability check used by the scheduler (USB disk present? server answering?). Null = unknown.</summary>
    bool? QuickCheck(BackupTarget target);
}

public sealed class TargetUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public interface ISecretProtector
{
    string Protect(string plain);
    string Unprotect(string protectedValue);
}

/// <summary>A consistent, read-only view of the source (VSS shadow copy on Windows).</summary>
public interface ISourceSnapshot : IDisposable
{
    /// <summary>The job's source folder inside the snapshot.</summary>
    string Root { get; }
}

public interface ISourceSnapshotProvider
{
    /// <summary>Creates a snapshot of the volume holding <paramref name="sourcePath"/>, or returns null when not possible (logged).</summary>
    ISourceSnapshot? TryCreate(string sourcePath, Action<string> log);
}

public sealed class NoSourceSnapshots : ISourceSnapshotProvider
{
    public ISourceSnapshot? TryCreate(string sourcePath, Action<string> log) => null;
}

public interface ICommandRunner
{
    (int ExitCode, string Output) Run(string command, IDictionary<string, string> env, TimeSpan timeout, CancellationToken ct);
}

public sealed class ShellCommandRunner : ICommandRunner
{
    public (int ExitCode, string Output) Run(string command, IDictionary<string, string> env, TimeSpan timeout, CancellationToken ct)
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/d /c " + command)
            : new ProcessStartInfo("/bin/sh", new[] { "-c", command });
        psi.RedirectStandardOutput = psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Příkaz nejde spustit.");
        var output = new System.Text.StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        var deadline = DateTime.UtcNow + timeout;
        while (!p.WaitForExit(250))
        {
            if (ct.IsCancellationRequested || DateTime.UtcNow > deadline)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                ct.ThrowIfCancellationRequested();
                return (-1, output + "\n(časový limit vypršel)");
            }
        }
        p.WaitForExit();
        return (p.ExitCode, output.ToString());
    }
}

/// <summary>Append-only run history (history.jsonl).</summary>
public sealed class HistoryStore(string path)
{
    private readonly object _gate = new();
    private const int MaxLines = 5000;

    public void Add(RunRecord r)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                File.AppendAllText(path, JsonSerializer.Serialize(r, Json.Compact) + "\n");
                var info = new FileInfo(path);
                if (info.Length > 4_000_000)
                {
                    var lines = File.ReadAllLines(path);
                    int from = lines.Length; long size = 0;
                    while (from > 0 && lines.Length - from < MaxLines && (size += lines[from - 1].Length + 1) < 3_000_000) from--;
                    File.WriteAllLines(path, lines.Skip(from));
                }
            }
            catch { }
        }
    }

    public List<RunRecord> Read(string? jobId, int limit)
    {
        lock (_gate)
        {
            if (!File.Exists(path)) return new();
            var list = new List<RunRecord>();
            foreach (var line in File.ReadLines(path))
            {
                try
                {
                    var r = JsonSerializer.Deserialize<RunRecord>(line, Json.Compact);
                    if (r != null && (jobId == null || r.JobId == jobId)) list.Add(r);
                }
                catch (JsonException) { }
            }
            return list.Skip(Math.Max(0, list.Count - limit)).ToList();
        }
    }
}

/// <summary>
/// Heart of the service: decides when jobs run, checks conditions, runs one operation at a time
/// (backup to each target, verification, restore), keeps state + history for the UI, and answers IPC requests.
/// </summary>
public sealed class VaultEngine : IDisposable
{
    private readonly ConfigStore _config;
    private readonly string _statePath;
    private readonly ITargetConnector _connector;
    private readonly ISystemProbe _probe;
    private readonly ISecretProtector _secrets;
    private readonly ISourceSnapshotProvider _snapshots;
    private readonly ICommandRunner _commands;
    private readonly HistoryStore _history;
    private readonly string _cacheRoot;

    /// <summary>How many times one run reconnects to a target that dropped out in the middle.</summary>
    public const int MaxReconnects = 3;
    /// <summary>Pause before reconnecting.</summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(30);
    private readonly Action<string> _log;
    private readonly Func<DateTime> _utcNow;

    private readonly object _gate = new();
    private readonly ServiceState _state;
    private readonly LinkedList<ServiceEvent> _events = new();
    private long _seq;
    private readonly Dictionary<string, string?> _forced = new(); // jobId → tag
    private Task? _current;
    private string? _currentJobId;
    private CancellationTokenSource? _currentCts;
    private bool _userCancelled;
    private string? _operation;
    private double _operationProgress;
    private readonly Dictionary<string, bool> _targetsOnline = new();
    private DateTime _lastOnlineCheck = DateTime.MinValue;
    private readonly Dictionary<string, (DateTime Loaded, SnapshotManifest M)> _manifestCache = new();
    private readonly DateTime _started;

    public string Version { get; set; } = "0.0.0";
    public Func<IpcRequest, CancellationToken, Task<IpcResponse?>>? ExtraHandler { get; set; }
    public Func<string>? LogProvider { get; set; }
    public event Action<TimeSpan>? IdleReported;

    public VaultEngine(ConfigStore config, string statePath, ITargetConnector connector, ISystemProbe probe, ISecretProtector secrets,
        Action<string>? log = null, Func<DateTime>? utcNow = null, ISourceSnapshotProvider? snapshots = null,
        ICommandRunner? commands = null, string? historyPath = null)
    {
        _config = config; _statePath = statePath; _connector = connector; _probe = probe; _secrets = secrets;
        _snapshots = snapshots ?? new NoSourceSnapshots();
        _commands = commands ?? new ShellCommandRunner();
        _cacheRoot = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(statePath))!, "cache");
        _history = new HistoryStore(historyPath ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(statePath))!, "history.jsonl"));
        _log = log ?? (_ => { });
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _started = _utcNow();
        _state = JsonFile.LoadOrDefault(statePath, () => new ServiceState());
        foreach (var s in _state.Jobs.Values)
        {
            s.Running = false; s.Progress = 0; s.CurrentItem = null; s.WaitingReason = null; s.CurrentTargetId = null; s.BytesPerSecond = null;
            s.Targets ??= new();
        }
    }

    public bool IsBusy { get { lock (_gate) return _current is { IsCompleted: false }; } }

    // =================================================================== scheduling

    private void RefreshTargetsOnline(AppConfig cfg, bool force)
    {
        var now = _utcNow();
        if (!force && now - _lastOnlineCheck < TimeSpan.FromSeconds(55)) return;
        _lastOnlineCheck = now;
        foreach (var t in cfg.Targets)
        {
            bool? ok;
            ok = QuickCheckAny(t);
            if (ok is bool b) lock (_gate) _targetsOnline[t.Id] = b;
        }
        lock (_gate) foreach (var id in _targetsOnline.Keys.Where(id => cfg.FindTarget(id) == null).ToList()) _targetsOnline.Remove(id);
    }

    private bool AnyTargetOnline(BackupJob job) =>
        job.TargetIds.Any(id => !_targetsOnline.TryGetValue(id, out var on) || on);

    /// <summary>Called periodically (every ~20 s). Starts at most one job.</summary>
    public void Tick()
    {
        var cfg = _config.Snapshot();
        var nowUtc = _utcNow();
        var nowLocal = nowUtc.ToLocalTime();
        RefreshTargetsOnline(cfg, force: false);

        lock (_gate)
        {
            foreach (var id in _state.Jobs.Keys.Where(id => cfg.FindJob(id) == null).ToList()) _state.Jobs.Remove(id);
            if (_state.PausedUntilUtc is DateTime pu && pu <= nowUtc) { _state.PausedUntilUtc = null; SaveStateLocked(); }
            bool paused = _state.PausedUntilUtc != null;

            var candidates = new List<(BackupJob Job, DateTime Due, bool Forced)>();
            foreach (var job in cfg.Jobs)
            {
                var st = _state.For(job.Id);
                bool forced = _forced.ContainsKey(job.Id);
                if (!job.Enabled && !forced) { st.NextRunUtc = null; st.WaitingReason = null; continue; }
                var due = ScheduleCalculator.NextDue(job, st, nowLocal, cfg.General);
                st.NextRunUtc = due?.ToUniversalTime();
                if (forced) candidates.Add((job, DateTime.MinValue, true));
                else if (paused) st.WaitingReason = due is DateTime pd && pd <= nowLocal ? "Zálohování je pozastavené" : null;
                else if (due is DateTime d && d <= nowLocal) candidates.Add((job, d, false));
                else st.WaitingReason = null;
            }

            if (_current is { IsCompleted: false }) return;

            foreach (var (job, _, forced) in candidates.OrderBy(c => c.Due))
            {
                var st = _state.For(job.Id);
                string? why = null;
                if (job.TargetIds.Count == 0) why = "Úloha nemá nastavený žádný cíl";
                else if (!forced)
                {
                    if (job.Schedule.Kind == ScheduleKind.OnTargetConnected && !job.TargetIds.Any(id => _targetsOnline.TryGetValue(id, out var on) && on))
                        why = "Čeká na připojení cíle";
                    else if (!AnyTargetOnline(job)) why = "Cíl není dostupný";
                    else
                    {
                        bool network = job.TargetIds.Select(cfg.FindTarget).Any(t => t?.IsNetwork == true);
                        why = ConditionEvaluator.WhyNot(job, _probe, nowLocal, network);
                    }
                }
                if (why == null && !Directory.Exists(job.SourcePath)) why = "Zdrojová složka není dostupná";
                if (why != null) { st.WaitingReason = why; continue; }

                _forced.Remove(job.Id, out var tag);
                StartJob(job, cfg, tag);
                return;
            }
        }
    }

    public void RunNow(string jobId, string? tag = null)
    {
        var job = _config.Snapshot().FindJob(jobId) ?? throw new InvalidOperationException("Úloha neexistuje.");
        lock (_gate) _forced[job.Id] = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim();
        Tick();
    }

    public void RunAll()
    {
        lock (_gate) foreach (var j in _config.Snapshot().Jobs.Where(j => j.Enabled)) _forced[j.Id] = null;
        Tick();
    }

    public void Cancel(string? jobId)
    {
        lock (_gate)
        {
            if (jobId != null) _forced.Remove(jobId); else _forced.Clear();
            if (jobId == null || _currentJobId == jobId) { _userCancelled = true; _currentCts?.Cancel(); }
        }
    }

    public void SetPause(DateTime? untilUtc)
    {
        lock (_gate)
        {
            _state.PausedUntilUtc = untilUtc;
            if (untilUtc != null) _forced.Clear();
            SaveStateLocked();
        }
        _log(untilUtc == null ? "Zálohování obnoveno." : $"Zálohování pozastaveno do {(untilUtc == DateTime.MaxValue ? "odvolání" : untilUtc.Value.ToLocalTime().ToString("g"))}.");
        Tick();
    }

    private void StartJob(BackupJob job, AppConfig cfg, string? tag)
    {
        var st = _state.For(job.Id);
        st.Running = true; st.Progress = 0; st.CurrentItem = "Připravuji…"; st.WaitingReason = null;
        var cts = new CancellationTokenSource();
        _currentCts = cts; _currentJobId = job.Id; _userCancelled = false;
        _current = Task.Run(() => ExecuteJob(job, cfg, tag, cts.Token));
    }

    private string? RepoPassword(BackupJob job) =>
        job.Encryption.Enabled && job.Encryption.HasPassword ? _secrets.Unprotect(job.Encryption.ProtectedPassword!) : null;

    private bool? QuickCheck(BackupTarget t)
    {
        try { return _connector.QuickCheck(t); } catch { return false; }
    }

    /// <summary>Reachable through the main address or any alternate one.</summary>
    private bool? QuickCheckAny(BackupTarget t)
    {
        bool? result = false;
        for (int i = 0; i <= (t.SupportsAlternates ? t.AlternateAddresses.Count : 0); i++)
        {
            var r = QuickCheck(t.WithAddress(i));
            if (r == true) return true;
            if (r == null) result = null;
        }
        return result;
    }

    /// <summary>
    /// Opens the target through its main address, falling back to the alternate addresses in order.
    /// <paramref name="usedAddress"/> is the alternate that worked, or null when the main address was used.
    /// </summary>
    private IBackupStorage OpenWithFallback(BackupTarget target, out string? usedAddress)
    {
        usedAddress = null;
        int count = target.SupportsAlternates ? target.AlternateAddresses.Count + 1 : 1;
        if (count == 1) return _connector.Open(target);

        var errors = new List<string>();
        var addresses = target.AllAddresses().ToList();
        for (int i = 0; i < count; i++)
        {
            var variant = target.WithAddress(i);
            if (QuickCheck(variant) == false)
            {
                errors.Add($"{addresses[i]}: neodpovídá");
                continue;
            }
            try
            {
                var storage = _connector.Open(variant);
                if (i > 0)
                {
                    usedAddress = addresses[i];
                    _log($"  {target.Name}: hlavní adresa nedostupná, používám záložní {addresses[i]}");
                }
                return storage;
            }
            catch (TargetUnavailableException ex) { errors.Add($"{addresses[i]}: {ex.Message}"); }
        }
        throw new TargetUnavailableException("Žádná adresa cíle není dostupná – " + string.Join("; ", errors));
    }

    private IBackupStorage OpenTargetStorage(BackupTarget target, BackupJob job) => OpenTargetStorage(target, job, out _);

    private IBackupStorage OpenTargetStorage(BackupTarget target, BackupJob job, out string? usedAddress)
    {
        var storage = OpenWithFallback(target, out usedAddress);
        if (target.BandwidthLimitKBps > 0) storage = new ThrottledStorage(storage, target.BandwidthLimitKBps);
        return storage;
    }

    private static RunResult Worst(IEnumerable<RunResult> results)
    {
        var order = new[] { RunResult.Failed, RunResult.Cancelled, RunResult.Warning, RunResult.Success, RunResult.NoChanges, RunResult.None };
        var list = results.ToList();
        return order.FirstOrDefault(list.Contains, RunResult.None);
    }

    private void ExecuteJob(BackupJob job, AppConfig cfg, string? tag, CancellationToken ct)
    {
        JobState st; lock (_gate) st = _state.For(job.Id);
        var started = _utcNow();
        _log($"Start zálohy '{job.Name}' ({job.Mode}, cílů: {job.TargetIds.Count}){(tag != null ? $" [{tag}]" : "")}");
        var perTarget = new List<(string TargetName, RunResult Result, string Message)>();
        bool anyReached = false;
        ISourceSnapshot? shadow = null;

        void SetLive(double p, string? item, double? speed = null) { lock (_gate) { st.Progress = p; st.CurrentItem = item; st.BytesPerSecond = speed; } }

        try
        {
            // ---- pre command
            if (!string.IsNullOrWhiteSpace(job.PreCommand))
            {
                SetLive(0, "Spouštím příkaz před zálohou…");
                var (code, output) = _commands.Run(job.PreCommand!, Env(job, null), TimeSpan.FromMinutes(30), ct);
                _log($"  Příkaz před zálohou skončil s kódem {code}: {Trim(output)}");
                if (code != 0) throw new InvalidOperationException($"Příkaz před zálohou selhal (kód {code}) – záloha neproběhla.");
            }

            // ---- shadow copy (shared by all targets)
            string? sourceRoot = null;
            if (job.UseShadowCopy)
            {
                SetLive(0, "Vytvářím stínovou kopii disku (VSS)…");
                shadow = _snapshots.TryCreate(job.SourcePath, _log);
                sourceRoot = shadow?.Root;
            }

            var targets = job.TargetIds.Select(cfg.FindTarget).Where(t => t != null).Cast<BackupTarget>().ToList();
            var reconnects = new int[targets.Count];
            void WaitToReconnect(int i, string prefix)
            {
                reconnects[i]++;
                SetLive(i / (double)targets.Count, prefix + "Cíl se odpojil – za chvíli se zkusím připojit znovu…");
                ct.WaitHandle.WaitOne(ReconnectDelay);
                ct.ThrowIfCancellationRequested();
            }
            void RecordFailure(BackupTarget target, DateTime since, string message) => _history.Add(new RunRecord
            {
                StartedUtc = since, DurationSeconds = (_utcNow() - since).TotalSeconds, Kind = RunKind.Backup,
                JobId = job.Id, JobName = job.Name, TargetId = target.Id, Result = RunResult.Failed, Message = message,
            });
            for (int ti = 0; ti < targets.Count; ti++)
            {
                ct.ThrowIfCancellationRequested();
                var target = targets[ti];
                TargetRunState ts;
                lock (_gate) { ts = st.ForTarget(target.Id); st.CurrentTargetId = target.Id; }
                var targetStarted = _utcNow();
                string prefix = targets.Count > 1 ? $"[{target.Name}] " : "";
                SetLive(0, prefix + "Připojuji cíl…");

                IBackupStorage storage;
                string? usedAddress;
                try { storage = OpenTargetStorage(target, job, out usedAddress); lock (_gate) ts.LastAddressUsed = usedAddress; }
                catch (TargetUnavailableException ex) when (reconnects[ti] is > 0 and < MaxReconnects)
                {
                    _log($"  {prefix}cíl je pořád nedostupný ({ex.Message}) – další pokus ({reconnects[ti] + 1}/{MaxReconnects})");
                    WaitToReconnect(ti, prefix);
                    ti--;
                    continue;
                }
                catch (TargetUnavailableException ex)
                {
                    RecordFailure(target, targetStarted, "Cíl nedostupný – " + ex.Message);
                    lock (_gate) { ts.LastResult = RunResult.Failed; ts.LastMessage = "Nedostupný: " + ex.Message; _targetsOnline[target.Id] = false; }
                    perTarget.Add((target.Name, RunResult.Failed, "cíl nedostupný – " + ex.Message));
                    _log($"  {prefix}cíl nedostupný – {ex.Message}");
                    continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lock (_gate) { ts.LastResult = RunResult.Failed; ts.LastMessage = ex.Message; }
                    RecordFailure(target, targetStarted, ex.Message);
                    perTarget.Add((target.Name, RunResult.Failed, ex.Message));
                    _log($"  {prefix}nelze otevřít cíl – {ex.Message}");
                    continue;
                }
                anyReached = true;
                lock (_gate) _targetsOnline[target.Id] = true;

                using (storage)
                {
                    var scoped = storage.Sub(job.EffectiveSubfolder);
                    BackupOutcome? outcome = null;
                    RunResult result; string message;
                    bool reconnect = false;
                    try
                    {
                        var ctx = new BackupContext
                        {
                            Job = job,
                            Storage = scoped,
                            SourceRoot = sourceRoot,
                            FromShadowCopy = shadow != null,
                            RepoPassword = RepoPassword(job),
                            Tag = tag,
                            Cancel = ct,
                            NowUtc = _utcNow(),
                            CacheDir = job.FullCheckEveryDays > 0 ? Path.Combine(_cacheRoot, Ids.SafeName($"{job.Id}-{target.Id}")) : null,
                            Progress = new SyncProgress(p => SetLive((ti + p.Fraction) / targets.Count, prefix + p.CurrentItem, p.BytesPerSecond)),
                        };
                        outcome = BackupEngine.Run(ctx);
                        result = outcome.Result; message = outcome.Message;
                        _log($"  {prefix}obsah cíle: {(outcome.UsedLocalCache ? "z místního záznamu (rychle)" : "zkontrolován na cíli (plná kontrola)")}");
                        foreach (var w in outcome.Warnings.Take(50)) _log($"  ! {prefix}{w}");
                        InvalidateCache(job.Id);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (ex is TargetUnavailableException || ex is StorageLockedException && reconnects[ti] > 0) // our own stale lock after a drop
                    {
                        // connection lost in the middle (VPN dropped, came home, NAS restarted…)
                        result = RunResult.Failed; message = ex.Message;
                        lock (_gate) _targetsOnline[target.Id] = false;
                        reconnect = reconnects[ti] < MaxReconnects;
                        _log($"  {prefix}{ex.Message}" + (reconnect ? $" – zkusím se znovu připojit ({reconnects[ti] + 1}/{MaxReconnects})" : ""));
                    }
                    catch (Exception ex)
                    {
                        result = RunResult.Failed; message = ex.Message;
                        _log($"  {prefix}chyba: {ex}");
                    }

                    if (reconnect)
                    {
                        WaitToReconnect(ti, prefix);
                        ti--; // same target again; already copied data is kept on the target
                        continue;
                    }

                    lock (_gate)
                    {
                        ts.LastResult = result; ts.LastMessage = message;
                        if (outcome != null)
                        {
                            if (result != RunResult.Failed) ts.LastSuccessUtc = _utcNow();
                            ts.SourceBytes = outcome.Stats.TotalBytes; ts.SourceFiles = outcome.Stats.FileCount;
                            if (outcome.StoredBytesTotal > 0) ts.StoredBytes = outcome.StoredBytesTotal;
                            if (job.Mode == BackupMode.Timeline) ts.SnapshotCount = outcome.SnapshotCount;
                            if (outcome.Space != null) { ts.TargetFreeBytes = outcome.Space.FreeBytes; ts.TargetTotalBytes = outcome.Space.TotalBytes; }
                        }
                    }
                    perTarget.Add((target.Name, result, message));
                    _history.Add(new RunRecord
                    {
                        StartedUtc = targetStarted, DurationSeconds = (_utcNow() - targetStarted).TotalSeconds, Kind = RunKind.Backup,
                        JobId = job.Id, JobName = job.Name, TargetId = target.Id, Result = result, Message = message,
                        Added = outcome?.Stats.Added ?? 0, Modified = outcome?.Stats.Modified ?? 0, Deleted = outcome?.Stats.Deleted ?? 0,
                        SourceBytes = outcome?.Stats.TotalBytes ?? 0, WrittenBytes = outcome?.Stats.StoredBytes ?? 0,
                        StoredBytes = outcome?.StoredBytesTotal ?? 0, SnapshotId = outcome?.SnapshotId,
                        Warnings = outcome?.Warnings.Count > 0 ? outcome.Warnings.Take(50).ToList() : null,
                    });

                    // ---- periodic verification
                    if (result != RunResult.Failed && job.Mode == BackupMode.Timeline && job.VerifyEveryDays > 0
                        && (ts.LastVerifyUtc == null || _utcNow() - ts.LastVerifyUtc > TimeSpan.FromDays(job.VerifyEveryDays)))
                    {
                        RunVerify(job, target, scoped, ts, p => SetLive((ti + p.Fraction) / targets.Count, prefix + "Kontrola: " + p.CurrentItem), ct);
                    }
                }
            }
        }
        catch (OperationCanceledException) { perTarget.Add(("", RunResult.Cancelled, "Záloha byla zrušena.")); }
        catch (Exception ex) { perTarget.Add(("", RunResult.Failed, ex.Message)); _log($"Chyba zálohy '{job.Name}': {ex}"); }
        finally
        {
            if (shadow != null) { try { shadow.Dispose(); } catch (Exception ex) { _log("Nelze smazat stínovou kopii: " + ex.Message); } }
        }

        foreach (var p in perTarget.Where(p => p.TargetName == "")) // cancelled, or failed before reaching a target
            _history.Add(new RunRecord
            {
                StartedUtc = started, DurationSeconds = (_utcNow() - started).TotalSeconds, Kind = RunKind.Backup,
                JobId = job.Id, JobName = job.Name, Result = p.Result, Message = p.Message,
            });

        var overall = Worst(perTarget.Select(p => p.Result));
        // Partial success with several targets → warning, not failure
        if (overall == RunResult.Failed && perTarget.Any(p => p.Result is RunResult.Success or RunResult.NoChanges or RunResult.Warning))
            overall = RunResult.Warning;
        string summary = perTarget.Count == 1 || perTarget.All(p => p.TargetName == "")
            ? perTarget.LastOrDefault().Message ?? ""
            : string.Join(" · ", perTarget.Select(p => p.TargetName == "" ? p.Message : $"{p.TargetName}: {p.Message}"));

        // ---- post command
        if (!string.IsNullOrWhiteSpace(job.PostCommand))
        {
            try
            {
                var (code, output) = _commands.Run(job.PostCommand!, Env(job, overall), TimeSpan.FromMinutes(30), CancellationToken.None);
                _log($"  Příkaz po záloze skončil s kódem {code}: {Trim(output)}");
            }
            catch (Exception ex) { _log("  Příkaz po záloze selhal: " + ex.Message); }
        }

        lock (_gate)
        {
            var now = _utcNow();
            st.Running = false; st.Progress = 0; st.CurrentItem = null; st.CurrentTargetId = null; st.BytesPerSecond = null;
            st.LastAttemptUtc = now;
            st.LastResult = overall;
            if (overall == RunResult.Cancelled && _userCancelled) st.LastCancelUtc = now;
            st.LastMessage = summary;
            if (overall is RunResult.Success or RunResult.NoChanges or RunResult.Warning) st.LastSuccessUtc = now;
            if (!anyReached && overall == RunResult.Failed) st.WaitingReason = "Cíl nedostupný – zkusím to znovu";
            _currentCts = null; _currentJobId = null;
            var title = overall switch
            {
                RunResult.Success => $"Záloha „{job.Name}“ hotová",
                RunResult.NoChanges => $"Záloha „{job.Name}“ – beze změn",
                RunResult.Warning => $"Záloha „{job.Name}“ s upozorněním",
                RunResult.Cancelled => $"Záloha „{job.Name}“ zrušena",
                _ => $"Záloha „{job.Name}“ selhala",
            };
            AddEvent(job.Id, title, summary, overall);
            SaveStateLocked();
        }
        _log($"Konec zálohy '{job.Name}': {overall} – {summary} ({Format.Duration(_utcNow() - started)})");
    }

    private static Dictionary<string, string> Env(BackupJob job, RunResult? result)
    {
        var d = new Dictionary<string, string> { ["TIMEVAULT_JOB"] = job.Name, ["TIMEVAULT_SOURCE"] = job.SourcePath };
        if (result != null) d["TIMEVAULT_RESULT"] = result.ToString()!;
        return d;
    }

    private static string Trim(string s) { s = s.Trim().Replace("\r", "").Replace('\n', ' '); return s.Length > 300 ? s[..300] + "…" : s; }

    private void RunVerify(BackupJob job, BackupTarget target, IBackupStorage scoped, TargetRunState ts, Action<BackupProgress> progress, CancellationToken ct)
    {
        var started = _utcNow();
        RunResult result; string message;
        try
        {
            var repo = SnapshotRepository.Open(scoped, RepoPassword(job));
            var v = repo.Verify(job.VerifyReadPercent, new SyncProgress(progress), ct, quarantine: true);
            result = v.Ok ? RunResult.Success : RunResult.Failed;
            message = v.Message;
            foreach (var p in v.Missing.Concat(v.Corrupt).Concat(v.Problems).Take(30)) _log("  ! kontrola: " + p);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { result = RunResult.Failed; message = "Kontrola selhala: " + ex.Message; }
        if (result == RunResult.Failed) // don't trust the local record of this target any more
            try { Directory.Delete(Path.Combine(_cacheRoot, Ids.SafeName($"{job.Id}-{target.Id}")), true); } catch { }
        lock (_gate)
        {
            ts.LastVerifyUtc = _utcNow(); ts.LastVerifyResult = result; ts.LastVerifyMessage = message;
            if (result == RunResult.Failed) AddEvent(job.Id, $"Kontrola zálohy „{job.Name}“ našla problém", message, RunResult.Failed);
        }
        _log($"  Kontrola '{job.Name}' → {target.Name}: {message}");
        _history.Add(new RunRecord
        {
            StartedUtc = started, DurationSeconds = (_utcNow() - started).TotalSeconds, Kind = RunKind.Verify,
            JobId = job.Id, JobName = job.Name, TargetId = target.Id, Result = result, Message = message,
        });
    }

    /// <summary>Starts an on-demand verification of all targets of a timeline job.</summary>
    public void StartVerify(string jobId)
    {
        var cfg = _config.Snapshot();
        var job = cfg.FindJob(jobId) ?? throw new InvalidOperationException("Úloha neexistuje.");
        if (job.Mode != BackupMode.Timeline) throw new InvalidOperationException("Kontrolu lze spustit jen pro časovou linku.");
        var forced = Json.Clone(job);
        forced.VerifyReadPercent = Math.Max(job.VerifyReadPercent, 10);
        StartOperation(job, $"Kontrola „{job.Name}“", (progress, ct) =>
        {
            var results = new List<RunResult>();
            foreach (var target in job.TargetIds.Select(cfg.FindTarget).Where(t => t != null).Cast<BackupTarget>())
            {
                using var storage = OpenTargetStorage(target, job);
                TargetRunState ts;
                lock (_gate) ts = _state.For(job.Id).ForTarget(target.Id);
                RunVerify(forced, target, storage.Sub(job.EffectiveSubfolder), ts, progress, ct);
                results.Add(ts.LastVerifyResult);
            }
            var r = Worst(results);
            return (r, r == RunResult.Success ? "Kontrola dokončena – data jsou v pořádku." : "Kontrola našla problémy, podrobnosti v logu.");
        });
    }

    private sealed class SyncProgress(Action<BackupProgress> a) : IProgress<BackupProgress> { public void Report(BackupProgress v) => a(v); }

    // =================================================================== events / state

    private void AddEvent(string jobId, string title, string message, RunResult result)
    {
        _events.AddLast(new ServiceEvent { Seq = ++_seq, TimeUtc = _utcNow(), JobId = jobId, Title = title, Message = message, Result = result });
        while (_events.Count > 100) _events.RemoveFirst();
    }

    private void SaveStateLocked()
    {
        try { JsonFile.Save(_statePath, _state); }
        catch (Exception ex) { _log("Nelze uložit stav: " + ex.Message); }
    }

    public StatusInfo GetStatus()
    {
        lock (_gate)
        {
            var cfg = _config.Snapshot();
            return new StatusInfo
            {
                Version = Version,
                ServiceStartedUtc = _started,
                Jobs = cfg.Jobs.Select(j => Json.Clone(_state.For(j.Id))).ToList(),
                Events = _events.ToList(),
                Operation = _operation,
                OperationProgress = _operationProgress,
                PausedUntilUtc = _state.PausedUntilUtc,
                TargetsOnline = new Dictionary<string, bool>(_targetsOnline),
            };
        }
    }

    public List<RunRecord> GetRunHistory(string? jobId, int limit) => _history.Read(jobId, Math.Clamp(limit, 1, 5000));

    // =================================================================== config

    /// <summary>Config for the UI – secrets are never sent back.</summary>
    public AppConfig GetConfigForClient()
    {
        var cfg = _config.Snapshot();
        foreach (var t in cfg.Targets)
        {
            t.ProtectedPassword = t.HasPassword ? "***" : null;
            t.ProtectedPrivateKey = t.HasPrivateKey ? "***" : null;
        }
        foreach (var j in cfg.Jobs) j.Encryption.ProtectedPassword = j.Encryption.HasPassword ? "***" : null;
        return cfg;
    }

    public void SaveConfigFromClient(AppConfig incoming)
    {
        var current = _config.Snapshot();
        foreach (var t in incoming.Targets) ApplySecrets(t, current.FindTarget(t.Id));
        foreach (var j in incoming.Jobs)
        {
            var old = current.FindJob(j.Id);
            j.Encryption ??= new();
            if (!string.IsNullOrEmpty(j.Encryption.NewPassword)) j.Encryption.ProtectedPassword = _secrets.Protect(j.Encryption.NewPassword);
            else j.Encryption.ProtectedPassword = old?.Encryption.ProtectedPassword;
            j.Encryption.NewPassword = null;
            if (j.Encryption.Enabled && string.IsNullOrEmpty(j.Encryption.ProtectedPassword))
                throw new InvalidOperationException($"Úloha „{j.Name}“: šifrování je zapnuté, ale chybí heslo.");

            // The folder on the target is derived from the name → keep the old one after a rename, or the history would be lost.
            bool hasData; lock (_gate) hasData = _state.Jobs.TryGetValue(j.Id, out var js) && js.LastSuccessUtc != null;
            if (old != null && hasData && string.IsNullOrWhiteSpace(old.TargetSubfolder) && string.IsNullOrWhiteSpace(j.TargetSubfolder)
                && old.EffectiveSubfolder != j.EffectiveSubfolder)
                j.TargetSubfolder = old.EffectiveSubfolder;
        }
        foreach (var j in incoming.Jobs) ValidateLocation(j, current.FindJob(j.Id), incoming);
        _config.Save(incoming);
        lock (_gate) _lastOnlineCheck = DateTime.MinValue;
        // forget local records of deleted jobs / targets
        try
        {
            if (Directory.Exists(_cacheRoot))
            {
                var keep = incoming.Jobs.SelectMany(j => j.TargetIds.Select(t => Ids.SafeName($"{j.Id}-{t}"))).ToHashSet();
                foreach (var d in Directory.GetDirectories(_cacheRoot))
                    if (!keep.Contains(Path.GetFileName(d))) Directory.Delete(d, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        Tick();
    }

    /// <summary>New or moved jobs only, so an old configuration never blocks saving something unrelated.</summary>
    private static void ValidateLocation(BackupJob j, BackupJob? old, AppConfig cfg)
    {
        if (old != null && old.EffectiveSubfolder == j.EffectiveSubfolder && old.SourcePath == j.SourcePath && old.TargetIds.SequenceEqual(j.TargetIds)) return;
        static bool Inside(string a, string b) => (a + "/").StartsWith(b.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);
        var mine = j.EffectiveSubfolder;
        var clash = cfg.Jobs.FirstOrDefault(o => o.Id != j.Id && o.TargetIds.Intersect(j.TargetIds).Any()
                                                 && (Inside(mine, o.EffectiveSubfolder) || Inside(o.EffectiveSubfolder, mine)));
        if (clash != null)
            throw new InvalidOperationException($"Zálohy „{j.Name}“ a „{clash.Name}“ by na cíli používaly stejnou složku ({mine}) a mazaly by si data. Zvol jinou podsložku na cíli.");
        var src = j.SourcePath.Replace('\\', '/').TrimEnd('/');
        foreach (var t in j.TargetIds.Select(cfg.FindTarget))
            if (src.Length > 0 && t is { Kind: TargetKind.Folder } && Inside(t.Path.Replace('\\', '/').TrimEnd('/') + "/" + mine, src))
                throw new InvalidOperationException($"Cíl „{t.Name}“ leží uvnitř zálohované složky – záloha by zálohovala sama sebe.");
    }

    private void ApplySecrets(BackupTarget t, BackupTarget? existing)
    {
        if (t.NewPassword != null) t.ProtectedPassword = t.NewPassword.Length == 0 ? null : _secrets.Protect(t.NewPassword);
        else t.ProtectedPassword = existing?.ProtectedPassword;
        if (t.NewPrivateKey != null) t.ProtectedPrivateKey = t.NewPrivateKey.Length == 0 ? null : _secrets.Protect(t.NewPrivateKey);
        else t.ProtectedPrivateKey = existing?.ProtectedPrivateKey;
        // host key pinning survives edits unless the host changed
        if (existing != null && (existing.Host != t.Host || existing.Port != t.Port)) t.HostKeyFingerprint = null;
        else t.HostKeyFingerprint ??= existing?.HostKeyFingerprint;
        t.NewPassword = null; t.NewPrivateKey = null;
    }

    public string TestTarget(BackupTarget t)
    {
        var existing = _config.Snapshot().FindTarget(t.Id);
        var copy = Json.Clone(t);
        copy.NewPassword = t.NewPassword; copy.NewPrivateKey = t.NewPrivateKey;
        ApplySecrets(copy, existing);
        if (copy.SupportsAlternates && copy.AlternateAddresses.Count > 0)
        {
            var addresses = copy.AllAddresses().ToList();
            var lines = new List<string>();
            int ok = 0;
            for (int i = 0; i < addresses.Count; i++)
            {
                var label = i == 0 ? "Hlavní adresa" : $"Záložní adresa {i}";
                try { lines.Add($"✔ {label} ({addresses[i]}): {TestOne(copy.WithAddress(i), existing, t.Id)}"); ok++; }
                catch (Exception ex) { lines.Add($"✘ {label} ({addresses[i]}): {ex.Message}"); }
            }
            if (ok == 0) throw new TargetUnavailableException(string.Join("\n", lines));
            return string.Join("\n", lines);
        }
        return TestOne(copy, existing, t.Id);
    }

    private string TestOne(BackupTarget copy, BackupTarget? existing, string targetId)
    {
        using var storage = _connector.Open(copy);
        var probe = $".timevault-test-{Guid.NewGuid():N}"[..24];
        storage.WriteAllBytes(probe, "ok"u8.ToArray());
        var back = storage.ReadAllBytes(probe);
        storage.Delete(probe);
        if (back.Length != 2) throw new IOException("Zapsaná data nejdou přečíst zpět.");
        var space = storage.GetSpace();
        // persist a host key learned during the test (SFTP trust on first use)
        if (existing != null && copy.HostKeyFingerprint != null && existing.HostKeyFingerprint == null)
        {
            var cfg = _config.Snapshot();
            var target = cfg.FindTarget(targetId);
            if (target != null) { target.HostKeyFingerprint = copy.HostKeyFingerprint; _config.Save(cfg); }
        }
        return $"Připojení funguje – zápis i čtení na {storage.Location} je OK."
               + (space != null ? $"\nVolné místo: {Format.Bytes(space.FreeBytes)} z {Format.Bytes(space.TotalBytes)}." : "");
    }

    // =================================================================== timeline queries

    private (IBackupStorage Root, IBackupStorage Scoped, BackupJob Job) OpenJobStorage(string jobId, string? targetId)
    {
        var cfg = _config.Snapshot();
        var job = cfg.FindJob(jobId) ?? throw new InvalidOperationException("Úloha neexistuje.");
        var tid = targetId ?? job.TargetIds.FirstOrDefault() ?? throw new InvalidOperationException("Úloha nemá cíl.");
        var target = cfg.FindTarget(tid) ?? throw new InvalidOperationException("Cíl neexistuje.");
        var root = OpenTargetStorage(target, job);
        return (root, root.Sub(job.EffectiveSubfolder), job);
    }

    private SnapshotManifest LoadCached(string key, SnapshotRepository repo, string snapshotId)
    {
        key = key + "|" + snapshotId;
        lock (_manifestCache)
        {
            if (_manifestCache.TryGetValue(key, out var hit)) return hit.M;
        }
        var m = repo.LoadSnapshot(snapshotId);
        lock (_manifestCache)
        {
            _manifestCache[key] = (DateTime.UtcNow, m);
            foreach (var old in _manifestCache.OrderBy(kv => kv.Value.Loaded).Take(Math.Max(0, _manifestCache.Count - 8)).ToList())
                _manifestCache.Remove(old.Key);
        }
        return m;
    }

    private void InvalidateCache(string jobId)
    {
        lock (_manifestCache)
            foreach (var k in _manifestCache.Keys.Where(k => k.StartsWith(jobId + "|")).ToList()) _manifestCache.Remove(k);
    }

    private T WithRepo<T>(SnapshotRef r, Func<SnapshotRepository, BackupJob, string, T> f)
    {
        var (root, scoped, job) = OpenJobStorage(r.JobId, r.TargetId);
        using (root)
        {
            var repo = SnapshotRepository.Open(scoped, RepoPassword(job));
            var tid = r.TargetId ?? job.TargetIds.FirstOrDefault();
            // snapshot records never change → read them from the local copy when there is one
            if (job.FullCheckEveryDays > 0)
                repo.ManifestCacheDir = new LocalCache(Path.Combine(_cacheRoot, Ids.SafeName($"{job.Id}-{tid}"))).ManifestDir;
            return f(repo, job, $"{job.Id}|{tid}");
        }
    }

    public List<SnapshotSummary> ListSnapshots(SnapshotRef r)
    {
        var (root, scoped, job) = OpenJobStorage(r.JobId, r.TargetId);
        using (root)
        {
            if (job.Mode == BackupMode.Mirror)
            {
                JobState st; lock (_gate) st = Json.Clone(_state.For(job.Id));
                var ts = st.Targets.FirstOrDefault(t => t.TargetId == (r.TargetId ?? job.TargetIds.FirstOrDefault()));
                return new()
                {
                    new SnapshotSummary
                    {
                        Id = Timeline.MirrorSnapshotId,
                        CreatedUtc = ts?.LastSuccessUtc ?? st.LastSuccessUtc ?? DateTime.UtcNow,
                        Stats = new SnapshotStats { FileCount = ts?.SourceFiles ?? 0, TotalBytes = ts?.SourceBytes ?? 0 },
                        Tag = "Aktuální stav zrcadla",
                    },
                };
            }
            if (!SnapshotRepository.Exists(scoped)) return new();
            var list = SnapshotRepository.Open(scoped, RepoPassword(job)).ListSnapshots();
            list.Reverse(); // newest first
            return list;
        }
    }

    /// <summary>Local record when valid – listing a big mirror over the network for every opened folder takes minutes.</summary>
    private IEnumerable<StorageItem> MirrorItems(IBackupStorage scoped, SnapshotRef r, string? folder)
    {
        var tid = r.TargetId ?? _config.Snapshot().FindJob(r.JobId)?.TargetIds.FirstOrDefault();
        return BackupEngine.CachedMirrorItems(scoped, Path.Combine(_cacheRoot, Ids.SafeName($"{r.JobId}-{tid}")))
               ?? scoped.List(StorageExtensions.Norm(folder), recursive: true);
    }

    public List<BrowseItem> Browse(SnapshotRef r)
    {
        if (r.SnapshotId == Timeline.MirrorSnapshotId)
        {
            var (root, scoped, _) = OpenJobStorage(r.JobId, r.TargetId);
            using (root) return BackupEngine.BrowseMirror(MirrorItems(scoped, r, r.Path), r.Path);
        }
        return WithRepo(r, (repo, _, key) => Timeline.Browse(LoadCached(key, repo, r.SnapshotId), r.Path));
    }

    public List<BrowseItem> Search(SnapshotRef r)
    {
        if (r.SnapshotId == Timeline.MirrorSnapshotId)
        {
            var (root, scoped, _) = OpenJobStorage(r.JobId, r.TargetId);
            using (root)
            {
                var q = r.Query ?? "";
                return MirrorItems(scoped, r, "").Where(i => !i.Path.StartsWith(BackupEngine.MirrorMetaDir + "/") && i.Path.Contains(q, StringComparison.OrdinalIgnoreCase))
                    .Take(500).Select(i => new BrowseItem { Name = i.Path[(i.Path.LastIndexOf('/') + 1)..], Path = i.Path, Size = i.Size, ModifiedUtc = i.ModifiedUtc }).ToList();
            }
        }
        return WithRepo(r, (repo, _, key) => Timeline.Search(LoadCached(key, repo, r.SnapshotId), r.Query ?? ""));
    }

    public List<FileChange> Changes(SnapshotRef r)
    {
        if (r.SnapshotId == Timeline.MirrorSnapshotId) return new();
        return WithRepo(r, (repo, _, key) =>
        {
            var ids = repo.ListSnapshotIds();
            var idx = ids.IndexOf(r.SnapshotId);
            if (idx < 0) throw new InvalidOperationException("Záloha neexistuje.");
            var newer = LoadCached(key, repo, r.SnapshotId);
            var older = idx > 0 ? LoadCached(key, repo, ids[idx - 1]) : null;
            return Timeline.Diff(older, newer);
        });
    }

    public List<FileVersion> History(SnapshotRef r)
    {
        if (r.SnapshotId == Timeline.MirrorSnapshotId) return new();
        return WithRepo(r, (repo, _, key) => Timeline.History(repo, r.Path ?? "", id => LoadCached(key, repo, id)));
    }

    /// <summary>Find files / folders by name in all versions, including ones that were deleted.</summary>
    public List<HistoryHit> SearchHistory(SnapshotRef r)
    {
        var cfg = _config.Snapshot();
        if (cfg.FindJob(r.JobId)?.Mode == BackupMode.Mirror) return new();
        return WithRepo(r, (repo, _, _) => Timeline.SearchHistory(repo, r.Query ?? ""));
    }

    public void ChangeRepoPassword(RepoPasswordChange req)
    {
        var cfg = _config.Snapshot();
        var job = cfg.FindJob(req.JobId) ?? throw new InvalidOperationException("Úloha neexistuje.");
        var old = RepoPassword(job) ?? throw new InvalidOperationException("Úloha není šifrovaná.");
        if (IsBusy) throw new InvalidOperationException("Právě běží záloha, zkus to za chvíli.");
        // Every target must be reachable first; when a write fails, all of them go back to the old password.
        var open = new List<IBackupStorage>();
        var repos = new List<(SnapshotRepository Repo, TimeVault.Core.Security.EncryptionHeader Old)>();
        try
        {
            foreach (var target in job.TargetIds.Select(cfg.FindTarget).Where(t => t != null).Cast<BackupTarget>())
            {
                IBackupStorage storage;
                try { storage = OpenTargetStorage(target, job); }
                catch (TargetUnavailableException ex) { throw new InvalidOperationException($"Heslo zůstalo beze změny – cíl „{target.Name}“ není dostupný ({ex.Message}). Připoj všechny cíle a zkus to znovu."); }
                open.Add(storage);
                var scoped = storage.Sub(job.EffectiveSubfolder);
                if (!SnapshotRepository.Exists(scoped)) continue;
                var repo = SnapshotRepository.Open(scoped, old);
                if (repo.Marker.Encryption != null) repos.Add((repo, repo.Marker.Encryption));
            }
            int touched = 0;
            try { foreach (var (repo, _) in repos) { touched++; repo.ChangePassword(old, req.NewPassword); } }
            catch
            {
                foreach (var (repo, header) in repos.Take(touched))
                    try { repo.RestoreHeader(header); } catch (Exception ex) { _log($"  Nelze vrátit původní heslo na {repo.Storage.Location}: {ex.Message}"); }
                throw;
            }
        }
        finally { foreach (var o in open) try { o.Dispose(); } catch { } }
        job.Encryption.ProtectedPassword = _secrets.Protect(req.NewPassword);
        _config.Save(cfg);
        _log($"Heslo šifrované zálohy '{job.Name}' bylo změněno.");
    }

    /// <summary>Runs a background operation in the single worker slot.</summary>
    private void StartOperation(BackupJob job, string title, Func<Action<BackupProgress>, CancellationToken, (RunResult, string)> work)
    {
        lock (_gate)
        {
            if (_current is { IsCompleted: false }) throw new InvalidOperationException("Právě probíhá jiná záloha nebo obnova, zkus to za chvíli.");
            var cts = new CancellationTokenSource();
            _currentCts = cts; _currentJobId = job.Id;
            _operation = title;
            _operationProgress = 0;
            _current = Task.Run(() =>
            {
                RunResult result; string msg;
                try { (result, msg) = work(p => { lock (_gate) _operationProgress = p.Fraction; }, cts.Token); }
                catch (OperationCanceledException) { result = RunResult.Cancelled; msg = "Zrušeno."; }
                catch (Exception ex) { result = RunResult.Failed; msg = ex.Message; _log($"Chyba ({title}): {ex}"); }
                _log($"{title}: {result} – {msg}");
                lock (_gate)
                {
                    _operation = null; _operationProgress = 0; _currentCts = null; _currentJobId = null;
                    AddEvent(job.Id, title + (result is RunResult.Success ? " – hotovo" : " – problém"), msg, result);
                    SaveStateLocked();
                }
            });
        }
    }

    /// <summary>Starts a restore in the background (shares the single worker slot with backups).</summary>
    public void StartRestore(RestoreRequest req)
    {
        var cfg = _config.Snapshot();
        var job = cfg.FindJob(req.JobId) ?? throw new InvalidOperationException("Úloha neexistuje.");
        var dest = string.IsNullOrWhiteSpace(req.Destination) ? job.SourcePath : req.Destination!;
        var started = _utcNow();
        StartOperation(job, $"Obnova „{job.Name}“", (progress, ct) =>
        {
            var (root, scoped, _) = OpenJobStorage(req.JobId, req.TargetId);
            using (root)
            {
                RestoreOutcome o;
                if (req.SnapshotId == Timeline.MirrorSnapshotId)
                    o = Timeline.RestoreMirror(scoped, req, dest, new SyncProgress(progress), ct);
                else
                {
                    var repo = SnapshotRepository.Open(scoped, RepoPassword(job));
                    o = Timeline.Restore(repo, repo.LoadSnapshot(req.SnapshotId), req, dest, new SyncProgress(progress), ct);
                }
                foreach (var e in o.Errors.Take(50)) _log("  ! " + e);
                var result = o.Errors.Count > 0 ? RunResult.Warning : RunResult.Success;
                _history.Add(new RunRecord
                {
                    StartedUtc = started, DurationSeconds = (_utcNow() - started).TotalSeconds, Kind = RunKind.Restore,
                    JobId = job.Id, JobName = job.Name, TargetId = req.TargetId, Result = result, Message = o.Message, WrittenBytes = o.Bytes,
                    SnapshotId = req.SnapshotId,
                });
                return (result, o.Message + $" → {dest}");
            }
        });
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
            case Commands.RunNow: { var r = req.Get<JobRef>(); RunNow(r.JobId, r.Tag); return IpcResponse.Success(); }
            case Commands.RunAll: RunAll(); return IpcResponse.Success();
            case Commands.Cancel: Cancel(req.Payload is null ? null : req.Get<JobRef>().JobId); return IpcResponse.Success();
            case Commands.Verify: StartVerify(req.Get<JobRef>().JobId); return IpcResponse.Success();
            case Commands.SetPause: SetPause(req.Payload is null ? null : req.Get<PauseRequest>().UntilUtc); return IpcResponse.Success();
            case Commands.TestTarget: return IpcResponse.Success(TestTarget(req.Get<TargetTestRequest>().Target));
            case Commands.ListSnapshots: return IpcResponse.Success(ListSnapshots(req.Get<SnapshotRef>()));
            case Commands.Browse: return IpcResponse.Success(Browse(req.Get<SnapshotRef>()));
            case Commands.Search: return IpcResponse.Success(Search(req.Get<SnapshotRef>()));
            case Commands.Changes: return IpcResponse.Success(Changes(req.Get<SnapshotRef>()));
            case Commands.History: return IpcResponse.Success(History(req.Get<SnapshotRef>()));
            case Commands.SearchHistory: return IpcResponse.Success(SearchHistory(req.Get<SnapshotRef>()));
            case Commands.Restore: StartRestore(req.Get<RestoreRequest>()); return IpcResponse.Success();
            case Commands.ChangeRepoPassword: ChangeRepoPassword(req.Get<RepoPasswordChange>()); return IpcResponse.Success();
            case Commands.GetRunHistory: { var q = req.Payload is null ? new HistoryQuery() : req.Get<HistoryQuery>(); return IpcResponse.Success(GetRunHistory(q.JobId, q.Limit)); }
            case Commands.ReportIdle: IdleReported?.Invoke(TimeSpan.FromSeconds(req.Get<IdleReport>().IdleSeconds)); return IpcResponse.Success();
            case Commands.GetLog: return IpcResponse.Success(LogProvider?.Invoke() ?? "");
        }
        if (ExtraHandler != null && await ExtraHandler(req, ct) is { } extra) return extra;
        return IpcResponse.Fail("Neznámý příkaz: " + req.Command);
    }

    public void Dispose()
    {
        lock (_gate) { _forced.Clear(); _currentCts?.Cancel(); } // not a user cancel: the job runs again after restart
        try { _current?.Wait(TimeSpan.FromSeconds(15)); } catch { }
        lock (_gate) SaveStateLocked();
    }

    public void WaitForIdle(TimeSpan timeout)
    {
        Task? t; lock (_gate) t = _current;
        t?.Wait(timeout);
    }
}

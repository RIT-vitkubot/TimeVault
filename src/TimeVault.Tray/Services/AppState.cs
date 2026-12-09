using System.Windows.Threading;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Ipc;

namespace TimeVault.Tray.Services;

public enum Health { Offline, Ok, Running, Paused, Warning, Error }

public sealed record Overall(Health Health, string Headline, string Detail);

/// <summary>Stale / failed job reported on the dashboard and in the flyout.</summary>
public sealed record JobProblem(string JobId, string JobName, bool IsError, string Text);

/// <summary>
/// Shared client-side state: latest status + configuration from the service, polling, idle reporting.
/// All members are used from the UI thread only.
/// </summary>
public sealed class AppState
{
    public static AppState Current { get; private set; } = null!;

    public IServiceApi Api { get; }
    public StatusInfo? Status { get; private set; }
    public AppConfig? Config { get; private set; }
    public bool Online { get; private set; }
    public string? OfflineReason { get; private set; }
    public UpdateInfo? Update { get; private set; }

    /// <summary>Raised after each status poll (also when the service went away).</summary>
    public event Action? Changed;
    /// <summary>Raised after the configuration was (re)loaded.</summary>
    public event Action? ConfigChanged;
    public event Action? UpdateChanged;

    /// <summary>Returns true while a window is visible – then the status is refreshed every 2 s instead of 5 s.</summary>
    public Func<bool> UiVisible { get; set; } = () => false;

    private readonly DispatcherTimer _timer;
    private DateTime _lastPoll = DateTime.MinValue, _lastIdle = DateTime.MinValue;
    private bool _polling;

    public AppState(IServiceApi api)
    {
        Api = api;
        Current = this;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += async (_, _) =>
        {
            var every = UiVisible() ? 2 : 5;
            if ((DateTime.UtcNow - _lastPoll).TotalSeconds >= every) await RefreshAsync();
        };
    }

    public void Start() { _timer.Start(); _ = RefreshAsync(); }
    public void Stop() => _timer.Stop();

    public void SetUpdate(UpdateInfo? u) { Update = u; UpdateChanged?.Invoke(); }

    public async Task RefreshAsync()
    {
        if (_polling) return;
        _polling = true;
        _lastPoll = DateTime.UtcNow;
        try
        {
            Status = await Api.GetStatusAsync();
            var wasOnline = Online;
            Online = true; OfflineReason = null;
            if (!wasOnline || Config == null) await ReloadConfigAsync();

            if ((DateTime.UtcNow - _lastIdle).TotalSeconds >= 10)
            {
                _lastIdle = DateTime.UtcNow;
                try { await Api.ReportIdleAsync(IdleTime.Get().TotalSeconds); } catch { /* not important */ }
            }
        }
        catch (Exception ex)
        {
            Online = false;
            OfflineReason = ex.Message;
            Status = null;
        }
        finally { _polling = false; }
        Changed?.Invoke();
    }

    public async Task ReloadConfigAsync()
    {
        try
        {
            Config = await Api.GetConfigAsync();
            ConfigChanged?.Invoke();
        }
        catch { /* RefreshAsync reports the outage */ }
    }

    /// <summary>Saves a full configuration and reloads it. Throws on error (shown inline by the caller).</summary>
    public async Task SaveConfigAsync(AppConfig cfg)
    {
        await Api.SaveConfigAsync(cfg);
        await ReloadConfigAsync();
        await RefreshAsync();
    }

    /// <summary>Copy of the current configuration for editing (secrets are "***" placeholders, New* fields null).</summary>
    public AppConfig EditableConfig() => Json.Clone(Config ?? new AppConfig());

    // ------------------------------------------------------------------ lookups

    public JobState? StateOf(string jobId) => Status?.Jobs.FirstOrDefault(j => j.JobId == jobId);
    public BackupJob? Job(string? id) => Config?.FindJob(id);
    public BackupTarget? Target(string? id) => Config?.FindTarget(id);
    public string JobName(string? id) => Job(id)?.Name ?? "Záloha";
    public string TargetName(string? id) => Target(id)?.Name ?? "Neznámý cíl";
    public bool? TargetOnline(string id) => Status != null && Status.TargetsOnline.TryGetValue(id, out var on) ? on : null;

    public bool IsPaused => Status?.PausedUntilUtc is { } p && p > DateTime.UtcNow;

    /// <summary>Free/total bytes of a target as last seen by any job.</summary>
    public (long? free, long? total) TargetSpace(string targetId)
    {
        var st = Status?.Jobs.SelectMany(j => j.Targets).Where(t => t.TargetId == targetId && t.TargetTotalBytes > 0)
            .OrderByDescending(t => t.LastSuccessUtc ?? DateTime.MinValue).FirstOrDefault();
        return (st?.TargetFreeBytes, st?.TargetTotalBytes);
    }

    /// <summary>Space used by all TimeVault jobs on a target.</summary>
    public long TargetUsed(string targetId) =>
        Status?.Jobs.SelectMany(j => j.Targets).Where(t => t.TargetId == targetId).Sum(t => t.StoredBytes) ?? 0;

    public List<JobProblem> Problems()
    {
        var res = new List<JobProblem>();
        if (Config == null || Status == null) return res;
        var staleDays = Config.General.StaleWarningDays;
        foreach (var job in Config.Jobs.Where(j => j.Enabled))
        {
            var st = StateOf(job.Id);
            if (st == null || st.Running) continue;
            int staleFor = st.LastSuccessUtc is { } ls ? (int)(DateTime.UtcNow - ls).TotalDays : -1;
            bool stale = staleDays > 0 && staleFor >= staleDays;
            string staleNote = stale ? $" Poslední úspěšná záloha je {staleFor} {Fmt.Plural(staleFor, "den", "dny", "dní")} stará." : "";
            if (st.LastResult == RunResult.Failed)
                res.Add(new JobProblem(job.Id, job.Name, true, $"Poslední záloha „{job.Name}“ selhala: {st.LastMessage?.TrimEnd('.')}.{staleNote}"));
            else if (st.LastResult == RunResult.Warning)
                res.Add(new JobProblem(job.Id, job.Name, false, $"Záloha „{job.Name}“ skončila s varováním: {st.LastMessage?.TrimEnd('.')}.{staleNote}"));
            else if (stale)
                res.Add(new JobProblem(job.Id, job.Name, false, $"„{job.Name}“ nemá úspěšnou zálohu už {staleFor} {Fmt.Plural(staleFor, "den", "dny", "dní")}."));
            else if (st.LastSuccessUtc == null && st.LastAttemptUtc != null && st.LastResult != RunResult.Cancelled)
                res.Add(new JobProblem(job.Id, job.Name, true, $"Záloha „{job.Name}“ zatím ani jednou neproběhla úspěšně."));
        }
        return res;
    }

    public Overall ComputeOverall()
    {
        if (!Online || Status == null)
            return new Overall(Health.Offline, "Služba TimeVault neběží", "Zálohy se teď neprovádějí. Spusť službu TimeVault (services.msc) nebo TimeVault přeinstaluj.");

        var running = Status.Jobs.FirstOrDefault(j => j.Running);
        if (running != null)
        {
            var target = running.CurrentTargetId != null ? " → " + TargetName(running.CurrentTargetId) : "";
            return new Overall(Health.Running, $"Probíhá záloha {running.Progress:P0}", JobName(running.JobId) + target);
        }
        if (Status.Operation != null)
            return new Overall(Health.Running, $"{Status.Operation} {Status.OperationProgress:P0}", "Probíhá operace služby");

        var problems = Problems();
        var last = Status.Jobs.Where(j => j.LastSuccessUtc != null).Select(j => j.LastSuccessUtc!.Value).DefaultIfEmpty().Max();
        var lastText = last == default ? "Zatím žádná dokončená záloha" : "Poslední záloha " + Fmt.When(last);

        if (problems.Any(p => p.IsError))
            return new Overall(Health.Error, "Některá záloha selhala", problems.First(p => p.IsError).Text);
        if (IsPaused)
            return new Overall(Health.Paused, "Zálohy jsou pozastavené", Fmt.PauseText(Status.PausedUntilUtc));
        if (problems.Count > 0)
            return new Overall(Health.Warning, "Vyžaduje pozornost", problems[0].Text);
        if (Config is { Jobs.Count: 0 })
            return new Overall(Health.Warning, "Zatím nic nezálohuješ", "Otevři TimeVault a přidej první zálohu.");
        return new Overall(Health.Ok, "Vše v pořádku", lastText);
    }
}

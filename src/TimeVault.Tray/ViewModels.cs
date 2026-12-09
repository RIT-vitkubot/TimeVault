using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Tray.Services;
using Wpf.Ui.Controls;

namespace TimeVault.Tray;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class Vis
{
    public static Visibility Of(bool b) => b ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Status kinds used by the TvStatusIcon style: ok, warn, err, run, none, off, paused.</summary>
public static class StatusKind
{
    public static string Of(RunResult r) => r switch
    {
        RunResult.Success or RunResult.NoChanges => "ok",
        RunResult.Warning => "warn",
        RunResult.Failed => "err",
        RunResult.Cancelled => "none",
        _ => "none",
    };

    public static string Of(Health h) => h switch
    {
        Health.Ok => "ok",
        Health.Running => "run",
        Health.Warning => "warn",
        Health.Error => "err",
        Health.Paused => "paused",
        _ => "down",
    };
}

public static class TargetIcons
{
    public static SymbolRegular Of(TargetKind k) => k switch
    {
        TargetKind.Folder => SymbolRegular.Server24,
        TargetKind.ExternalDrive => SymbolRegular.UsbStick24,
        TargetKind.Sftp => SymbolRegular.Code24,
        TargetKind.S3 => SymbolRegular.Database24,
        TargetKind.WebDav => SymbolRegular.Globe24,
        TargetKind.Rclone => SymbolRegular.Cloud24,
        _ => SymbolRegular.Storage24,
    };
}

/// <summary>One target line inside a job card: used space and free space.</summary>
public sealed class TargetLineVM : Observable
{
    private string _name = "", _used = "", _free = "", _freeLong = "", _status = "none", _tip = "";
    private double _fraction;
    private Visibility _meterVis;
    private SymbolRegular _symbol;
    public string TargetId { get; init; } = "";
    public string Name { get => _name; set => Set(ref _name, value); }
    public SymbolRegular Symbol { get => _symbol; set => Set(ref _symbol, value); }
    public string UsedText { get => _used; set { if (Set(ref _used, value)) Raise(nameof(UsedLine)); } }
    public string FreeText { get => _free; set => Set(ref _free, value); }
    public string FreeLongText { get => _freeLong; set { if (Set(ref _freeLong, value)) Raise(nameof(UsedLine)); } }
    /// <summary>"Záloha 31,5 GB · volno 2,8 TB z 3,6 TB" (without a dangling separator when free space is unknown).</summary>
    public string UsedLine => "Záloha " + _used + (string.IsNullOrEmpty(_freeLong) ? "" : "  ·  " + _freeLong);
    public double Fraction { get => _fraction; set => Set(ref _fraction, value); }
    public Visibility MeterVisibility { get => _meterVis; set => Set(ref _meterVis, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    public string Tip { get => _tip; set => Set(ref _tip, value); }

    public void Update(AppState app, JobState? st)
    {
        var t = app.Target(TargetId);
        Name = t?.Name ?? "Neznámý cíl";
        Symbol = TargetIcons.Of(t?.Kind ?? TargetKind.Folder);
        var ts = st?.Targets.FirstOrDefault(x => x.TargetId == TargetId);
        UsedText = ts is { StoredBytes: > 0 } ? Fmt.Bytes(ts.StoredBytes) : "zatím prázdné";
        var free = ts?.TargetFreeBytes; var total = ts?.TargetTotalBytes;
        if (free == null) (free, total) = app.TargetSpace(TargetId);
        if (free is { } f && total is { } tot && tot > 0)
        {
            FreeText = $"volno {Fmt.Bytes(f)}";
            FreeLongText = $"volno {Fmt.Bytes(f)} z {Fmt.Bytes(tot)}";
            Fraction = Math.Clamp((double)(tot - f) / tot, 0, 1);
            MeterVisibility = Visibility.Visible;
        }
        else
        {
            FreeText = FreeLongText = app.TargetOnline(TargetId) == false ? "nedostupný" : "";
            MeterVisibility = Visibility.Collapsed;
        }
        var online = app.TargetOnline(TargetId);
        Status = online == false ? "off" : ts == null ? "none" : StatusKind.Of(ts.LastResult);
        Tip = (ts?.LastSuccessUtc != null ? "Poslední úspěšná záloha na tento cíl " + Fmt.When(ts.LastSuccessUtc) : "Na tento cíl zatím neproběhla záloha")
              + (ts is { StoredBytes: > 0 } ? $"\nZáloha zabírá {Fmt.Bytes(ts.StoredBytes)}" : "")
              + (ts is { SnapshotCount: > 1 } ? $" ({Fmt.Count(ts.SnapshotCount, "verze", "verze", "verzí")})" : "");
    }
}

/// <summary>Job card used by the flyout and the Zálohy page.</summary>
public sealed class JobCardVM : Observable
{
    private string _name = "", _source = "", _mode = "", _schedule = "", _targetsText = "", _status = "none", _statusText = "",
        _last = "", _next = "", _progressText = "", _currentItem = "", _waiting = "";
    private SymbolRegular _modeSymbol;
    private bool _running, _encrypted, _enabled = true;
    private double _progress;

    public string Id { get; init; } = "";
    public string Name { get => _name; set => Set(ref _name, value); }
    public string SourcePath { get => _source; set => Set(ref _source, value); }
    public string ModeText { get => _mode; set => Set(ref _mode, value); }
    public SymbolRegular ModeSymbol { get => _modeSymbol; set => Set(ref _modeSymbol, value); }
    public string ScheduleText { get => _schedule; set => Set(ref _schedule, value); }
    public string TargetsText { get => _targetsText; set => Set(ref _targetsText, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }
    public string LastText { get => _last; set => Set(ref _last, value); }
    public string NextText { get => _next; set => Set(ref _next, value); }
    public string WaitingText { get => _waiting; set { if (Set(ref _waiting, value)) Raise(nameof(WaitingVisibility)); } }
    public Visibility WaitingVisibility => Vis.Of(!string.IsNullOrEmpty(_waiting) && !_running);
    public bool IsRunning
    {
        get => _running;
        set { if (Set(ref _running, value)) { Raise(nameof(RunningVisibility)); Raise(nameof(IdleVisibility)); Raise(nameof(WaitingVisibility)); } }
    }
    public Visibility RunningVisibility => Vis.Of(_running);
    public Visibility IdleVisibility => Vis.Of(!_running);
    public double Progress { get => _progress; set => Set(ref _progress, value); }
    public string ProgressText { get => _progressText; set => Set(ref _progressText, value); }
    public string CurrentItem { get => _currentItem; set => Set(ref _currentItem, value); }
    public bool Encrypted { get => _encrypted; set { if (Set(ref _encrypted, value)) Raise(nameof(EncryptedVisibility)); } }
    public Visibility EncryptedVisibility => Vis.Of(_encrypted);
    public bool Enabled { get => _enabled; set { if (Set(ref _enabled, value)) Raise(nameof(DisabledVisibility)); } }
    public Visibility DisabledVisibility => Vis.Of(!_enabled);
    public bool IsTimeline { get; private set; }
    public ObservableCollection<TargetLineVM> Targets { get; } = new();

    public void Update(AppState app, BackupJob job, JobState? st)
    {
        Name = job.Name;
        SourcePath = job.SourcePath;
        IsTimeline = job.Mode == BackupMode.Timeline;
        ModeText = Fmt.Mode(job);
        ModeSymbol = IsTimeline ? SymbolRegular.History24 : SymbolRegular.Copy24;
        ScheduleText = Fmt.Schedule(job.Schedule);
        Encrypted = job.Encryption.Enabled;
        Enabled = job.Enabled;
        TargetsText = string.Join(", ", job.TargetIds.Select(app.TargetName));

        IsRunning = st?.Running == true;
        if (IsRunning)
        {
            Progress = Math.Clamp(st!.Progress, 0, 1);
            var parts = new List<string> { st.Progress.ToString("P0", Fmt.Cs) };
            var speed = Fmt.Speed(st.BytesPerSecond);
            if (speed.Length > 0) parts.Add(speed);
            if (st.CurrentTargetId != null) parts.Add("→ " + app.TargetName(st.CurrentTargetId));
            ProgressText = string.Join(" · ", parts);
            CurrentItem = st.CurrentItem ?? "Připravuji…";
            Status = "run";
            StatusText = "Probíhá záloha";
        }
        else
        {
            Status = st == null ? "none" : StatusKind.Of(st.LastResult);
            StatusText = st == null || st.LastResult == RunResult.None ? "Zatím neproběhla" :
                st.LastResult is RunResult.Success or RunResult.NoChanges ? "V pořádku" :
                Fmt.Result(st.LastResult) + (string.IsNullOrEmpty(st.LastMessage) ? "" : ": " + st.LastMessage);
        }
        LastText = st?.LastSuccessUtc != null ? "Naposledy " + Fmt.When(st.LastSuccessUtc) : "Ještě nezálohováno";
        NextText = !job.Enabled ? "Vypnuto"
            : app.IsPaused ? "Pozastaveno"
            : job.Schedule.Kind == ScheduleKind.Manual ? "Jen ručně"
            : st?.NextRunUtc != null ? "Další " + Fmt.When(st.NextRunUtc)
            : job.Schedule.Kind == ScheduleKind.OnTargetConnected ? "Po připojení cíle" : "";
        WaitingText = st?.WaitingReason != null ? "Čeká: " + st.WaitingReason : "";

        // targets – update in place to avoid flicker
        for (int i = 0; i < job.TargetIds.Count; i++)
        {
            var id = job.TargetIds[i];
            if (i >= Targets.Count || Targets[i].TargetId != id)
            {
                if (i < Targets.Count) Targets.RemoveAt(i);
                Targets.Insert(i, new TargetLineVM { TargetId = id });
            }
            Targets[i].Update(app, st);
        }
        while (Targets.Count > job.TargetIds.Count) Targets.RemoveAt(Targets.Count - 1);
    }

    /// <summary>Synchronises a card collection with the configured jobs (keeps existing instances).</summary>
    public static void Sync(ObservableCollection<JobCardVM> cards, AppState app)
    {
        var jobs = app.Config?.Jobs ?? new List<BackupJob>();
        for (int i = 0; i < jobs.Count; i++)
        {
            var id = jobs[i].Id;
            var idx = -1;
            for (int k = i; k < cards.Count; k++) if (cards[k].Id == id) { idx = k; break; }
            if (idx < 0) cards.Insert(i, new JobCardVM { Id = id });
            else if (idx != i) cards.Move(idx, i);
            cards[i].Update(app, jobs[i], app.StateOf(id));
        }
        while (cards.Count > jobs.Count) cards.RemoveAt(cards.Count - 1);
    }
}

/// <summary>Activity line (dashboard).</summary>
public sealed class ActivityVM
{
    public string Title { get; init; } = "";
    public string Message { get; init; } = "";
    public string When { get; init; } = "";
    public string Status { get; init; } = "none";
    public DateTime TimeUtc { get; init; }
}

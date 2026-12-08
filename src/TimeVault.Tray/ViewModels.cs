using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;

namespace TimeVault.Tray;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed class JobRow : Observable
{
    public BackupJob Job { get; private set; }
    public JobRow(BackupJob job) { Job = job; }

    private string _icon = "", _name = "", _mode = "", _source = "", _schedule = "", _last = "—", _next = "—", _status = "";
    private double _progress;
    private Visibility _progressVisibility = Visibility.Collapsed;

    public string Icon { get => _icon; set => Set(ref _icon, value); }
    public string Name { get => _name; set => Set(ref _name, value); }
    public string ModeText { get => _mode; set => Set(ref _mode, value); }
    public string Source { get => _source; set => Set(ref _source, value); }
    public string ScheduleText { get => _schedule; set => Set(ref _schedule, value); }
    public string LastText { get => _last; set => Set(ref _last, value); }
    public string NextText { get => _next; set => Set(ref _next, value); }
    public string StatusText { get => _status; set => Set(ref _status, value); }
    public double ProgressPercent { get => _progress; set => Set(ref _progress, value); }
    public Visibility ProgressVisibility { get => _progressVisibility; set => Set(ref _progressVisibility, value); }

    public void Update(BackupJob job, JobState? st)
    {
        Job = job;
        Name = job.Name;
        ModeText = job.Mode == BackupMode.Timeline ? $"Časová linka ({job.KeepSnapshots}×)" : "Zrcadlo";
        Source = job.SourcePath;
        ScheduleText = Text.Schedule(job.Schedule);
        LastText = st?.LastSuccessUtc is DateTime l ? Text.When(l) : "—";
        NextText = !job.Enabled ? "vypnuto" : st?.NextRunUtc is DateTime n ? (n <= DateTime.UtcNow ? "teď" : Text.When(n)) : "ručně";

        bool running = st?.Running == true;
        ProgressVisibility = running ? Visibility.Visible : Visibility.Collapsed;
        ProgressPercent = (st?.Progress ?? 0) * 100;
        if (running)
        {
            Icon = "⏳";
            StatusText = $"{st!.Progress:P0}  {st.CurrentItem}";
        }
        else if (!job.Enabled) { Icon = "⏸"; StatusText = "Vypnuto"; }
        else if (st?.WaitingReason is string w) { Icon = "⌛"; StatusText = w; }
        else
        {
            Icon = st?.LastResult switch
            {
                RunResult.Success or RunResult.NoChanges => "✅",
                RunResult.Warning => "⚠",
                RunResult.Failed => "❌",
                RunResult.Cancelled => "⏹",
                _ => "•",
            };
            StatusText = st?.LastMessage ?? "Zatím nezálohováno";
        }
    }
}

public sealed class SnapshotRow
{
    public SnapshotSummary S { get; }
    public SnapshotRow(SnapshotSummary s) => S = s;
    public string Title => S.CreatedUtc.ToLocalTime().ToString("dddd d. M. yyyy  H:mm");
    public string Subtitle => $"{S.Stats.FileCount} souborů · {Format.Bytes(S.Stats.TotalBytes)} · zapsáno {Format.Bytes(S.Stats.StoredBytes)}";
    public string ChangesText => S.Stats.Added + S.Stats.Modified + S.Stats.Deleted == 0
        ? "beze změn v souborech"
        : $"+{S.Stats.Added} nových  ~{S.Stats.Modified} změněných  −{S.Stats.Deleted} smazaných";
}

public sealed class ChangeRow
{
    public FileChange C { get; }
    public ChangeRow(FileChange c) => C = c;
    public string Path => C.Path;
    public string KindIcon => C.Kind switch { ChangeKind.Added => "➕", ChangeKind.Modified => "✏", _ => "🗑" };
    public string KindText => C.Kind switch { ChangeKind.Added => "nový", ChangeKind.Modified => "změněn", _ => "smazán" };
    public string SizeText => C.Kind switch
    {
        ChangeKind.Modified => $"{Format.Bytes(C.PreviousSize ?? 0)} → {Format.Bytes(C.Size)}",
        ChangeKind.Deleted => Format.Bytes(C.PreviousSize ?? 0),
        _ => Format.Bytes(C.Size),
    };
}

public sealed class HistoryRow
{
    public FileVersion V { get; }
    public HistoryRow(FileVersion v) => V = v;
    public string SnapshotText => V.SnapshotUtc.ToLocalTime().ToString("d. M. yyyy H:mm");
    public string ModifiedText => V.ModifiedUtc.ToLocalTime().ToString("d. M. yyyy H:mm:ss");
    public string SizeText => Format.Bytes(V.Size);
    public string ChangedText => V.Changed ? "● jiná verze obsahu" : "stejný obsah";
}

public static class Text
{
    private static readonly string[] DayNames = { "Ne", "Po", "Út", "St", "Čt", "Pá", "So" };

    public static string Schedule(ScheduleSettings s) => s.Kind switch
    {
        ScheduleKind.Manual => "Ručně",
        ScheduleKind.Interval => s.IntervalMinutes % 60 == 0 ? $"Každé {s.IntervalMinutes / 60} h" : $"Každých {s.IntervalMinutes} min",
        ScheduleKind.Daily => $"Denně v {s.TimeOfDay}",
        ScheduleKind.Weekly => $"{string.Join(" ", s.Days.OrderBy(d => ((int)d + 6) % 7).Select(d => DayNames[(int)d]))} v {s.TimeOfDay}",
        _ => "",
    };

    public static string When(DateTime utc)
    {
        var l = utc.ToLocalTime();
        var today = DateTime.Today;
        if (l.Date == today) return $"dnes {l:H:mm}";
        if (l.Date == today.AddDays(-1)) return $"včera {l:H:mm}";
        if (l.Date == today.AddDays(1)) return $"zítra {l:H:mm}";
        return l.ToString("d. M. H:mm");
    }
}

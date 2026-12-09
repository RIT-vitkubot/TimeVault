using System.Windows;
using System.Windows.Controls;
using TimeVault.Core.Config;
using TimeVault.Tray.Controls;
using TimeVault.Tray.Services;
using Wpf.Ui.Controls;

namespace TimeVault.Tray.Pages;

public sealed record ProblemVM(string JobId, string Text, bool IsError)
{
    public string Kind => IsError ? "err" : "warn";
}

public sealed record SpaceVM(string Name, SymbolRegular Symbol, double Fraction, string Percent, string Detail, Visibility MeterVisibility);

public partial class DashboardPage : UserControl, IPage
{
    private AppState State => App.State;
    private List<RunRecord> _history = new();
    private DateTime _historyLoaded = DateTime.MinValue;

    public DashboardPage()
    {
        InitializeComponent();
        Loaded += (_, _) => { State.Changed += Refresh; State.ConfigChanged += Refresh; };
        Unloaded += (_, _) => { State.Changed -= Refresh; State.ConfigChanged -= Refresh; };
        Chart.AxisFormat = v => Fmt.Bytes((long)v);
    }

    public async void OnNavigatedTo()
    {
        Refresh();
        await LoadHistoryAsync();
    }

    public async Task LoadHistoryAsync(bool force = false)
    {
        if (!force && (DateTime.UtcNow - _historyLoaded).TotalSeconds < 60 && _history.Count > 0) return;
        try
        {
            _history = await State.Api.GetRunHistoryAsync(null, 3000);
            _historyLoaded = DateTime.UtcNow;
        }
        catch { /* offline – the banner already says so */ }
        Refresh();
    }

    private void Refresh()
    {
        var cfg = State.Config;
        var st = State.Status;
        var jobs = cfg?.Jobs ?? new List<BackupJob>();

        Subtitle.Text = !State.Online ? "Bez spojení se službou se nedá zjistit aktuální stav."
            : jobs.Count == 0 ? "Zatím tu není žádná záloha. Začni v části Zálohy."
            : $"{Fmt.Count(jobs.Count, "záloha", "zálohy", "záloh")} · {Fmt.Count(cfg!.Targets.Count, "cíl", "cíle", "cílů")}";

        ProblemsList.ItemsSource = State.Problems().Select(p => new ProblemVM(p.JobId, p.Text, p.IsError)).ToList();

        // ---- stat cards
        var states = st?.Jobs ?? new List<JobState>();
        var lastJob = states.Where(j => j.LastSuccessUtc != null).OrderByDescending(j => j.LastSuccessUtc).FirstOrDefault();
        StatLast.Text = lastJob == null ? "–" : Fmt.Ago(lastJob.LastSuccessUtc);
        StatLastSub.Text = lastJob == null ? "Zatím žádná dokončená záloha" : $"{Fmt.When(lastJob.LastSuccessUtc)} · {State.JobName(lastJob.JobId)}";

        long source = 0; long files = 0;
        foreach (var j in states)
        {
            var best = j.Targets.OrderByDescending(t => t.SourceBytes).FirstOrDefault();
            if (best != null) { source += best.SourceBytes; files += best.SourceFiles; }
        }
        StatProtected.Text = source > 0 ? Fmt.Bytes(source) : "–";
        StatProtectedSub.Text = files > 0 ? $"{Fmt.Files(files)} v {Fmt.Count(states.Count, "záloze", "zálohách", "zálohách")}" : "Zatím nic";

        var targetStates = states.SelectMany(j => j.Targets).ToList();
        long stored = targetStates.Sum(t => t.StoredBytes);
        StatStored.Text = stored > 0 ? Fmt.Bytes(stored) : "–";
        var usedTargets = targetStates.Select(t => t.TargetId).Distinct().Count();
        StatStoredSub.Text = $"na {Fmt.Count(usedTargets, "cíli", "cílech", "cílech")}, včetně všech verzí";

        // dedup: what all kept versions would take as full copies vs. what they take
        long logical = 0, physical = 0; int versions = 0;
        foreach (var j in states)
        {
            var job = State.Job(j.JobId);
            if (job?.Mode != BackupMode.Timeline) continue;
            foreach (var t in j.Targets.Where(t => t.SnapshotCount > 0 && t.StoredBytes > 0))
            {
                logical += t.SourceBytes * t.SnapshotCount;
                physical += t.StoredBytes;
                versions += t.SnapshotCount;
            }
        }
        if (logical > 0 && physical > 0)
        {
            var saving = Math.Max(0, 1 - (double)physical / logical);
            StatDedup.Text = saving.ToString("P0", Fmt.Cs);
            StatDedupSub.Text = $"{Fmt.Count(versions, "verze", "verze", "verzí")} zabírá {Fmt.Bytes(physical)} místo {Fmt.Bytes(logical)}";
        }
        else { StatDedup.Text = "–"; StatDedupSub.Text = "Jen u záloh s časovou linkou"; }

        // ---- space per target
        var spaces = new List<SpaceVM>();
        foreach (var t in cfg?.Targets ?? new List<BackupTarget>())
        {
            var (free, total) = State.TargetSpace(t.Id);
            var used = State.TargetUsed(t.Id);
            var online = State.TargetOnline(t.Id);
            if (free is { } f && total is { } tot && tot > 0)
            {
                var frac = (double)(tot - f) / tot;
                spaces.Add(new SpaceVM(t.Name, TargetIcons.Of(t.Kind), frac, frac.ToString("P0", Fmt.Cs) + " plné",
                    $"TimeVault {Fmt.Bytes(used)} · volno {Fmt.Bytes(f)} z {Fmt.Bytes(tot)}", Visibility.Visible));
            }
            else
            {
                spaces.Add(new SpaceVM(t.Name, TargetIcons.Of(t.Kind), 0, online == false ? "nedostupný" : "",
                    used > 0 ? $"TimeVault {Fmt.Bytes(used)} · velikost úložiště neznámá" : online == false ? "Cíl teď není dostupný" : "Zatím nepoužitý", Visibility.Collapsed));
            }
        }
        SpaceList.ItemsSource = spaces;
        SpaceEmpty.Visibility = Vis.Of(spaces.Count == 0);
        SpaceEmpty.Text = State.Online ? "Až proběhne první záloha, uvidíš tu obsazené a volné místo na každém cíli." : "Bez spojení se službou nejde zjistit.";

        RefreshChart();

        // ---- activity: service events + history
        var acts = new List<ActivityVM>();
        foreach (var e in st?.Events ?? new())
            acts.Add(new ActivityVM { Title = e.Title, Message = e.Message, TimeUtc = e.TimeUtc, When = Fmt.When(e.TimeUtc), Status = e.Result == RunResult.None ? "run" : StatusKind.Of(e.Result) });
        foreach (var r in _history.Take(40))
        {
            if (acts.Any(a => Math.Abs((a.TimeUtc - r.StartedUtc.AddSeconds(r.DurationSeconds)).TotalMinutes) < 3 && a.Title.StartsWith(r.JobName))) continue;
            acts.Add(new ActivityVM
            {
                Title = $"{r.JobName} – {Fmt.Kind(r.Kind).ToLower(Fmt.Cs)} → {State.TargetName(r.TargetId)}",
                Message = r.Message + (r.WrittenBytes > 0 ? $" · zapsáno {Fmt.Bytes(r.WrittenBytes)}" : ""),
                TimeUtc = r.StartedUtc.AddSeconds(r.DurationSeconds),
                When = Fmt.When(r.StartedUtc.AddSeconds(r.DurationSeconds)),
                Status = StatusKind.Of(r.Result),
            });
        }
        ActivityList.ItemsSource = acts.OrderByDescending(a => a.TimeUtc).Take(7).ToList();
    }

    private void RefreshChart()
    {
        var days = Enumerable.Range(0, 30).Select(i => DateTime.Today.AddDays(-29 + i)).ToList();
        var backups = _history.Where(r => r.Kind == RunKind.Backup).ToList();
        var area = ChartMode.SelectedIndex == 1;
        Chart.Area = area;
        if (!area)
        {
            var pts = days.Select(d =>
            {
                var recs = backups.Where(r => r.StartedUtc.ToLocalTime().Date == d).ToList();
                var bytes = recs.Sum(r => r.WrittenBytes);
                var failed = recs.Count(r => r.Result == RunResult.Failed);
                var label = $"Zapsáno {Fmt.Bytes(bytes)} · {Fmt.Count(recs.Count, "běh", "běhy", "běhů")}" + (failed > 0 ? $" · {failed} {Fmt.Plural(failed, "chyba", "chyby", "chyb")}" : "");
                return new ChartPoint(d, bytes, label, failed > 0);
            }).ToList();
            Chart.Points = pts;
            ChartSummary.Text = $"Za 30 dní zapsáno {Fmt.Bytes((long)pts.Sum(p => p.Value))} v {Fmt.Count(backups.Count(r => r.StartedUtc.ToLocalTime().Date >= days[0]), "běhu", "bězích", "bězích")}. Díky deduplikaci se ukládají jen změny.";
        }
        else
        {
            var latest = new Dictionary<string, long>();
            var ordered = backups.OrderBy(r => r.StartedUtc).ToList();
            int idx = 0;
            var pts = new List<ChartPoint>();
            foreach (var d in days)
            {
                while (idx < ordered.Count && ordered[idx].StartedUtc.ToLocalTime().Date <= d)
                {
                    var r = ordered[idx++];
                    if (r.StoredBytes > 0) latest[$"{r.JobId}|{r.TargetId}"] = r.StoredBytes;
                }
                var sum = latest.Values.Sum();
                pts.Add(new ChartPoint(d, sum, "Celkem uloženo " + Fmt.Bytes(sum)));
            }
            Chart.Points = pts;
            var first = pts.FirstOrDefault(p => p.Value > 0)?.Value ?? 0;
            var last = pts.LastOrDefault()?.Value ?? 0;
            ChartSummary.Text = $"Zálohy teď zabírají {Fmt.Bytes((long)last)}" + (first > 0 && last >= first ? $", za 30 dní přibylo {Fmt.Bytes((long)(last - first))}." : ".");
        }
    }

    private void ChartMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) RefreshChart();
    }

    private async void RunJob_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
            await MainWindow.Instance!.Try(async () => { await State.Api.RunNowAsync(id); await State.RefreshAsync(); }, $"Záloha „{State.JobName(id)}“ byla spuštěna.");
    }

    private void AllHistory_Click(object sender, RoutedEventArgs e) => MainWindow.Instance?.Navigate("history");
}

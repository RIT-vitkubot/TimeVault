using System.Windows;
using System.Windows.Controls;
using TimeVault.Core.Config;
using TimeVault.Tray.Services;
using Wpf.Ui.Controls;

namespace TimeVault.Tray.Pages;

public sealed class RunRowVM
{
    public string Status { get; init; } = "none";
    public string When { get; init; } = "";
    public string Duration { get; init; } = "";
    public string Job { get; init; } = "";
    public string Target { get; init; } = "";
    public string Kind { get; init; } = "";
    public SymbolRegular KindSymbol { get; init; }
    public string Added { get; init; } = "";
    public string Modified { get; init; } = "";
    public string Deleted { get; init; } = "";
    public Visibility ChangesVisibility { get; init; }
    public string Written { get; init; } = "";
    public string Result { get; init; } = "";
    public string Message { get; init; } = "";
    public string Tip { get; init; } = "";
}

public sealed record FilterItem(string Text, object? Value);

/// <summary>Historie běhů: every backup / verify / restore from the service's history.jsonl, filterable.</summary>
public partial class HistoryPage : UserControl, IPage
{
    private List<RunRecord> _all = new();
    private bool _suppress, _loading;
    private DateTime _loadedAt = DateTime.MinValue;
    private AppState State => App.State;

    public HistoryPage()
    {
        InitializeComponent();
        _suppress = true;
        KindFilter.ItemsSource = new[]
        {
            new FilterItem("Všechny druhy", null), new FilterItem("Zálohy", RunKind.Backup),
            new FilterItem("Kontroly dat", RunKind.Verify), new FilterItem("Obnovy", RunKind.Restore),
        };
        KindFilter.SelectedIndex = 0;
        ResultFilter.ItemsSource = new[]
        {
            new FilterItem("Všechny výsledky", null), new FilterItem("Úspěšné", RunResult.Success),
            new FilterItem("S varováním", RunResult.Warning), new FilterItem("Chyby", RunResult.Failed),
            new FilterItem("Zrušené", RunResult.Cancelled),
        };
        ResultFilter.SelectedIndex = 0;
        _suppress = false;
        FillJobs();
        Loaded += (_, _) => State.ConfigChanged += FillJobs;
        Unloaded += (_, _) => State.ConfigChanged -= FillJobs;
    }

    public void OnNavigatedTo()
    {
        if ((DateTime.UtcNow - _loadedAt).TotalSeconds > 10) _ = LoadAsync();
    }

    private void FillJobs()
    {
        var keep = (JobFilter.SelectedItem as FilterItem)?.Value as string;
        var items = new List<FilterItem> { new("Všechny zálohy", null) };
        items.AddRange((State.Config?.Jobs ?? new()).Select(j => new FilterItem(j.Name, j.Id)));
        _suppress = true;
        JobFilter.ItemsSource = items;
        JobFilter.SelectedItem = items.FirstOrDefault(i => (i.Value as string) == keep) ?? items[0];
        _suppress = false;
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => _ = LoadAsync();

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppress && IsInitialized && Rows != null) Apply();
    }

    private async Task LoadAsync()
    {
        if (_loading) return;
        _loading = true;
        Loading.Visibility = Visibility.Visible;
        Empty.Visibility = Visibility.Collapsed;
        try
        {
            _all = await State.Api.GetRunHistoryAsync(null, 2000) ?? new();
            _loadedAt = DateTime.UtcNow;
            Apply();
        }
        catch (Exception ex)
        {
            _all = new();
            Rows.ItemsSource = null;
            ShowEmpty("Historii nejde načíst: " + ex.Message);
            SetSummary(new List<RunRecord>());
        }
        finally
        {
            _loading = false;
            Loading.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowEmpty(string text)
    {
        EmptyText.Text = text;
        Empty.Visibility = Visibility.Visible;
    }

    private void Apply()
    {
        var job = (JobFilter.SelectedItem as FilterItem)?.Value as string;
        var kind = (KindFilter.SelectedItem as FilterItem)?.Value as RunKind?;
        var result = (ResultFilter.SelectedItem as FilterItem)?.Value as RunResult?;
        var list = _all.Where(r => (job == null || r.JobId == job)
                                   && (kind == null || r.Kind == kind)
                                   && (result == null || r.Result == result || (result == RunResult.Success && r.Result == RunResult.NoChanges)))
            .OrderByDescending(r => r.StartedUtc).ToList();
        Rows.ItemsSource = list.Select(ToRow).ToList();
        SetSummary(list);
        Empty.Visibility = Visibility.Collapsed;
        if (list.Count == 0)
            ShowEmpty(_all.Count == 0 ? "Zatím tu nic není. Po první záloze se tu objeví každý běh s výsledkem." : "Filtrům neodpovídá žádný záznam.");
    }

    private void SetSummary(List<RunRecord> list)
    {
        SumRuns.Text = Fmt.Count(list.Count, "záznam", "záznamy", "záznamů");
        var failed = list.Count(r => r.Result == RunResult.Failed);
        SumFailed.Text = Fmt.Count(failed, "chyba", "chyby", "chyb");
        SumWritten.Text = "zapsáno " + Fmt.Bytes(list.Sum(r => r.WrittenBytes));
    }

    public static string Duration(double seconds)
    {
        if (seconds <= 0) return "";
        var t = TimeSpan.FromSeconds(seconds);
        if (t.TotalSeconds < 60) return $"trvalo {(int)t.TotalSeconds} s";
        if (t.TotalMinutes < 60) return $"trvalo {(int)t.TotalMinutes} min {t.Seconds} s";
        return $"trvalo {(int)t.TotalHours} h {t.Minutes} min";
    }

    private RunRowVM ToRow(RunRecord r)
    {
        var changes = r.Kind == RunKind.Backup && r.Result != RunResult.Failed;
        return new RunRowVM
        {
            Status = StatusKind.Of(r.Result),
            When = Fmt.When(r.StartedUtc),
            Duration = Duration(r.DurationSeconds),
            Job = string.IsNullOrEmpty(r.JobName) ? State.JobName(r.JobId) : r.JobName,
            Target = r.TargetId == null ? "" : "→ " + State.TargetName(r.TargetId),
            Kind = Fmt.Kind(r.Kind),
            KindSymbol = r.Kind switch { RunKind.Verify => SymbolRegular.ShieldCheckmark24, RunKind.Restore => SymbolRegular.ArrowUndo24, _ => SymbolRegular.ArrowSync24 },
            Added = $"+{r.Added}",
            Modified = $"~{r.Modified}",
            Deleted = $"−{r.Deleted}",
            ChangesVisibility = Vis.Of(changes),
            Written = r.WrittenBytes > 0 ? Fmt.Bytes(r.WrittenBytes) : "–",
            Result = Fmt.Result(r.Result),
            Message = r.Message,
            Tip = $"{Fmt.Full(r.StartedUtc)} · {Fmt.Kind(r.Kind)} · {Fmt.Result(r.Result)}\n{r.Message}"
                  + (r.SourceBytes > 0 ? $"\nVelikost zdroje: {Fmt.Bytes(r.SourceBytes)}" : "")
                  + (r.StoredBytes > 0 ? $"\nNa cíli celkem: {Fmt.Bytes(r.StoredBytes)}" : "")
                  + (r.Warnings is { Count: > 0 } w ? "\n\nUpozornění:\n" + string.Join("\n", w.Take(15)) + (w.Count > 15 ? "\n… další jsou v protokolu služby" : "") : ""),
        };
    }
}

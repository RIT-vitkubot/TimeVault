using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Ipc;

namespace TimeVault.Tray;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<JobRow> _jobs = new();
    private AppConfig _config = new();
    private bool _configLoaded;

    public MainWindow()
    {
        InitializeComponent();
        JobsGrid.ItemsSource = _jobs;
        App.Instance.StatusUpdated += OnStatus;
        Closed += (_, _) => App.Instance.StatusUpdated -= OnStatus;
        Loaded += async (_, _) => { await LoadConfig(); OnStatus(); };
    }

    private static PipeClient Api => App.Api;

    // =============================================================== config & status

    private async Task LoadConfig()
    {
        try
        {
            _config = await Api.CallAsync<AppConfig>(Commands.GetConfig) ?? new AppConfig();
            _configLoaded = true;
        }
        catch (Exception ex)
        {
            StatusBarText.Text = "Služba TimeVault neběží: " + ex.Message;
            return;
        }
        RebuildJobs();
        TargetsList.ItemsSource = null;
        TargetsList.ItemsSource = _config.Targets;
        var selectedTimeline = (TimelineJobCombo.SelectedItem as BackupJob)?.Id;
        TimelineJobCombo.ItemsSource = _config.Jobs.Where(j => j.Mode == BackupMode.Timeline).ToList();
        TimelineJobCombo.SelectedItem = _config.Jobs.FirstOrDefault(j => j.Id == selectedTimeline && j.Mode == BackupMode.Timeline);

        NotifySuccess.IsChecked = _config.General.NotifyOnSuccess;
        NotifyFailure.IsChecked = _config.General.NotifyOnFailure;
        NotifyWaiting.IsChecked = _config.General.NotifyOnWaiting;
        RetryMinutes.Text = _config.General.RetryAfterFailureMinutes.ToString();
    }

    private async Task<bool> SaveConfig()
    {
        if (!_configLoaded) { MessageBox.Show("Konfigurace není načtená – běží služba TimeVault?", "TimeVault"); return false; }
        var ok = await App.SafeCall(() => Api.CallAsync(Commands.SaveConfig, _config));
        await LoadConfig();
        await App.Instance.ReloadConfig();
        return ok;
    }

    private void RebuildJobs()
    {
        _jobs.Clear();
        foreach (var j in _config.Jobs) _jobs.Add(new JobRow(j));
        OnStatus();
    }

    private void OnStatus()
    {
        var s = App.Instance.LastStatus;
        if (s == null)
        {
            StatusBarText.Text = "⚠ Služba TimeVault neběží nebo není dostupná.";
            return;
        }
        if (!_configLoaded) _ = LoadConfig();
        foreach (var row in _jobs)
            row.Update(row.Job, s.Jobs.FirstOrDefault(j => j.JobId == row.Job.Id));

        StatusBarText.Text = s.Operation != null
            ? $"{s.Operation} – {s.OperationProgress:P0}"
            : s.Jobs.FirstOrDefault(j => j.Running) is { } r
                ? $"Probíhá záloha „{_config.FindJob(r.JobId)?.Name}“ – {r.Progress:P0}  {r.CurrentItem}"
                : $"Služba běží (verze {s.Version}). Úloh: {_config.Jobs.Count}, cílů: {_config.Targets.Count}.";
        ServiceInfo.Text = $"Služba TimeVault {s.Version}, spuštěna {s.ServiceStartedUtc.ToLocalTime():d. M. yyyy H:mm}. Data a konfigurace: C:\\ProgramData\\TimeVault";
    }

    private BackupJob? SelectedJob => (JobsGrid.SelectedItem as JobRow)?.Job;

    // =============================================================== jobs

    private async void AddJob_Click(object sender, RoutedEventArgs e)
    {
        if (_config.Targets.Count == 0)
        {
            MessageBox.Show("Nejdřív přidej cíl zálohy (záložka „Kam zálohovat“).", "TimeVault");
            Tabs.SelectedIndex = 1;
            return;
        }
        var job = new BackupJob { TargetId = _config.Targets[0].Id };
        var dlg = new JobEditorWindow(job, _config.Targets) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _config.Jobs.Add(dlg.Result);
            await SaveConfig();
        }
    }

    private async void EditJob_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedJob is not { } job) return;
        var dlg = new JobEditorWindow(Json.Clone(job), _config.Targets) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            var i = _config.Jobs.FindIndex(j => j.Id == job.Id);
            if (i >= 0) _config.Jobs[i] = dlg.Result;
            await SaveConfig();
        }
    }

    private async void DeleteJob_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedJob is not { } job) return;
        if (MessageBox.Show($"Smazat úlohu „{job.Name}“?\n\nUž uložené zálohy na cíli zůstanou, smaže se jen nastavení.", "TimeVault",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _config.Jobs.RemoveAll(j => j.Id == job.Id);
        await SaveConfig();
    }

    private async void RunJob_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedJob is { } job) await App.SafeCall(() => Api.CallAsync(Commands.RunNow, new JobRef { JobId = job.Id }));
    }

    private async void CancelJob_Click(object sender, RoutedEventArgs e) =>
        await App.SafeCall(() => Api.CallAsync(Commands.Cancel, SelectedJob is { } j ? new JobRef { JobId = j.Id } : null));

    private async void RunAll_Click(object sender, RoutedEventArgs e) => await App.SafeCall(() => Api.CallAsync(Commands.RunAll));

    private void OpenTimeline_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedJob is { Mode: BackupMode.Timeline } job)
            TimelineJobCombo.SelectedItem = ((IEnumerable<BackupJob>)TimelineJobCombo.ItemsSource).FirstOrDefault(j => j.Id == job.Id);
        else if (SelectedJob != null)
        {
            MessageBox.Show("Tahle záloha je v režimu Zrcadlo – soubory najdeš přímo na cíli. Časovou linku zapneš v nastavení úlohy.", "TimeVault");
            return;
        }
        TimelineTab.IsSelected = true;
    }

    // =============================================================== targets

    private BackupTarget? SelectedTarget => TargetsList.SelectedItem as BackupTarget;

    private async void AddTarget_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new TargetEditorWindow(new BackupTarget()) { Owner = this };
        if (dlg.ShowDialog() == true) { _config.Targets.Add(dlg.Result); await SaveConfig(); }
    }

    private async void EditTarget_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedTarget is not { } t) return;
        var dlg = new TargetEditorWindow(Json.Clone(t)) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            var i = _config.Targets.FindIndex(x => x.Id == t.Id);
            if (i >= 0) _config.Targets[i] = dlg.Result;
            await SaveConfig();
        }
    }

    private async void DeleteTarget_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedTarget is not { } t) return;
        if (_config.Jobs.Any(j => j.TargetId == t.Id))
        {
            MessageBox.Show("Tento cíl používají některé úlohy – nejdřív jim nastav jiný cíl.", "TimeVault");
            return;
        }
        if (MessageBox.Show($"Smazat cíl „{t.Name}“?", "TimeVault", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        _config.Targets.RemoveAll(x => x.Id == t.Id);
        await SaveConfig();
    }

    private async void TestTarget_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedTarget is not { } t) return;
        await TestTargetAsync(t);
    }

    public static async Task TestTargetAsync(BackupTarget t)
    {
        try
        {
            var msg = await new PipeClient(60000).CallAsync<string>(Commands.TestTarget, new TargetTestRequest { Target = t });
            MessageBox.Show(msg, "Test připojení", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Test připojení selhal", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    // =============================================================== timeline

    private BackupJob? TimelineJob => TimelineJobCombo.SelectedItem as BackupJob;
    private SnapshotRow? SelectedSnapshot => SnapshotsList.SelectedItem as SnapshotRow;
    private static readonly PipeClient SlowApi = new(10000);

    private async void TimelineJob_Changed(object sender, SelectionChangedEventArgs e) => await LoadSnapshots();
    private async void RefreshSnapshots_Click(object sender, RoutedEventArgs e) => await LoadSnapshots();

    private async Task LoadSnapshots()
    {
        SnapshotsList.ItemsSource = null;
        SnapshotTree.Items.Clear();
        ChangesGrid.ItemsSource = null;
        HistoryGrid.ItemsSource = null;
        if (TimelineJob is not { } job) return;
        TimelineHint.Text = "Načítám zálohy…";
        try
        {
            var list = await SlowApi.CallAsync<List<SnapshotSummary>>(Commands.ListSnapshots, new JobRef { JobId = job.Id }) ?? new();
            SnapshotsList.ItemsSource = list.Select(s => new SnapshotRow(s)).ToList();
            TimelineHint.Text = list.Count == 0
                ? "Zatím tu není žádná záloha. Spusť ji v záložce Zálohy."
                : $"{list.Count} záloh (nejnovější nahoře). Vyber jednu a uvidíš, jak složka vypadala v tu chvíli.";
            if (list.Count > 0) SnapshotsList.SelectedIndex = 0;
        }
        catch (Exception ex) { TimelineHint.Text = "Nelze načíst zálohy: " + ex.Message; }
    }

    private async void Snapshot_Changed(object sender, SelectionChangedEventArgs e)
    {
        SnapshotTree.Items.Clear();
        ChangesGrid.ItemsSource = null;
        if (TimelineJob is not { } job || SelectedSnapshot is not { } snap) return;
        var root = new TreeViewItem { Header = "📁 " + System.IO.Path.GetFileName(job.SourcePath.TrimEnd('\\')), Tag = new BrowseItem { Path = "", IsDirectory = true, Name = "" }, IsExpanded = false };
        root.Items.Add(Placeholder());
        SnapshotTree.Items.Add(root);
        root.IsExpanded = true;
        try
        {
            var changes = await SlowApi.CallAsync<List<FileChange>>(Commands.Changes, new SnapshotRef { JobId = job.Id, SnapshotId = snap.S.Id }) ?? new();
            ChangesGrid.ItemsSource = changes.Select(c => new ChangeRow(c)).ToList();
        }
        catch (Exception ex) { StatusBarText.Text = "Změny nelze načíst: " + ex.Message; }
    }

    private static TreeViewItem Placeholder() => new() { Header = "načítám…", Tag = null };

    private async void Tree_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TreeViewItem item || item.Tag is not BrowseItem bi || !bi.IsDirectory) return;
        if (!(item.Items.Count == 1 && item.Items[0] is TreeViewItem { Tag: null })) return; // already loaded
        if (TimelineJob is not { } job || SelectedSnapshot is not { } snap) return;
        try
        {
            var children = await SlowApi.CallAsync<List<BrowseItem>>(Commands.Browse, new SnapshotRef { JobId = job.Id, SnapshotId = snap.S.Id, Path = bi.Path }) ?? new();
            item.Items.Clear();
            foreach (var c in children)
            {
                var header = c.IsDirectory
                    ? $"📁 {c.Name}   ({Format.Bytes(c.Size)})"
                    : $"📄 {c.Name}   {Format.Bytes(c.Size)} · {c.ModifiedUtc?.ToLocalTime():d. M. yyyy H:mm}";
                var child = new TreeViewItem { Header = header, Tag = c };
                if (c.IsDirectory) child.Items.Add(Placeholder());
                item.Items.Add(child);
            }
            if (children.Count == 0) item.Items.Add(new TreeViewItem { Header = "(prázdná složka)", Tag = "empty" });
        }
        catch (Exception ex)
        {
            item.Items.Clear();
            item.Items.Add(new TreeViewItem { Header = "Chyba: " + ex.Message, Tag = "error" });
        }
    }

    private BrowseItem? SelectedBrowseItem => (SnapshotTree.SelectedItem as TreeViewItem)?.Tag as BrowseItem;

    private async void ShowHistory_Click(object sender, RoutedEventArgs e)
    {
        if (TimelineJob is not { } job || SelectedBrowseItem is not { IsDirectory: false } file) return;
        HistoryTitle.Text = $"Načítám historii {file.Path}…";
        HistoryTab.IsSelected = true;
        try
        {
            var versions = await new PipeClient(60000).CallAsync<List<FileVersion>>(Commands.History, new SnapshotRef { JobId = job.Id, Path = file.Path }) ?? new();
            HistoryGrid.ItemsSource = versions.Select(v => new HistoryRow(v)).ToList();
            HistoryTitle.Text = $"{file.Path}: {versions.Count} záloh obsahuje tento soubor, {versions.Count(v => v.Changed)} různých verzí. Dvojklik = přejít na zálohu.";
        }
        catch (Exception ex) { HistoryTitle.Text = "Historii nelze načíst: " + ex.Message; }
    }

    private void History_DoubleClick(object sender, RoutedEventArgs e)
    {
        if (HistoryGrid.SelectedItem is not HistoryRow h || SnapshotsList.ItemsSource is not IEnumerable<SnapshotRow> rows) return;
        SnapshotsList.SelectedItem = rows.FirstOrDefault(r => r.S.Id == h.V.SnapshotId);
        SnapshotsList.ScrollIntoView(SnapshotsList.SelectedItem);
    }

    private RestoreConflict Conflict =>
        Enum.TryParse<RestoreConflict>((ConflictCombo.SelectedItem as ComboBoxItem)?.Tag as string, out var c) ? c : RestoreConflict.KeepBoth;

    private async void RestoreOriginal_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedBrowseItem is not { } item || item.Path == "") { MessageBox.Show("Vyber v obsahu zálohy soubor nebo složku. Pro celou zálohu použij „Obnovit celou zálohu“.", "TimeVault"); return; }
        await StartRestore(new List<string> { item.Path }, null);
    }

    private async void RestoreTo_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedBrowseItem;
        var dest = PickFolder();
        if (dest == null) return;
        await StartRestore(item == null || item.Path == "" ? new() : new List<string> { item.Path }, dest);
    }

    private async void RestoreAll_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedSnapshot == null) return;
        var answer = MessageBox.Show("Obnovit celou zálohu do JINÉ složky?\n\nAno = vyberu složku\nNe = obnovit na původní místo (podle volby „Když soubor existuje“)",
            "Obnovit celou zálohu", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return;
        string? dest = null;
        if (answer == MessageBoxResult.Yes && (dest = PickFolder()) == null) return;
        await StartRestore(new(), dest);
    }

    private static string? PickFolder()
    {
        var dlg = new OpenFolderDialog { Title = "Kam obnovit soubory?" };
        return dlg.ShowDialog() == true ? dlg.FolderName : null;
    }

    private async Task StartRestore(List<string> paths, string? destination)
    {
        if (TimelineJob is not { } job || SelectedSnapshot is not { } snap) return;
        var what = paths.Count == 0 ? "celou zálohu" : paths[0];
        var where = destination ?? job.SourcePath;
        if (MessageBox.Show($"Obnovit {what}\nze zálohy {snap.Title}\ndo {where}?\n\nKdyž soubor existuje: {(ConflictCombo.SelectedItem as ComboBoxItem)?.Content}",
                "Obnova", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        var req = new RestoreRequest { JobId = job.Id, SnapshotId = snap.S.Id, Paths = paths, Destination = destination, Conflict = Conflict };
        if (await App.SafeCall(() => SlowApi.CallAsync(Commands.Restore, req)))
            StatusBarText.Text = "Obnova spuštěna – průběh uvidíš tady dole a po dokončení přijde upozornění.";
    }

    // =============================================================== settings / log

    private async void SaveGeneral_Click(object sender, RoutedEventArgs e)
    {
        _config.General.NotifyOnSuccess = NotifySuccess.IsChecked == true;
        _config.General.NotifyOnFailure = NotifyFailure.IsChecked == true;
        _config.General.NotifyOnWaiting = NotifyWaiting.IsChecked == true;
        if (int.TryParse(RetryMinutes.Text, out var r) && r > 0) _config.General.RetryAfterFailureMinutes = r;
        if (await SaveConfig()) StatusBarText.Text = "Nastavení uloženo.";
    }

    private async void RefreshLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            LogBox.Text = await Api.CallAsync<string>(Commands.GetLog) ?? "";
            LogBox.ScrollToEnd();
        }
        catch (Exception ex) { LogBox.Text = ex.Message; }
    }
}

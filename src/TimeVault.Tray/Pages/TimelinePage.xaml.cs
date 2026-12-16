using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Tray.Services;
using Wpf.Ui.Controls;

namespace TimeVault.Tray.Pages;

internal static class Brushes2
{
    public static Brush Res(string key) => Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;
    public static Brush Folder => new SolidColorBrush(Color.FromRgb(0xE8, 0xB3, 0x39));
}

public sealed class SnapshotVM
{
    public SnapshotSummary S { get; init; } = new();
    public string Title { get; init; } = "";
    public string? Tag { get; init; }
    public Visibility TagVisibility => Vis.Of(!string.IsNullOrEmpty(Tag));
    public string Size { get; init; } = "";
    public string Added { get; init; } = "";
    public string Modified { get; init; } = "";
    public string Deleted { get; init; } = "";
    public string Written { get; init; } = "";
    public Visibility StatsVisibility { get; init; }
    public Thickness RailMargin { get; init; }
    /// <summary>Something was added / changed / deleted in this version.</summary>
    public bool HasChanges { get; init; }
    public double RowOpacity => HasChanges ? 1.0 : 0.6;
    public double RowHeight => HasChanges ? 58 : 46;
    public double DotSize => HasChanges ? 14 : 9;
    public Thickness DotMargin => new(0, HasChanges ? 13 : 15, 0, 0);
    public Brush DotStroke { get; init; } = Brushes.Gray;
    public Brush DotFill { get; init; } = Brushes.Transparent;
}

public sealed class TreeNodeVM : Observable
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public bool IsDirectory { get; init; }
    public bool IsPlaceholder { get; init; }
    public bool Loaded { get; set; }
    public string Info { get; init; } = "";
    public SymbolRegular Symbol => IsPlaceholder ? SymbolRegular.MoreHorizontal24 : IsDirectory ? SymbolRegular.Folder24 : FileIcons.Of(Name);
    public Brush IconBrush => IsDirectory ? Brushes2.Folder : Brushes2.Res("TextFillColorSecondaryBrush");
    public ObservableCollection<TreeNodeVM> Children { get; } = new();
}

public sealed class FileRowVM
{
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public string Sub { get; init; } = "";
    public string Right { get; init; } = "";
    public bool IsDirectory { get; init; }
    /// <summary>Version to restore from (null = the selected version).</summary>
    public string? SnapshotId { get; init; }
    /// <summary>Text for the restore bar, e.g. "z verze 10. 12. 15:36 (poslední, kde ještě byla)".</summary>
    public string? From { get; init; }
    public SymbolRegular Symbol { get; init; }
    public Brush IconBrush { get; init; } = Brushes.Gray;
}

public sealed class VersionVM
{
    public FileVersion V { get; init; } = new();
    public string Title { get; init; } = "";
    public string Sub { get; init; } = "";
    public string Size { get; init; } = "";
    public SymbolRegular Symbol { get; init; }
    public Brush IconBrush { get; init; } = Brushes.Gray;
}

public static class FileIcons
{
    public static SymbolRegular Of(string name) => System.IO.Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".heic" or ".webp" or ".bmp" or ".raw" or ".cr2" or ".nef" => SymbolRegular.Image24,
        ".mp4" or ".mov" or ".mkv" or ".avi" => SymbolRegular.Video24,
        ".mp3" or ".wav" or ".flac" or ".m4a" => SymbolRegular.MusicNote224,
        ".pdf" => SymbolRegular.DocumentPdf24,
        ".zip" or ".7z" or ".rar" => SymbolRegular.FolderZip24,
        ".xlsx" or ".xls" or ".csv" => SymbolRegular.Table24,
        ".cs" or ".py" or ".js" or ".ts" or ".json" or ".xml" or ".m" => SymbolRegular.Code24,
        _ => SymbolRegular.Document24,
    };
}

/// <summary>Časová linka: versions of a job, browsing, search, diff, file history and restore.</summary>
public partial class TimelinePage : UserControl, IPage
{
    private AppState State => App.State;
    private static MainWindow Shell => MainWindow.Instance!;

    private BackupJob? _job;
    private string? _targetId;
    private SnapshotSummary? _snap;
    private string _browsePath = "";
    private bool _suppress;
    private int _loadToken;

    /// <summary>What "Obnovit vybrané" restores.</summary>
    private (string path, bool dir, string? snapshotId)? _selection;
    private string? _destination;

    public TimelinePage()
    {
        InitializeComponent();
        Loaded += (_, _) => State.ConfigChanged += OnConfig;
        Unloaded += (_, _) => State.ConfigChanged -= OnConfig;
        OnConfig();
    }

    public void OnNavigatedTo()
    {
        if (_job == null) OnConfig();
    }

    private void OnConfig()
    {
        var jobs = State.Config?.Jobs ?? new List<BackupJob>();
        var keep = _job?.Id;
        _suppress = true;
        JobBox.ItemsSource = jobs;
        JobBox.SelectedItem = jobs.FirstOrDefault(j => j.Id == keep) ?? jobs.FirstOrDefault();
        _suppress = false;
        if ((JobBox.SelectedItem as BackupJob)?.Id != keep || _snap == null) _ = LoadJobAsync(JobBox.SelectedItem as BackupJob, null);
    }

    // ------------------------------------------------------------------ public API (navigation, Explorer integration, screenshots)

    public Task SelectJob(string jobId, string? targetId = null)
    {
        var job = State.Job(jobId);
        if (job == null) return Task.CompletedTask;
        _suppress = true;
        if ((JobBox.ItemsSource as IEnumerable<BackupJob>)?.Any(j => j.Id == jobId) != true) JobBox.ItemsSource = State.Config?.Jobs ?? new List<BackupJob>();
        JobBox.SelectedItem = (JobBox.ItemsSource as IEnumerable<BackupJob>)?.FirstOrDefault(j => j.Id == jobId);
        _suppress = false;
        return LoadJobAsync(job, targetId);
    }

    public void SelectTab(int index) => Tabs.SelectedIndex = index;

    /// <summary>TimeVault.exe --history "C:\full\path": select the job containing it and show the file history / folder content.</summary>
    public async void OpenPath(string fullPath)
    {
        try
        {
            fullPath = System.IO.Path.GetFullPath(fullPath.Trim().Trim('"'));
        }
        catch { }
        if (State.Config == null)
        {
            Shell.ShowMessage("Služba TimeVault neběží – historii souboru teď nejde zobrazit.", InfoBarSeverity.Warning, "Nelze zobrazit historii");
            return;
        }
        var job = (State.Config?.Jobs ?? new()).Where(j => !string.IsNullOrWhiteSpace(j.SourcePath) && IsUnder(fullPath, j.SourcePath))
            .OrderByDescending(j => j.SourcePath.Length).FirstOrDefault();
        if (job == null)
        {
            Shell.ShowMessage($"„{fullPath}“ není v žádné záloze. Přidej zálohu složky, ve které je.", InfoBarSeverity.Warning, "Nezálohováno");
            return;
        }
        var rel = fullPath.Length <= job.SourcePath.TrimEnd('\\').Length ? "" : fullPath[(job.SourcePath.TrimEnd('\\').Length + 1)..].Replace('\\', '/');
        bool isDir = Directory.Exists(fullPath) || (!File.Exists(fullPath) && !System.IO.Path.HasExtension(fullPath));
        await SelectJob(job.Id);
        if (isDir)
        {
            Tabs.SelectedIndex = 0;
            await BrowseAsync(rel);
        }
        else
        {
            HistoryPathBox.Text = rel;
            Tabs.SelectedIndex = 3;
            await LoadHistoryAsync(rel);
        }
    }

    private static bool IsUnder(string path, string root)
    {
        root = root.TrimEnd('\\', '/');
        return path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ job / target / snapshots

    private void JobBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppress) _ = LoadJobAsync(JobBox.SelectedItem as BackupJob, null);
    }

    private void TargetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppress && _job != null) _ = LoadSnapshotsAsync((TargetBox.SelectedItem as BackupTarget)?.Id);
    }

    private void Reload_Click(object sender, RoutedEventArgs e) { if (_job != null) _ = LoadSnapshotsAsync(_targetId); }

    private async Task LoadJobAsync(BackupJob? job, string? targetId)
    {
        _job = job;
        var targets = job?.TargetIds.Select(State.Target).Where(t => t != null).Cast<BackupTarget>().ToList() ?? new();
        _suppress = true;
        TargetBox.ItemsSource = targets;
        TargetBox.SelectedItem = targets.FirstOrDefault(t => t.Id == targetId) ?? targets.FirstOrDefault();
        _suppress = false;
        TargetPanel.Visibility = Vis.Of(targets.Count > 1);
        await LoadSnapshotsAsync((TargetBox.SelectedItem as BackupTarget)?.Id);
    }

    private async Task LoadSnapshotsAsync(string? targetId)
    {
        _targetId = targetId;
        var token = ++_loadToken;
        SnapshotList.ItemsSource = null;
        _allSnaps = new();
        _snap = null;
        ClearDetail();
        if (_job == null)
        {
            ShowSnapshotEmpty(!State.Online && State.Config == null ? "Služba TimeVault neběží – verze teď nejde načíst." : State.Config is { Jobs.Count: 0 } ? "Zatím nemáš žádnou zálohu. Přidej ji na stránce Zálohy." : "Vyber zálohu.");
            return;
        }
        ShowSnapshotEmpty("Načítám verze…");
        try
        {
            var list = await State.Api.ListSnapshotsAsync(_job.Id, targetId);
            if (token != _loadToken) return;
            if (list.Count == 0) { ShowSnapshotEmpty("Na tomto cíli zatím není žádná záloha."); return; }
            SnapshotEmpty.Visibility = Visibility.Collapsed;
            _allSnaps = list;
            ApplySnapshotFilter(null);
        }
        catch (Exception ex)
        {
            if (token == _loadToken) ShowSnapshotEmpty("Verze nejde načíst: " + ex.Message);
        }
    }

    /// <summary>All versions of the current job/target, newest first (unfiltered).</summary>
    private List<SnapshotSummary> _allSnaps = new();

    private static bool Changed(SnapshotSummary s) =>
        s.Id == Timeline.MirrorSnapshotId || s.Stats.Added + s.Stats.Modified + s.Stats.Deleted > 0;

    private void ApplySnapshotFilter(string? selectId)
    {
        var onlyChanged = OnlyChangedBox.IsChecked == true;
        var shown = onlyChanged ? _allSnaps.Where((s, i) => Changed(s) || i == _allSnaps.Count - 1).ToList() : _allSnaps;
        var vms = shown.Select((s, i) => ToVM(s, i, shown.Count)).ToList();
        SnapshotList.ItemsSource = vms;
        var mirror = _job?.Mode == BackupMode.Mirror;
        int unchanged = _allSnaps.Count(s => !Changed(s));
        SnapshotCount.Text = mirror ? "zrcadlo"
            : Fmt.Count(_allSnaps.Count, "verze", "verze", "verzí") + (onlyChanged && unchanged > 0 ? $" ({unchanged} skryto)" : "");
        OnlyChangedBox.Visibility = Vis.Of(!mirror);
        SnapshotList.SelectedItem = vms.FirstOrDefault(v => v.S.Id == selectId) ?? vms.FirstOrDefault();
    }

    private void OnlyChanged_Changed(object sender, RoutedEventArgs e)
    {
        if (_allSnaps.Count > 0) ApplySnapshotFilter(_snap?.Id);
    }

    private void ShowSnapshotEmpty(string text)
    {
        SnapshotEmpty.Text = text;
        SnapshotEmpty.Visibility = Visibility.Visible;
        SnapshotCount.Text = "";
    }

    private SnapshotVM ToVM(SnapshotSummary s, int i, int count)
    {
        var mirror = s.Id == Timeline.MirrorSnapshotId;
        var st = s.Stats;
        var changed = Changed(s);
        // only non-zero counts are shown, so a version with changes stands out at first sight
        string Part(int n, string sign) => !mirror && n > 0 ? $"{sign}{n}  " : "";
        var dotColor = !changed ? "ControlStrongStrokeColorDefaultBrush"
            : st.Deleted > 0 && st.Added == 0 && st.Modified == 0 ? "SystemFillColorCriticalBrush"
            : "AccentFillColorDefaultBrush";
        return new SnapshotVM
        {
            S = s,
            Title = Fmt.When(s.CreatedUtc),
            Tag = s.Tag,
            Size = Fmt.Bytes(st.TotalBytes),
            HasChanges = changed,
            DotStroke = Brushes2.Res(dotColor),
            DotFill = changed ? Brushes2.Res(dotColor) : Brushes2.Res("SolidBackgroundFillColorBaseBrush"),
            Added = Part(st.Added, "+"),
            Modified = Part(st.Modified, "~"),
            Deleted = Part(st.Deleted, "−"),
            Written = mirror ? Fmt.Files(st.FileCount)
                : !changed ? "beze změn"
                : st.StoredBytes > 0 ? $"· zapsáno {Fmt.Bytes(st.StoredBytes)}" : "",
            StatsVisibility = Visibility.Visible,
            RailMargin = new Thickness(0, i == 0 ? 20 : 0, 0, i == count - 1 ? 0 : 0) is var m && i == count - 1 ? new Thickness(0, i == 0 ? 20 : 0, 0, 999) : m,
        };
    }

    private async void SnapshotList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SnapshotList.SelectedItem is not SnapshotVM vm) return;
        _snap = vm.S;
        SnapshotTitle.Text = (vm.S.Id == Timeline.MirrorSnapshotId ? "Zrcadlo · stav z " : "Verze z ") + Fmt.Full(vm.S.CreatedUtc);
        SetSelection(null);
        // Content of the previous version must not stay on screen – reload it for the newly selected one.
        Tree.ItemsSource = null;
        SearchList.ItemsSource = null;
        await RefreshTabAsync();
    }

    // ------------------------------------------------------------------ tabs

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || ContentPanel == null) return;
        _ = RefreshTabAsync();
    }

    private void ClearDetail()
    {
        Tree.ItemsSource = null;
        SearchList.ItemsSource = null;
        ChangesList.ItemsSource = null;
        SnapshotTitle.Text = "";
        SetSelection(null);
        ShowDetailMessage(null);
    }

    private async Task RefreshTabAsync()
    {
        var tab = Tabs.SelectedIndex;
        ContentPanel.Visibility = Vis.Of(tab == 0);
        SearchPanel.Visibility = Vis.Of(tab == 1);
        ChangesPanel.Visibility = Vis.Of(tab == 2);
        HistoryPanel.Visibility = Vis.Of(tab == 3);
        ShowDetailMessage(null);
        if (_job == null || _snap == null) return;
        var mirror = _snap.Id == Timeline.MirrorSnapshotId;
        switch (tab)
        {
            case 0:
                if (Tree.ItemsSource == null) await BrowseAsync(_browsePath);
                break;
            case 1:
                if (SearchList.ItemsSource == null) SearchInfo.Text = SearchHint();
                break;
            case 2:
                if (mirror) { ChangesPanel.Visibility = Visibility.Collapsed; ShowDetailMessage("Zrcadlo uchovává jen aktuální stav, takže nemá změny mezi verzemi.\nPro historii změn přepni zálohu na časovou linku."); }
                else await LoadChangesAsync();
                break;
            case 3:
                if (mirror) { HistoryPanel.Visibility = Visibility.Collapsed; ShowDetailMessage("Zrcadlo uchovává jen poslední verzi každého souboru."); }
                else if (_selection is { dir: false } sel && string.IsNullOrWhiteSpace(HistoryPathBox.Text)) HistoryPathBox.Text = sel.path;
                else if (VersionList.ItemsSource == null) HistoryInfo.Text = "Vyber soubor v Obsahu nebo zadej jeho cestu a zobraz všechny jeho verze.";
                break;
        }
    }

    private void ShowDetailMessage(string? text)
    {
        DetailMessage.Text = text ?? "";
        DetailMessage.Visibility = Vis.Of(text != null);
    }

    private async Task<T?> RunBusy<T>(Func<Task<T>> f) where T : class
    {
        Busy.Visibility = Visibility.Visible;
        try { return await f(); }
        catch (Exception ex) { ShowDetailMessage(ex.Message); return null; }
        finally { Busy.Visibility = Visibility.Collapsed; }
    }

    // ---- Obsah

    private async Task BrowseAsync(string path)
    {
        if (_job == null || _snap == null) return;
        _browsePath = path.Trim('/');
        BrowsePathText.Text = System.IO.Path.GetFileName(_job.SourcePath.TrimEnd('\\')) + (_browsePath.Length > 0 ? "  ›  " + _browsePath.Replace("/", "  ›  ") : "");
        UpButton.IsEnabled = _browsePath.Length > 0;
        var snapId = _snap.Id;
        var items = await RunBusy(() => State.Api.BrowseAsync(_job.Id, _targetId, snapId, _browsePath));
        if (items == null || _snap?.Id != snapId) return; // user picked another version meanwhile
        Tree.ItemsSource = new ObservableCollection<TreeNodeVM>(items.Select(ToNode));
        if (items.Count == 0) ShowDetailMessage("Složka je prázdná.");
    }

    private static TreeNodeVM ToNode(BrowseItem b)
    {
        var n = new TreeNodeVM
        {
            Name = b.Name, Path = b.Path, IsDirectory = b.IsDirectory,
            Info = b.IsDirectory ? (b.Size > 0 ? Fmt.Bytes(b.Size) : "") : $"{Fmt.Bytes(b.Size)}" + (b.ModifiedUtc != null ? $"  ·  {Fmt.Full(b.ModifiedUtc)}" : ""),
        };
        if (b.IsDirectory) n.Children.Add(new TreeNodeVM { Name = "Načítám…", IsPlaceholder = true });
        return n;
    }

    private async void Tree_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not System.Windows.Controls.TreeViewItem { DataContext: TreeNodeVM node } || node.Loaded || !node.IsDirectory || _job == null || _snap == null) return;
        node.Loaded = true;
        try
        {
            var items = await State.Api.BrowseAsync(_job.Id, _targetId, _snap.Id, node.Path);
            node.Children.Clear();
            foreach (var i in items) node.Children.Add(ToNode(i));
            if (items.Count == 0) node.Children.Add(new TreeNodeVM { Name = "(prázdná složka)", IsPlaceholder = true });
        }
        catch (Exception ex)
        {
            node.Loaded = false;
            node.Children.Clear();
            node.Children.Add(new TreeNodeVM { Name = "Chyba: " + ex.Message, IsPlaceholder = true });
        }
    }

    private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (Tree.SelectedItem is TreeNodeVM { IsPlaceholder: false } n) SetSelection((n.Path, n.IsDirectory, null));
    }

    private async void Tree_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Tree.SelectedItem is TreeNodeVM { IsDirectory: true, IsPlaceholder: false } n) { await BrowseAsync(n.Path); e.Handled = true; }
        else if (Tree.SelectedItem is TreeNodeVM { IsDirectory: false } f) { HistoryPathBox.Text = f.Path; Tabs.SelectedIndex = 3; await LoadHistoryAsync(f.Path); }
    }

    private async void Up_Click(object sender, RoutedEventArgs e)
    {
        var i = _browsePath.LastIndexOf('/');
        await BrowseAsync(i < 0 ? "" : _browsePath[..i]);
    }

    // ---- Hledat

    private async void Search_Click(object sender, RoutedEventArgs e) => await SearchAsync();
    private async void SearchBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) await SearchAsync(); }

    private bool SearchAllVersions => SearchAll.IsChecked == true && _job?.Mode != BackupMode.Mirror;

    private string SearchHint() => SearchAllVersions
        ? "Hledá v názvech souborů a složek ve všech verzích – najde i to, co už jsi smazal, a řekne kdy. Můžeš použít * a ?."
        : "Hledá ve vybrané verzi. Můžeš použít * a ?.";

    private void SearchScope_Changed(object sender, RoutedEventArgs e)
    {
        if (SearchInfo == null) return;
        SearchList.ItemsSource = null;
        SearchInfo.Text = SearchHint();
    }

    /// <summary>Screenshot mode / deep links: run a search.</summary>
    public Task SearchFor(string query, bool allVersions = true)
    {
        Tabs.SelectedIndex = 1;
        (allVersions ? SearchAll : SearchOne).IsChecked = true;
        SearchBox.Text = query;
        return SearchAsync();
    }

    private async Task SearchAsync()
    {
        if (_job == null || _snap == null) return;
        var q = SearchBox.Text.Trim();
        if (q.Length == 0) return;
        if (SearchAllVersions) { await SearchHistoryAsync(q); return; }
        var res = await RunBusy(() => State.Api.SearchAsync(_job.Id, _targetId, _snap.Id, q));
        if (res == null) return;
        SearchList.ItemsSource = res.Select(b => new FileRowVM
        {
            Name = b.Name, Path = b.Path, IsDirectory = b.IsDirectory,
            Sub = System.IO.Path.GetDirectoryName(b.Path.Replace('/', '\\')) is { Length: > 0 } d ? d : "(kořen zálohy)",
            Right = Fmt.Bytes(b.Size) + (b.ModifiedUtc != null ? "  ·  " + Fmt.Full(b.ModifiedUtc) : ""),
            Symbol = b.IsDirectory ? SymbolRegular.Folder24 : FileIcons.Of(b.Name),
            IconBrush = b.IsDirectory ? Brushes2.Folder : Brushes2.Res("TextFillColorSecondaryBrush"),
        }).ToList();
        SearchInfo.Text = res.Count == 0 ? $"Nic nenalezeno pro „{q}“." : res.Count >= 500 ? "Zobrazeno prvních 500 výsledků – upřesni hledání." : $"Nalezeno: {Fmt.Files(res.Count)}";
    }

    private async Task SearchHistoryAsync(string q)
    {
        if (_job == null) return;
        SearchList.ItemsSource = null;
        SearchInfo.Text = "Procházím všechny verze… (u velkých záloh to chvíli trvá)";
        var jobId = _job.Id;
        var res = await RunBusy(() => State.Api.SearchHistoryAsync(jobId, _targetId, q));
        if (res == null || _job?.Id != jobId) { SearchInfo.Text = SearchHint(); return; }
        SearchList.ItemsSource = res.Select(h =>
        {
            var folder = System.IO.Path.GetDirectoryName(h.Path.Replace('/', '\\')) is { Length: > 0 } d ? d : "(kořen zálohy)";
            string status = h.ExistsInLatest
                ? $"Existuje  ·  ve {Fmt.Count(h.VersionCount, "verzi", "verzích", "verzích")}" + (h.ChangeCount > 0 ? $", {Fmt.Count(h.ChangeCount, "změna", "změny", "změn")}" : "")
                : $"Smazáno {Fmt.When(h.DeletedUtc ?? h.LastSeenUtc)}  ·  naposledy ve verzi z {Fmt.When(h.LastSeenUtc)}";
            return new FileRowVM
            {
                Name = h.Name,
                Path = h.Path,
                IsDirectory = h.IsDirectory,
                SnapshotId = h.LastSnapshotId,
                From = h.ExistsInLatest ? $"z verze {Fmt.When(h.LastSeenUtc)}" : $"z verze {Fmt.When(h.LastSeenUtc)}, poslední kde ještě byl{(h.IsDirectory ? "a" : "")}",
                Sub = status + "  ·  " + folder,
                Right = Fmt.Bytes(h.Size),
                Symbol = h.IsDirectory ? SymbolRegular.Folder24 : FileIcons.Of(h.Name),
                IconBrush = !h.ExistsInLatest ? Brushes2.Res("SystemFillColorCriticalBrush") : h.IsDirectory ? Brushes2.Folder : Brushes2.Res("TextFillColorSecondaryBrush"),
            };
        }).ToList();
        int deleted = res.Count(h => !h.ExistsInLatest);
        SearchInfo.Text = res.Count == 0 ? $"„{q}“ není v žádné verzi."
            : (res.Count >= 500 ? "Zobrazeno prvních 500 výsledků – upřesni hledání. " : $"Nalezeno: {res.Count}" + (deleted > 0 ? $", z toho smazané: {deleted} (nahoře, červeně). " : ". "))
              + "Klikni a dej Obnovit vybrané, nebo dvojklikem otevři verzi, kde ještě byl.";
    }

    private async void SearchList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SearchList.SelectedItem is FileRowVM { SnapshotId: not null } f) await OpenInVersionAsync(f);
    }

    /// <summary>Selects the version a search hit comes from and shows it there (folder → content, file → its history).</summary>
    private async Task OpenInVersionAsync(FileRowVM f)
    {
        if (_allSnaps.All(s => s.Id != f.SnapshotId)) return;
        if (SnapshotList.ItemsSource is IEnumerable<SnapshotVM> shown && shown.All(v => v.S.Id != f.SnapshotId))
            OnlyChangedBox.IsChecked = false; // make sure the version is in the list
        var vm = (SnapshotList.ItemsSource as IEnumerable<SnapshotVM>)?.FirstOrDefault(v => v.S.Id == f.SnapshotId);
        if (vm == null) return;
        if (f.IsDirectory)
        {
            _browsePath = f.Path;
            Tabs.SelectedIndex = 0;
            if (SnapshotList.SelectedItem == vm) { Tree.ItemsSource = null; await BrowseAsync(f.Path); }
            else SnapshotList.SelectedItem = vm; // reloads the content of that version at _browsePath
        }
        else
        {
            HistoryPathBox.Text = f.Path;
            SnapshotList.SelectedItem = vm;
            Tabs.SelectedIndex = 3;
            await LoadHistoryAsync(f.Path);
        }
        SnapshotList.ScrollIntoView(vm);
        SetSelection((f.Path, f.IsDirectory, f.SnapshotId), f.From);
    }

    // ---- Změny

    private async Task LoadChangesAsync()
    {
        if (_job == null || _snap == null) return;
        var res = await RunBusy(() => State.Api.ChangesAsync(_job.Id, _targetId, _snap.Id));
        if (res == null) return;
        ChAdded.Text = $"+ {res.Count(c => c.Kind == ChangeKind.Added)} přidáno";
        ChModified.Text = $"~ {res.Count(c => c.Kind == ChangeKind.Modified)} změněno";
        ChDeleted.Text = $"− {res.Count(c => c.Kind == ChangeKind.Deleted)} smazáno";
        // a deleted file is only in the previous version → restore it from there
        var idx = _allSnaps.FindIndex(s => s.Id == _snap.Id);
        var prev = idx >= 0 && idx + 1 < _allSnaps.Count ? _allSnaps[idx + 1] : null;
        ChangesList.ItemsSource = res.OrderBy(c => c.Kind).ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase).Select(c => new FileRowVM
        {
            Name = System.IO.Path.GetFileName(c.Path),
            Path = c.Path,
            SnapshotId = c.Kind == ChangeKind.Deleted ? prev?.Id : null,
            From = c.Kind == ChangeKind.Deleted && prev != null ? $"z verze {Fmt.When(prev.CreatedUtc)}, před smazáním" : null,
            Sub = (c.Kind switch { ChangeKind.Added => "Přidáno", ChangeKind.Modified => "Změněno", _ => "Smazáno" })
                  + (System.IO.Path.GetDirectoryName(c.Path.Replace('/', '\\')) is { Length: > 0 } d ? "  ·  " + d : ""),
            Right = c.Kind == ChangeKind.Modified && c.PreviousSize is { } p ? $"{Fmt.Bytes(p)} → {Fmt.Bytes(c.Size)}" : Fmt.Bytes(c.Size),
            Symbol = c.Kind switch { ChangeKind.Added => SymbolRegular.AddCircle24, ChangeKind.Modified => SymbolRegular.Edit24, _ => SymbolRegular.Delete24 },
            IconBrush = Brushes2.Res(c.Kind switch { ChangeKind.Added => "SystemFillColorSuccessBrush", ChangeKind.Modified => "AccentTextFillColorPrimaryBrush", _ => "SystemFillColorCriticalBrush" }),
        }).ToList();
        if (res.Count == 0) ShowDetailMessage("V této verzi se nic nezměnilo.");
    }

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if ((sender as ListBox)?.SelectedItem is FileRowVM f)
        {
            SetSelection((f.Path, f.IsDirectory, f.SnapshotId), f.From);
            if (!f.IsDirectory) HistoryPathBox.Text = f.Path;
        }
    }

    // ---- Historie souboru

    private async void ShowHistory_Click(object sender, RoutedEventArgs e) => await LoadHistoryAsync(HistoryPathBox.Text);
    private async void HistoryPathBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) await LoadHistoryAsync(HistoryPathBox.Text); }

    private async Task LoadHistoryAsync(string path)
    {
        path = path.Trim().Replace('\\', '/').Trim('/');
        if (_job == null || path.Length == 0) return;
        if (_job.Mode == BackupMode.Mirror) { HistoryInfo.Text = "Zrcadlo uchovává jen poslední verzi každého souboru."; return; }
        HistoryInfo.Text = "Hledám všechny verze… (u velkých záloh to chvíli trvá)";
        VersionList.ItemsSource = null;
        var res = await RunBusy(() => State.Api.HistoryAsync(_job.Id, _targetId, path));
        if (res == null) { HistoryInfo.Text = ""; return; }
        var changed = res.Count(v => v.Changed);
        HistoryInfo.Text = res.Count == 0 ? $"„{path}“ v žádné verzi není."
            : $"{System.IO.Path.GetFileName(path)}: v {Fmt.Count(res.Count, "verzi", "verzích", "verzích")}, z toho {Fmt.Count(changed, "změna", "změny", "změn")}. Vyber verzi a obnov ji.";
        VersionList.ItemsSource = res.OrderByDescending(v => v.SnapshotUtc).Select(v => new VersionVM
        {
            V = v,
            Title = "Záloha " + Fmt.When(v.SnapshotUtc),
            Sub = v.Changed ? $"Upraveno {Fmt.Full(v.ModifiedUtc)}" : "Beze změny oproti předchozí verzi",
            Size = Fmt.Bytes(v.Size),
            Symbol = v.Changed ? SymbolRegular.DocumentEdit24 : SymbolRegular.Document24,
            IconBrush = Brushes2.Res(v.Changed ? "AccentTextFillColorPrimaryBrush" : "TextFillColorTertiaryBrush"),
        }).ToList();
        _historyPath = path;
    }

    private string _historyPath = "";

    private void VersionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VersionList.SelectedItem is VersionVM v) SetSelection((_historyPath, false, v.V.SnapshotId), "verze z " + Fmt.When(v.V.SnapshotUtc));
    }

    // ------------------------------------------------------------------ restore

    private void SetSelection((string path, bool dir, string? snapshotId)? sel, string? from = null)
    {
        _selection = sel;
        RestoreButton.IsEnabled = sel != null && _job != null;
        RestoreAllButton.IsEnabled = _snap != null;
        RestoreWhat.Text = sel is { } s
            ? $"Obnovit {(s.dir ? "složku" : "soubor")} „{s.path}“" + (from != null ? $" ({from})" : _snap != null ? $" z verze {Fmt.When(_snap.CreatedUtc)}" : "")
            : _snap != null ? $"Obnova z verze {Fmt.When(_snap.CreatedUtc)} – vyber soubor nebo složku, nebo obnov celou verzi" : "Vyber verzi";
    }

    private void Dest_Changed(object sender, RoutedEventArgs e)
    {
        if (PickDest == null) return;
        PickDest.IsEnabled = ToFolder.IsChecked == true;
        DestText.Text = ToFolder.IsChecked == true ? (_destination ?? "nevybráno") : "";
    }

    private void PickDest_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Kam obnovit soubory" };
        if (dlg.ShowDialog(Window.GetWindow(this)) == true) { _destination = dlg.FolderName; DestText.Text = _destination; }
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (_selection is not { } sel || _job == null || _snap == null) return;
        await RestoreAsync(sel.snapshotId ?? _snap.Id, new List<string> { sel.path }, $"„{sel.path}“");
    }

    private async void RestoreAll_Click(object sender, RoutedEventArgs e)
    {
        if (_job == null || _snap == null) return;
        await RestoreAsync(_snap.Id, new List<string>(), $"celou zálohu „{_job.Name}“ z {Fmt.When(_snap.CreatedUtc)}");
    }

    private async Task RestoreAsync(string snapshotId, List<string> paths, string what)
    {
        if (_job == null) return;
        string? dest = null;
        if (ToFolder.IsChecked == true)
        {
            if (_destination == null) { Shell.ShowMessage("Vyber složku, kam se má obnovovat.", InfoBarSeverity.Warning); return; }
            dest = _destination;
        }
        var conflict = ConflictBox.SelectedItem is ComboBoxItem { Tag: string t } && Enum.TryParse<RestoreConflict>(t, out var c) ? c : RestoreConflict.KeepBoth;
        var where = dest ?? _job.SourcePath;
        var conflictText = conflict switch
        {
            RestoreConflict.Overwrite => "Existující soubory budou PŘEPSÁNY.",
            RestoreConflict.Skip => "Existující soubory se přeskočí.",
            _ => "Když soubor už existuje, obnovená verze se uloží vedle něj s datem v názvu.",
        };
        if (!await Shell.ConfirmAsync("Obnovit " + what + "?", $"Cíl: {where}\n{conflictText}", "Obnovit")) return;
        await Shell.Try(async () =>
        {
            await State.Api.RestoreAsync(new RestoreRequest { JobId = _job.Id, TargetId = _targetId, SnapshotId = snapshotId, Paths = paths, Destination = dest, Conflict = conflict });
            await State.RefreshAsync();
        }, "Obnova běží na pozadí – průběh vidíš vlevo nahoře. Výsledek najdeš v historii běhů.");
    }
}

using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Tray.Services;
using Wpf.Ui.Controls;

namespace TimeVault.Tray.Pages;

public sealed class TargetCardVM : Observable
{
    private string _name = "", _kind = "", _desc = "", _usedBy = "", _onlineText = "", _used = "", _free = "", _noSpace = "", _limit = "",
        _testText = "", _testStatus = "none";
    private Brush _onlineBrush = Brushes.Gray;
    private double _fraction;
    private bool _hasSpace, _testing, _tested, _canTest = true;
    private SymbolRegular _symbol;

    public string Id { get; init; } = "";
    public string Name { get => _name; set => Set(ref _name, value); }
    public SymbolRegular Symbol { get => _symbol; set => Set(ref _symbol, value); }
    public string KindText { get => _kind; set => Set(ref _kind, value); }
    public string Description { get => _desc; set => Set(ref _desc, value); }
    public string UsedBy { get => _usedBy; set => Set(ref _usedBy, value); }
    public string OnlineText { get => _onlineText; set => Set(ref _onlineText, value); }
    public Brush OnlineBrush { get => _onlineBrush; set => Set(ref _onlineBrush, value); }
    public string LimitText { get => _limit; set { if (Set(ref _limit, value)) Raise(nameof(LimitVisibility)); } }
    public Visibility LimitVisibility => Vis.Of(_limit.Length > 0);
    public string UsedText { get => _used; set => Set(ref _used, value); }
    public string FreeText { get => _free; set => Set(ref _free, value); }
    public double Fraction { get => _fraction; set => Set(ref _fraction, value); }
    public bool HasSpace { get => _hasSpace; set { if (Set(ref _hasSpace, value)) { Raise(nameof(SpaceVisibility)); Raise(nameof(NoSpaceVisibility)); } } }
    public Visibility SpaceVisibility => Vis.Of(_hasSpace);
    public Visibility NoSpaceVisibility => Vis.Of(!_hasSpace && _noSpace.Length > 0);
    public string NoSpaceText { get => _noSpace; set { if (Set(ref _noSpace, value)) Raise(nameof(NoSpaceVisibility)); } }

    public bool CanTest { get => _canTest; set => Set(ref _canTest, value); }
    public bool Testing { get => _testing; set { if (Set(ref _testing, value)) { Raise(nameof(TestingVisibility)); Raise(nameof(TestDoneVisibility)); Raise(nameof(TestVisibility)); } } }
    public bool Tested { get => _tested; set { if (Set(ref _tested, value)) Raise(nameof(TestVisibility)); } }
    public Visibility TestVisibility => Vis.Of(_testing || _tested);
    public Visibility TestingVisibility => Vis.Of(_testing);
    public Visibility TestDoneVisibility => Vis.Of(!_testing);
    public string TestText { get => _testText; set => Set(ref _testText, value); }
    public string TestStatus { get => _testStatus; set => Set(ref _testStatus, value); }

    public void Update(AppState app, BackupTarget t)
    {
        Name = t.Name;
        Symbol = TargetIcons.Of(t.Kind);
        KindText = Fmt.TargetKindName(t.Kind);
        Description = Describe(t);
        var jobs = (app.Config?.Jobs ?? new()).Where(j => j.TargetIds.Contains(t.Id)).Select(j => j.Name).ToList();
        UsedBy = jobs.Count == 0 ? "zatím žádná záloha" : string.Join(", ", jobs);
        var online = app.Online ? app.TargetOnline(t.Id) : null;
        (OnlineText, OnlineBrush) = online switch
        {
            true => (t.Kind == TargetKind.ExternalDrive ? "Připojen" : "Dostupný", Brushes2.Res("SystemFillColorSuccessBrush")),
            false => (t.Kind == TargetKind.ExternalDrive ? "Nepřipojen" : "Nedostupný", Brushes2.Res("SystemFillColorCriticalBrush")),
            _ => ("Stav neznámý", Brushes2.Res("TextFillColorTertiaryBrush")),
        };
        var viaAlt = app.Status?.Jobs.SelectMany(j => j.Targets).Where(x => x.TargetId == t.Id && x.LastSuccessUtc != null)
            .OrderByDescending(x => x.LastSuccessUtc).FirstOrDefault()?.LastAddressUsed;
        if (online == true && viaAlt != null) OnlineText = "Dostupný přes záložní adresu";
        LimitText = t.BandwidthLimitKBps > 0 ? $"max. {Fmt.Bytes(t.BandwidthLimitKBps * 1024L)}/s" : "";
        var used = app.TargetUsed(t.Id);
        var (free, total) = app.TargetSpace(t.Id);
        UsedText = Fmt.Bytes(used);
        if (free is { } f && total is { } tot && tot > 0)
        {
            HasSpace = true;
            FreeText = $"volno {Fmt.Bytes(f)} z {Fmt.Bytes(tot)}";
            Fraction = Math.Clamp((double)(tot - f) / tot, 0, 1);
        }
        else
        {
            HasSpace = false;
            NoSpaceText = used > 0 ? $"TimeVault zabírá {Fmt.Bytes(used)} · volné místo cíl nehlásí" : "Volné místo se zjistí při první záloze.";
        }
        CanTest = app.Online;
    }

    /// <summary>Like BackupTarget.Describe(), but hides user names and shows the drive label nicely.</summary>
    public static string Describe(BackupTarget t)
    {
        string d;
        try { d = t.Describe(); }
        catch { d = t.Path; }
        if (t.SupportsAlternates && t.AlternateAddresses.Count > 0)
            d += t.AlternateAddresses.Count == 1 ? $"  ·  záložní: {t.AlternateAddresses[0]}" : $"  ·  +{t.AlternateAddresses.Count} záložní adresy";
        return d;
    }
}

/// <summary>Cíle: all backup targets as cards (kind, availability, space, which jobs use them).</summary>
public partial class TargetsPage : UserControl, IPage
{
    private readonly ObservableCollection<TargetCardVM> _cards = new();
    private AppState State => App.State;
    private static MainWindow Shell => MainWindow.Instance!;

    public TargetsPage()
    {
        InitializeComponent();
        Cards.ItemsSource = _cards;
        Loaded += (_, _) => { State.Changed += Refresh; State.ConfigChanged += Refresh; Refresh(); };
        Unloaded += (_, _) => { State.Changed -= Refresh; State.ConfigChanged -= Refresh; };
        Refresh();
    }

    public void OnNavigatedTo() => Refresh();

    private void Refresh()
    {
        var targets = State.Config?.Targets ?? new List<BackupTarget>();
        for (int i = 0; i < targets.Count; i++)
        {
            var id = targets[i].Id;
            var idx = -1;
            for (int k = i; k < _cards.Count; k++) if (_cards[k].Id == id) { idx = k; break; }
            if (idx < 0) _cards.Insert(i, new TargetCardVM { Id = id });
            else if (idx != i) _cards.Move(idx, i);
            _cards[i].Update(State, targets[i]);
        }
        while (_cards.Count > targets.Count) _cards.RemoveAt(_cards.Count - 1);
        EmptyState.Visibility = Vis.Of(State.Config != null && targets.Count == 0);
        OfflineState.Visibility = Vis.Of(State.Config == null && !State.Online);
        AddButton.IsEnabled = State.Online;
    }

    private static string IdOf(object sender) => (sender as FrameworkElement)?.Tag as string ?? "";

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (!State.Online) { Shell.ShowMessage("Služba TimeVault neběží – cíle teď nejde měnit."); return; }
        var n = State.Config?.Targets.Count ?? 0;
        Shell.ShowEditor(new TargetEditorPage(new BackupTarget { Name = n == 0 ? "Síťový disk" : $"Cíl {n + 1}" }, true));
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        var t = State.Target(IdOf(sender));
        if (t == null) return;
        Shell.ShowEditor(new TargetEditorPage(Json.Clone(t), false));
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        var id = IdOf(sender);
        var t = State.Target(id);
        var card = _cards.FirstOrDefault(c => c.Id == id);
        if (t == null || card == null || card.Testing) return;
        card.Testing = true;
        card.TestText = "Zkouším se připojit…";
        try
        {
            var msg = await State.Api.TestTargetAsync(Json.Clone(t));
            card.TestStatus = "ok";
            card.TestText = string.IsNullOrWhiteSpace(msg) ? "Připojení funguje." : msg;
        }
        catch (Exception ex)
        {
            card.TestStatus = "err";
            card.TestText = ex.Message;
        }
        finally { card.Testing = false; card.Tested = true; }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var id = IdOf(sender);
        var t = State.Target(id);
        if (t == null) return;
        var users = (State.Config?.Jobs ?? new()).Where(j => j.TargetIds.Contains(id)).Select(j => $"„{j.Name}“").ToList();
        if (users.Count > 0)
        {
            Shell.ShowMessage($"Cíl „{t.Name}“ používá {(users.Count == 1 ? "záloha" : "zálohy")} {string.Join(", ", users)}. Nejdřív ho v {(users.Count == 1 ? "ní" : "nich")} odeber.", InfoBarSeverity.Warning, "Cíl se používá");
            return;
        }
        if (!await Shell.ConfirmAsync($"Odebrat cíl „{t.Name}“?", "Data, která už na cíli jsou, zůstanou zachovaná – TimeVault na ně jen přestane ukládat.", "Odebrat")) return;
        var cfg = State.EditableConfig();
        cfg.Targets.RemoveAll(x => x.Id == id);
        await Shell.Try(() => State.SaveConfigAsync(cfg), $"Cíl „{t.Name}“ byl odebrán.");
    }
}

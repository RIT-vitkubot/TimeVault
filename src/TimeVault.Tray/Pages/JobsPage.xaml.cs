using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using TimeVault.Core.Config;
using TimeVault.Tray.Services;
using Wpf.Ui.Controls;

namespace TimeVault.Tray.Pages;

public partial class JobsPage : UserControl, IPage
{
    private readonly ObservableCollection<JobCardVM> _cards = new();
    private AppState State => App.State;
    private static MainWindow Shell => MainWindow.Instance!;

    public JobsPage()
    {
        InitializeComponent();
        Cards.ItemsSource = _cards;
        Loaded += (_, _) => { State.Changed += Refresh; State.ConfigChanged += Refresh; Refresh(); };
        Unloaded += (_, _) => { State.Changed -= Refresh; State.ConfigChanged -= Refresh; };
    }

    public void OnNavigatedTo() => Refresh();

    private void Refresh()
    {
        JobCardVM.Sync(_cards, State);
        EmptyState.Visibility = Vis.Of(State.Config != null && State.Config.Jobs.Count == 0);
        OfflineState.Visibility = Vis.Of(State.Config == null && !State.Online);
    }

    private static string? IdOf(object sender) =>
        sender is FrameworkElement fe ? fe.Tag as string ?? (fe.DataContext as JobCardVM)?.Id : null;

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (State.Config == null) { Shell.ShowMessage("Konfigurace není načtená – běží služba TimeVault?"); return; }
        if (State.Config.Targets.Count == 0)
        {
            Shell.ShowMessage("Nejdřív přidej cíl – místo, kam se bude zálohovat (síťový disk, USB disk, cloud…).", InfoBarSeverity.Informational, "Chybí cíl");
            Shell.Navigate("targets");
            return;
        }
        var job = new BackupJob { Mode = BackupMode.Timeline, TargetIds = { State.Config.Targets[0].Id } };
        job.Name = "";
        Shell.ShowEditor(new JobEditorPage(job, true));
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        var job = State.Job(IdOf(sender));
        if (job != null) Shell.ShowEditor(new JobEditorPage(Json.Clone(job), false));
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (IdOf(sender) is { } id)
            await Shell.Try(async () => { await State.Api.RunNowAsync(id); await State.RefreshAsync(); }, $"Záloha „{State.JobName(id)}“ byla spuštěna.");
    }

    private async void RunTagged_Click(object sender, RoutedEventArgs e)
    {
        if (IdOf(sender) is not { } id) return;
        var tag = await Shell.PromptAsync("Zálohovat s popiskem",
            "Popisek se zobrazí na časové lince, takže tuhle verzi později snadno najdeš.", "např. před přeinstalací Windows", "Zálohovat");
        if (tag == null) return;
        await Shell.Try(async () => { await State.Api.RunNowAsync(id, tag); await State.RefreshAsync(); }, $"Záloha „{State.JobName(id)}“ byla spuštěna.");
    }

    private async void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (IdOf(sender) is { } id)
            await Shell.Try(async () => { await State.Api.CancelAsync(id); await State.RefreshAsync(); }, "Záloha se ruší…");
    }

    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        if (IdOf(sender) is { } id)
            await Shell.Try(async () => { await State.Api.VerifyAsync(id); await State.RefreshAsync(); },
                $"Kontrola dat zálohy „{State.JobName(id)}“ byla spuštěna. Výsledek najdeš v historii běhů.");
    }

    private void Timeline_Click(object sender, RoutedEventArgs e)
    {
        if (IdOf(sender) is not { } id) return;
        Shell.Navigate("timeline");
        Shell.Timeline.SelectJob(id);
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { ContextMenu: { } menu } fe)
        {
            menu.DataContext = fe.DataContext;
            foreach (var item in menu.Items.OfType<System.Windows.Controls.MenuItem>()) item.Tag = IdOf(fe);
            menu.PlacementTarget = fe;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (State.Job(IdOf(sender)) is not { } job) return;
        if (!await Shell.ConfirmAsync($"Smazat zálohu „{job.Name}“?",
                "Smaže se jen nastavení. Data, která už jsou na cílech uložená, zůstanou a můžeš je smazat ručně.", "Smazat")) return;
        var cfg = State.EditableConfig();
        cfg.Jobs.RemoveAll(j => j.Id == job.Id);
        await Shell.Try(() => State.SaveConfigAsync(cfg), $"Záloha „{job.Name}“ byla odstraněna.");
    }
}

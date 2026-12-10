using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;
using TimeVault.Core.Config;
using TimeVault.Tray.Services;
using Wpf.Ui.Controls;

namespace TimeVault.Tray.Pages;

public sealed class TargetChoice : Observable
{
    private bool _selected;
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public SymbolRegular Symbol { get; init; }
    public bool Selected { get => _selected; set => Set(ref _selected, value); }
}

/// <summary>Job editor with all options, grouped like Windows 11 Settings.</summary>
public partial class JobEditorPage : UserControl
{
    private readonly BackupJob _job;
    private readonly bool _isNew;
    private readonly bool _canChangeEncryption;
    private readonly List<TargetChoice> _targets;
    private AppState State => App.State;
    private static MainWindow Shell => MainWindow.Instance!;

    public JobEditorPage(BackupJob job, bool isNew)
    {
        _job = job;
        _isNew = isNew;
        InitializeComponent();

        var st = State.StateOf(job.Id);
        _canChangeEncryption = isNew || st == null || (st.LastAttemptUtc == null && st.Targets.All(t => t.SnapshotCount == 0));

        _targets = (State.Config?.Targets ?? new()).Select(t => new TargetChoice
        {
            Id = t.Id, Name = t.Name, Description = t.Describe(), Symbol = TargetIcons.Of(t.Kind), Selected = job.TargetIds.Contains(t.Id),
        }).ToList();
        TargetList.ItemsSource = _targets;
        Load();
    }

    // ------------------------------------------------------------------ load

    private void Load()
    {
        var j = _job;
        TitleText.Text = _isNew ? "Nová záloha" : j.Name;
        NameBox.Text = j.Name;
        SourceBox.Text = j.SourcePath;
        SubfolderBox.Text = j.TargetSubfolder;
        SubfolderBox.PlaceholderText = string.IsNullOrWhiteSpace(j.Name) ? "podle názvu zálohy" : j.EffectiveSubfolder;
        EnabledSwitch.IsChecked = j.Enabled;

        ModeTimeline.IsChecked = j.Mode == BackupMode.Timeline;
        ModeMirror.IsChecked = j.Mode == BackupMode.Mirror;

        var r = j.Retention;
        KeepLastBox.Value = Math.Max(1, r.KeepLast);
        KeepHourlyBox.Value = r.KeepHourly; KeepDailyBox.Value = r.KeepDaily; KeepWeeklyBox.Value = r.KeepWeekly;
        KeepMonthlyBox.Value = r.KeepMonthly; KeepYearlyBox.Value = r.KeepYearly; MaxAgeBox.Value = r.MaxAgeDays;
        AdvancedRetention.IsChecked = r.IsAdvanced || r.MaxAgeDays > 0;

        MirrorDeleteBox.SelectedItem = MirrorDeleteBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == j.MirrorDeleteMode.ToString());
        ArchiveDaysBox.Value = j.MirrorArchiveDays;

        EncryptSwitch.IsChecked = j.Encryption.Enabled;
        EncryptSwitch.IsEnabled = _canChangeEncryption;
        ChangePasswordButton.Visibility = Vis.Of(!_canChangeEncryption && j.Encryption.Enabled);
        if (_canChangeEncryption)
            PasswordHint.Text = j.Encryption.HasPassword ? "Heslo je uložené. Vyplň ho jen, pokud ho chceš nastavit jinak." : "Zvol heslo (aspoň 8 znaků) a zadej ho dvakrát.";
        else if (j.Encryption.Enabled)
            PasswordHint.Text = "Záloha je zašifrovaná. Heslo můžeš změnit – na všech cílech se přešifruje klíč zálohy, data zůstanou.";
        else
            EncryptRow.Description = "Šifrování jde zapnout jen u nové zálohy. Pokud ho chceš, vytvoř novou zálohu (stávající data zůstanou).";

        var s = j.Schedule;
        ScheduleKindBox.SelectedItem = ScheduleKindBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == s.Kind.ToString());
        IntervalBox.Value = s.IntervalMinutes;
        TimeBox.Text = s.TimeOfDay;
        foreach (var (tb, day) in DayToggles()) tb.IsChecked = s.Days.Contains(day);
        RunMissedSwitch.IsChecked = s.RunMissed;

        var c = j.Conditions;
        AcSwitch.IsChecked = c.OnlyOnAcPower;
        BatteryBox.Value = c.MinBatteryPercent;
        WindowSwitch.IsChecked = c.UseTimeWindow;
        WindowFromBox.Text = c.WindowFrom; WindowToBox.Text = c.WindowTo;
        ProcessesBox.Text = string.Join(", ", c.BlockingProcesses);
        IdleBox.Value = c.MinIdleMinutes;
        MeteredSwitch.IsChecked = c.SkipOnMeteredNetwork;
        SkipNoChangesSwitch.IsChecked = c.SkipIfNoChanges;

        ExcludesBox.Text = string.Join(Environment.NewLine, j.Excludes);
        MaxSizeBox.Value = j.MaxFileSizeMB;

        VssSwitch.IsChecked = j.UseShadowCopy;
        VerifyDaysBox.Value = j.VerifyEveryDays;
        FullCheckDaysBox.Value = j.FullCheckEveryDays;
        VerifyPercentBox.Value = j.VerifyReadPercent;
        PreBox.Text = j.PreCommand ?? "";
        PostBox.Text = j.PostCommand ?? "";

        UpdateVisibility();
    }

    private IEnumerable<(ToggleButton, DayOfWeek)> DayToggles() => new[]
    {
        (D1, DayOfWeek.Monday), (D2, DayOfWeek.Tuesday), (D3, DayOfWeek.Wednesday), (D4, DayOfWeek.Thursday),
        (D5, DayOfWeek.Friday), (D6, DayOfWeek.Saturday), (D0, DayOfWeek.Sunday),
    };

    private ScheduleKind SelectedSchedule =>
        ScheduleKindBox?.SelectedItem is ComboBoxItem { Tag: string t } && Enum.TryParse<ScheduleKind>(t, out var k) ? k : ScheduleKind.Daily;

    private void UpdateVisibility()
    {
        if (!IsInitializedFully) return;
        var timeline = ModeTimeline.IsChecked == true;
        TimelinePanel.Visibility = Vis.Of(timeline);
        MirrorPanel.Visibility = Vis.Of(!timeline);
        EncryptionSection.Visibility = Vis.Of(timeline);
        SkipNoChangesRow.Visibility = Vis.Of(timeline);
        GfsGrid.Visibility = Vis.Of(AdvancedRetention.IsChecked == true);
        ArchiveDaysRow.Visibility = Vis.Of(MirrorDeleteBox.SelectedItem is ComboBoxItem { Tag: "Archive" });
        PasswordPanel.Visibility = Vis.Of(EncryptSwitch.IsChecked == true);
        PasswordBox1.Parent.SetValue(VisibilityProperty, Vis.Of(_canChangeEncryption || _job.Encryption.Enabled));

        var k = SelectedSchedule;
        IntervalRow.Visibility = Vis.Of(k is ScheduleKind.Interval or ScheduleKind.OnTargetConnected);
        IntervalRow.Header = k == ScheduleKind.OnTargetConnected ? "Nejvýše jednou za" : "Interval";
        IntervalRow.Description = k == ScheduleKind.OnTargetConnected ? "Po připojení cíle zálohovat, pokud od poslední zálohy uplynulo aspoň tolik minut." : "Jak často zálohovat.";
        TimeRow.Visibility = Vis.Of(k is ScheduleKind.Daily or ScheduleKind.Weekly);
        DaysRow.Visibility = Vis.Of(k == ScheduleKind.Weekly);
        RunMissedRow.Visibility = Vis.Of(k is ScheduleKind.Daily or ScheduleKind.Weekly or ScheduleKind.Interval);
        ScheduleRow.Description = k switch
        {
            ScheduleKind.Manual => "Záloha poběží jen, když ji spustíš (z aplikace nebo z ikony).",
            ScheduleKind.OnTargetConnected => "Ideální pro USB disk: záloha se spustí, jakmile ho připojíš.",
            _ => "Podmínky níže můžou spuštění odložit.",
        };
    }

    private bool IsInitializedFully => KeepLastBox != null && GfsGrid != null && RunMissedRow != null && PasswordPanel != null;

    private void Mode_Changed(object sender, RoutedEventArgs e) => UpdateVisibility();
    private void AdvancedRetention_Changed(object sender, RoutedEventArgs e) => UpdateVisibility();
    private void MirrorDelete_Changed(object sender, SelectionChangedEventArgs e) => UpdateVisibility();
    private void Encrypt_Changed(object sender, RoutedEventArgs e) => UpdateVisibility();
    private void Schedule_Changed(object sender, SelectionChangedEventArgs e) => UpdateVisibility();

    // ------------------------------------------------------------------ actions

    private void PickSource_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Vyber složku, kterou chceš zálohovat" };
        if (Directory.Exists(SourceBox.Text)) dlg.InitialDirectory = SourceBox.Text;
        if (dlg.ShowDialog(Window.GetWindow(this)) == true)
        {
            SourceBox.Text = dlg.FolderName;
            if (string.IsNullOrWhiteSpace(NameBox.Text)) NameBox.Text = Path.GetFileName(dlg.FolderName.TrimEnd('\\')) is { Length: > 0 } n ? n : dlg.FolderName;
        }
    }

    private void ManageTargets_Click(object sender, RoutedEventArgs e) => Shell.Navigate("targets");

    private void Cancel_Click(object sender, RoutedEventArgs e) => Shell.CloseEditor("jobs");

    private void ShowError(string msg)
    {
        ErrorBar.Message = msg;
        ErrorBar.IsOpen = true;
        ErrorBar.Visibility = Visibility.Visible;
        ErrorBar.BringIntoView();
    }

    private static int Num(NumberBox nb) => (int)Math.Round(nb.Value ?? 0);

    private static bool ValidTime(string s) => TimeSpan.TryParseExact(s.Trim(), new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var t) && t.TotalHours < 24;

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var j = _job;
        j.Name = NameBox.Text.Trim();
        j.SourcePath = SourceBox.Text.Trim();
        j.TargetSubfolder = SubfolderBox.Text.Trim();
        j.Enabled = EnabledSwitch.IsChecked == true;
        j.TargetIds = _targets.Where(t => t.Selected).Select(t => t.Id).ToList();
        j.TargetId = null;
        j.Mode = ModeTimeline.IsChecked == true ? BackupMode.Timeline : BackupMode.Mirror;

        j.Retention.KeepLast = Math.Max(1, Num(KeepLastBox));
        if (AdvancedRetention.IsChecked == true)
        {
            j.Retention.KeepHourly = Num(KeepHourlyBox); j.Retention.KeepDaily = Num(KeepDailyBox); j.Retention.KeepWeekly = Num(KeepWeeklyBox);
            j.Retention.KeepMonthly = Num(KeepMonthlyBox); j.Retention.KeepYearly = Num(KeepYearlyBox); j.Retention.MaxAgeDays = Num(MaxAgeBox);
        }
        else
        {
            j.Retention.KeepHourly = j.Retention.KeepDaily = j.Retention.KeepWeekly = j.Retention.KeepMonthly = j.Retention.KeepYearly = j.Retention.MaxAgeDays = 0;
        }
        j.KeepSnapshots = null; j.KeepDays = null; j.MirrorDeletes = null;

        if (MirrorDeleteBox.SelectedItem is ComboBoxItem { Tag: string md } && Enum.TryParse<MirrorDeleteMode>(md, out var mdm)) j.MirrorDeleteMode = mdm;
        j.MirrorArchiveDays = Num(ArchiveDaysBox);

        j.Schedule.Kind = SelectedSchedule;
        j.Schedule.IntervalMinutes = Math.Max(5, Num(IntervalBox));
        j.Schedule.TimeOfDay = TimeBox.Text.Trim();
        j.Schedule.Days = DayToggles().Where(d => d.Item1.IsChecked == true).Select(d => d.Item2).ToList();
        j.Schedule.RunMissed = RunMissedSwitch.IsChecked == true;

        var c = j.Conditions;
        c.OnlyOnAcPower = AcSwitch.IsChecked == true;
        c.MinBatteryPercent = Math.Clamp(Num(BatteryBox), 0, 100);
        c.UseTimeWindow = WindowSwitch.IsChecked == true;
        c.WindowFrom = WindowFromBox.Text.Trim(); c.WindowTo = WindowToBox.Text.Trim();
        c.BlockingProcesses = ProcessesBox.Text.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p[..^4] : p).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        c.MinIdleMinutes = Num(IdleBox);
        c.SkipOnMeteredNetwork = MeteredSwitch.IsChecked == true;
        c.SkipIfNoChanges = SkipNoChangesSwitch.IsChecked == true;

        j.Excludes = ExcludesBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
        j.MaxFileSizeMB = Num(MaxSizeBox);
        j.UseShadowCopy = VssSwitch.IsChecked == true;
        j.VerifyEveryDays = Num(VerifyDaysBox);
        j.FullCheckEveryDays = Num(FullCheckDaysBox);
        j.VerifyReadPercent = Math.Clamp(Num(VerifyPercentBox), 0, 100);
        j.PreCommand = string.IsNullOrWhiteSpace(PreBox.Text) ? null : PreBox.Text.Trim();
        j.PostCommand = string.IsNullOrWhiteSpace(PostBox.Text) ? null : PostBox.Text.Trim();

        // ---- validation
        if (j.Name.Length == 0) { ShowError("Zadej název zálohy."); return; }
        if (j.SourcePath.Length == 0) { ShowError("Vyber složku, kterou chceš zálohovat."); return; }
        if (!State.Api.IsDemo && !Directory.Exists(j.SourcePath)) { ShowError($"Složka „{j.SourcePath}“ neexistuje."); return; }
        if (j.TargetIds.Count == 0) { ShowError("Vyber aspoň jeden cíl."); return; }
        if (j.Schedule.Kind is ScheduleKind.Daily or ScheduleKind.Weekly && !ValidTime(j.Schedule.TimeOfDay)) { ShowError("Čas zálohy zadej ve formátu 20:00."); return; }
        if (j.Schedule.Kind == ScheduleKind.Weekly && j.Schedule.Days.Count == 0) { ShowError("Vyber aspoň jeden den v týdnu."); return; }
        if (c.UseTimeWindow && (!ValidTime(c.WindowFrom) || !ValidTime(c.WindowTo))) { ShowError("Časové okno zadej ve formátu 22:00 – 06:00."); return; }
        var cfg = State.EditableConfig();
        if (cfg.Jobs.Any(x => x.Id != j.Id && x.Name.Equals(j.Name, StringComparison.OrdinalIgnoreCase))) { ShowError($"Záloha s názvem „{j.Name}“ už existuje."); return; }

        j.Encryption.Enabled = j.Mode == BackupMode.Timeline && EncryptSwitch.IsChecked == true;
        j.Encryption.NewPassword = null;
        if (j.Encryption.Enabled && _canChangeEncryption)
        {
            var p1 = PasswordBox1.Password ?? ""; var p2 = PasswordBox2.Password ?? "";
            if (p1.Length > 0 || !j.Encryption.HasPassword)
            {
                if (p1.Length < 8) { ShowError("Heslo pro šifrování musí mít aspoň 8 znaků."); return; }
                if (p1 != p2) { ShowError("Hesla se neshodují."); return; }
                j.Encryption.NewPassword = p1;
            }
        }

        var i = cfg.Jobs.FindIndex(x => x.Id == j.Id);
        if (i >= 0) cfg.Jobs[i] = j; else cfg.Jobs.Add(j);
        SaveButton.IsEnabled = false;
        try
        {
            await State.SaveConfigAsync(cfg);
            Shell.CloseEditor("jobs");
            Shell.ShowMessage($"Záloha „{j.Name}“ je uložená.", InfoBarSeverity.Success);
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { SaveButton.IsEnabled = true; j.Encryption.NewPassword = null; }
    }

    private async void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        var p1 = PasswordBox1.Password ?? ""; var p2 = PasswordBox2.Password ?? "";
        if (p1.Length < 8) { ShowError("Nové heslo musí mít aspoň 8 znaků."); return; }
        if (p1 != p2) { ShowError("Hesla se neshodují."); return; }
        if (!await Shell.ConfirmAsync("Změnit heslo zálohy?", "Klíč zálohy se na všech cílech přešifruje novým heslem. Staré heslo pak přestane fungovat.", "Změnit heslo")) return;
        ChangePasswordButton.IsEnabled = false;
        try
        {
            await State.Api.ChangeRepoPasswordAsync(_job.Id, p1);
            PasswordBox1.Password = ""; PasswordBox2.Password = "";
            Shell.ShowMessage("Heslo zálohy bylo změněno.", InfoBarSeverity.Success);
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { ChangePasswordButton.IsEnabled = true; }
    }
}

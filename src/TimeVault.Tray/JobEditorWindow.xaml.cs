using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using TimeVault.Core.Config;
using TimeVault.Core.Scheduling;

namespace TimeVault.Tray;

public partial class JobEditorWindow : Window
{
    public BackupJob Result { get; private set; }
    private readonly List<BackupTarget> _targets;

    public JobEditorWindow(BackupJob job, List<BackupTarget> targets)
    {
        InitializeComponent();
        Result = job;
        _targets = targets;
        TargetCombo.ItemsSource = targets;
        Load(job);
    }

    private void Load(BackupJob j)
    {
        NameBox.Text = j.Name;
        SourceBox.Text = j.SourcePath;
        EnabledBox.IsChecked = j.Enabled;
        TargetCombo.SelectedItem = _targets.FirstOrDefault(t => t.Id == j.TargetId) ?? _targets.FirstOrDefault();
        SubfolderBox.Text = j.TargetSubfolder;
        ModeMirror.IsChecked = j.Mode == BackupMode.Mirror;
        ModeTimeline.IsChecked = j.Mode == BackupMode.Timeline;
        KeepBox.Text = j.KeepSnapshots.ToString();
        KeepDaysBox.Text = j.KeepDays.ToString();
        SkipNoChangesBox.IsChecked = j.Conditions.SkipIfNoChanges;
        MirrorDeletesBox.IsChecked = j.MirrorDeletes;

        ScheduleCombo.SelectedItem = ScheduleCombo.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == j.Schedule.Kind.ToString());
        IntervalBox.Text = j.Schedule.IntervalMinutes.ToString();
        TimeBox.Text = j.Schedule.TimeOfDay;
        foreach (CheckBox cb in DaysPanel.Children)
            cb.IsChecked = j.Schedule.Days.Contains(Enum.Parse<DayOfWeek>((string)cb.Tag));
        RunMissedBox.IsChecked = j.Schedule.RunMissed;

        var c = j.Conditions;
        AcOnlyBox.IsChecked = c.OnlyOnAcPower;
        MinBatteryBox.Text = c.MinBatteryPercent.ToString();
        WindowBox.IsChecked = c.UseTimeWindow;
        WindowFromBox.Text = c.WindowFrom;
        WindowToBox.Text = c.WindowTo;
        IdleBox.Text = c.MinIdleMinutes.ToString();
        ProcessesBox.Text = string.Join(Environment.NewLine, c.BlockingProcesses);
        ExcludesBox.Text = string.Join(Environment.NewLine, j.Excludes);
        UpdateVisibility();
    }

    private void Mode_Changed(object sender, RoutedEventArgs e) => UpdateVisibility();
    private void Schedule_Changed(object sender, SelectionChangedEventArgs e) => UpdateVisibility();

    private ScheduleKind SelectedKind =>
        Enum.TryParse<ScheduleKind>((ScheduleCombo.SelectedItem as ComboBoxItem)?.Tag as string, out var k) ? k : ScheduleKind.Daily;

    private void UpdateVisibility()
    {
        if (TimelinePanel == null || DaysPanel == null) return; // during InitializeComponent
        bool timeline = ModeTimeline.IsChecked == true;
        TimelinePanel.Visibility = timeline ? Visibility.Visible : Visibility.Collapsed;
        MirrorPanel.Visibility = timeline ? Visibility.Collapsed : Visibility.Visible;
        var k = SelectedKind;
        IntervalPanel.Visibility = k == ScheduleKind.Interval ? Visibility.Visible : Visibility.Collapsed;
        TimePanel.Visibility = k is ScheduleKind.Daily or ScheduleKind.Weekly ? Visibility.Visible : Visibility.Collapsed;
        DaysPanel.Visibility = k == ScheduleKind.Weekly ? Visibility.Visible : Visibility.Collapsed;
        RunMissedBox.Visibility = k is ScheduleKind.Daily or ScheduleKind.Weekly ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PickSource_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Kterou složku zálohovat?" };
        if (!string.IsNullOrWhiteSpace(SourceBox.Text)) dlg.InitialDirectory = SourceBox.Text;
        if (dlg.ShowDialog(this) == true)
        {
            SourceBox.Text = dlg.FolderName;
            if (string.IsNullOrWhiteSpace(NameBox.Text) || NameBox.Text == "Nová záloha")
                NameBox.Text = System.IO.Path.GetFileName(dlg.FolderName.TrimEnd('\\')) is { Length: > 0 } n ? n : dlg.FolderName;
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        string? error = null;
        int Int(TextBox box, string what, int min, int max)
        {
            if (int.TryParse(box.Text.Trim(), out var v) && v >= min && v <= max) return v;
            error ??= $"{what}: zadej číslo {min}–{max}.";
            return min;
        }
        string Time(TextBox box, string what)
        {
            if (ScheduleCalculator.ParseTime(box.Text) is TimeSpan t) return $"{t.Hours:00}:{t.Minutes:00}";
            error ??= $"{what}: zadej čas ve formátu HH:mm.";
            return box.Text;
        }
        static List<string> Lines(TextBox box) =>
            box.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var j = Result;
        j.Name = NameBox.Text.Trim();
        j.SourcePath = SourceBox.Text.Trim();
        j.Enabled = EnabledBox.IsChecked == true;
        j.TargetId = (TargetCombo.SelectedItem as BackupTarget)?.Id;
        j.TargetSubfolder = SubfolderBox.Text.Trim();
        j.Mode = ModeTimeline.IsChecked == true ? BackupMode.Timeline : BackupMode.Mirror;
        j.KeepSnapshots = Int(KeepBox, "Počet záloh", 1, 100000);
        j.KeepDays = Int(KeepDaysBox, "Stáří záloh", 0, 100000);
        j.MirrorDeletes = MirrorDeletesBox.IsChecked == true;

        j.Schedule.Kind = SelectedKind;
        j.Schedule.IntervalMinutes = j.Schedule.Kind == ScheduleKind.Interval ? Int(IntervalBox, "Interval", 1, 100000) : j.Schedule.IntervalMinutes;
        if (j.Schedule.Kind is ScheduleKind.Daily or ScheduleKind.Weekly) j.Schedule.TimeOfDay = Time(TimeBox, "Čas zálohy");
        j.Schedule.Days = DaysPanel.Children.Cast<CheckBox>().Where(c => c.IsChecked == true).Select(c => Enum.Parse<DayOfWeek>((string)c.Tag)).ToList();
        j.Schedule.RunMissed = RunMissedBox.IsChecked == true;

        var c = j.Conditions;
        c.OnlyOnAcPower = AcOnlyBox.IsChecked == true;
        c.MinBatteryPercent = Int(MinBatteryBox, "Baterie", 0, 100);
        c.UseTimeWindow = WindowBox.IsChecked == true;
        if (c.UseTimeWindow) { c.WindowFrom = Time(WindowFromBox, "Okno od"); c.WindowTo = Time(WindowToBox, "Okno do"); }
        c.MinIdleMinutes = Int(IdleBox, "Nečinnost", 0, 100000);
        c.SkipIfNoChanges = SkipNoChangesBox.IsChecked == true;
        c.BlockingProcesses = Lines(ProcessesBox);
        j.Excludes = Lines(ExcludesBox);

        if (j.Name.Length == 0) error ??= "Zadej název úlohy.";
        if (j.SourcePath.Length == 0) error ??= "Vyber složku, kterou chceš zálohovat.";
        if (j.TargetId == null) error ??= "Vyber cíl zálohy.";
        if (j.Schedule.Kind == ScheduleKind.Weekly && j.Schedule.Days.Count == 0) error ??= "Vyber aspoň jeden den v týdnu.";

        if (error != null) { MessageBox.Show(error, "Úloha zálohy", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        DialogResult = true;
    }
}

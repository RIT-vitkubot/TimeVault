using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using TimeVault.Core.Config;
using TimeVault.Tray.Services;
using Wpf.Ui.Controls;

namespace TimeVault.Tray.Pages;

/// <summary>Nastavení: theme, general service settings, updates, config export/import, service info + log, about.</summary>
public partial class SettingsPage : UserControl, IPage
{
    private AppState State => App.State;
    private static MainWindow Shell => MainWindow.Instance!;
    private bool _loading;
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    private string? _checkedText;

    public SettingsPage()
    {
        InitializeComponent();
        _saveTimer.Tick += async (_, _) => { _saveTimer.Stop(); await SaveGeneralAsync(); };
        Loaded += (_, _) => { State.Changed += Refresh; State.ConfigChanged += LoadConfig; State.UpdateChanged += Refresh; };
        Unloaded += (_, _) => { State.Changed -= Refresh; State.ConfigChanged -= LoadConfig; State.UpdateChanged -= Refresh; };
        LogRow.Bottom = null; // attached when the log is shown (an empty Bottom still takes space)
        AboutTitle.Text = $"TimeVault {UpdateChecker.CurrentVersion.ToString(3)}";
        LoadConfig();
    }

    public void OnNavigatedTo() { LoadConfig(); Refresh(); }

    private void LoadConfig()
    {
        if (_saveTimer.IsEnabled) return; // don't overwrite what the user is typing
        _loading = true;
        try
        {
            var g = State.Config?.General ?? new GeneralSettings();
            var theme = State.Config != null ? g.Theme : ThemeService.Setting;
            ThemeBox.SelectedItem = ThemeBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == theme) ?? ThemeBox.Items[0];
            RetryBox.Value = g.RetryAfterFailureMinutes;
            StaleBox.Value = g.StaleWarningDays;
            UpdatesSwitch.IsChecked = g.CheckForUpdates;
        }
        finally { _loading = false; }
        Refresh();
    }

    private void Refresh()
    {
        var online = State.Online;
        RetryBox.IsEnabled = StaleBox.IsEnabled = UpdatesSwitch.IsEnabled = ImportButton.IsEnabled = ExportButton.IsEnabled = online;
        LogButton.IsEnabled = online;

        ServiceDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, online ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
        ServiceState.Text = online ? $"Běží · verze {State.Status?.Version}" : "Neběží";
        ServiceRow.Description = online
            ? $"Spuštěna {Fmt.When(State.Status?.ServiceStartedUtc)}. Zálohy provádí služba pod účtem systému, takže běží i bez přihlášení. Data a protokoly: C:\\ProgramData\\TimeVault"
            : "Zálohy se teď neprovádějí. Spusť službu TimeVault ve správě služeb (services.msc) nebo TimeVault přeinstaluj.";

        var cur = UpdateChecker.CurrentVersion.ToString(3);
        if (State.Update is { } u)
        {
            UpdateRow.Header = $"Je dostupná nová verze {u.Version.ToString(3)}";
            UpdateRow.Description = $"Máš verzi {cur}. Instalátor se stáhne do dočasné složky a spustí – nastavení i zálohy zůstanou.";
            InstallButton.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateRow.Header = "Verze";
            UpdateRow.Description = _checkedText ?? $"Máš TimeVault {cur}.";
            InstallButton.Visibility = Visibility.Collapsed;
        }
    }

    // ------------------------------------------------------------------ general

    private void Theme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !IsInitialized || ThemeService.ScreenshotMode) return;
        var theme = (ThemeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "System";
        ThemeService.Apply(theme);
        if (State.Online) Schedule();
    }

    private void General_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsInitialized) return;
        Schedule();
    }

    private void Updates_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (UpdatesSwitch.IsChecked != true) State.SetUpdate(null);
        Schedule();
    }

    private void SetSaveState(string text)
    {
        SaveState.Text = text;
        SaveState.Visibility = Vis.Of(text.Length > 0);
    }

    private void Schedule()
    {
        SetSaveState("Ukládám…");
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private async Task SaveGeneralAsync()
    {
        if (!State.Online || State.Config == null) { SetSaveState("Služba neběží – změny nejde uložit."); return; }
        var cfg = State.EditableConfig();
        cfg.General.Theme = (ThemeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "System";
        cfg.General.RetryAfterFailureMinutes = Math.Clamp((int)Math.Round(RetryBox.Value ?? 30), 5, 1440);
        cfg.General.StaleWarningDays = Math.Clamp((int)Math.Round(StaleBox.Value ?? 3), 0, 365);
        cfg.General.CheckForUpdates = UpdatesSwitch.IsChecked == true;
        try
        {
            await State.SaveConfigAsync(cfg);
            SetSaveState("Uloženo.");
        }
        catch (Exception ex)
        {
            SetSaveState("");
            Shell.ShowMessage("Nastavení nejde uložit: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ updates

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        CheckButton.IsEnabled = false;
        CheckButton.Content = "Hledám…";
        try
        {
            await App.Instance.CheckForUpdatesAsync(force: true);
            _checkedText = State.Update == null ? $"Máš nejnovější verzi {UpdateChecker.CurrentVersion.ToString(3)} (zkontrolováno {Fmt.When(DateTime.UtcNow)})." : null;
            Refresh();
        }
        finally
        {
            CheckButton.IsEnabled = true;
            CheckButton.Content = "Zkontrolovat teď";
        }
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (State.Update is not { } u) return;
        InstallButton.IsEnabled = false;
        var progress = new Progress<double>(p => InstallButton.Content = $"Stahuji… {p:P0}");
        var ok = await Shell.Try(() => UpdateChecker.DownloadAndRunAsync(u, progress));
        InstallButton.Content = ok ? "Instalátor spuštěn" : "Stáhnout a nainstalovat";
        InstallButton.IsEnabled = !ok;
    }

    // ------------------------------------------------------------------ export / import

    /// <summary>Copy of the configuration without any secret (DPAPI blobs are useless elsewhere anyway).</summary>
    public static AppConfig WithoutSecrets(AppConfig cfg)
    {
        var c = Json.Clone(cfg);
        foreach (var t in c.Targets)
        {
            t.ProtectedPassword = null; t.NewPassword = null;
            t.ProtectedPrivateKey = null; t.NewPrivateKey = null;
        }
        foreach (var j in c.Jobs) { j.Encryption.ProtectedPassword = null; j.Encryption.NewPassword = null; }
        return c;
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (State.Config == null) return;
        var dlg = new SaveFileDialog
        {
            Title = "Exportovat nastavení TimeVault",
            FileName = $"TimeVault-nastaveni-{DateTime.Now:yyyy-MM-dd}.json",
            Filter = "Nastavení TimeVault (*.json)|*.json",
            DefaultExt = ".json",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, JsonSerializer.Serialize(WithoutSecrets(State.Config), Json.Options));
            Shell.ShowMessage($"Nastavení je uložené v {dlg.FileName}. Hesla a klíče v souboru nejsou.", InfoBarSeverity.Success);
        }
        catch (Exception ex) { Shell.ShowMessage("Export se nepodařil: " + ex.Message); }
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Importovat nastavení TimeVault", Filter = "Nastavení TimeVault (*.json)|*.json|Všechny soubory|*.*" };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        AppConfig? imported;
        try
        {
            imported = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(dlg.FileName), Json.Options);
            if (imported == null || (imported.Jobs.Count == 0 && imported.Targets.Count == 0)) throw new InvalidDataException("Soubor neobsahuje žádné zálohy ani cíle.");
        }
        catch (Exception ex)
        {
            Shell.ShowMessage("Soubor nejde načíst: " + (ex is JsonException ? "není to platné nastavení TimeVault." : ex.Message));
            return;
        }
        imported = WithoutSecrets(imported);
        var needSecrets = imported.Targets.Where(t => t.Kind is TargetKind.Sftp or TargetKind.S3 or TargetKind.WebDav || (t.Kind == TargetKind.Folder && !string.IsNullOrEmpty(t.UserName)))
            .Select(t => t.Name).ToList();
        var encrypted = imported.Jobs.Where(j => j.Encryption.Enabled).Select(j => j.Name).ToList();
        var msg = $"Importuje se {Fmt.Count(imported.Jobs.Count, "záloha", "zálohy", "záloh")} a {Fmt.Count(imported.Targets.Count, "cíl", "cíle", "cílů")}. Současné zálohy a cíle se nahradí (data na cílech zůstanou).";
        if (needSecrets.Count > 0) msg += $"\n\nHesla nebo klíče bude potřeba znovu zadat u cílů: {string.Join(", ", needSecrets)}.";
        if (encrypted.Count > 0) msg += $"\nŠifrované zálohy ({string.Join(", ", encrypted)}) budou potřebovat své heslo.";
        if (!await Shell.ConfirmAsync("Importovat nastavení?", msg, "Importovat")) return;

        var cfg = State.EditableConfig();
        cfg.Jobs = imported.Jobs;
        cfg.Targets = imported.Targets;
        cfg.General = imported.General;
        var ok = await Shell.Try(() => State.SaveConfigAsync(cfg));
        if (ok)
            Shell.ShowMessage(needSecrets.Count > 0
                ? $"Nastavení je importované. Teď v Cílech zadej hesla u: {string.Join(", ", needSecrets)}."
                : "Nastavení je importované.", needSecrets.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success, "Import dokončen");
        LoadConfig();
    }

    // ------------------------------------------------------------------ log

    private async void Log_Click(object sender, RoutedEventArgs e)
    {
        LogButton.IsEnabled = false;
        try
        {
            var text = await State.Api.GetLogAsync();
            LogBox.Text = string.IsNullOrWhiteSpace(text) ? "Protokol je prázdný." : text;
            LogRow.Bottom = LogBox;
            LogBox.Visibility = Visibility.Visible;
            CopyLogButton.Visibility = Visibility.Visible;
            LogButton.Content = "Obnovit";
            LogBox.ScrollToEnd();
        }
        catch (Exception ex) { Shell.ShowMessage("Protokol nejde načíst: " + ex.Message); }
        finally { LogButton.IsEnabled = State.Online; }
    }

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(LogBox.Text); Shell.ShowMessage("Protokol je zkopírovaný do schránky.", InfoBarSeverity.Success); }
        catch (Exception ex) { Shell.ShowMessage("Kopírování se nepodařilo: " + ex.Message); }
    }

    /// <summary>Screenshot mode: show the log viewer opened.</summary>
    public Task ShowLogAsync() { Log_Click(this, new RoutedEventArgs()); return Task.Delay(200); }
}

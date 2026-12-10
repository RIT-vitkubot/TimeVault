using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Ipc;
using TimeVault.Tray.Services;
using Wpf.Ui.Controls;
using TextBox = Wpf.Ui.Controls.TextBox;
using PasswordBox = Wpf.Ui.Controls.PasswordBox;
using TextBlock = System.Windows.Controls.TextBlock;
using TimeVault.Tray.Controls;

namespace TimeVault.Tray.Pages;

public sealed class DriveChoice
{
    public string VolumeId { get; init; } = "";
    public string? Label { get; init; }
    public string Display { get; init; } = "";
    public bool Connected { get; init; }
}

/// <summary>Target editor: fields switch by <see cref="TargetKind"/>. Secrets are only sent when the user typed something.</summary>
public partial class TargetEditorPage : UserControl
{
    private readonly BackupTarget _target;
    private readonly bool _isNew;
    private bool _nameTouched, _loading = true;
    private List<RcloneProviderInfo> _providers = new();
    private readonly Dictionary<string, Control> _rcOptionInputs = new();
    private CancellationTokenSource? _authCts;
    private bool _drivesLoaded, _rcloneLoaded;

    private AppState State => App.State;
    private static MainWindow Shell => MainWindow.Instance!;

    public TargetEditorPage(BackupTarget target, bool isNew)
    {
        _target = target;
        _isNew = isNew;
        InitializeComponent();
        TestRow.Bottom = null; // attached on first test
        Load();
        _loading = false;
        Unloaded += (_, _) => _authCts?.Cancel();
    }

    private TargetKind Kind =>
        KindGrid.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag is string s && Enum.TryParse<TargetKind>(s, out var k) ? k : TargetKind.Folder;

    // ------------------------------------------------------------------ load

    private void Load()
    {
        var t = _target;
        TitleText.Text = _isNew ? "Nový cíl" : t.Name;
        NameBox.Text = t.Name;
        _nameTouched = !_isNew;
        LimitBox.Value = t.BandwidthLimitKBps;
        AltBox.Text = string.Join(Environment.NewLine, t.AlternateAddresses ?? new());

        const string keep = "uloženo – vyplň jen pro změnu";
        void Secret(PasswordBox box, SettingRow row, bool has)
        {
            box.PlaceholderText = has ? keep : "";
            if (has) row.Description = "Heslo je uložené. Nech prázdné, pokud ho nechceš měnit.";
        }

        // Folder
        FolderPathBox.Text = t.Kind == TargetKind.Folder ? t.Path : "";
        FolderUserBox.Text = t.Kind == TargetKind.Folder ? t.UserName ?? "" : "";
        Secret(FolderPassBox, FolderPassRow, t.Kind == TargetKind.Folder && t.HasPassword);

        // External drive
        DrivePathBox.Text = t.Kind == TargetKind.ExternalDrive ? t.Path : "TimeVault";

        // SFTP
        SftpHostBox.Text = t.Host ?? "";
        SftpPortBox.Value = t.Port > 0 ? t.Port : 22;
        SftpUserBox.Text = t.Kind == TargetKind.Sftp ? t.UserName ?? "" : "";
        SftpPathBox.Text = t.Kind == TargetKind.Sftp ? t.Path : "";
        SftpAuthBox.SelectedIndex = t.Kind == TargetKind.Sftp && t.HasPassword && !t.HasPrivateKey ? 1 : 0;
        Secret(SftpPassBox, SftpPassRow, t.Kind == TargetKind.Sftp && t.HasPassword);
        if (t.HasPrivateKey)
        {
            SftpKeyBox.PlaceholderText = "Klíč je uložený. Vlož nový jen pokud ho chceš změnit.";
            SftpKeyRow.Description = "Klíč je uložený ve službě. Nový vlož nebo načti jen pro změnu.";
        }
        if (!string.IsNullOrEmpty(t.HostKeyFingerprint))
        {
            SftpFingerprint.Text = "Otisk klíče serveru (ověřený při prvním připojení): SHA256:" + t.HostKeyFingerprint;
            SftpFingerprint.Visibility = Visibility.Visible;
        }

        // S3
        S3EndpointBox.Text = t.Endpoint ?? "";
        S3RegionBox.Text = t.Region ?? "";
        S3BucketBox.Text = t.Bucket ?? "";
        S3KeyBox.Text = t.Kind == TargetKind.S3 ? t.UserName ?? "" : "";
        S3PrefixBox.Text = t.Kind == TargetKind.S3 ? t.Path : "";
        Secret(S3SecretBox, S3SecretRow, t.Kind == TargetKind.S3 && t.HasPassword);
        if (t.Kind == TargetKind.S3 && t.HasPassword) S3SecretRow.Description = "Tajný klíč je uložený. Nech prázdné, pokud ho nechceš měnit.";
        S3PresetBox.SelectedIndex = PresetIndex(t.Endpoint);

        // WebDAV
        DavUrlBox.Text = t.Url ?? "";
        DavUserBox.Text = t.Kind == TargetKind.WebDav ? t.UserName ?? "" : "";
        DavPathBox.Text = t.Kind == TargetKind.WebDav ? t.Path : "";
        Secret(DavPassBox, DavPassRow, t.Kind == TargetKind.WebDav && t.HasPassword);

        // rclone
        RcPathBox.Text = t.Kind == TargetKind.Rclone ? t.Path : "";
        if (t.Kind == TargetKind.Rclone && !string.IsNullOrEmpty(t.RcloneRemote))
            RcRemoteBox.ItemsSource = new List<string> { t.RcloneRemote };
        RcRemoteBox.SelectedItem = t.RcloneRemote;
        RcExisting.IsChecked = true;

        var radio = KindGrid.Children.OfType<RadioButton>().First(r => (string)r.Tag == t.Kind.ToString());
        radio.IsChecked = true;
        UpdatePanels();
    }

    private static int PresetIndex(string? endpoint)
    {
        var e = (endpoint ?? "").ToLowerInvariant();
        if (e.Length == 0 || e.Contains("amazonaws.com")) return 0;
        if (e.Contains("backblazeb2.com")) return 1;
        if (e.Contains("r2.cloudflarestorage.com")) return 2;
        if (e.Contains("minio") || e.Contains(":9000")) return 3;
        return 4;
    }

    private void UpdatePanels()
    {
        var k = Kind;
        FolderPanel.Visibility = Vis.Of(k == TargetKind.Folder);
        DrivePanel.Visibility = Vis.Of(k == TargetKind.ExternalDrive);
        SftpPanel.Visibility = Vis.Of(k == TargetKind.Sftp);
        S3Panel.Visibility = Vis.Of(k == TargetKind.S3);
        WebDavPanel.Visibility = Vis.Of(k == TargetKind.WebDav);
        RclonePanel.Visibility = Vis.Of(k == TargetKind.Rclone);
        AltRow.Visibility = Vis.Of(k is TargetKind.Folder or TargetKind.Sftp or TargetKind.WebDav or TargetKind.S3);
        AltBox.PlaceholderText = k switch
        {
            TargetKind.Sftp => "10.8.0.2\nmuj-server.duckdns.org:2222",
            TargetKind.WebDav => "https://10.8.0.2/remote.php/dav/files/vitek",
            TargetKind.S3 => "http://10.8.0.2:9000",
            _ => @"\\10.8.0.2\nas\zalohy",
        };

        var key = (SftpAuthBox.SelectedItem as ComboBoxItem)?.Tag as string == "key";
        SftpKeyRow.Visibility = Vis.Of(key);
        SftpPassRow.Visibility = Vis.Of(!key);

        var rcNew = RcNew.IsChecked == true;
        RcRemoteRow.Visibility = Vis.Of(!rcNew);
        RcNewPanel.Visibility = Vis.Of(rcNew);
        var prov = RcProviderBox.SelectedItem as RcloneProviderInfo;
        RcOAuthRow.Visibility = Vis.Of(rcNew && prov is { UsesOAuth: true });
        RcFormRow.Visibility = Vis.Of(rcNew && prov is { UsesOAuth: false });

        if (k == TargetKind.ExternalDrive && !_drivesLoaded) { _drivesLoaded = true; _ = LoadDrivesAsync(); }
        if (k == TargetKind.Rclone && !_rcloneLoaded) { _rcloneLoaded = true; _ = LoadRcloneAsync(); }
    }

    private static readonly Dictionary<TargetKind, string> DefaultNames = new()
    {
        [TargetKind.Folder] = "Síťový disk",
        [TargetKind.ExternalDrive] = "USB disk",
        [TargetKind.Sftp] = "SFTP server",
        [TargetKind.S3] = "S3 úložiště",
        [TargetKind.WebDav] = "WebDAV",
        [TargetKind.Rclone] = "Cloud",
    };

    private void Kind_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || FolderPanel == null) return;
        if (!_loading && !_nameTouched && DefaultNames.TryGetValue(Kind, out var n))
        {
            _loading = true; NameBox.Text = n; _loading = false;
        }
        UpdatePanels();
        HideTest();
    }

    private void NameBox_TextChanged(object sender, TextChangedEventArgs e) { if (!_loading) _nameTouched = true; }
    private void SftpAuth_Changed(object sender, SelectionChangedEventArgs e) { if (IsInitialized && FolderPanel != null) UpdatePanels(); }
    private void RcMode_Changed(object sender, RoutedEventArgs e) { if (IsInitialized && FolderPanel != null) UpdatePanels(); }

    // ------------------------------------------------------------------ folder / key pickers

    private void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Složka pro zálohy" };
        if (!string.IsNullOrWhiteSpace(FolderPathBox.Text)) dlg.InitialDirectory = FolderPathBox.Text;
        if (dlg.ShowDialog(Window.GetWindow(this)) == true) FolderPathBox.Text = dlg.FolderName;
    }

    private void LoadKey_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Soukromý klíč SSH",
            Filter = "Soukromý klíč|*.*",
            InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh"),
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            var text = File.ReadAllText(dlg.FileName);
            if (!text.Contains("PRIVATE KEY")) { ShowError("Soubor nevypadá jako soukromý klíč (chybí „PRIVATE KEY“). Vyber soubor bez přípony .pub."); return; }
            SftpKeyBox.Text = text.Trim();
        }
        catch (Exception ex) { ShowError("Klíč nejde načíst: " + ex.Message); }
    }

    // ------------------------------------------------------------------ external drives

    private void RefreshDrives_Click(object sender, RoutedEventArgs e) => _ = LoadDrivesAsync();

    private async Task LoadDrivesAsync()
    {
        DriveInfo.Visibility = Visibility.Collapsed;
        var choices = new List<DriveChoice>();
        try
        {
            var drives = await State.Api.ListDrivesAsync();
            choices.AddRange(drives.Select(d => new DriveChoice
            {
                VolumeId = d.VolumeId, Label = d.Label, Connected = true,
                Display = $"{d.Letter} {(string.IsNullOrEmpty(d.Label) ? "Disk bez názvu" : d.Label)} · {Fmt.Bytes(d.TotalBytes)}, volno {Fmt.Bytes(d.FreeBytes)}",
            }));
            if (drives.Count == 0) ShowDriveInfo("Žádný externí disk není připojený. Připoj disk a klikni na Znovu načíst.");
        }
        catch (Exception ex) { ShowDriveInfo("Disky nejde načíst: " + ex.Message); }

        var current = _target.Kind == TargetKind.ExternalDrive ? _target.VolumeId : null;
        if (!string.IsNullOrEmpty(current) && choices.All(c => !c.VolumeId.Equals(current, StringComparison.OrdinalIgnoreCase)))
            choices.Insert(0, new DriveChoice { VolumeId = current, Label = _target.VolumeLabel, Display = $"{_target.VolumeLabel ?? "Disk"} (teď nepřipojený)" });
        var selected = (DriveBox.SelectedItem as DriveChoice)?.VolumeId ?? current;
        DriveBox.ItemsSource = choices;
        DriveBox.SelectedItem = choices.FirstOrDefault(c => c.VolumeId.Equals(selected ?? "", StringComparison.OrdinalIgnoreCase)) ?? choices.FirstOrDefault();
    }

    private void ShowDriveInfo(string text)
    {
        DriveInfo.Text = text;
        DriveInfo.Visibility = Visibility.Visible;
    }

    // ------------------------------------------------------------------ S3 presets

    private void S3Preset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || S3EndpointBox == null) return;
        var tag = (S3PresetBox.SelectedItem as ComboBoxItem)?.Tag as string;
        S3EndpointRow.Description = tag switch
        {
            "aws" => "U Amazonu nech prázdné – adresa se odvodí z regionu.",
            "b2" => "s3.<region>.backblazeb2.com – najdeš u bucketu v Backblaze.",
            "r2" => "<ID účtu>.r2.cloudflarestorage.com – najdeš v Cloudflare › R2.",
            "minio" => "Adresa serveru MinIO, např. http://nas.local:9000",
            _ => "Adresa S3 serveru podle dokumentace poskytovatele.",
        };
        if (_loading) return;
        var region = S3RegionBox.Text.Trim();
        switch (tag)
        {
            case "aws": S3EndpointBox.Text = ""; break;
            case "b2": S3EndpointBox.Text = $"s3.{(region.Length > 0 ? region : "eu-central-003")}.backblazeb2.com"; if (region.Length == 0) S3RegionBox.Text = "eu-central-003"; break;
            case "r2": S3EndpointBox.Text = "<ID účtu>.r2.cloudflarestorage.com"; S3RegionBox.Text = "auto"; break;
            case "minio": if (PresetIndex(S3EndpointBox.Text) != 3) S3EndpointBox.Text = "http://nas.local:9000"; if (region.Length == 0) S3RegionBox.Text = "us-east-1"; break;
        }
    }

    private void S3Region_LostFocus(object sender, RoutedEventArgs e)
    {
        if ((S3PresetBox.SelectedItem as ComboBoxItem)?.Tag as string == "b2" && S3RegionBox.Text.Trim().Length > 0)
            S3EndpointBox.Text = $"s3.{S3RegionBox.Text.Trim()}.backblazeb2.com";
    }

    // ------------------------------------------------------------------ rclone

    private static readonly string[] Popular = { "drive", "onedrive", "dropbox", "pcloud", "box", "mega", "koofr", "jottacloud", "protondrive", "yandex", "opendrive", "sharefile" };

    private void RcRefresh_Click(object sender, RoutedEventArgs e) => _ = LoadRemotesAsync(RcRemoteBox.SelectedItem as string);

    private async Task LoadRcloneAsync()
    {
        await LoadRemotesAsync(_target.RcloneRemote);
        try
        {
            var list = await State.Api.RcloneProvidersAsync();
            // hide storage kinds that TimeVault offers natively and rclone's meta backends
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "local", "alias", "crypt", "chunker", "combine", "compress", "union", "hasher", "cache", "memory", "tardigrade" };
            _providers = list.Where(p => !skip.Contains(p.Name))
                .OrderBy(p => Array.IndexOf(Popular, p.Name) is var i && i >= 0 ? i : 100)
                .ThenBy(p => p.ToString(), StringComparer.CurrentCultureIgnoreCase).ToList();
            RcProviderBox.ItemsSource = _providers;
            if (RcProviderBox.SelectedIndex < 0 && _providers.Count > 0) RcProviderBox.SelectedIndex = 0;
        }
        catch (Exception ex) { ShowRcStatus("err", "Seznam cloudových služeb nejde načíst: " + ex.Message); }
    }

    private async Task LoadRemotesAsync(string? select)
    {
        try
        {
            var remotes = (await State.Api.RcloneListRemotesAsync()).Select(r => r.Trim().TrimEnd(':')).Where(r => r.Length > 0).Distinct().ToList();
            if (!string.IsNullOrEmpty(select) && !remotes.Contains(select)) remotes.Insert(0, select);
            RcRemoteBox.ItemsSource = remotes;
            RcRemoteBox.SelectedItem = remotes.FirstOrDefault(r => r == select) ?? remotes.FirstOrDefault();
            if (remotes.Count == 0) RcNew.IsChecked = true;
        }
        catch (Exception ex)
        {
            ShowRcStatus("err", "Seznam účtů nejde načíst: " + ex.Message);
        }
    }

    private void RcProvider_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (RcProviderBox.SelectedItem is not RcloneProviderInfo p) return;
        var existing = (RcRemoteBox.ItemsSource as IEnumerable<string>)?.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new();
        var baseName = Regex.Replace(p.Prefix ?? p.Name, "[^A-Za-z0-9_-]", "");
        if (baseName.Length == 0) baseName = "cloud";
        var name = baseName;
        for (int i = 2; existing.Contains(name); i++) name = baseName + i;
        RcNameBox.Text = name;

        RcOptionsPanel.Children.Clear();
        _rcOptionInputs.Clear();
        var opts = p.Options.Where(o => o.Required && !o.Advanced).ToList();
        foreach (var o in opts)
        {
            var label = new TextBlock { Text = OptionLabel(o), Style = (Style)FindResource("TvLabel"), Margin = new Thickness(0, 6, 0, 4) };
            RcOptionsPanel.Children.Add(label);
            Control input = o.IsPassword
                ? new PasswordBox { Width = 340, HorizontalAlignment = HorizontalAlignment.Left }
                : new TextBox { Width = 340, HorizontalAlignment = HorizontalAlignment.Left, Text = o.Default ?? "", PlaceholderText = o.Examples?.FirstOrDefault() ?? "" };
            RcOptionsPanel.Children.Add(input);
            _rcOptionInputs[o.Name] = input;
            if (!string.IsNullOrWhiteSpace(o.Help))
                RcOptionsPanel.Children.Add(new TextBlock { Text = FirstLine(o.Help!), Style = (Style)FindResource("TvCaption"), Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap });
        }
        if (opts.Count == 0)
            RcOptionsPanel.Children.Add(new TextBlock { Text = "Tahle služba nevyžaduje žádné údaje.", Style = (Style)FindResource("TvSecondary") });
        RcFormRow.Description = $"Povinné údaje pro {p}.";
        RcStatus.Visibility = Visibility.Collapsed;
        UpdatePanels();
    }

    private static string FirstLine(string s) { var l = s.Split('\n')[0].Trim(); return l.Length > 160 ? l[..160] + "…" : l; }

    private static string OptionLabel(RcloneOptionInfo o) => o.Name.ToLowerInvariant() switch
    {
        "user" or "username" => "Uživatel",
        "pass" or "password" => "Heslo",
        "url" or "endpoint" => "Adresa serveru",
        "host" => "Server",
        "api_key" or "apikey" => "API klíč",
        _ => o.Name,
    };

    private string? ValidRemoteName()
    {
        var name = RcNameBox.Text.Trim();
        if (!Regex.IsMatch(name, "^[A-Za-z0-9_][A-Za-z0-9_-]{0,40}$")) { ShowError("Název připojení může obsahovat jen písmena bez diakritiky, číslice, - a _."); return null; }
        if ((RcRemoteBox.ItemsSource as IEnumerable<string>)?.Contains(name, StringComparer.OrdinalIgnoreCase) == true) { ShowError($"Připojení „{name}“ už existuje – zvol jiný název nebo ho vyber mezi existujícími."); return null; }
        return name;
    }

    private async void RcLogin_Click(object sender, RoutedEventArgs e)
    {
        if (_authCts != null) { _authCts.Cancel(); return; }
        if (RcProviderBox.SelectedItem is not RcloneProviderInfo p) return;
        var name = ValidRemoteName();
        if (name == null) return;
        HideError();
        _authCts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        RcLoginButton.Content = "Zrušit přihlášení";
        ShowRcStatus(null, $"V prohlížeči se otevřelo přihlášení k {p}. Přihlas se a povol přístup – pak se sem vrať.");
        try
        {
            var token = State.Api.IsDemo ? "{\"access_token\":\"demo\"}" : await RcloneAuthorizer.AuthorizeAsync(p.Name, _authCts.Token);
            ShowRcStatus(null, "Ukládám připojení ve službě…");
            await State.Api.RcloneCreateRemoteAsync(new RcloneRemoteRequest { Name = name, Type = p.Name, Options = new() { ["token"] = token } });
            await RemoteCreated(name, p);
        }
        catch (OperationCanceledException) { ShowRcStatus("warn", "Přihlášení bylo zrušeno nebo vypršel čas (5 minut)."); }
        catch (Exception ex) { ShowRcStatus("err", ex.Message); }
        finally
        {
            _authCts?.Dispose(); _authCts = null;
            RcLoginButton.Content = "Přihlásit se v prohlížeči";
        }
    }

    private async void RcCreate_Click(object sender, RoutedEventArgs e)
    {
        if (RcProviderBox.SelectedItem is not RcloneProviderInfo p) return;
        var name = ValidRemoteName();
        if (name == null) return;
        var options = new Dictionary<string, string>();
        foreach (var (key, input) in _rcOptionInputs)
        {
            var v = input switch { PasswordBox pb => pb.Password ?? "", TextBox tb => tb.Text.Trim(), _ => "" };
            if (v.Length == 0) { ShowError($"Vyplň „{OptionLabel(p.Options.First(o => o.Name == key))}“."); return; }
            options[key] = v;
        }
        HideError();
        RcCreateButton.IsEnabled = false;
        ShowRcStatus(null, "Vytvářím připojení…");
        try
        {
            await State.Api.RcloneCreateRemoteAsync(new RcloneRemoteRequest { Name = name, Type = p.Name, Options = options });
            await RemoteCreated(name, p);
        }
        catch (Exception ex) { ShowRcStatus("err", ex.Message); }
        finally { RcCreateButton.IsEnabled = true; }
    }

    private async Task RemoteCreated(string name, RcloneProviderInfo p)
    {
        await LoadRemotesAsync(name);
        RcExisting.IsChecked = true;
        ShowRcStatus("ok", $"Účet {p} je připojený jako „{name}“.");
        if (!_nameTouched) { _loading = true; NameBox.Text = p.ToString(); _loading = false; }
    }

    private void ShowRcStatus(string? status, string text)
    {
        RcStatus.Visibility = Visibility.Visible;
        RcStatusRing.Visibility = Vis.Of(status == null);
        RcStatusIcon.Visibility = Vis.Of(status != null);
        RcStatusIcon.Tag = status;
        RcStatusText.Text = text;
    }

    /// <summary>Screenshot mode: run the connection test.</summary>
    public void StartTest() => Test_Click(this, new RoutedEventArgs());

    /// <summary>Screenshot mode: show the "add a new cloud account" form.</summary>
    public void ShowNewAccountForm()
    {
        RcNew.IsChecked = true;
        RcProviderBox.SelectedIndex = 0;
        UpdatePanels();
    }

    // ------------------------------------------------------------------ build / validate

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Builds the target from the form. Returns an error message or null.</summary>
    private string? Build(BackupTarget t)
    {
        t.Name = NameBox.Text.Trim();
        t.Kind = Kind;
        t.BandwidthLimitKBps = Math.Max(0, (int)Math.Round(LimitBox.Value ?? 0));
        t.NewPassword = null;
        t.NewPrivateKey = null;
        var kindChanged = t.Kind != _target.Kind;

        string? pass = null;
        switch (t.Kind)
        {
            case TargetKind.Folder:
                t.Path = FolderPathBox.Text.Trim();
                t.UserName = NullIfEmpty(FolderUserBox.Text);
                pass = FolderPassBox.Password;
                if (t.Path.Length == 0) return "Zadej cestu ke složce, např. \\\\NAS\\zalohy.";
                if (Regex.IsMatch(t.Path, @"^[A-Za-z]:\\?$")) return "Nezálohuj přímo do kořene disku – zadej složku, např. D:\\Zálohy.";
                if (!t.Path.StartsWith(@"\\") && !Regex.IsMatch(t.Path, @"^[A-Za-z]:\\")) return "Zadej úplnou cestu – D:\\Zálohy nebo \\\\server\\sdílená složka.";
                break;
            case TargetKind.ExternalDrive:
                if (DriveBox.SelectedItem is not DriveChoice d) return "Vyber externí disk. Pokud ho v seznamu nevidíš, připoj ho a klikni na Znovu načíst.";
                t.VolumeId = d.VolumeId;
                t.VolumeLabel = d.Label;
                t.Path = DrivePathBox.Text.Trim().Trim('\\', '/');
                if (t.Path.Length == 0) t.Path = "TimeVault";
                break;
            case TargetKind.Sftp:
                t.Host = SftpHostBox.Text.Trim();
                t.Port = (int)Math.Round(SftpPortBox.Value ?? 22);
                t.UserName = NullIfEmpty(SftpUserBox.Text);
                t.Path = SftpPathBox.Text.Trim();
                if (t.Host.Length == 0) return "Zadej adresu SFTP serveru.";
                if (t.UserName == null) return "Zadej uživatele SFTP serveru.";
                if ((SftpAuthBox.SelectedItem as ComboBoxItem)?.Tag as string == "key")
                {
                    var key = SftpKeyBox.Text.Trim();
                    if (key.Length > 0)
                    {
                        if (!key.Contains("PRIVATE KEY")) return "Vložený text není soukromý klíč (chybí „-----BEGIN … PRIVATE KEY-----“).";
                        t.NewPrivateKey = key;
                    }
                    else if (!t.HasPrivateKey || kindChanged) return "Vlož soukromý klíč nebo ho načti ze souboru.";
                    if (t.NewPrivateKey != null) t.ProtectedPassword = null;
                }
                else
                {
                    pass = SftpPassBox.Password;
                    if (string.IsNullOrEmpty(pass) && (!t.HasPassword || kindChanged)) return "Zadej heslo k SFTP serveru.";
                    if (!string.IsNullOrEmpty(pass)) t.ProtectedPrivateKey = null;
                }
                break;
            case TargetKind.S3:
                t.Endpoint = NullIfEmpty(S3EndpointBox.Text);
                t.Region = NullIfEmpty(S3RegionBox.Text);
                t.Bucket = NullIfEmpty(S3BucketBox.Text);
                t.UserName = NullIfEmpty(S3KeyBox.Text);
                t.Path = S3PrefixBox.Text.Trim().Trim('/');
                pass = S3SecretBox.Password;
                if (t.Endpoint?.Contains('<') == true) return "Doplň do adresy endpointu ID svého účtu.";
                if (t.Bucket == null) return "Zadej název bucketu.";
                if (t.UserName == null) return "Zadej access key.";
                if (string.IsNullOrEmpty(pass) && (!t.HasPassword || kindChanged)) return "Zadej secret key.";
                break;
            case TargetKind.WebDav:
                t.Url = NullIfEmpty(DavUrlBox.Text);
                t.UserName = NullIfEmpty(DavUserBox.Text);
                t.Path = DavPathBox.Text.Trim();
                pass = DavPassBox.Password;
                if (t.Url == null || !Uri.TryCreate(t.Url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return "Zadej adresu WebDAV serveru začínající https://";
                break;
            case TargetKind.Rclone:
                t.RcloneRemote = RcRemoteBox.SelectedItem as string;
                t.Path = RcPathBox.Text.Trim().Trim('/');
                if (string.IsNullOrEmpty(t.RcloneRemote)) return RcNew.IsChecked == true ? "Nejdřív se přihlas ke cloudovému účtu (tlačítko Přihlásit se v prohlížeči)." : "Vyber připojený účet.";
                break;
        }
        t.AlternateAddresses = t.SupportsAlternates
            ? AltBox.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : new();
        foreach (var a in t.AlternateAddresses)
        {
            if (t.Kind == TargetKind.Folder && !a.StartsWith(@"\\") && !Regex.IsMatch(a, @"^[A-Za-z]:\\"))
                return $"Záložní adresa „{a}“ musí být úplná cesta, např. \\\\10.8.0.2\\nas\\zalohy.";
            if (t.Kind == TargetKind.WebDav && !(Uri.TryCreate(a, UriKind.Absolute, out var au) && au.Scheme is "http" or "https"))
                return $"Záložní adresa „{a}“ musí začínat https://";
        }
        if (!string.IsNullOrEmpty(pass)) t.NewPassword = pass;
        if (kindChanged && t.NewPassword == null && t.Kind != TargetKind.Sftp) t.ProtectedPassword = null;
        if (t.Kind is TargetKind.ExternalDrive or TargetKind.Rclone) { t.ProtectedPassword = null; t.UserName = null; }
        if (t.Kind != TargetKind.Sftp) { t.ProtectedPrivateKey = null; t.HostKeyFingerprint = t.Kind == _target.Kind ? t.HostKeyFingerprint : null; }
        if (t.Kind == TargetKind.Sftp && (t.Host != _target.Host || t.Port != _target.Port)) t.HostKeyFingerprint = null;
        return null;
    }

    // ------------------------------------------------------------------ actions

    private void ShowError(string msg)
    {
        ErrorBar.Title = "Zkontroluj údaje";
        ErrorBar.Message = msg;
        ErrorBar.IsOpen = true;
        ErrorBar.Visibility = Visibility.Visible;
        ErrorBar.BringIntoView();
    }

    private void HideError() { ErrorBar.IsOpen = false; ErrorBar.Visibility = Visibility.Collapsed; }

    private void HideTest() { if (TestRow != null) TestRow.Bottom = null; }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Shell.CloseEditor("targets");

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        var t = Json.Clone(_target);
        var err = Build(t);
        if (err != null) { ShowError(err); return; }
        HideError();
        TestButton.IsEnabled = false;
        TestRow.Bottom = TestResult;
        TestResult.Visibility = Visibility.Visible;
        TestRing.Visibility = Visibility.Visible;
        TestIcon.Visibility = Visibility.Collapsed;
        TestText.Text = "Zkouším se připojit… (může to trvat až minutu)";
        try
        {
            var msg = await State.Api.TestTargetAsync(t);
            TestIcon.Tag = "ok";
            TestText.Text = string.IsNullOrWhiteSpace(msg) ? "Připojení funguje." : msg;
        }
        catch (Exception ex)
        {
            TestIcon.Tag = "err";
            TestText.Text = ex.Message;
        }
        finally
        {
            TestRing.Visibility = Visibility.Collapsed;
            TestIcon.Visibility = Visibility.Visible;
            TestButton.IsEnabled = true;
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var t = Json.Clone(_target);
        var err = Build(t);
        if (err == null && t.Name.Length == 0) err = "Zadej název cíle.";
        var cfg = State.EditableConfig();
        if (err == null && cfg.Targets.Any(x => x.Id != t.Id && x.Name.Equals(t.Name, StringComparison.OrdinalIgnoreCase))) err = $"Cíl s názvem „{t.Name}“ už existuje.";
        if (err != null) { ShowError(err); return; }
        HideError();

        var i = cfg.Targets.FindIndex(x => x.Id == t.Id);
        if (i >= 0) cfg.Targets[i] = t; else cfg.Targets.Add(t);
        SaveButton.IsEnabled = false;
        try
        {
            await State.SaveConfigAsync(cfg);
            Shell.CloseEditor("targets");
            Shell.ShowMessage($"Cíl „{t.Name}“ je uložený.", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            ErrorBar.Title = "Nejde uložit";
            ErrorBar.Message = ex.Message;
            ErrorBar.IsOpen = true;
            ErrorBar.Visibility = Visibility.Visible;
            ErrorBar.BringIntoView();
        }
        finally { SaveButton.IsEnabled = true; }
    }
}

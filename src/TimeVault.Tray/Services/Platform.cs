using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace TimeVault.Tray.Services;

/// <summary>Light/dark theme: follows Windows unless GeneralSettings.Theme overrides it.</summary>
public static class ThemeService
{
    public static string Setting { get; private set; } = "System";
    public static bool IsDark { get; private set; }
    /// <summary>Fixed accent + no backdrop (deterministic screenshots).</summary>
    public static bool ScreenshotMode { get; set; }
    public static event Action? Changed;

    private static bool _hooked;

    public static void Apply(string? setting)
    {
        Setting = string.IsNullOrWhiteSpace(setting) ? "System" : setting;
        var dark = Setting switch
        {
            "Dark" => true,
            "Light" => false,
            _ => SystemIsDark(),
        };
        ApplyTheme(dark);
        if (!_hooked)
        {
            _hooked = true;
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color && Setting == "System")
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => ApplyTheme(SystemIsDark()));
            };
        }
    }

    public static void ApplyTheme(bool dark)
    {
        IsDark = dark;
        var theme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        if (ScreenshotMode)
        {
            ApplicationThemeManager.Apply(theme, WindowBackdropType.None, false);
            ApplicationAccentColorManager.Apply(Color.FromRgb(0x00, 0x78, 0xD4), theme);
        }
        else
        {
            ApplicationThemeManager.Apply(theme, WindowBackdropType.Mica, true);
        }
        Changed?.Invoke();
    }

    public static bool SystemIsDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    /// <summary>Windows 11 (build 22000+) supports Mica.</summary>
    public static bool SupportsMica => Environment.OSVersion.Version.Build >= 22000;
}

public sealed record UpdateInfo(Version Version, string Tag, string? DownloadUrl, string? AssetName, string? PageUrl);

/// <summary>Checks GitHub releases (quietly – any failure, e.g. 404 on a private repo, means "no update").</summary>
public static class UpdateChecker
{
    private const string LatestUrl = "https://api.github.com/repos/RIT-vitkubot/TimeVault/releases/latest";

    public static Version CurrentVersion
    {
        get
        {
            var asm = Assembly.GetExecutingAssembly();
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (info != null && Version.TryParse(info.Split('+', '-')[0], out var v)) return v;
            return asm.GetName().Version ?? new Version(0, 0);
        }
    }

    private static HttpClient Http()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TimeVault", CurrentVersion.ToString()));
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return c;
    }

    public static async Task<UpdateInfo?> CheckAsync()
    {
        try
        {
            using var http = Http();
            using var resp = await http.GetAsync(LatestUrl);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V').Split('-')[0], out var latest)) return null;
            if (Normalize(latest) <= Normalize(CurrentVersion)) return null;
            string? url = null, name = null;
            if (root.TryGetProperty("assets", out var assets))
                foreach (var a in assets.EnumerateArray())
                {
                    var n = a.GetProperty("name").GetString() ?? "";
                    if (n.StartsWith("TimeVault-Setup", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        url = a.GetProperty("browser_download_url").GetString();
                        name = n;
                        break;
                    }
                }
            var page = root.TryGetProperty("html_url", out var h) ? h.GetString() : null;
            return new UpdateInfo(latest, tag, url, name, page);
        }
        catch { return null; }
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>Downloads the installer to %TEMP% and starts it (the installer asks for UAC itself).</summary>
    public static async Task DownloadAndRunAsync(UpdateInfo u, IProgress<double>? progress = null)
    {
        if (u.DownloadUrl == null)
        {
            if (u.PageUrl != null) Process.Start(new ProcessStartInfo(u.PageUrl) { UseShellExecute = true });
            return;
        }
        using var http = Http();
        http.Timeout = TimeSpan.FromMinutes(10);
        var path = Path.Combine(Path.GetTempPath(), u.AssetName ?? $"TimeVault-Setup-{u.Version}.exe");
        using (var resp = await http.GetAsync(u.DownloadUrl, HttpCompletionOption.ResponseHeadersRead))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? 0;
            await using var src = await resp.Content.ReadAsStreamAsync();
            await using var dst = File.Create(path);
            var buf = new byte[81920];
            long done = 0; int n;
            while ((n = await src.ReadAsync(buf)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n));
                done += n;
                if (total > 0) progress?.Report((double)done / total);
            }
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }
}

/// <summary>Runs "rclone authorize &lt;type&gt;" in the user's session (browser login) and returns the token JSON.</summary>
public static class RcloneAuthorizer
{
    public static string? RclonePath()
    {
        var p = Path.Combine(AppContext.BaseDirectory, "rclone.exe");
        return File.Exists(p) ? p : null;
    }

    public static async Task<string> AuthorizeAsync(string type, CancellationToken ct)
    {
        var exe = RclonePath() ?? throw new InvalidOperationException("Chybí rclone.exe vedle TimeVault.exe – přeinstaluj TimeVault.");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.ArgumentList.Add("authorize");
        psi.ArgumentList.Add(type);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("rclone se nepodařilo spustit.");
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync(ct);
        var output = await outTask + "\n" + await errTask;
        // rclone prints: Paste the following into your remote machine --->\n{"access_token":...}\n<---End paste
        var start = output.IndexOf("--->", StringComparison.Ordinal);
        var end = output.IndexOf("<---", StringComparison.Ordinal);
        string? json = null;
        if (start >= 0 && end > start) json = output[(start + 4)..end].Trim();
        else
        {
            var b = output.IndexOf('{'); var e = output.LastIndexOf('}');
            if (b >= 0 && e > b) json = output[b..(e + 1)];
        }
        if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith('{'))
            throw new InvalidOperationException("Přihlášení se nepodařilo dokončit." + (p.ExitCode != 0 ? $" (rclone skončil s kódem {p.ExitCode})" : ""));
        return json;
    }
}

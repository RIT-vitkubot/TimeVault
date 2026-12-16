using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TimeVault.Core.Config;
using TimeVault.Core.Engine;
using TimeVault.Core.Ipc;
using TimeVault.Tray.Pages;
using TimeVault.Tray.Services;
using TimeVault.Tray.Tray;

namespace TimeVault.Tray.Screens;

/// <summary>
/// --screenshots &lt;dir&gt;: renders every page, the flyout and the editors with demo data in light and dark theme to PNG, then exits.
/// Runs without the service. Used by CI so the UI can be reviewed without a Windows machine.
/// </summary>
public static class ScreenshotRunner
{
    private static string _dir = "screenshots";
    private const int W = 1280, H = 800;

    public static void LogError(string text)
    {
        try { File.AppendAllText(Path.Combine(_dir, "errors.txt"), DateTime.Now.ToString("HH:mm:ss ") + text + "\n\n"); } catch { }
    }

    public static async Task RunAsync(string dir)
    {
        _dir = Path.GetFullPath(dir);
        Directory.CreateDirectory(_dir);
        try
        {
            await App.State.RefreshAsync();
            await App.State.ReloadConfigAsync();
            App.State.SetUpdate(null);

            foreach (var dark in new[] { false, true })
            {
                var theme = dark ? "dark" : "light";
                ThemeService.ApplyTheme(dark);
                await Step("main", theme, () => MainShots(theme));
                await Step("flyout", theme, () => FlyoutShots(theme));
            }
        }
        catch (Exception ex) { LogError(ex.ToString()); }
        finally
        {
            File.WriteAllText(Path.Combine(_dir, "done.txt"), string.Join("\n", Directory.GetFiles(_dir, "*.png").Select(Path.GetFileName)));
            Application.Current.Shutdown();
        }
    }

    private static async Task Step(string name, string theme, Func<Task> f)
    {
        try { await f(); }
        catch (Exception ex) { LogError($"[{name}/{theme}] {ex}"); }
    }

    private static async Task Settle(int ms = 500)
    {
        for (int i = 0; i < 3; i++) await Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await Task.Delay(ms);
        await Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    // ------------------------------------------------------------------ main window

    private static async Task MainShots(string theme)
    {
        var w = App.Instance.ShowMainWindow();
        AllowLargeWindow(w);
        w.Left = 0; w.Top = 0; w.Width = 900; w.Height = 600; // triggers WM_GETMINMAXINFO with the new limits
        await Settle(100);
        w.Width = W; w.Height = H;
        await Settle(800);

        var pages = new (string key, string file)[]
        {
            ("dashboard", "01-prehled"), ("jobs", "02-zalohy"), ("timeline", "03-casova-linka"),
            ("targets", "06-cile"), ("history", "07-historie-behu"), ("settings", "08-nastaveni"),
        };
        foreach (var (key, file) in pages)
        {
            await Step(file, theme, async () =>
            {
                w.Navigate(key);
                await Settle(700);
                if (key == "timeline") w.Timeline.SelectTab(0);
                await Settle(300);
                Save(w, $"{file}-{theme}");
                if (key == "settings") await SaveFull(w, $"{file}-{theme}-cela");
            });
        }

        await Step("timeline-history", theme, async () =>
        {
            w.Navigate("timeline");
            w.Timeline.OpenPath(@"C:\Users\Vitek\Documents\Škola\Diplomová práce\kapitola-3-mereni.docx");
            await Settle(900);
            Save(w, $"04-casova-linka-historie-souboru-{theme}");
            w.Timeline.SelectTab(2);
            await Settle(600);
            Save(w, $"05-casova-linka-zmeny-{theme}");
            w.Timeline.SelectTab(1);
            await Settle(600);
            Save(w, $"05b-casova-linka-hledat-{theme}");
            await w.Timeline.SearchFor("test");
            await Settle(600);
            Save(w, $"05c-casova-linka-hledat-smazane-{theme}");
        });

        await Step("job-editor", theme, async () =>
        {
            var job = App.State.Config!.Jobs.First(j => j.Id == "j-fusion");
            w.ShowEditor(new JobEditorPage(Json.Clone(job), false));
            await Settle(700);
            Save(w, $"09-editor-zalohy-{theme}");
            await SaveFull(w, $"09-editor-zalohy-{theme}-cely");
            w.CloseEditor("jobs");
        });

        await Step("job-editor-new", theme, async () =>
        {
            var job = new BackupJob { Name = "Nová záloha", SourcePath = @"C:\Users\Vitek\Desktop", TargetIds = { "t-nas" }, Mode = BackupMode.Timeline };
            job.Retention.KeepLast = 30;
            w.ShowEditor(new JobEditorPage(job, true));
            await Settle(700);
            await SaveFull(w, $"10-editor-nova-zaloha-{theme}-cely");
            w.CloseEditor("jobs");
        });

        foreach (var (id, file) in new[] { ("t-b2", "11-editor-cile-s3"), ("t-gd", "12-editor-cile-rclone"), ("t-usb", "13-editor-cile-usb"), ("t-vps", "14-editor-cile-sftp") })
        {
            await Step(file, theme, async () =>
            {
                var t = App.State.Config!.Targets.First(x => x.Id == id);
                w.ShowEditor(new TargetEditorPage(Json.Clone(t), false));
                await Settle(700);
                Save(w, $"{file}-{theme}");
                await SaveFull(w, $"{file}-{theme}-cely");
                w.CloseEditor("targets");
            });
        }

        foreach (var (kind, file) in new[] { (TargetKind.Folder, "14b-novy-cil-slozka"), (TargetKind.WebDav, "14c-novy-cil-webdav"), (TargetKind.Rclone, "14d-novy-cil-cloud") })
        {
            await Step(file, theme, async () =>
            {
                var ed = new TargetEditorPage(new BackupTarget { Kind = kind, Name = kind == TargetKind.Folder ? "Síťový disk" : kind == TargetKind.WebDav ? "Nextcloud" : "Cloud" }, true);
                w.ShowEditor(ed);
                await Settle(500);
                if (kind == TargetKind.Rclone) ed.ShowNewAccountForm();
                await Settle(400);
                await SaveFull(w, $"{file}-{theme}-cely");
                w.CloseEditor("targets");
            });
        }

        await Step("target-test", theme, async () =>
        {
            var ed = new TargetEditorPage(Json.Clone(App.State.Config!.Targets.First(x => x.Id == "t-nas")), false);
            w.ShowEditor(ed);
            await Settle(400);
            ed.StartTest();
            await Settle(900);
            await SaveFull(w, $"14e-editor-cile-nas-test-{theme}-cely");
            w.CloseEditor("targets");
        });

        await Step("settings-log", theme, async () =>
        {
            w.Navigate("settings");
            await Settle(300);
            await ((SettingsPage)w.GetPage("settings")).ShowLogAsync();
            await Settle(400);
            await SaveFull(w, $"08b-nastaveni-protokol-{theme}-cela");
        });

        await Step("offline", theme, async () =>
        {
            var real = App.State;
            var offline = new AppState(new OfflineApi());
            await offline.RefreshAsync();
            w.Close();
            await Settle(200);
            App.SetStateForScreenshots(offline);
            var ow = App.Instance.ShowMainWindow();
            AllowLargeWindow(ow);
            ow.Left = 0; ow.Top = 0; ow.Width = 900; ow.Height = 600;
            await Settle(100);
            ow.Width = W; ow.Height = H;
            foreach (var key in new[] { "dashboard", "jobs", "timeline", "targets", "history", "settings" })
            {
                await Step("offline-" + key, theme, async () =>
                {
                    ow.Navigate(key);
                    await Settle(500);
                    Save(ow, $"30-sluzba-nebezi-{key}-{theme}");
                });
            }
            ow.Close();
            await Settle(200);
            App.SetStateForScreenshots(real);
            w = App.Instance.ShowMainWindow();
            AllowLargeWindow(w);
            w.Left = 0; w.Top = 0; w.Width = W; w.Height = H;
            await Settle(400);
        });

        await Step("dialog", theme, async () =>
        {
            w.Navigate("jobs");
            await Settle(300);
            _ = w.PromptAsync("Zálohovat s popiskem", "Popisek se zobrazí na časové lince, takže tuhle verzi později snadno najdeš.", "např. před přeinstalací Windows", "Zálohovat");
            await Settle(400);
            Save(w, $"15-dialog-popisek-{theme}");
            w.CancelDialog();
        });

        await Step("paused", theme, async () =>
        {
            await App.State.Api.SetPauseAsync(DateTime.MaxValue);
            await App.State.RefreshAsync();
            w.Navigate("dashboard");
            await Settle(500);
            Save(w, $"16-prehled-pozastaveno-{theme}");
            await App.State.Api.SetPauseAsync(null);
            await App.State.RefreshAsync();
        });

        await Step("update", theme, async () =>
        {
            App.State.SetUpdate(new UpdateInfo(new Version(0, 3, 0), "v0.3.0", "https://example.invalid/TimeVault-Setup-0.3.0.exe", "TimeVault-Setup-0.3.0.exe", null));
            w.Navigate("settings");
            await Settle(400);
            Save(w, $"17-aktualizace-{theme}");
            App.State.SetUpdate(null);
        });

        w.Close();
        await Settle(200);
    }

    // ------------------------------------------------------------------ flyout

    private static async Task FlyoutShots(string theme)
    {
        var f = new FlyoutWindow(App.State) { Left = 80, Top = 20 };
        f.Show();
        await Settle(700);
        SaveFlyout(f, $"20-flyout-{theme}");

        await App.State.Api.SetPauseAsync(Actions.PauseUntil(PauseKind.Tomorrow));
        await App.State.RefreshAsync();
        App.State.SetUpdate(new UpdateInfo(new Version(0, 3, 0), "v0.3.0", null, null, null));
        await Settle(500);
        SaveFlyout(f, $"21-flyout-pozastaveno-{theme}");
        await App.State.Api.SetPauseAsync(null);
        App.State.SetUpdate(null);
        await App.State.RefreshAsync();
        f.Close();

        // service not running
        var offline = new AppState(new OfflineApi());
        await offline.RefreshAsync();
        var f2 = new FlyoutWindow(offline) { Left = 80, Top = 20 };
        f2.Show();
        await Settle(500);
        SaveFlyout(f2, $"22-flyout-sluzba-nebezi-{theme}");
        f2.Close();
        await Settle(200);
    }

    // ------------------------------------------------------------------ rendering

    private static Brush Bg() => Application.Current.TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush ?? Brushes.White;

    private static void Save(Window w, string name)
    {
        w.UpdateLayout();
        var el = (FrameworkElement)w.Content;
        int pw = (int)Math.Ceiling(el.ActualWidth), ph = (int)Math.Ceiling(el.ActualHeight);
        var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen()) dc.DrawRectangle(Bg(), null, new Rect(0, 0, pw, ph));
        rtb.Render(bg);
        rtb.Render(el);
        Write(rtb, name);
    }

    /// <summary>Renders the whole scrollable page: temporarily grows the window so the page fits, then renders it normally.</summary>
    private static async Task SaveFull(MainWindow w, string name)
    {
        w.UpdateLayout();
        var sv = FindScrollViewer(w.CurrentContent);
        if (sv == null) { Save(w, name); return; }
        var extra = sv.ExtentHeight - sv.ViewportHeight;
        if (extra <= 1) { Save(w, name); return; }
        var old = w.Height;
        w.Height = old + Math.Min(extra + 2, 3200);
        await Settle(250);
        Save(w, name);
        w.Height = old;
        await Settle(150);
    }

    private static System.Windows.Controls.ScrollViewer? FindScrollViewer(DependencyObject? d)
    {
        if (d == null) return null;
        if (d is System.Windows.Controls.ScrollViewer s) return s;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var r = FindScrollViewer(VisualTreeHelper.GetChild(d, i));
            if (r != null) return r;
        }
        return null;
    }

    private static void SaveFlyout(Window f, string name)
    {
        f.UpdateLayout();
        int pw = (int)Math.Ceiling(f.ActualWidth), ph = (int)Math.Ceiling(f.ActualHeight);
        var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen())
        {
            // a calm "desktop wallpaper" behind the flyout so the shadow and rounded corners are visible
            var dark = ThemeService.IsDark;
            var brush = new LinearGradientBrush(
                dark ? Color.FromRgb(0x10, 0x1a, 0x2e) : Color.FromRgb(0xc9, 0xd9, 0xee),
                dark ? Color.FromRgb(0x23, 0x1b, 0x3a) : Color.FromRgb(0xe6, 0xdc, 0xf0), 45);
            dc.DrawRectangle(brush, null, new Rect(0, 0, pw, ph));
        }
        rtb.Render(bg);
        rtb.Render((Visual)f.Content);
        Write(rtb, name);
    }

    private static void Write(BitmapSource bmp, string name)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(Path.Combine(_dir, name + ".png"));
        enc.Save(fs);
    }

    // ------------------------------------------------------------------ allow a 1280×800 window on a small CI screen

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MINMAXINFO { public POINT Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }

    private static void AllowLargeWindow(Window w)
    {
        var src = HwndSource.FromHwnd(new WindowInteropHelper(w).Handle);
        src?.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == 0x0024) // WM_GETMINMAXINFO
            {
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                mmi.MaxTrackSize = new POINT { X = 4000, Y = 4000 };
                mmi.MaxSize = new POINT { X = 4000, Y = 4000 };
                Marshal.StructureToPtr(mmi, lParam, true);
                // not handled: WPF's own handler must read the enlarged limits too
            }
            return IntPtr.Zero;
        });
    }

    /// <summary>Simulates a stopped service.</summary>
    private sealed class OfflineApi : IServiceApi
    {
        private static Exception Down() => new IpcException("Služba TimeVault neběží (nelze se připojit).");
        public bool IsDemo => true;
        public Task<StatusInfo> GetStatusAsync() => Task.FromException<StatusInfo>(Down());
        public Task<AppConfig> GetConfigAsync() => Task.FromException<AppConfig>(Down());
        public Task SaveConfigAsync(AppConfig config) => Task.FromException(Down());
        public Task RunNowAsync(string jobId, string? tag = null) => Task.FromException(Down());
        public Task RunAllAsync() => Task.FromException(Down());
        public Task CancelAsync(string? jobId) => Task.FromException(Down());
        public Task VerifyAsync(string jobId) => Task.FromException(Down());
        public Task SetPauseAsync(DateTime? untilUtc) => Task.FromException(Down());
        public Task<string> TestTargetAsync(BackupTarget target) => Task.FromException<string>(Down());
        public Task<List<SnapshotSummary>> ListSnapshotsAsync(string jobId, string? targetId) => Task.FromException<List<SnapshotSummary>>(Down());
        public Task<List<BrowseItem>> BrowseAsync(string jobId, string? targetId, string snapshotId, string? path) => Task.FromException<List<BrowseItem>>(Down());
        public Task<List<BrowseItem>> SearchAsync(string jobId, string? targetId, string snapshotId, string query) => Task.FromException<List<BrowseItem>>(Down());
        public Task<List<FileChange>> ChangesAsync(string jobId, string? targetId, string snapshotId) => Task.FromException<List<FileChange>>(Down());
        public Task<List<FileVersion>> HistoryAsync(string jobId, string? targetId, string path) => Task.FromException<List<FileVersion>>(Down());
        public Task<List<HistoryHit>> SearchHistoryAsync(string jobId, string? targetId, string query) => Task.FromException<List<HistoryHit>>(Down());
        public Task RestoreAsync(RestoreRequest request) => Task.FromException(Down());
        public Task ChangeRepoPasswordAsync(string jobId, string newPassword) => Task.FromException(Down());
        public Task ReportIdleAsync(double idleSeconds) => Task.FromException(Down());
        public Task<string> GetLogAsync() => Task.FromException<string>(Down());
        public Task<List<RunRecord>> GetRunHistoryAsync(string? jobId, int limit = 1000) => Task.FromException<List<RunRecord>>(Down());
        public Task<List<DriveInfoDto>> ListDrivesAsync() => Task.FromException<List<DriveInfoDto>>(Down());
        public Task<List<RcloneProviderInfo>> RcloneProvidersAsync() => Task.FromException<List<RcloneProviderInfo>>(Down());
        public Task RcloneCreateRemoteAsync(RcloneRemoteRequest request) => Task.FromException(Down());
        public Task<List<string>> RcloneListRemotesAsync() => Task.FromException<List<string>>(Down());
    }
}

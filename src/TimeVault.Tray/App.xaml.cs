using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using TimeVault.Core.Config;
using TimeVault.Core.Ipc;
using WinForms = System.Windows.Forms;

namespace TimeVault.Tray;

public partial class App : Application
{
    public static PipeClient Api { get; } = new(4000);
    public static App Instance => (App)Current;

    private WinForms.NotifyIcon? _tray;
    private System.Drawing.Icon? _iconOk, _iconBusy, _iconError;
    private DispatcherTimer? _timer;
    private long _lastSeq = -1;
    private MainWindow? _window;
    private Mutex? _single;
    private int _idleCounter;

    public StatusInfo? LastStatus { get; private set; }
    public AppConfig? Config { get; private set; }
    public bool ServiceReachable { get; private set; }
    public event Action? StatusUpdated;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _single = new Mutex(true, @"Local\TimeVault.Tray", out bool first);
        if (!first)
        {
            // Already running → just ask the other instance to show itself via a named event.
            try { EventWaitHandle.OpenExisting(@"Local\TimeVault.Tray.Show").Set(); } catch { }
            Shutdown();
            return;
        }
        var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\TimeVault.Tray.Show");
        ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => Dispatcher.Invoke(ShowMainWindow), null, -1, false);

        _iconOk = LoadIcon("timevault.ico");
        _iconBusy = LoadIcon("timevault-busy.ico");
        _iconError = LoadIcon("timevault-error.ico");

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Otevřít TimeVault", null, (_, _) => ShowMainWindow());
        menu.Items.Add("Zálohovat vše teď", null, async (_, _) => await SafeCall(() => Api.CallAsync(Commands.RunAll)));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Ukončit ikonu (služba běží dál)", null, (_, _) => ExitApp());

        _tray = new WinForms.NotifyIcon
        {
            Icon = _iconOk,
            Text = "TimeVault",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => ShowMainWindow();
        _tray.BalloonTipClicked += (_, _) => ShowMainWindow();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += async (_, _) => await Poll();
        _timer.Start();
        _ = Poll();
        _ = ReloadConfig();

        if (e.Args.Contains("--show")) ShowMainWindow();
    }

    private static System.Drawing.Icon LoadIcon(string name)
    {
        var info = GetResourceStream(new Uri($"pack://application:,,,/Assets/{name}"));
        return new System.Drawing.Icon(info!.Stream);
    }

    public void ShowMainWindow()
    {
        if (_window == null)
        {
            _window = new MainWindow();
            _window.Closed += (_, _) => _window = null;
        }
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void ExitApp()
    {
        _timer?.Stop();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        Shutdown();
    }

    public async Task ReloadConfig()
    {
        try { Config = await Api.CallAsync<AppConfig>(Commands.GetConfig); }
        catch { /* service down – Poll shows it */ }
    }

    private bool _polling;

    private async Task Poll()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            LastStatus = await Api.CallAsync<StatusInfo>(Commands.GetStatus);
            if (!ServiceReachable && Config == null) await ReloadConfig();
            ServiceReachable = true;

            if (++_idleCounter >= 5)
            {
                _idleCounter = 0;
                await Api.CallAsync(Commands.ReportIdle, new IdleReport { IdleSeconds = IdleTime().TotalSeconds });
            }
        }
        catch
        {
            ServiceReachable = false;
            LastStatus = null;
        }
        finally { _polling = false; }
        UpdateTray();
        StatusUpdated?.Invoke();
    }

    private void UpdateTray()
    {
        if (_tray == null) return;
        var s = LastStatus;
        if (s == null)
        {
            _tray.Icon = _iconError;
            _tray.Text = "TimeVault – služba neběží";
            return;
        }

        var running = s.Jobs.FirstOrDefault(j => j.Running);
        var jobs = Config?.Jobs ?? new();
        string Name(string id) => jobs.FirstOrDefault(j => j.Id == id)?.Name ?? "záloha";
        bool failed = s.Jobs.Any(j => j.LastResult == RunResult.Failed && jobs.Any(x => x.Id == j.JobId && x.Enabled));

        string text;
        if (running != null) { _tray.Icon = _iconBusy; text = $"Zálohuji {Name(running.JobId)} {running.Progress:P0}"; }
        else if (s.Operation != null) { _tray.Icon = _iconBusy; text = $"Obnova {s.OperationProgress:P0}"; }
        else if (failed) { _tray.Icon = _iconError; text = "Některá záloha selhala"; }
        else
        {
            _tray.Icon = _iconOk;
            var last = s.Jobs.Where(j => j.LastSuccessUtc != null).Select(j => j.LastSuccessUtc!.Value).DefaultIfEmpty().Max();
            text = last == default ? "Zatím žádná záloha" : $"Poslední záloha {last.ToLocalTime():d.M. H:mm}";
        }
        _tray.Text = Truncate("TimeVault – " + text, 63);

        // Notifications for new events
        var maxSeq = s.Events.Count == 0 ? 0 : s.Events.Max(e => e.Seq);
        if (_lastSeq < 0 || maxSeq < _lastSeq) { _lastSeq = maxSeq; return; } // first poll / service restart
        var g = Config?.General ?? new GeneralSettings();
        foreach (var ev in s.Events.Where(e => e.Seq > _lastSeq))
        {
            bool show = ev.Result switch
            {
                RunResult.Failed => g.NotifyOnFailure,
                RunResult.Warning => g.NotifyOnFailure,
                RunResult.Success or RunResult.NoChanges => g.NotifyOnSuccess || ev.Title.StartsWith("Obnova"),
                RunResult.None => g.NotifyOnWaiting,
                _ => false,
            };
            if (show)
                _tray.ShowBalloonTip(5000, ev.Title, string.IsNullOrEmpty(ev.Message) ? " " : Truncate(ev.Message, 250),
                    ev.Result is RunResult.Failed ? WinForms.ToolTipIcon.Error : ev.Result is RunResult.Warning ? WinForms.ToolTipIcon.Warning : WinForms.ToolTipIcon.Info);
        }
        _lastSeq = maxSeq;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public static async Task<bool> SafeCall(Func<Task> action)
    {
        try { await action(); return true; }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "TimeVault", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    // ---- idle time (GetLastInputInfo) ----
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    private static TimeSpan IdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime));
    }
}

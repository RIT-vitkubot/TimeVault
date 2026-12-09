using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using TimeVault.Tray.Services;
using TimeVault.Tray.Tray;

namespace TimeVault.Tray;

public partial class App : Application
{
    public static App Instance => (App)Current;
    public static AppState State { get; private set; } = null!;

    /// <summary>--screenshots only: render the main window against another state (e.g. a stopped service).</summary>
    internal static void SetStateForScreenshots(AppState state) => State = state;

    private Mutex? _single;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private DispatcherTimer? _updateTimer;
    private string _appliedTheme = "";

    /// <summary>Last error of an action started from the tray (shown inline in the flyout / main window, never as a popup).</summary>
    public event Action<string>? ErrorReported;

    private static readonly string LocalDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TimeVault");
    private static readonly string ArgsFile = Path.Combine(LocalDir, "tray-args.txt");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        CultureInfo.DefaultThreadCurrentCulture = Fmt.Cs;
        CultureInfo.DefaultThreadCurrentUICulture = Fmt.Cs;
        Thread.CurrentThread.CurrentCulture = Fmt.Cs;
        Thread.CurrentThread.CurrentUICulture = Fmt.Cs;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(XmlLanguage.GetLanguage("cs-CZ")));
        DispatcherUnhandledException += OnUnhandled;

        var args = e.Args;
        var shotsIdx = Array.FindIndex(args, a => a.Equals("--screenshots", StringComparison.OrdinalIgnoreCase));
        if (shotsIdx >= 0)
        {
            var dir = shotsIdx + 1 < args.Length ? args[shotsIdx + 1] : "screenshots";
            ThemeService.ScreenshotMode = true;
            State = new AppState(new DemoServiceApi());
            _ = Screens.ScreenshotRunner.RunAsync(dir);
            return;
        }

        _single = new Mutex(true, @"Local\TimeVault.Tray", out bool first);
        if (!first)
        {
            // Already running → hand the arguments over and ask the other instance to show itself.
            try
            {
                Directory.CreateDirectory(LocalDir);
                File.WriteAllLines(ArgsFile, args);
                EventWaitHandle.OpenExisting(@"Local\TimeVault.Tray.Show").Set();
            }
            catch { }
            Shutdown();
            return;
        }
        var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\TimeVault.Tray.Show");
        ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => Dispatcher.BeginInvoke(OnShowSignal), null, -1, false);

        ThemeService.Apply("System");
        IServiceApi api = args.Contains("--demo") ? new DemoServiceApi() : new PipeServiceApi();
        State = new AppState(api) { UiVisible = () => _window?.IsVisible == true || _tray?.FlyoutVisible == true };
        State.ConfigChanged += OnConfigChanged;

        _tray = new TrayIcon(State);
        State.Start();

        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(12) };
        _updateTimer.Tick += async (_, _) => await CheckForUpdatesAsync();
        _updateTimer.Start();
        DispatcherTimer once = new() { Interval = TimeSpan.FromSeconds(20) };
        once.Tick += async (_, _) => { once.Stop(); await CheckForUpdatesAsync(); };
        once.Start();

        HandleArgs(args);
    }

    private void OnShowSignal()
    {
        string[] args = Array.Empty<string>();
        try
        {
            if (File.Exists(ArgsFile)) { args = File.ReadAllLines(ArgsFile); File.Delete(ArgsFile); }
        }
        catch { }
        if (!HandleArgs(args)) ShowMainWindow();
    }

    /// <summary>Returns true when a window was opened.</summary>
    private bool HandleArgs(string[] args)
    {
        var h = Array.FindIndex(args, a => a.Equals("--history", StringComparison.OrdinalIgnoreCase));
        if (h >= 0 && h + 1 < args.Length)
        {
            OpenHistory(args[h + 1]);
            return true;
        }
        if (args.Contains("--show")) { ShowMainWindow(); return true; }
        return false;
    }

    private void OnConfigChanged()
    {
        var theme = State.Config?.General.Theme ?? "System";
        if (theme != _appliedTheme)
        {
            _appliedTheme = theme;
            ThemeService.Apply(theme);
        }
    }

    public async Task CheckForUpdatesAsync(bool force = false)
    {
        if (!force && State.Config?.General.CheckForUpdates == false) return;
        var u = await UpdateChecker.CheckAsync();
        State.SetUpdate(u);
    }

    public MainWindow ShowMainWindow(string? page = null)
    {
        _tray?.HideFlyout();
        if (_window == null)
        {
            _window = new MainWindow();
            _window.Closed += (_, _) => _window = null;
            MainWindow = _window;
        }
        if (page != null) _window.Navigate(page);
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        return _window;
    }

    /// <summary>Explorer integration: TimeVault.exe --history "C:\path\file.docx".</summary>
    public async void OpenHistory(string fullPath)
    {
        var w = ShowMainWindow("timeline");
        if (State.Config == null) await State.ReloadConfigAsync();
        w.Timeline.OpenPath(fullPath);
    }

    public void ReportError(string message) => ErrorReported?.Invoke(message);

    public void ExitApp()
    {
        State?.Stop();
        _tray?.Dispose();
        _window?.Close();
        Shutdown();
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(LocalDir);
            File.AppendAllText(Path.Combine(LocalDir, "tray-error.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {e.Exception}\n\n");
        }
        catch { }
        if (ThemeService.ScreenshotMode)
        {
            Screens.ScreenshotRunner.LogError(e.Exception.ToString());
            e.Handled = true;
            return;
        }
        e.Handled = true;
        ReportError("Neočekávaná chyba: " + e.Exception.Message);
    }
}

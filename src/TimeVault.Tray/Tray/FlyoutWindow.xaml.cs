using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using TimeVault.Tray.Services;
using Wpf.Ui.Controls;
using WinForms = System.Windows.Forms;

namespace TimeVault.Tray.Tray;

public sealed class FlyoutVM : Observable
{
    private string _status = "none", _headline = "", _detail = "", _pauseText = "", _updateText = "", _errorText = "";
    private bool _online, _paused, _hasUpdate, _hasError;

    public ObservableCollection<JobCardVM> Jobs { get; } = new();
    public string Status { get => _status; set => Set(ref _status, value); }
    public string Headline { get => _headline; set => Set(ref _headline, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public bool Online { get => _online; set { if (Set(ref _online, value)) Raise(nameof(JobsVisibility)); } }
    public Visibility JobsVisibility => Vis.Of(_online && Jobs.Count > 0);
    public bool Paused
    {
        get => _paused;
        set { if (Set(ref _paused, value)) { Raise(nameof(PausedVisibility)); Raise(nameof(PauseIcon)); Raise(nameof(PauseButtonText)); } }
    }
    public Visibility PausedVisibility => Vis.Of(_paused);
    public string PauseText { get => _pauseText; set => Set(ref _pauseText, value); }
    public IconElement PauseIcon => new SymbolIcon(_paused ? SymbolRegular.Play24 : SymbolRegular.Pause24);
    public string PauseButtonText => _paused ? "Pokračovat" : "Pozastavit";
    public bool HasUpdate { get => _hasUpdate; set { if (Set(ref _hasUpdate, value)) Raise(nameof(UpdateVisibility)); } }
    public Visibility UpdateVisibility => Vis.Of(_hasUpdate);
    public string UpdateText { get => _updateText; set => Set(ref _updateText, value); }
    public bool HasError { get => _hasError; set { if (Set(ref _hasError, value)) Raise(nameof(ErrorVisibility)); } }
    public Visibility ErrorVisibility => Vis.Of(_hasError);
    public string ErrorText { get => _errorText; set => Set(ref _errorText, value); }

    public void Update(AppState app)
    {
        var o = app.ComputeOverall();
        Status = StatusKind.Of(o.Health);
        Headline = o.Headline;
        Detail = o.Detail;
        Online = app.Online;
        Paused = app.IsPaused;
        PauseText = Fmt.PauseText(app.Status?.PausedUntilUtc);
        HasUpdate = app.Update != null;
        UpdateText = app.Update != null ? $"Je dostupná verze {app.Update.Version.ToString(3)}" : "";
        JobCardVM.Sync(Jobs, app);
        Raise(nameof(JobsVisibility));
    }
}

/// <summary>Windows 11-style quick panel shown above the tray icon.</summary>
public partial class FlyoutWindow : Window
{
    private readonly AppState _state;
    public FlyoutVM VM { get; } = new();

    public FlyoutWindow(AppState state)
    {
        _state = state;
        InitializeComponent();
        DataContext = VM;
        _state.Changed += Refresh;
        _state.ConfigChanged += Refresh;
        _state.UpdateChanged += Refresh;
        App.Instance.ErrorReported += OnError;
        Deactivated += (_, _) => { if (!ThemeService.ScreenshotMode) Hide(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Hide(); };
        SizeChanged += (_, _) => { if (IsVisible && !ThemeService.ScreenshotMode) Position(); };
        Closed += (_, _) =>
        {
            _state.Changed -= Refresh; _state.ConfigChanged -= Refresh; _state.UpdateChanged -= Refresh;
            App.Instance.ErrorReported -= OnError;
        };
        Refresh();
    }

    public void Refresh() => VM.Update(_state);

    private void OnError(string msg)
    {
        VM.ErrorText = msg;
        VM.HasError = true;
    }

    public void ShowNearTray()
    {
        Refresh();
        Left = -30000; Top = -30000;
        Show();
        UpdateLayout();
        Position();
        Activate();
        Focus();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(28, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
    }

    // ------------------------------------------------------------ placement (pixels, per-monitor DPI)

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    private void Position()
    {
        var cursor = WinForms.Cursor.Position;
        var screen = WinForms.Screen.FromPoint(cursor);
        var wa = screen.WorkingArea;
        var b = screen.Bounds;
        double scale = 1;
        try
        {
            var mon = MonitorFromPoint(new POINT { X = cursor.X, Y = cursor.Y }, 2);
            if (GetDpiForMonitor(mon, 0, out var dx, out _) == 0) scale = dx / 96.0;
        }
        catch { }

        int w = (int)Math.Ceiling(ActualWidth * scale), h = (int)Math.Ceiling(ActualHeight * scale);
        int inset = (int)Math.Round(4 * scale); // 16 DIP transparent shadow margin – 12 DIP visual gap
        int x = wa.Right - w + inset, y = wa.Bottom - h + inset;          // taskbar at the bottom (default)
        if (wa.Top > b.Top) y = wa.Top - inset;                           // taskbar at the top
        else if (wa.Left > b.Left) { x = wa.Left - inset; }               // taskbar on the left
        else if (wa.Right < b.Right) { x = wa.Right - w + inset; }        // taskbar on the right

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010); // NOSIZE | NOZORDER | NOACTIVATE
    }

    // ------------------------------------------------------------ actions

    private async void RunAll_Click(object sender, RoutedEventArgs e) => await Actions.RunAll();

    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (_state.IsPaused) { await Actions.Resume(); return; }
        if (PauseButton.ContextMenu is { } m)
        {
            m.PlacementTarget = PauseButton;
            m.IsOpen = true;
        }
    }

    private async void Pause1h_Click(object sender, RoutedEventArgs e) => await Actions.Pause(PauseKind.OneHour);
    private async void PauseTomorrow_Click(object sender, RoutedEventArgs e) => await Actions.Pause(PauseKind.Tomorrow);
    private async void PauseForever_Click(object sender, RoutedEventArgs e) => await Actions.Pause(PauseKind.UntilResumed);
    private async void Resume_Click(object sender, RoutedEventArgs e) => await Actions.Resume();

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        App.Instance.ShowMainWindow();
    }

    private void Update_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        App.Instance.ShowMainWindow("settings");
    }

    private void DismissError_Click(object sender, RoutedEventArgs e) => VM.HasError = false;
}

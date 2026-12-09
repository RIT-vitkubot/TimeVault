using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TimeVault.Tray.Pages;
using TimeVault.Tray.Services;
using TimeVault.Tray.Tray;
using Wpf.Ui.Controls;

namespace TimeVault.Tray;

/// <summary>Implemented by pages that want to refresh when shown.</summary>
public interface IPage
{
    void OnNavigatedTo();
}

public partial class MainWindow : FluentWindow
{
    public static MainWindow? Instance { get; private set; }

    private readonly Dictionary<string, UserControl> _pages = new();
    private string _current = "dashboard";
    private readonly DispatcherTimer _messageTimer = new() { Interval = TimeSpan.FromSeconds(7) };
    private TaskCompletionSource<string?>? _dialog;
    private AppState State => App.State;

    public MainWindow()
    {
        Instance = this;
        InitializeComponent();
        if (ThemeService.ScreenshotMode) WindowBackdropType = WindowBackdropType.None;
        _messageTimer.Tick += (_, _) => { _messageTimer.Stop(); HideMessage(); };
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(InfoBar.IsOpenProperty, typeof(InfoBar))
            .AddValueChanged(MessageBar, (_, _) => { if (!MessageBar.IsOpen) MessageBar.Visibility = Visibility.Collapsed; });

        State.Changed += OnState;
        State.ConfigChanged += OnState;
        State.UpdateChanged += OnState;
        App.Instance.ErrorReported += OnError;
        Closed += (_, _) =>
        {
            State.Changed -= OnState; State.ConfigChanged -= OnState; State.UpdateChanged -= OnState;
            App.Instance.ErrorReported -= OnError;
            if (Instance == this) Instance = null;
        };

        HideMessage();
        Nav.SelectedIndex = 0;
        OnState();
    }

    // ------------------------------------------------------------------ navigation

    public UserControl GetPage(string key)
    {
        if (!_pages.TryGetValue(key, out var p))
        {
            p = key switch
            {
                "jobs" => new JobsPage(),
                "timeline" => new TimelinePage(),
                "targets" => new TargetsPage(),
                "history" => new HistoryPage(),
                "settings" => new SettingsPage(),
                _ => new DashboardPage(),
            };
            _pages[key] = p;
        }
        return p;
    }

    public TimelinePage Timeline => (TimelinePage)GetPage("timeline");

    public void Navigate(string key)
    {
        foreach (ListBoxItem item in Nav.Items)
            if ((string)item.Tag == key) { Nav.SelectedItem = item; break; }
        ShowPage(key);
    }

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is ListBoxItem { Tag: string key }) ShowPage(key);
    }

    private void ShowPage(string key)
    {
        _current = key;
        var page = GetPage(key);
        if (PageHost.Content != page) PageHost.Content = page;
        (page as IPage)?.OnNavigatedTo();
    }

    /// <summary>Shows an editor (job / target) in place of the current page.</summary>
    public void ShowEditor(UserControl editor) => PageHost.Content = editor;

    public void CloseEditor(string? navigateTo = null) => Navigate(navigateTo ?? _current);

    public string CurrentPage => _current;

    public DependencyObject? CurrentContent => PageHost.Content as DependencyObject;

    public void CancelDialog() => DialogCancel_Click(this, new RoutedEventArgs());

    // ------------------------------------------------------------------ state

    private void OnState()
    {
        var o = State.ComputeOverall();
        SideStatusIcon.Tag = StatusKind.Of(o.Health);
        SideHeadline.Text = o.Headline;
        SideDetail.Text = o.Health == Health.Offline ? "Zálohy neprobíhají" : o.Health == Health.Running ? o.Detail : Fmt.Ago(LastSuccess());
        SideDetail.ToolTip = o.Detail;

        OfflineBar.IsOpen = !State.Online;
        OfflineBar.Visibility = Vis.Of(!State.Online);
        if (State.OfflineReason != null) OfflineBar.ToolTip = State.OfflineReason;
        PauseBar.IsOpen = State.Online && State.IsPaused;
        PauseBar.Visibility = Vis.Of(PauseBar.IsOpen);
        PauseBar.Message = Fmt.PauseText(State.Status?.PausedUntilUtc) + ". Ruční zálohy fungují dál.";

        UpdateBar.Visibility = Vis.Of(State.Update != null);
        if (State.Update != null) UpdateText.Text = $"Je dostupná nová verze TimeVault {State.Update.Version.ToString(3)} (máš {UpdateChecker.CurrentVersion.ToString(3)}).";

        RunAllButton.IsEnabled = State.Online;
        ServiceDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, State.Online ? "SystemFillColorSuccessBrush" : "SystemFillColorCriticalBrush");
        ServiceText.Text = State.Online
            ? $"Služba běží · verze {State.Status?.Version}" + (State.Api.IsDemo ? " (ukázková data)" : "")
            : "Služba TimeVault neběží";
    }

    private DateTime? LastSuccess() =>
        State.Status?.Jobs.Where(j => j.LastSuccessUtc != null).Select(j => j.LastSuccessUtc).DefaultIfEmpty(null).Max() is { } d
            ? d : null;

    // ------------------------------------------------------------------ inline messages

    public void ShowMessage(string text, InfoBarSeverity severity = InfoBarSeverity.Error, string? title = null)
    {
        MessageBar.Title = title ?? severity switch
        {
            InfoBarSeverity.Success => "Hotovo",
            InfoBarSeverity.Warning => "Upozornění",
            InfoBarSeverity.Informational => "Informace",
            _ => "Chyba",
        };
        MessageBar.Message = text;
        MessageBar.Severity = severity;
        MessageBar.IsOpen = true;
        MessageBar.Visibility = Visibility.Visible;
        _messageTimer.Stop();
        if (severity is InfoBarSeverity.Success or InfoBarSeverity.Informational) _messageTimer.Start();
    }

    public void HideMessage()
    {
        MessageBar.IsOpen = false;
        MessageBar.Visibility = Visibility.Collapsed;
    }

    private void OnError(string msg) => ShowMessage(msg);

    /// <summary>Runs a service call, shows errors inline. Returns false on failure.</summary>
    public async Task<bool> Try(Func<Task> action, string? success = null)
    {
        try
        {
            await action();
            if (success != null) ShowMessage(success, InfoBarSeverity.Success);
            return true;
        }
        catch (Exception ex)
        {
            ShowMessage(ex.Message);
            return false;
        }
    }

    // ------------------------------------------------------------------ modal overlay

    public async Task<bool> ConfirmAsync(string title, string message, string primary = "OK") =>
        await ShowDialog(title, message, primary, null) != null;

    public Task<string?> PromptAsync(string title, string message, string placeholder, string primary = "OK") =>
        ShowDialog(title, message, primary, placeholder);

    private Task<string?> ShowDialog(string title, string message, string primary, string? placeholder)
    {
        _dialog?.TrySetResult(null);
        _dialog = new TaskCompletionSource<string?>();
        DialogTitle.Text = title;
        DialogText.Text = message;
        DialogText.Visibility = Vis.Of(!string.IsNullOrEmpty(message));
        DialogPrimary.Content = primary;
        DialogInput.Visibility = Vis.Of(placeholder != null);
        DialogInput.PlaceholderText = placeholder ?? "";
        DialogInput.Text = "";
        Overlay.Visibility = Visibility.Visible;
        if (placeholder != null) Dispatcher.BeginInvoke(() => DialogInput.Focus(), DispatcherPriority.Input);
        return _dialog.Task;
    }

    private void DialogPrimary_Click(object sender, RoutedEventArgs e)
    {
        Overlay.Visibility = Visibility.Collapsed;
        _dialog?.TrySetResult(DialogInput.Visibility == Visibility.Visible ? DialogInput.Text : "");
    }

    private void DialogCancel_Click(object sender, RoutedEventArgs e)
    {
        Overlay.Visibility = Visibility.Collapsed;
        _dialog?.TrySetResult(null);
    }

    // ------------------------------------------------------------------ actions

    private async void RunAll_Click(object sender, RoutedEventArgs e) =>
        await Try(async () => { await State.Api.RunAllAsync(); await State.RefreshAsync(); }, "Zálohy byly spuštěny.");

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (State.Update is not { } u) return;
        UpdateButton.IsEnabled = false;
        var progress = new Progress<double>(p => UpdateButton.Content = $"Stahuji… {p:P0}");
        var ok = await Try(() => UpdateChecker.DownloadAndRunAsync(u, progress));
        UpdateButton.Content = ok ? "Instalátor spuštěn" : "Stáhnout a nainstalovat";
        UpdateButton.IsEnabled = !ok;
    }
}

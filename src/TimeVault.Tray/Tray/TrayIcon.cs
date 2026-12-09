using System.Windows;
using TimeVault.Tray.Services;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace TimeVault.Tray.Tray;

/// <summary>Tray actions shared by the flyout, the context menu and the main window. Errors are reported inline, never as popups.</summary>
public static class Actions
{
    public static async Task<bool> Run(Func<IServiceApi, Task> action)
    {
        try
        {
            await action(App.State.Api);
            await App.State.RefreshAsync();
            return true;
        }
        catch (Exception ex)
        {
            App.Instance.ReportError(ex.Message);
            return false;
        }
    }

    public static Task<bool> RunAll() => Run(api => api.RunAllAsync());
    public static Task<bool> Resume() => Run(api => api.SetPauseAsync(null));
    public static Task<bool> Pause(PauseKind kind) => Run(api => api.SetPauseAsync(PauseUntil(kind)));

    public static DateTime PauseUntil(PauseKind kind) => kind switch
    {
        PauseKind.OneHour => DateTime.UtcNow.AddHours(1),
        PauseKind.Tomorrow => DateTime.Today.AddDays(1).AddHours(7).ToUniversalTime(),
        _ => DateTime.MaxValue,
    };
}

public enum PauseKind { OneHour, Tomorrow, UntilResumed }

/// <summary>Notification area icon: left click = flyout, right click = small menu. No balloon notifications.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly AppState _state;
    private readonly WinForms.NotifyIcon _icon;
    private readonly Drawing.Icon _ok, _busy, _error, _paused;
    private FlyoutWindow? _flyout;
    private DateTime _flyoutHiddenAt = DateTime.MinValue;
    private readonly WinForms.ToolStripMenuItem _pauseItem, _resumeItem;

    public bool FlyoutVisible => _flyout?.IsVisible == true;

    public TrayIcon(AppState state)
    {
        _state = state;
        _ok = LoadIcon("timevault.ico");
        _busy = LoadIcon("timevault-busy.ico");
        _error = LoadIcon("timevault-error.ico");
        _paused = LoadIcon("timevault-paused.ico");

        var menu = new WinForms.ContextMenuStrip { ShowImageMargin = false, Font = new Drawing.Font("Segoe UI", 9.5f), Padding = new WinForms.Padding(4) };
        var open = new WinForms.ToolStripMenuItem("Otevřít TimeVault", null, (_, _) => App.Instance.ShowMainWindow()) { Font = new Drawing.Font("Segoe UI", 9.5f, Drawing.FontStyle.Bold) };
        menu.Items.Add(open);
        menu.Items.Add(new WinForms.ToolStripMenuItem("Zálohovat vše teď", null, async (_, _) => await Actions.RunAll()));
        _pauseItem = new WinForms.ToolStripMenuItem("Pozastavit zálohy");
        _pauseItem.DropDownItems.Add("Na 1 hodinu", null, async (_, _) => await Actions.Pause(PauseKind.OneHour));
        _pauseItem.DropDownItems.Add("Do zítřka (7:00)", null, async (_, _) => await Actions.Pause(PauseKind.Tomorrow));
        _pauseItem.DropDownItems.Add("Do odvolání", null, async (_, _) => await Actions.Pause(PauseKind.UntilResumed));
        menu.Items.Add(_pauseItem);
        _resumeItem = new WinForms.ToolStripMenuItem("Pokračovat v zálohování", null, async (_, _) => await Actions.Resume());
        menu.Items.Add(_resumeItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(new WinForms.ToolStripMenuItem("Ukončit ikonu (služba zálohuje dál)", null, (_, _) => App.Instance.ExitApp()));
        menu.Opening += (_, _) =>
        {
            HideFlyout();
            _pauseItem.Visible = !_state.IsPaused;
            _resumeItem.Visible = _state.IsPaused;
            menu.Renderer = new ModernMenuRenderer(ThemeService.IsDark);
            foreach (var dd in new[] { _pauseItem.DropDown }) { dd.Renderer = menu.Renderer; dd.Font = menu.Font; dd.Padding = menu.Padding; }
            foreach (WinForms.ToolStripItem it in menu.Items) it.Padding = new WinForms.Padding(6, 5, 6, 5);
            foreach (WinForms.ToolStripItem it in _pauseItem.DropDownItems) it.Padding = new WinForms.Padding(6, 5, 6, 5);
            if (_pauseItem.DropDown is WinForms.ToolStripDropDownMenu ddm) ddm.ShowImageMargin = false;
        };

        _icon = new WinForms.NotifyIcon { Icon = _ok, Text = "TimeVault", Visible = true, ContextMenuStrip = menu };
        _icon.MouseUp += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) ToggleFlyout(); };
        _state.Changed += Update;
        Update();
    }

    private static Drawing.Icon LoadIcon(string name)
    {
        var info = Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/{name}"))!;
        // ask for the small size so Windows does not downscale the 256 px frame badly
        return new Drawing.Icon(info.Stream, WinForms.SystemInformation.SmallIconSize);
    }

    public void ToggleFlyout()
    {
        if (FlyoutVisible) { HideFlyout(); return; }
        // the click on the icon deactivated (and hid) the flyout a moment ago → treat as "close"
        if ((DateTime.UtcNow - _flyoutHiddenAt).TotalMilliseconds < 350) return;
        if (_flyout == null)
        {
            _flyout = new FlyoutWindow(_state);
            _flyout.IsVisibleChanged += (_, _) => { if (_flyout?.IsVisible == false) _flyoutHiddenAt = DateTime.UtcNow; };
        }
        _flyout.ShowNearTray();
        _ = _state.RefreshAsync();
    }

    public void HideFlyout()
    {
        if (FlyoutVisible) _flyout!.Hide();
    }

    private void Update()
    {
        var o = _state.ComputeOverall();
        _icon.Icon = o.Health switch
        {
            Health.Running => _busy,
            Health.Error or Health.Offline => _error,
            Health.Paused => _paused,
            _ => _ok,
        };
        var text = "TimeVault – " + o.Headline;
        if (o.Health is Health.Ok or Health.Running) text += "\n" + o.Detail;
        _icon.Text = text.Length > 127 ? text[..126] + "…" : text;
    }

    public void Dispose()
    {
        _state.Changed -= Update;
        _icon.Visible = false;
        _icon.Dispose();
        _flyout?.Close();
    }
}

/// <summary>Windows 11-like flat rendering of the WinForms tray context menu.</summary>
internal sealed class ModernMenuRenderer : WinForms.ToolStripProfessionalRenderer
{
    private readonly bool _dark;
    private readonly Drawing.Color _bg, _fg, _hover, _border, _sep;

    public ModernMenuRenderer(bool dark) : base(new Colors(dark))
    {
        _dark = dark;
        _bg = dark ? Drawing.Color.FromArgb(44, 44, 44) : Drawing.Color.FromArgb(249, 249, 249);
        _fg = dark ? Drawing.Color.FromArgb(255, 255, 255) : Drawing.Color.FromArgb(26, 26, 26);
        _hover = dark ? Drawing.Color.FromArgb(61, 61, 61) : Drawing.Color.FromArgb(234, 234, 234);
        _border = dark ? Drawing.Color.FromArgb(70, 70, 70) : Drawing.Color.FromArgb(220, 220, 220);
        _sep = dark ? Drawing.Color.FromArgb(70, 70, 70) : Drawing.Color.FromArgb(225, 225, 225);
        RoundedEdges = false;
    }

    protected override void OnRenderToolStripBackground(WinForms.ToolStripRenderEventArgs e)
    {
        using var b = new Drawing.SolidBrush(_bg);
        e.Graphics.FillRectangle(b, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(WinForms.ToolStripRenderEventArgs e)
    {
        using var p = new Drawing.Pen(_border);
        var r = e.AffectedBounds; r.Width -= 1; r.Height -= 1;
        e.Graphics.DrawRectangle(p, r);
    }

    protected override void OnRenderMenuItemBackground(WinForms.ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        e.Graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var r = new Drawing.Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2);
        using var path = Rounded(r, 4);
        using var b = new Drawing.SolidBrush(_hover);
        e.Graphics.FillPath(b, path);
    }

    protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? _fg : Drawing.Color.Gray;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(WinForms.ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = _fg;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderSeparator(WinForms.ToolStripSeparatorRenderEventArgs e)
    {
        using var p = new Drawing.Pen(_sep);
        var y = e.Item.Height / 2;
        e.Graphics.DrawLine(p, 8, y, e.Item.Width - 8, y);
    }

    private static Drawing.Drawing2D.GraphicsPath Rounded(Drawing.Rectangle r, int rad)
    {
        var p = new Drawing.Drawing2D.GraphicsPath();
        var d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private sealed class Colors(bool dark) : WinForms.ProfessionalColorTable
    {
        private Drawing.Color Bg => dark ? Drawing.Color.FromArgb(44, 44, 44) : Drawing.Color.FromArgb(249, 249, 249);
        public override Drawing.Color ToolStripDropDownBackground => Bg;
        public override Drawing.Color ImageMarginGradientBegin => Bg;
        public override Drawing.Color ImageMarginGradientMiddle => Bg;
        public override Drawing.Color ImageMarginGradientEnd => Bg;
        public override Drawing.Color MenuBorder => Bg;
        public override Drawing.Color MenuItemBorder => Drawing.Color.Transparent;
    }
}

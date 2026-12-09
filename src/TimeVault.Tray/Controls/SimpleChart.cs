using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TimeVault.Tray.Services;

namespace TimeVault.Tray.Controls;

public sealed record ChartPoint(DateTime Day, double Value, string Label, bool Problem = false);

/// <summary>Lightweight bar / area chart drawn with DrawingContext (no chart library).</summary>
public sealed class SimpleChart : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(nameof(Points), typeof(IReadOnlyList<ChartPoint>), typeof(SimpleChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty AreaProperty = DependencyProperty.Register(nameof(Area), typeof(bool), typeof(SimpleChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<ChartPoint>? Points { get => (IReadOnlyList<ChartPoint>?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
    /// <summary>Area/line chart instead of bars.</summary>
    public bool Area { get => (bool)GetValue(AreaProperty); set => SetValue(AreaProperty, value); }
    public Func<double, string> AxisFormat { get; set; } = v => v.ToString("N0", CultureInfo.CurrentCulture);

    private const double LeftAxis = 64, BottomAxis = 24, TopPad = 8;
    private int _hover = -1;

    public SimpleChart()
    {
        ThemeService.Changed += InvalidateVisual;
        Unloaded += (_, _) => ThemeService.Changed -= InvalidateVisual;
        Loaded += (_, _) => { ThemeService.Changed -= InvalidateVisual; ThemeService.Changed += InvalidateVisual; };
        ToolTipService.SetInitialShowDelay(this, 0);
    }

    private Brush Res(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pts = Points;
        if (pts == null || pts.Count == 0) return;
        var x = e.GetPosition(this).X - LeftAxis;
        var w = (ActualWidth - LeftAxis) / pts.Count;
        var i = (int)Math.Floor(x / w);
        if (i < 0 || i >= pts.Count) { ToolTip = null; return; }
        if (i != _hover)
        {
            _hover = i;
            ToolTip = $"{pts[i].Day:d. M. yyyy}\n{pts[i].Label}";
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth; var h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // hit testing
        var pts = Points;
        var text = Res("TextFillColorTertiaryBrush", Brushes.Gray);
        var grid = Res("DividerStrokeColorDefaultBrush", Brushes.LightGray);
        var accent = Res("AccentFillColorDefaultBrush", Brushes.SteelBlue);
        var critical = Res("SystemFillColorCriticalBrush", Brushes.IndianRed);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var face = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        FormattedText Ft(string s) => new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, 11, text, dpi);

        if (pts == null || pts.Count == 0 || pts.All(p => p.Value <= 0))
        {
            var t = Ft("Zatím nejsou k dispozici žádná data.");
            dc.DrawText(t, new Point((w - t.Width) / 2, (h - t.Height) / 2));
            return;
        }

        var plotW = w - LeftAxis; var plotH = h - BottomAxis - TopPad;
        if (plotW <= 10 || plotH <= 10) return;
        var max = Math.Max(1, pts.Max(p => p.Value));
        var nice = NiceMax(max);
        var gridPen = new Pen(grid, 1); gridPen.Freeze();

        for (int g = 0; g <= 4; g++)
        {
            var v = nice * g / 4;
            var y = Math.Round(TopPad + plotH - plotH * g / 4) + 0.5;
            dc.DrawLine(gridPen, new Point(LeftAxis, y), new Point(w, y));
            var lbl = Ft(AxisFormat(v));
            dc.DrawText(lbl, new Point(LeftAxis - 10 - lbl.Width, y - lbl.Height / 2));
        }

        var slot = plotW / pts.Count;
        if (!Area)
        {
            var bw = Math.Max(2, Math.Min(28, slot * 0.62));
            for (int i = 0; i < pts.Count; i++)
            {
                var bh = plotH * pts[i].Value / nice;
                var x = LeftAxis + slot * i + (slot - bw) / 2;
                var brush = i == _hover ? Res("AccentFillColorSecondaryBrush", accent) : accent;
                if (bh > 0.5)
                {
                    var r = new Rect(x, TopPad + plotH - bh, bw, bh);
                    var rad = Math.Min(3, Math.Min(bw / 2, bh / 2));
                    dc.DrawRoundedRectangle(brush, null, r, rad, rad);
                    if (bh > rad) dc.DrawRectangle(brush, null, new Rect(x, r.Bottom - rad, bw, rad)); // square bottom
                }
                if (pts[i].Problem)
                    dc.DrawEllipse(critical, null, new Point(x + bw / 2, TopPad + plotH - bh - 6), 2.5, 2.5);
            }
        }
        else
        {
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                Point P(int i) => new(LeftAxis + slot * i + slot / 2, TopPad + plotH - plotH * pts[i].Value / nice);
                ctx.BeginFigure(new Point(LeftAxis + slot / 2, TopPad + plotH), true, true);
                for (int i = 0; i < pts.Count; i++) ctx.LineTo(P(i), true, true);
                ctx.LineTo(new Point(LeftAxis + slot * (pts.Count - 1) + slot / 2, TopPad + plotH), true, true);
            }
            geo.Freeze();
            var fill = accent.Clone(); fill.Opacity = 0.18;
            dc.DrawGeometry(fill, null, geo);
            var line = new Pen(accent, 2) { LineJoin = PenLineJoin.Round };
            var lg = new StreamGeometry();
            using (var ctx = lg.Open())
            {
                ctx.BeginFigure(new Point(LeftAxis + slot / 2, TopPad + plotH - plotH * pts[0].Value / nice), false, false);
                for (int i = 1; i < pts.Count; i++) ctx.LineTo(new Point(LeftAxis + slot * i + slot / 2, TopPad + plotH - plotH * pts[i].Value / nice), true, true);
            }
            dc.DrawGeometry(null, line, lg);
            if (_hover >= 0 && _hover < pts.Count)
                dc.DrawEllipse(accent, new Pen(Res("SolidBackgroundFillColorBaseBrush", Brushes.White), 2),
                    new Point(LeftAxis + slot * _hover + slot / 2, TopPad + plotH - plotH * pts[_hover].Value / nice), 4.5, 4.5);
        }

        // x labels: about 6 of them
        var step = Math.Max(1, (int)Math.Ceiling(pts.Count / 6.0));
        for (int i = pts.Count - 1; i >= 0; i -= step)
        {
            var lbl = Ft(pts[i].Day.Date == DateTime.Today ? "dnes" : pts[i].Day.ToString("d. M.", CultureInfo.CurrentCulture));
            var cx = LeftAxis + slot * i + slot / 2;
            dc.DrawText(lbl, new Point(Math.Min(w - lbl.Width, cx - lbl.Width / 2), TopPad + plotH + 6));
        }
    }

    private static double NiceMax(double v)
    {
        var exp = Math.Pow(1024, Math.Floor(Math.Log(Math.Max(v, 1), 1024)));
        var m = v / exp;
        double[] steps = { 1, 2, 4, 5, 8, 10, 20, 25, 40, 50, 80, 100, 200, 250, 400, 500, 800, 1000, 1024 };
        foreach (var s in steps) if (m <= s) return s * exp;
        return v;
    }
}

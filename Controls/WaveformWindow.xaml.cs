using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ScopeWorkbench.Controls;

/// <summary>
/// 简易波形预览：把 :WAV:DATA? 读到的采样点画成曲线。
/// 只用 WPF 原生 Canvas/Polyline，不引入任何第三方绘图库。
/// </summary>
public partial class WaveformWindow : Window
{
    public sealed record Trace(string Name, double[] Times, double[] Volts, Color Color);

    private IReadOnlyList<Trace> _traces;

    // 与主界面一致的深色配色，避免打开时突兀。
    private static readonly Brush GridBrush = new SolidColorBrush(Color.FromRgb(0x1B, 0x27, 0x40));
    private static readonly Brush AxisBrush = new SolidColorBrush(Color.FromRgb(0x5A, 0x6B, 0x84));
    private static readonly Brush LabelBrush = new SolidColorBrush(Color.FromRgb(0x7C, 0x8D, 0xB0));

    public WaveformWindow(IReadOnlyList<Trace> traces, Func<Task<IReadOnlyList<Trace>>>? refresh = null)
    {
        InitializeComponent();
        _traces = traces;
        _refresh = refresh;
        BuildLegend();
        Loaded += (_, _) => Draw();
        SizeChanged += (_, _) => Draw();

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _liveTimer.Tick += async (_, _) => await RefreshLiveAsync();
    }

    private readonly Func<Task<IReadOnlyList<Trace>>>? _refresh;
    private readonly DispatcherTimer _liveTimer;
    private bool _liveBusy;

    private async Task RefreshLiveAsync()
    {
        if (_liveBusy || _refresh == null) return;
        _liveBusy = true;
        try
        {
            var fresh = await _refresh();
            if (fresh.Count > 0)
            {
                _traces = fresh;
                BuildLegend();
                Draw();
                Title = $"波形预览（实时）  {DateTime.Now:HH:mm:ss}";
            }
        }
        catch { /* 单次失败不影响下一帧 */ }
        finally { _liveBusy = false; }
    }

    private void LiveToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (LiveToggle == null) return;
        if (LiveToggle.IsChecked == true && _refresh != null)
        {
            _liveTimer.Start();
            LiveToggle.Content = "实时 ON";
        }
        else
        {
            _liveTimer.Stop();
            LiveToggle.Content = "实时";
        }
    }

    private void BuildLegend()
    {
        LegendPanel.Children.Clear();
        foreach (var t in _traces)
        {
            var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 16, 0) };
            item.Children.Add(new Rectangle
            {
                Width = 14,
                Height = 3,
                Fill = new SolidColorBrush(t.Color),
                VerticalAlignment = VerticalAlignment.Center,
                RadiusX = 1.5,
                RadiusY = 1.5
            });
            item.Children.Add(new TextBlock
            {
                Text = t.Name,
                Foreground = LabelBrush,
                FontSize = 12,
                Margin = new Thickness(6, 0, 0, 0)
            });
            LegendPanel.Children.Add(item);
        }
    }

    private void Draw()
    {
        if (PlotCanvas == null || !IsLoaded) return;

        double w = PlotCanvas.ActualWidth;
        double h = PlotCanvas.ActualHeight;
        if (w < 40 || h < 40) return;

        PlotCanvas.Children.Clear();

        var valid = _traces.Where(t => t.Volts.Length > 1).ToList();
        if (valid.Count == 0)
        {
            EmptyHint.Text = "没有可显示的波形数据";
            EmptyHint.Visibility = Visibility.Visible;
            return;
        }
        EmptyHint.Visibility = Visibility.Collapsed;

        double tMin = valid.Min(t => t.Times[0]);
        double tMax = valid.Max(t => t.Times[^1]);
        double vMin = valid.Min(t => t.Volts.Min());
        double vMax = valid.Max(t => t.Volts.Max());
        if (Math.Abs(tMax - tMin) < 1e-15) tMax = tMin + 1;
        if (Math.Abs(vMax - vMin) < 1e-12)
        {
            vMin -= 0.5;
            vMax += 0.5;
        }

        // 留出边距给刻度文字
        const double left = 64, right = 16, top = 14, bottom = 34;
        double plotW = w - left - right;
        double plotH = h - top - bottom;
        if (plotW < 20 || plotH < 20) return;

        // 网格 + 刻度
        const int rows = 6, cols = 8;
        for (int i = 0; i <= rows; i++)
        {
            double y = top + plotH * i / rows;
            PlotCanvas.Children.Add(new Line
            {
                X1 = left, Y1 = y, X2 = left + plotW, Y2 = y,
                Stroke = GridBrush, StrokeThickness = 1
            });
            double v = vMax - (vMax - vMin) * i / rows;
            AddLabel(FormatSmall(v) + " V", 4, y - 8, LabelBrush);
        }
        for (int i = 0; i <= cols; i++)
        {
            double x = left + plotW * i / cols;
            PlotCanvas.Children.Add(new Line
            {
                X1 = x, Y1 = top, X2 = x, Y2 = top + plotH,
                Stroke = GridBrush, StrokeThickness = 1
            });
            double tv = tMin + (tMax - tMin) * i / cols;
            var lbl = new TextBlock
            {
                Text = FormatTime(tv),
                Foreground = LabelBrush,
                FontSize = 10
            };
            lbl.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(lbl, Math.Min(x - lbl.DesiredSize.Width / 2, left + plotW - lbl.DesiredSize.Width));
            Canvas.SetTop(lbl, top + plotH + 8);
            PlotCanvas.Children.Add(lbl);
        }

        // 坐标轴
        PlotCanvas.Children.Add(new Line
        {
            X1 = left, Y1 = top, X2 = left, Y2 = top + plotH,
            Stroke = AxisBrush, StrokeThickness = 1
        });
        PlotCanvas.Children.Add(new Line
        {
            X1 = left, Y1 = top + plotH, X2 = left + plotW, Y2 = top + plotH,
            Stroke = AxisBrush, StrokeThickness = 1
        });

        // 曲线：抽稀到像素级，避免 1000 点 × 4 通道产生过多线段
        int stride = Math.Max(1, valid.Max(t => t.Volts.Length) / Math.Max(1, (int)plotW));
        foreach (var t in valid)
        {
            var poly = new Polyline
            {
                Stroke = new SolidColorBrush(t.Color),
                StrokeThickness = 1.4,
                StrokeLineJoin = PenLineJoin.Round,
                SnapsToDevicePixels = true
            };
            for (int i = 0; i < t.Volts.Length; i += stride)
            {
                double x = left + (t.Times[i] - tMin) / (tMax - tMin) * plotW;
                double y = top + plotH - (t.Volts[i] - vMin) / (vMax - vMin) * plotH;
                poly.Points.Add(new Point(x, y));
            }
            // 保证末点也在（抽稀可能跳过）
            int last = t.Volts.Length - 1;
            poly.Points.Add(new Point(
                left + (t.Times[last] - tMin) / (tMax - tMin) * plotW,
                top + plotH - (t.Volts[last] - vMin) / (vMax - vMin) * plotH));
            PlotCanvas.Children.Add(poly);
        }

        AxisInfo.Text = string.Format(CultureInfo.InvariantCulture,
            "时间 {0} ~ {1}    电压 {2} ~ {3}    {4}",
            FormatTime(tMin), FormatTime(tMax), FormatSmall(vMin) + " V", FormatSmall(vMax) + " V",
            string.Join(" / ", valid.Select(t => $"{t.Name}:{t.Volts.Length}点")));
    }

    private void AddLabel(string text, double x, double y, Brush brush)
    {
        var tb = new TextBlock { Text = text, Foreground = brush, FontSize = 10 };
        Canvas.SetLeft(tb, x);
        Canvas.SetTop(tb, y);
        PlotCanvas.Children.Add(tb);
    }

    private static string FormatSmall(double v)
    {
        var abs = Math.Abs(v);
        if (abs >= 100) return v.ToString("0", CultureInfo.InvariantCulture);
        if (abs >= 1) return v.ToString("0.###", CultureInfo.InvariantCulture);
        if (abs >= 0.001) return v.ToString("0.####", CultureInfo.InvariantCulture);
        return v.ToString("G3", CultureInfo.InvariantCulture);
    }

    private static string FormatTime(double s)
    {
        var abs = Math.Abs(s);
        if (abs >= 1) return s.ToString("0.###", CultureInfo.InvariantCulture) + " s";
        if (abs >= 1e-3) return (s * 1e3).ToString("0.###", CultureInfo.InvariantCulture) + " ms";
        if (abs >= 1e-6) return (s * 1e6).ToString("0.###", CultureInfo.InvariantCulture) + " µs";
        return (s * 1e9).ToString("0", CultureInfo.InvariantCulture) + " ns";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

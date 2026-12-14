using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ScopeWorkbench.Analysis;

namespace ScopeWorkbench.Controls;

/// <summary>
/// 简易波形预览：把 :WAV:DATA? 读到的采样点画成曲线。
/// 只用 WPF 原生 Canvas/Polyline，不引入任何第三方绘图库。
/// </summary>
public partial class WaveformWindow : Window
{
    /// <summary>
    /// 单条曲线。Scale = 垂直挡位（V/div），Offset = 垂直偏移（V，屏幕中心处的电压值），
    /// 两者由主窗口从示波器回读；任一为空时该帧回退数据自适应缩放。
    /// </summary>
    public sealed record Trace(string Name, double[] Times, double[] Volts, Color Color,
                               double? Scale = null, double? Offset = null);

    private IReadOnlyList<Trace> _traces;
    private double? _secPerDiv;

    /// <summary>
    /// 每周期峰标记（曲线名 → 该曲线的峰列表）。存**时间/电压值**而不是像素坐标：
    /// Draw() 里用当前挡位/时基重算像素位置，实时刷新（挡位/时基可能变化）后标记仍然落在正确位置。
    /// 峰标记只在点「周期峰值」时重算（实时模式不自动重算），所以旧帧的标记可能来自旧数据。
    /// </summary>
    private readonly Dictionary<string, List<(double t, double v)>> _peakMarkers = new();

    // 与主界面一致的深色配色，避免打开时突兀。
    private static readonly Brush GridBrush = new SolidColorBrush(Color.FromRgb(0x1B, 0x27, 0x40));
    private static readonly Brush AxisBrush = new SolidColorBrush(Color.FromRgb(0x5A, 0x6B, 0x84));
    private static readonly Brush LabelBrush = new SolidColorBrush(Color.FromRgb(0x7C, 0x8D, 0xB0));

    /// <summary>
    /// 通道色板（与示波器默认通道配色一致，便于对照）。在线预览与 CSV 加载共用同一份，
    /// 同名通道两种来源下颜色一致。
    /// </summary>
    public static readonly Color[] ChannelPalette =
    {
        Color.FromRgb(0xE8, 0xC5, 0x4A), // CH1 黄
        Color.FromRgb(0x45, 0xC8, 0xD8), // CH2 青
        Color.FromRgb(0xB5, 0x8A, 0xE8), // CH3 紫
        Color.FromRgb(0x4A, 0xD8, 0x8A)  // CH4 绿
    };

    /// <summary>
    /// 把解析好的 CSV 波形数据转成预览窗曲线：每通道一条，颜色按通道序号取 <see cref="ChannelPalette"/>；
    /// 挡位来自 json 的 ScaleVPerDiv（所有通道同一挡位）。**Offset 必须传 0.0 而不是 null**——
    /// Draw() 的 useScale 判定要求 Scale 与 Offset 同时有值，只给 Scale 会让挡位标尺整体回退自适应。
    /// </summary>
    public static IReadOnlyList<Trace> FromWaveCsv(Analysis.WaveCsvData data)
    {
        var traces = new List<Trace>();
        for (int i = 0; i < data.Channels.Count; i++)
        {
            var (name, volts) = data.Channels[i];
            traces.Add(new Trace(name, data.Times, volts, ChannelPalette[i % ChannelPalette.Length],
                data.ScaleVPerDiv, data.ScaleVPerDiv.HasValue ? 0.0 : null));
        }
        return traces;
    }

    public WaveformWindow(IReadOnlyList<Trace> traces, double? secPerDiv,
                          Func<Task<(IReadOnlyList<Trace> Traces, double? SecPerDiv)>>? refresh = null)
    {
        InitializeComponent();
        WindowStyleScope.ApplyAppIcon(this);
        _traces = traces;
        _secPerDiv = secPerDiv;
        _refresh = refresh;
        BuildLegend();
        Loaded += (_, _) => Draw();
        SizeChanged += (_, _) => Draw();

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _liveTimer.Tick += async (_, _) => await RefreshLiveAsync();

        // 离线（无实时回调）打开：实时开关禁用，避免用户点了却毫无反应。
        // 标题标注数据来源；CSV 来源（主窗离线打开 / 窗内打开CSV）会把标题改成「波形预览（CSV: 文件名）」。
        if (refresh == null)
        {
            LiveToggle.IsEnabled = false;
            LiveToggle.ToolTip = "仅在线采集可用";
        }
        else
        {
            Title = "波形预览（在线）";
        }
    }

    private readonly Func<Task<(IReadOnlyList<Trace> Traces, double? SecPerDiv)>>? _refresh;
    private readonly DispatcherTimer _liveTimer;
    private bool _liveBusy;

    private async Task RefreshLiveAsync()
    {
        if (_liveBusy || _refresh == null) return;
        _liveBusy = true;
        try
        {
            var (freshTraces, freshSpd) = await _refresh();
            if (freshTraces.Count > 0)
            {
                _traces = freshTraces;
                if (freshSpd is > 0) _secPerDiv = freshSpd;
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
                // 图例带出每通道挡位，多通道不同挡位时也能对上各自的格子
                Text = t.Scale is > 0 ? $"{t.Name}  {FormatSmall(t.Scale.Value)}V/div" : t.Name,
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

        // 数据范围（挡位/时基缺失时的自适应回退用）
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

        // 垂直标尺：全部通道都有挡位+偏移 → 按示波器真实标尺绘制（每格 = 挡位，屏幕中心 = 偏移）；
        // 任一通道缺失 → 整体回退数据自适应。commonAxis 仅控制是否在行上标注电压值
        // （各通道挡位/偏移一致时标注才有唯一含义，不一致时改由图例标出各自挡位）。
        bool useScale = valid.All(t => t.Scale is > 0 && t.Offset.HasValue);
        bool commonAxis = false;
        double refScale = 0, refOffset = 0;
        if (useScale)
        {
            refScale = valid[0].Scale!.Value;
            refOffset = valid[0].Offset!.Value;
            if (refScale > 0)
                commonAxis = valid.All(t =>
                    Math.Abs(t.Scale!.Value - refScale) <= refScale * 1e-6 &&
                    Math.Abs(t.Offset!.Value - refOffset) <= Math.Max(refScale, 1e-9));
            else
                useScale = false;
        }
        bool useTimebase = _secPerDiv is > 0;

        // MSO5000 屏幕格数：水平 10（编程手册 :SYSTem:GAMount? 恒返回 10），垂直 8。
        const int vDivs = 8;
        int hDivs = 10;
        double tLo = tMin, tHi = tMax;
        if (useTimebase)
        {
            // NORM 模式数据横跨整个屏幕宽度，格数 ≈ 数据跨度/时基；窗口按整格数居中重铺。
            double spd = _secPerDiv!.Value;
            hDivs = Math.Max(2, Math.Min(20, (int)Math.Round((tMax - tMin) / spd)));
            double mid = (tMin + tMax) / 2;
            tLo = mid - hDivs * spd / 2;
            tHi = mid + hDivs * spd / 2;
        }

        // 纵向映射：有挡位 → 屏幕中心 = 偏移、每格 = 挡位；否则数据自适应
        double MapY(double v, Trace t) =>
            useScale && t.Scale is > 0 && t.Offset.HasValue
                ? top + plotH / 2 - (v - t.Offset.Value) / t.Scale.Value * (plotH / vDivs)
                : top + plotH - (v - vMin) / (vMax - vMin) * plotH;

        // 网格 + 刻度（纵轴 8 格、横轴 hDivs 格）
        for (int i = 0; i <= vDivs; i++)
        {
            double y = top + plotH * i / vDivs;
            bool isCenter = i == vDivs / 2;
            PlotCanvas.Children.Add(new Line
            {
                X1 = left, Y1 = y, X2 = left + plotW, Y2 = y,
                Stroke = isCenter ? AxisBrush : GridBrush,
                StrokeThickness = isCenter ? 1.2 : 1
            });
            double v = useScale
                ? refOffset + (vDivs / 2.0 - i) * refScale
                : vMax - (vMax - vMin) * i / vDivs;
            // 通道间挡位/偏移不一致时不标注电压值（无唯一含义），由图例给出各通道挡位
            if (commonAxis || !useScale)
                AddLabel(FormatSmall(v) + " V", 4, y - 8, LabelBrush);
        }
        for (int i = 0; i <= hDivs; i++)
        {
            double x = left + plotW * i / hDivs;
            PlotCanvas.Children.Add(new Line
            {
                X1 = x, Y1 = top, X2 = x, Y2 = top + plotH,
                Stroke = GridBrush, StrokeThickness = 1
            });
            double tv = tLo + (tHi - tLo) * i / hDivs;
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
                double x = left + (t.Times[i] - tLo) / (tHi - tLo) * plotW;
                poly.Points.Add(new Point(x, MapY(t.Volts[i], t)));
            }
            // 保证末点也在（抽稀可能跳过）
            int last = t.Volts.Length - 1;
            poly.Points.Add(new Point(
                left + (t.Times[last] - tLo) / (tHi - tLo) * plotW,
                MapY(t.Volts[last], t)));
            PlotCanvas.Children.Add(poly);
        }

        // 每周期峰标记：6×6 圆点，中心对齐 (PeakTime, PeakVolts)，颜色跟曲线。
        // 位置在 Draw() 里按当前映射重算（见 _peakMarkers 注释）；标记来自旧帧时可能落在
        // 当前时间窗外，直接丢弃不画。
        foreach (var t in valid)
        {
            if (!_peakMarkers.TryGetValue(t.Name, out var marks)) continue;
            var fill = new SolidColorBrush(t.Color);
            foreach (var (pt, pv) in marks)
            {
                double x = left + (pt - tLo) / (tHi - tLo) * plotW;
                if (x < left - 3 || x > left + plotW + 3) continue;
                var dot = new Ellipse { Width = 6, Height = 6, Fill = fill, StrokeThickness = 0 };
                Canvas.SetLeft(dot, x - 3);
                Canvas.SetTop(dot, MapY(pv, t) - 3);
                PlotCanvas.Children.Add(dot);
            }
        }

        AxisInfo.Text = string.Format(CultureInfo.InvariantCulture,
            "时基 {0}    垂直 {1}    时间 {2} ~ {3}    {4}",
            useTimebase ? FormatTime(_secPerDiv!.Value) + "/div" : "自适应",
            commonAxis ? FormatSmall(refScale) + " V/div" : (useScale ? "各通道挡位见图例" : "自适应"),
            FormatTime(tLo), FormatTime(tHi),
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

    // ---------------- 每周期峰值 ----------------

    /// <summary>点「周期峰值」：对所有有效曲线跑分析，峰标记上图、结果写到底部结果区。</summary>
    private void PeakButton_Click(object sender, RoutedEventArgs e)
    {
        // 阈值：50~100 之外钳位（不报错）；解析失败回默认 99
        int pct = 99;
        var txt = PeakTopBox?.Text?.Trim();
        if (!string.IsNullOrEmpty(txt) &&
            int.TryParse(txt, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
        {
            pct = Math.Clamp(v, 50, 100);
        }

        _peakMarkers.Clear();
        var sb = new StringBuilder();
        foreach (var t in _traces.Where(t => t.Volts.Length > 1))
        {
            var r = CyclePeakAnalyzer.Analyze(t.Times, t.Volts, pct);
            if (!r.Success)
            {
                sb.AppendLine($"{t.Name}：{r.Error}");
                continue;
            }

            _peakMarkers[t.Name] = r.Peaks.Select(p => (p.PeakTime, p.PeakVolts)).ToList();
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "{0}  周期 {1}  频率 {2:F1}Hz  峰值 {3:F5} V [{4:F5}~{5:F5}]  σ={6:F5}  N={7}",
                t.Name, FormatTime(r.PeriodSec), r.FrequencyHz, r.Mean, r.Min, r.Max, r.Std, r.Peaks.Count));

            int shown = Math.Min(r.Peaks.Count, 200);
            for (int k = 0; k < shown; k++)
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  #{0}  t={1}  峰={2:F5} V",
                    k + 1, FormatTime(r.Peaks[k].PeakTime), r.Peaks[k].PeakVolts));
            if (r.Peaks.Count > shown)
                sb.AppendLine($"  …（共 {r.Peaks.Count} 个周期，仅列前 {shown} 个）");
        }

        ResultsBox.Text = sb.ToString();
        ResultsBox.Visibility = sb.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Draw();   // 重算峰标记像素位置
    }

    // ---------------- 打开 CSV（窗内切换数据源） ----------------

    /// <summary>
    /// 「打开CSV」：把窗口数据源整体换成选中的 CSV 波形文件。
    /// 解析成功 → **先停在线实时**（IsChecked=false 触发 Unchecked 停计时器）→ 替换曲线与
    /// 时基（json 无时基则置 null 回自适应，比沿用旧值诚实）→ 清空峰标记与结果区 → 重画。
    /// 解析失败 → 弹窗提示，窗口状态完全不变（实时照跑、数据不动）。
    /// </summary>
    private void OpenCsvButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "CSV 波形|*.csv",
            InitialDirectory = @"C:\Users\hp\Documents\ScopeWorkbench"   // 目录不存在时对话框自动回退默认位置
        };
        if (dlg.ShowDialog(this) != true) return;

        var data = Analysis.WaveCsv.Parse(dlg.FileName);
        if (data == null || data.Channels.Count == 0)
        {
            MessageBox.Show(this,
                "解析失败：文件为空、没有有效数据行或格式不符（首行应为 time_s,ch1_v,… 列头）。",
                "打开 CSV", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;   // 窗口状态不变
        }

        // 在线实时模式下必须停：波形和来源都换了，继续刷新会把采集数据盖回 CSV 数据上
        if (LiveToggle.IsChecked == true) LiveToggle.IsChecked = false;

        _traces = FromWaveCsv(data);
        _secPerDiv = data.SecPerDiv;         // json 无时基 → null → 时间轴回数据自适应
        _peakMarkers.Clear();
        ResultsBox.Text = string.Empty;
        ResultsBox.Visibility = Visibility.Collapsed;
        BuildLegend();
        Title = $"波形预览（CSV: {System.IO.Path.GetFileName(dlg.FileName)}）";
        Draw();
    }
}

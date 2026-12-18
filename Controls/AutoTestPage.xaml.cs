using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ScopeWorkbench.Analysis;
using ScopeWorkbench.Services;

namespace ScopeWorkbench.Controls;

/// <summary>自动测试结果表一行（GridView 绑定用，全字符串属性）。</summary>
public sealed class AutoTestRow
{
    public string Key { get; set; } = "";
    public string Freq { get; set; } = "";
    public string Amp { get; set; } = "";
    public string DgVpp { get; set; } = "";
    public string DgOffset { get; set; } = "";
    public string Frames { get; set; } = "";
    public string UoMean { get; set; } = "";
    public string XiPeak { get; set; } = "";
    public string DiffPeak { get; set; } = "";
    public string Sys { get; set; } = "";
    public string S1 { get; set; } = "";
    public string S2 { get; set; } = "";
    public string S3 { get; set; } = "";
    public string Status { get; set; } = "";
}

/// <summary>一次自动测试的配置（由页面控件读取）。</summary>
public sealed class AutoTestConfig
{
    public List<double> AmplitudesVpp { get; set; } = new();
    public List<double> FrequenciesHz { get; set; } = new();
    public bool JointSweep { get; set; } = true;
    public int FramesPerPoint { get; set; } = 3;
    public double GapPeriods { get; set; } = 10;
    public double SettleSeconds { get; set; } = 2.5;
    public PeakDetWiring Wiring { get; set; } = PeakDetWiring.Standard;
    /// <summary>true = 取内存 RAW 完整深度（仔细，慢；每帧可达 25M 点/通道）；false = 只取屏显 NORM 1000 点（快速）。</summary>
    public bool RawMemory { get; set; } = true;
    /// <summary>true = 不使用 ESP（跳过启动前 ESP 在线检查与每点方案A 复位事务，直接设 DG + 采集；拔掉 ESP 供电也能测）。</summary>
    public bool WithoutEsp { get; set; }
    /// <summary>true = 固定挡位：每点按 FixedScaleCh/FixedOffsetCh 分通道下发（不随 Vpp 自动、CH4 不再细挡）。</summary>
    public bool FixedScaleOn { get; set; }
    /// <summary>固定挡位 V/div，索引 1~4 = CH1~CH4（仅 FixedScaleOn 时有效）。</summary>
    public double[] FixedScaleCh { get; set; } = new double[5];
    /// <summary>固定偏置 V，索引 1~4 = CH1~CH4（仅 FixedScaleOn 时有效）。</summary>
    public double[] FixedOffsetCh { get; set; } = new double[5];
    /// <summary>true = CH1/CH2 挡位自动取 CH3 的一半（CH1/CH2 各承担差分信号一半幅度；自动/固定模式均生效）。</summary>
    public bool HalfCh12 { get; set; } = true;
    /// <summary>某通道生效的固定挡位：勾 HalfCh12 时 CH1/CH2 = CH3/2（保留 4 位小数），否则取各自值。</summary>
    public double FixedScaleFor(int ch)
        => HalfCh12 && (ch == 1 || ch == 2) ? Math.Round(FixedScaleCh[3] / 2.0, 3) : FixedScaleCh[ch];
    /// <summary>某通道生效的固定偏置。</summary>
    public double FixedOffsetFor(int ch) => FixedOffsetCh[ch];
    public string Subdirectory { get; set; } = "autotest";
    /// <summary>true = 自动测量模式（12-17 用户要求，按键切换）：不扫幅度/频率，用当前信号逐个测量方案测；
    /// 每帧等统计次数满 StatCount 后保存（BMP+CSV+JSON）并复位统计；每方案保存 FramesPerScheme 帧；挡位 CH3/CH4 同挡 ≈8 格、偏置 0。</summary>
    public bool MeasureMode { get; set; }
    /// <summary>自动测量模式的测量方案名列表（空 = 全部方案）。</summary>
    public List<string> MeasureSchemes { get; set; } = new();
    /// <summary>自动测量模式：每帧要求的统计次数（默认 10）。</summary>
    public int StatCount { get; set; } = 10;
    /// <summary>自动测量模式：每个测量方案保存的帧数（默认 3）。</summary>
    public int FramesPerScheme { get; set; } = 3;
}

/// <summary>
/// 自动测试页（第三页，只服务本峰值检测板）。纯视图 + 参数解析/持久化；采集与设备操作在 MainWindow.AutoTest.cs。
/// 页面方法都不弹对话框，方便无界面自动化（测试后门 /state /set /click /autotest）。
/// </summary>
public partial class AutoTestPage : UserControl
{
    public event Action? RunRequested;
    public event Action? StopRequested;
    public event Action? ExportRequested;
    public Action<string>? Log { get; set; }

    private readonly ObservableCollection<AutoTestRow> _rows = new();
    private readonly Dictionary<string, int> _rowIndex = new(StringComparer.Ordinal);
    private AutoTestUiSettings _ui = new();
    private bool _loading;

    public AutoTestPage()
    {
        InitializeComponent();
        _ui = AutoTestUiSettings.Load();
        AutoTestResultsList.ItemsSource = _rows;
        AutoTestStartButton.Click += (_, _) => { PersistUiQuietly(); RunRequested?.Invoke(); };
        AutoTestStopButton.Click += (_, _) => StopRequested?.Invoke();
        AutoTestExportButton.Click += (_, _) => ExportRequested?.Invoke();
        foreach (var tb in new[] { AutoTestAmpsBox, AutoTestFreqsBox, AutoTestFramesBox, AutoTestGapBox,
                                    AutoTestSettleBox, AutoTestSubdirBox,
                                    AutoTestStatCountBox, AutoTestSchemeFramesBox, AutoTestSchemeNamesBox,
                                    AutoTestFixedScaleCh1Box, AutoTestFixedScaleCh2Box, AutoTestFixedScaleCh3Box, AutoTestFixedScaleCh4Box,
                                    AutoTestFixedOffsetCh1Box, AutoTestFixedOffsetCh2Box, AutoTestFixedOffsetCh3Box, AutoTestFixedOffsetCh4Box })
            tb.LostFocus += (_, _) => PersistUiQuietly();
        AutoTestMeasureModeCheck.Checked += (_, _) => { if (!_loading) PersistUiQuietly(); };
        AutoTestMeasureModeCheck.Unchecked += (_, _) => { if (!_loading) PersistUiQuietly(); };
        AutoTestJointCheck.Checked += (_, _) => PersistUiQuietly();
        AutoTestJointCheck.Unchecked += (_, _) => PersistUiQuietly();
        AutoTestWiringBox.SelectionChanged += (_, _) => { if (!_loading) PersistUiQuietly(); };
        AutoTestCaptureModeBox.SelectionChanged += (_, _) => { if (!_loading) PersistUiQuietly(); };
        AutoTestNoEspCheck.Checked += (_, _) => { if (!_loading) PersistUiQuietly(); };
        AutoTestNoEspCheck.Unchecked += (_, _) => { if (!_loading) PersistUiQuietly(); };
        AutoTestFixedScaleCheck.Checked += (_, _) => { UpdateFixedScaleEnabled(); if (!_loading) PersistUiQuietly(); };
        AutoTestFixedScaleCheck.Unchecked += (_, _) => { UpdateFixedScaleEnabled(); if (!_loading) PersistUiQuietly(); };
        AutoTestHalfCh12Check.Checked += (_, _) => { UpdateFixedScaleEnabled(); if (!_loading) PersistUiQuietly(); };
        AutoTestHalfCh12Check.Unchecked += (_, _) => { UpdateFixedScaleEnabled(); if (!_loading) PersistUiQuietly(); };
        AutoTestFixedScaleCh3Box.TextChanged += (_, _) => { if (!_loading) SyncHalfCh12(); };
        ApplyUiSettings(_ui);
    }

    // ---------------- 配置解析 ----------------

    public AutoTestConfig ReadConfig()
    {
        var cfg = new AutoTestConfig
        {
            FrequenciesHz = ParseList(AutoTestFreqsBox.Text, 1e-3, 1e7, "频率"),
            AmplitudesVpp = ParseList(AutoTestAmpsBox.Text, 1e-3, 4.0, "幅度"),
            JointSweep = AutoTestJointCheck.IsChecked == true,
            Wiring = SelectedWiring,
            RawMemory = SelectedCaptureMode == "raw",
            WithoutEsp = AutoTestNoEspCheck.IsChecked == true,
            FixedScaleOn = AutoTestFixedScaleCheck.IsChecked == true,
            HalfCh12 = AutoTestHalfCh12Check.IsChecked == true,
            Subdirectory = SanitizeDir(AutoTestSubdirBox.Text),
            MeasureMode = AutoTestMeasureModeCheck.IsChecked == true,
            StatCount = (int)Math.Round(ParseNum(AutoTestStatCountBox.Text, 10, "统计次数")),
            FramesPerScheme = (int)Math.Round(ParseNum(AutoTestSchemeFramesBox.Text, 3, "每方案帧数")),
            MeasureSchemes = (AutoTestSchemeNamesBox.Text ?? "")
                .Split(new[] { ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToList(),
        };
        if (cfg.FrequenciesHz.Count == 0) throw new FormatException("频率表为空");
        if (cfg.AmplitudesVpp.Count == 0) throw new FormatException("幅度表为空");
        if (!cfg.JointSweep) cfg.AmplitudesVpp = new List<double> { cfg.AmplitudesVpp[0] };
        cfg.FramesPerPoint = (int)Math.Round(ParseNum(AutoTestFramesBox.Text, 3, "每点帧数"));
        cfg.GapPeriods = ParseNum(AutoTestGapBox.Text, 10, "帧间隔周期");
        cfg.SettleSeconds = ParseNum(AutoTestSettleBox.Text, 2.5, "稳定等待秒");
        if (cfg.FixedScaleOn)
        {
            var sb = new[] { AutoTestFixedScaleCh1Box, AutoTestFixedScaleCh2Box, AutoTestFixedScaleCh3Box, AutoTestFixedScaleCh4Box };
            var ob = new[] { AutoTestFixedOffsetCh1Box, AutoTestFixedOffsetCh2Box, AutoTestFixedOffsetCh3Box, AutoTestFixedOffsetCh4Box };
            for (int ch = 1; ch <= 4; ch++)
            {
                double sv = ParseNum(sb[ch - 1].Text, 0.18, $"CH{ch} 固定挡位");
                double ov = ParseNum(ob[ch - 1].Text, 0, $"CH{ch} 固定偏置");
                if (!(sv >= 1e-3 && sv <= 10)) throw new FormatException($"CH{ch} 固定挡位必须在 0.001~10 V/div 内");
                if (Math.Abs(ov) > 10) throw new FormatException($"CH{ch} 固定偏置必须在 -10~10 V 内");
                cfg.FixedScaleCh[ch] = sv;
                cfg.FixedOffsetCh[ch] = ov;
            }
            if (cfg.HalfCh12 && cfg.FixedScaleFor(1) < 1e-3)
                throw new FormatException("CH1/CH2 = CH3/2 后挡位小于 0.001 V/div：请把 CH3 固定挡位设为 ≥ 0.002 V/div");
        }
        if (cfg.FramesPerPoint < 1 || cfg.FramesPerPoint > 10) throw new FormatException("每点帧数必须在 1~10 内");
        if (cfg.StatCount < 1 || cfg.StatCount > 1000) throw new FormatException("统计次数必须在 1~1000 内");
        if (cfg.FramesPerScheme < 1 || cfg.FramesPerScheme > 10) throw new FormatException("每方案帧数必须在 1~10 内");
        if (!(cfg.GapPeriods >= 1) || cfg.GapPeriods > 1000) throw new FormatException("帧间隔周期必须在 1~1000 内");
        if (!(cfg.SettleSeconds >= 0) || cfg.SettleSeconds > 60) throw new FormatException("稳定等待秒必须在 0~60 内");
        return cfg;
    }

    public PeakDetWiring SelectedWiring
    {
        get
        {
            var tag = (AutoTestWiringBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "standard";
            return string.Equals(tag, "swapped", StringComparison.OrdinalIgnoreCase)
                ? PeakDetWiring.Swapped : PeakDetWiring.Standard;
        }
        set
        {
            bool sw = value == PeakDetWiring.Swapped;
            AutoTestWiringBox.SelectedIndex = sw ? 1 : 0;
        }
    }

    /// <summary>采波方式：raw = 内存 RAW 完整深度（仔细）；screen = 只取屏显 NORM 1000 点（快速）。</summary>
    public string SelectedCaptureMode
    {
        get
        {
            var tag = (AutoTestCaptureModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "raw";
            return string.Equals(tag, "screen", StringComparison.OrdinalIgnoreCase) ? "screen" : "raw";
        }
        set => AutoTestCaptureModeBox.SelectedIndex = string.Equals(value, "screen", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    private static string SanitizeDir(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(s)) return "autotest";
        foreach (var bad in Path.GetInvalidFileNameChars()) s = s.Replace(bad, '_');
        s = s.Trim(' ', '.');
        return string.IsNullOrEmpty(s) ? "autotest" : s;
    }

    private static double ParseNum(string? text, double fallback, string name)
    {
        if (!double.TryParse((text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v))
            throw new FormatException($"{name} 不是有效数字: \"{text}\"");
        return v;
    }

    /// <summary>解析逗号/空格/分号分隔的数值表；支持 1k / 1M / kHz / MHz / Hz 后缀；强制 [min,max] 范围。</summary>
    public static List<double> ParseList(string? raw, double min, double max, string name)
    {
        var tokens = (raw ?? "").Split(new[] { ',', ';', '，', '；', ' ', '\t', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries);
        var list = new List<double>();
        foreach (var token in tokens)
        {
            var t = token.Trim();
            double mul = 1;
            if (t.EndsWith("MHz", StringComparison.OrdinalIgnoreCase)) { mul = 1e6; t = t[..^3]; }
            else if (t.EndsWith("kHz", StringComparison.OrdinalIgnoreCase)) { mul = 1e3; t = t[..^3]; }
            else if (t.EndsWith("Hz", StringComparison.OrdinalIgnoreCase)) { t = t[..^2]; }
            else if (t.EndsWith("M", StringComparison.OrdinalIgnoreCase)) { mul = 1e6; t = t[..^1]; }
            else if (t.EndsWith("k", StringComparison.OrdinalIgnoreCase)) { mul = 1e3; t = t[..^1]; }
            if (!double.TryParse(t.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                || !double.IsFinite(v) || v * mul < min || v * mul > max)
                throw new FormatException($"{name}列表里的 \"{token}\" 无效（允许范围 {min:G}~{max:G}，示例：10, 100, 1k, 10k, 100k）");
            list.Add(v * mul);
        }
        return list;
    }

    // ---------------- 状态 / 结果 ----------------

    public void SetStatus(string text)
    {
        AutoTestStatusText.Text = text;
        AutoTestStatusText.ToolTip = string.IsNullOrEmpty(text) ? null : text;
    }

    public void SetRunning(bool running, string? status = null)
    {
        AutoTestStartButton.IsEnabled = !running;
        AutoTestStopButton.IsEnabled = running;
        if (status != null) SetStatus(status);
    }

    public void SetCalibInfo(string text)
    {
        AutoTestCalibInfoText.Text = text;
        AutoTestCalibInfoText.ToolTip = string.IsNullOrEmpty(text) ? null : text;
    }

    public void SetExportInfo(string text)
    {
        AutoTestExportText.Text = text;
        AutoTestExportText.ToolTip = text;
    }

    public int ResultRowCount => _rows.Count;

    public void ClearResults()
    {
        _rows.Clear();
        _rowIndex.Clear();
        AutoTestExportButton.IsEnabled = false;
        SetExportInfo("");
    }

    public void EnableExport(bool on) => AutoTestExportButton.IsEnabled = on;

    private void Upsert(string key, AutoTestRow row)
    {
        if (_rowIndex.TryGetValue(key, out var idx) && idx >= 0 && idx < _rows.Count)
            _rows[idx] = row;
        else
        {
            _rowIndex[key] = _rows.Count;
            _rows.Add(row);
        }
    }

    private static string F1(double v) => double.IsFinite(v) ? v.ToString("0.0", CultureInfo.InvariantCulture) : "—";
    private static string F2(double v) => double.IsFinite(v) ? v.ToString("0.00", CultureInfo.InvariantCulture) : "—";

    /// <summary>把一个测试点的汇总结果填/更新进结果表（由主窗在每点结束后调用）。</summary>
    public void OnPointResult(AutoTestReportPoint p, string status)
    {
        string freqLabel = p.FrequencyHz >= 1e6 ? (p.FrequencyHz / 1e6).ToString("0.###", CultureInfo.InvariantCulture) + "M"
            : p.FrequencyHz >= 1e3 ? (p.FrequencyHz / 1e3).ToString("0.###", CultureInfo.InvariantCulture) + "k"
            : p.FrequencyHz.ToString("0.###", CultureInfo.InvariantCulture);
        string key = string.Create(CultureInfo.InvariantCulture, $"{p.NominalVpp:R}|{p.FrequencyHz:R}");
        Upsert(key, new AutoTestRow
        {
            Key = key,
            Freq = freqLabel,
            Amp = p.NominalVpp.ToString("0.###", CultureInfo.InvariantCulture),
            DgVpp = p.DgVpp.ToString("0.######", CultureInfo.InvariantCulture),
            DgOffset = p.DgOffsetV.ToString("0.######", CultureInfo.InvariantCulture),
            Frames = p.Frames.ToString(CultureInfo.InvariantCulture),
            UoMean = F2(p.UoMeanMv),
            XiPeak = F2(p.XiPeakMv),
            DiffPeak = F2(p.DiffPeakMv),
            Sys = (p.SysMv >= 0 ? "+" : "") + F2(p.SysMv),
            S1 = (p.S1Mv >= 0 ? "+" : "") + F2(p.S1Mv) + " / g " + (double.IsFinite(p.S1Gain) ? p.S1Gain.ToString("0.0000", CultureInfo.InvariantCulture) : "—"),
            S2 = (p.S2Mv >= 0 ? "+" : "") + F2(p.S2Mv) + " / g " + (double.IsFinite(p.S2Gain) ? p.S2Gain.ToString("0.0000", CultureInfo.InvariantCulture) : "—"),
            S3 = (p.S3Mv >= 0 ? "+" : "") + F2(p.S3Mv),
            Status = status,
        });
    }

    // ---------------- 界面参数持久化 ----------------

    /// <summary>固定挡位勾选后启用各通道挡位/偏置框；勾「CH1/CH2 = CH3 的 1/2」时 CH1/CH2 挡位框禁用并显示 CH3/2。</summary>
    private void UpdateFixedScaleEnabled()
    {
        bool on = AutoTestFixedScaleCheck.IsChecked == true;
        bool half = AutoTestHalfCh12Check.IsChecked == true;
        AutoTestFixedScaleCh1Box.IsEnabled = on && !half;
        AutoTestFixedScaleCh2Box.IsEnabled = on && !half;
        AutoTestFixedScaleCh3Box.IsEnabled = on;
        AutoTestFixedScaleCh4Box.IsEnabled = on;
        AutoTestFixedOffsetCh1Box.IsEnabled = on;
        AutoTestFixedOffsetCh2Box.IsEnabled = on;
        AutoTestFixedOffsetCh3Box.IsEnabled = on;
        AutoTestFixedOffsetCh4Box.IsEnabled = on;
        if (half) SyncHalfCh12();
    }

    /// <summary>CH1/CH2 挡位框显示 CH3/2（与 AutoTestConfig.FixedScaleFor 同一取整：4 位小数）。</summary>
    private void SyncHalfCh12()
    {
        if (AutoTestHalfCh12Check.IsChecked != true) return;
        if (double.TryParse((AutoTestFixedScaleCh3Box.Text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v3)
            && v3 > 0 && double.IsFinite(v3))
        {
            string t = Math.Round(v3 / 2.0, 3).ToString("0.###", CultureInfo.InvariantCulture);
            if (AutoTestFixedScaleCh1Box.Text != t) AutoTestFixedScaleCh1Box.Text = t;
            if (AutoTestFixedScaleCh2Box.Text != t) AutoTestFixedScaleCh2Box.Text = t;
        }
    }

    private void ApplyUiSettings(AutoTestUiSettings s)
    {
        _loading = true;
        try
        {
            AutoTestAmpsBox.Text = s.Amplitudes ?? "1";
            AutoTestFreqsBox.Text = s.Frequencies ?? "1, 2, 5, 10, 20, 50, 100, 200, 500, 1k, 2k, 5k, 10k, 20k, 50k, 100k";
            AutoTestJointCheck.IsChecked = s.JointSweep;
            AutoTestFramesBox.Text = s.FramesPerPoint.ToString(CultureInfo.InvariantCulture);
            AutoTestGapBox.Text = s.GapPeriods.ToString(CultureInfo.InvariantCulture);
            AutoTestSettleBox.Text = s.SettleSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            AutoTestSubdirBox.Text = string.IsNullOrWhiteSpace(s.Subdirectory) ? "autotest" : s.Subdirectory;
            AutoTestWiringBox.SelectedIndex = string.Equals(s.Wiring, "swapped", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            SelectedCaptureMode = s.CaptureMode;
            AutoTestNoEspCheck.IsChecked = s.WithoutEsp;
            AutoTestFixedScaleCheck.IsChecked = s.FixedScaleOn;
            AutoTestHalfCh12Check.IsChecked = s.HalfCh12;
            AutoTestFixedScaleCh1Box.Text = s.FixedScaleCh1;
            AutoTestFixedScaleCh2Box.Text = s.FixedScaleCh2;
            AutoTestFixedScaleCh3Box.Text = s.FixedScaleCh3;
            AutoTestFixedScaleCh4Box.Text = s.FixedScaleCh4;
            AutoTestFixedOffsetCh1Box.Text = s.FixedOffsetCh1;
            AutoTestFixedOffsetCh2Box.Text = s.FixedOffsetCh2;
            AutoTestFixedOffsetCh3Box.Text = s.FixedOffsetCh3;
            AutoTestFixedOffsetCh4Box.Text = s.FixedOffsetCh4;
            AutoTestMeasureModeCheck.IsChecked = s.MeasureMode;
            AutoTestStatCountBox.Text = string.IsNullOrWhiteSpace(s.StatCount) ? "10" : s.StatCount;
            AutoTestSchemeFramesBox.Text = string.IsNullOrWhiteSpace(s.FramesPerScheme) ? "3" : s.FramesPerScheme;
            AutoTestSchemeNamesBox.Text = s.SchemeNames ?? "测量方案1, 测量方案2";
        }
        finally { _loading = false; }
        UpdateFixedScaleEnabled();
    }

    public void PersistUiQuietly()
    {
        if (_loading) return;
        try
        {
            _ui.Amplitudes = (AutoTestAmpsBox.Text ?? "").Trim();
            _ui.Frequencies = (AutoTestFreqsBox.Text ?? "").Trim();
            _ui.JointSweep = AutoTestJointCheck.IsChecked == true;
            if (int.TryParse(AutoTestFramesBox.Text.Trim(), out var fr)) _ui.FramesPerPoint = Math.Clamp(fr, 1, 10);
            if (double.TryParse(AutoTestGapBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var gp)) _ui.GapPeriods = Math.Clamp(gp, 1, 1000);
            if (double.TryParse(AutoTestSettleBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var st)) _ui.SettleSeconds = Math.Clamp(st, 0, 60);
            _ui.Subdirectory = SanitizeDir(AutoTestSubdirBox.Text);
            _ui.Wiring = SelectedWiring == PeakDetWiring.Swapped ? "swapped" : "standard";
            _ui.CaptureMode = SelectedCaptureMode;
            _ui.WithoutEsp = AutoTestNoEspCheck.IsChecked == true;
            _ui.FixedScaleOn = AutoTestFixedScaleCheck.IsChecked == true;
            _ui.HalfCh12 = AutoTestHalfCh12Check.IsChecked == true;
            _ui.FixedScaleCh1 = (AutoTestFixedScaleCh1Box.Text ?? "").Trim();
            _ui.FixedScaleCh2 = (AutoTestFixedScaleCh2Box.Text ?? "").Trim();
            _ui.FixedScaleCh3 = (AutoTestFixedScaleCh3Box.Text ?? "").Trim();
            _ui.FixedScaleCh4 = (AutoTestFixedScaleCh4Box.Text ?? "").Trim();
            _ui.FixedOffsetCh1 = (AutoTestFixedOffsetCh1Box.Text ?? "").Trim();
            _ui.FixedOffsetCh2 = (AutoTestFixedOffsetCh2Box.Text ?? "").Trim();
            _ui.FixedOffsetCh3 = (AutoTestFixedOffsetCh3Box.Text ?? "").Trim();
            _ui.FixedOffsetCh4 = (AutoTestFixedOffsetCh4Box.Text ?? "").Trim();
            _ui.MeasureMode = AutoTestMeasureModeCheck.IsChecked == true;
            _ui.StatCount = (AutoTestStatCountBox.Text ?? "").Trim();
            _ui.FramesPerScheme = (AutoTestSchemeFramesBox.Text ?? "").Trim();
            _ui.SchemeNames = (AutoTestSchemeNamesBox.Text ?? "").Trim();
            _ui.Save();
        }
        catch { /* 配置保存失败不打断操作 */ }
    }
}

/// <summary>自动测试页参数持久化（&lt;APPDATA&gt;\ScopeWorkbench\autotest-ui.json）。</summary>
public sealed class AutoTestUiSettings
{
    public string Amplitudes { get; set; } = "1";
    public string Frequencies { get; set; } = "1, 2, 5, 10, 20, 50, 100, 200, 500, 1k, 2k, 5k, 10k, 20k, 50k, 100k";
    public bool JointSweep { get; set; } = true;
    public int FramesPerPoint { get; set; } = 3;
    public double GapPeriods { get; set; } = 10;
    public double SettleSeconds { get; set; } = 2.5;
    public string Subdirectory { get; set; } = "autotest";
    public string Wiring { get; set; } = "standard";
    /// <summary>采波方式：raw = 内存 RAW 完整深度（仔细）；screen = 屏显 NORM 1000 点（快速）。</summary>
    public string CaptureMode { get; set; } = "raw";
    /// <summary>true = 不使用 ESP（跳过 ESP 在线检查与方案A 复位，直接设 DG + 采集）。</summary>
    public bool WithoutEsp { get; set; }
    /// <summary>true = 固定挡位（每点按 CH1~CH4 各自的 FixedScaleCh*/FixedOffsetCh* 下发，不随 Vpp 自动设）。</summary>
    public bool FixedScaleOn { get; set; }
    /// <summary>true = CH1/CH2 挡位自动取 CH3 的一半（自动/固定模式均生效）。</summary>
    public bool HalfCh12 { get; set; } = true;
    public string FixedScaleCh1 { get; set; } = "0.09";
    public string FixedScaleCh2 { get; set; } = "0.09";
    public string FixedScaleCh3 { get; set; } = "0.18";
    public string FixedScaleCh4 { get; set; } = "0.24";
    public string FixedOffsetCh1 { get; set; } = "0";
    public string FixedOffsetCh2 { get; set; } = "0";
    public string FixedOffsetCh3 { get; set; } = "0";
    public string FixedOffsetCh4 { get; set; } = "0";
    /// <summary>自动测量模式（按键切换）：按测量方案 × 统计满 N 次 × 每方案 M 帧，不扫幅度/频率。</summary>
    public bool MeasureMode { get; set; }
    public string StatCount { get; set; } = "10";
    public string FramesPerScheme { get; set; } = "3";
    public string SchemeNames { get; set; } = "测量方案1, 测量方案2";

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScopeWorkbench", "autotest-ui.json");

    public static AutoTestUiSettings Load(string? path = null)
    {
        var file = string.IsNullOrWhiteSpace(path) ? DefaultPath : path!;
        var result = JsonFileStore.Load<AutoTestUiSettings>(file);
        var s = result.Status == JsonLoadStatus.Loaded && result.Value != null ? result.Value : new AutoTestUiSettings();
        if (string.IsNullOrWhiteSpace(s.Amplitudes)) s.Amplitudes = "1";
        if (string.IsNullOrWhiteSpace(s.Frequencies)) s.Frequencies = "1, 2, 5, 10, 20, 50, 100, 200, 500, 1k, 2k, 5k, 10k, 20k, 50k, 100k";
        s.FramesPerPoint = Math.Clamp(s.FramesPerPoint, 1, 10);
        s.GapPeriods = double.IsFinite(s.GapPeriods) ? Math.Clamp(s.GapPeriods, 1, 1000) : 10;
        s.SettleSeconds = double.IsFinite(s.SettleSeconds) ? Math.Clamp(s.SettleSeconds, 0, 60) : 2.5;
        if (string.IsNullOrWhiteSpace(s.Subdirectory)) s.Subdirectory = "autotest";
        if (!string.Equals(s.CaptureMode, "screen", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(s.CaptureMode, "raw", StringComparison.OrdinalIgnoreCase))
            s.CaptureMode = "raw";
        s.CaptureMode = s.CaptureMode.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(s.FixedScaleCh1)) s.FixedScaleCh1 = "0.09";
        if (string.IsNullOrWhiteSpace(s.FixedScaleCh2)) s.FixedScaleCh2 = "0.09";
        if (string.IsNullOrWhiteSpace(s.FixedScaleCh3)) s.FixedScaleCh3 = "0.18";
        if (string.IsNullOrWhiteSpace(s.FixedScaleCh4)) s.FixedScaleCh4 = "0.24";
        if (string.IsNullOrWhiteSpace(s.FixedOffsetCh1)) s.FixedOffsetCh1 = "0";
        if (string.IsNullOrWhiteSpace(s.FixedOffsetCh2)) s.FixedOffsetCh2 = "0";
        if (string.IsNullOrWhiteSpace(s.FixedOffsetCh3)) s.FixedOffsetCh3 = "0";
        if (string.IsNullOrWhiteSpace(s.FixedOffsetCh4)) s.FixedOffsetCh4 = "0";
        if (string.IsNullOrWhiteSpace(s.StatCount)) s.StatCount = "10";
        if (string.IsNullOrWhiteSpace(s.FramesPerScheme)) s.FramesPerScheme = "3";
        s.SchemeNames ??= "测量方案1, 测量方案2";
        return s;
    }

    public bool Save(string? path = null)
    {
        var file = string.IsNullOrWhiteSpace(path) ? DefaultPath : path!;
        return JsonFileStore.Save(file, this);
    }
}

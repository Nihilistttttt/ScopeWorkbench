using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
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
    public string Subdirectory { get; set; } = "autotest";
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
                                    AutoTestSettleBox, AutoTestSubdirBox })
            tb.LostFocus += (_, _) => PersistUiQuietly();
        AutoTestJointCheck.Checked += (_, _) => PersistUiQuietly();
        AutoTestJointCheck.Unchecked += (_, _) => PersistUiQuietly();
        AutoTestWiringBox.SelectionChanged += (_, _) => { if (!_loading) PersistUiQuietly(); };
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
            Subdirectory = SanitizeDir(AutoTestSubdirBox.Text),
        };
        if (cfg.FrequenciesHz.Count == 0) throw new FormatException("频率表为空");
        if (cfg.AmplitudesVpp.Count == 0) throw new FormatException("幅度表为空");
        if (!cfg.JointSweep) cfg.AmplitudesVpp = new List<double> { cfg.AmplitudesVpp[0] };
        cfg.FramesPerPoint = (int)Math.Round(ParseNum(AutoTestFramesBox.Text, 3, "每点帧数"));
        cfg.GapPeriods = ParseNum(AutoTestGapBox.Text, 10, "帧间隔周期");
        cfg.SettleSeconds = ParseNum(AutoTestSettleBox.Text, 2.5, "稳定等待秒");
        if (cfg.FramesPerPoint < 1 || cfg.FramesPerPoint > 10) throw new FormatException("每点帧数必须在 1~10 内");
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
        }
        finally { _loading = false; }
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
        return s;
    }

    public bool Save(string? path = null)
    {
        var file = string.IsNullOrWhiteSpace(path) ? DefaultPath : path!;
        return JsonFileStore.Save(file, this);
    }
}

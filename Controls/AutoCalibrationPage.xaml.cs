using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ScopeWorkbench.Analysis;
using ScopeWorkbench.Services;

namespace ScopeWorkbench.Controls;

/// <summary>逐频点结果表的一行（属性给 GridView 绑定）。</summary>
public sealed class CalResultRow
{
    public string Key { get; set; } = "";
    public string Freq { get; set; } = "";
    public string PerArm { get; set; } = "";
    public string Iter { get; set; } = "";
    public string DgVpp { get; set; } = "";
    public string DgOffset { get; set; } = "";
    public string Ch1Vpp { get; set; } = "";
    public string Ch2Vpp { get; set; } = "";
    public string Mean1 { get; set; } = "";
    public string Mean2 { get; set; } = "";
    public string Phase { get; set; } = "";
    public string Score { get; set; } = "";
    public string Dg2Vpp { get; set; } = "";
    public string Dg2Offset { get; set; } = "";
    public string Dev { get; set; } = "";
    public string Result { get; set; } = "";
}

/// <summary>校准表 ListView 的一行（持有记录引用）。</summary>
public sealed class CalTableRow
{
    public CalibrationEntry Entry { get; set; } = null!;
    // [12-19 couple] 双通道耦合的耦合相位差（°；非 couple 显示 —）。
    public string CoupleDev { get; set; } = "";
    public string Channel { get; set; } = "";
    public string Mode { get; set; } = "";
    public string Nominal { get; set; } = "";
    public string ArmRatio { get; set; } = "";
    public string Freq { get; set; } = "";
    public string DgVpp { get; set; } = "";
    public string DgOffset { get; set; } = "";
    public string Ch1Vpp { get; set; } = "";
    public string Ch2Vpp { get; set; } = "";
    public string Phase { get; set; } = "";
    public string Score { get; set; } = "";
    public string Pass { get; set; } = "";
    public string Iter { get; set; } = "";
    public string Updated { get; set; } = "";
    public string Source { get; set; } = "";
}

/// <summary>
/// 自动校准页（第二页）。纯视图 + 页面自有逻辑（结果表、校准表查看/编辑/删除/导入导出、参数持久化）；
/// 设备闭环与联动由 MainWindow 通过 <see cref="RunRequested"/> / <see cref="StopRequested"/> / <see cref="LinkChanged"/> 驱动。
/// 页面方法都是公开的、不弹对话框（导入导出有 From/To 路径重载），方便无界面/静默 UIA 自动化测试。
/// </summary>
public partial class AutoCalibrationPage : UserControl
{
    /// <summary>点「开始校准」/「停止」时通知主窗。</summary>
    public event Action? RunRequested;
    public event Action? StopRequested;
    /// <summary>联动开关变化（true = 开启）。</summary>
    public event Action<bool>? LinkChanged;
    /// <summary>日志出口（由主窗接到运行日志；[校准] 前缀由主窗加）。</summary>
    public Action<string>? Log { get; set; }

    private readonly ObservableCollection<CalResultRow> _results = new();
    private readonly Dictionary<string, int> _resultIndex = new(StringComparer.Ordinal);
    private readonly ObservableCollection<CalTableRow> _tableRows = new();
    private CalibrationTable _table = new();
    private string? _tablePath;
    private CalibrationUiSettings _ui;
    private bool _loading;

    public AutoCalibrationPage()
    {
        InitializeComponent();
        _ui = CalibrationUiSettings.Load();
        CalResultsList.ItemsSource = _results;
        CalTableList.ItemsSource = _tableRows;
        CalNominalBox.Minimum = 0.01;
        CalNominalBox.Maximum = 5.0;

        CalRunButton.Click += (_, _) => { PersistUiQuietly(); RunRequested?.Invoke(); };
        // [12-19] 最小容差：一键把五个容差框回填为可达下限（勾选后仍可手动微调）。
        CalMinTolCheck.Checked += (_, _) => ApplyMinimalTolerances();
        CalMinTolCheck.Unchecked += (_, _) => { /* 取消勾选不自动恢复默认值，尊重当前框值 */ };
        // [12-19] 最小容差：一键把五个容差框回填为可达下限（勾选后仍可手动微调）。
        CalMinTolCheck.Checked += (_, _) => ApplyMinimalTolerances();
        CalMinTolCheck.Unchecked += (_, _) => { /* 取消勾选不自动恢复默认值，尊重当前框值 */ };
        CalStopButton.Click += (_, _) => StopRequested?.Invoke();
        CalLinkCheck.Checked += (_, _) => OnLinkToggled(true);
        CalLinkCheck.Unchecked += (_, _) => OnLinkToggled(false);
        CalTableRefreshButton.Click += (_, _) => RefreshTable();
        CalTableDeleteButton.Click += (_, _) => DeleteSelected();
        CalEditSaveButton.Click += (_, _) => SaveEdited();
        CalTableExportButton.Click += (_, _) => ExportWithDialog();
        CalTableImportButton.Click += (_, _) => ImportWithDialog();
        CalTableList.SelectionChanged += (_, _) => FillEditBoxes();

        // 参数改动在失焦时落盘（不打断输入）；联动开关立即落盘
        foreach (var box in new[] { CalTolVppBox, CalTolOffsetBox, CalTolImbalanceBox, CalTolPhaseBox, CalTolFreqBox,
                                    CalMaxIterBox, CalPointsBox, CalManualVppBox, CalManualOffsetBox, CalFreqsBox, CalAmpsBox })
            box.LostFocus += (_, _) => PersistUiQuietly();
        CalChanBox.SelectionChanged += (_, _) => { if (!_loading) PersistUiQuietly(); };
        CalNominalBox.LostFocus += (_, _) => PersistUiQuietly();
        CalMultiAmpCheck.Checked += (_, _) => { UpdateMultiAmpEnabled(); if (!_loading) PersistUiQuietly(); };
        CalMultiAmpCheck.Unchecked += (_, _) => { UpdateMultiAmpEnabled(); if (!_loading) PersistUiQuietly(); };
        CalArmModeBox.SelectionChanged += (_, _) => OnArmModeChanged();
        CalArmRatioBox.LostFocus += (_, _) => PersistUiQuietly();
        CalScopeChBox.SelectionChanged += (_, _) => { if (!_loading) PersistUiQuietly(); };

        ApplyUiSettings(_ui);
    }

    // ---------------- 参数读取（MainWindow 用） ----------------

    public bool LinkEnabled => CalLinkCheck.IsChecked == true;
    public int SelectedChannel => (CalChanBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "2" ? 2 : 1;
    public double NominalVpp => CalNominalBox.BaseValue();

    /// <summary>true = 多幅度校准：按幅度列表逐档 × 频率列表逐点（忽略标称幅度框）；false = 只校准单个标称幅度。</summary>
    public bool MultiAmplitude => CalMultiAmpCheck.IsChecked == true;

    /// <summary>多幅度时启用幅度列表并禁用单标称框（不勾反之）。</summary>
    private void UpdateMultiAmpEnabled()
    {
        bool multi = CalMultiAmpCheck.IsChecked == true;
        CalAmpsBox.IsEnabled = multi;
        CalNominalBox.IsEnabled = !multi;
    }

    /// <summary>
    /// 生效的标称幅度列表（Vpp；差分 = 差分输出峰峰值，单通道 = 该路峰峰值）。
    /// 多幅度：解析幅度列表（逗号/空格分隔，单值或 起:步:止 区间含端点，支持 mV 后缀，上限 200 档）；否则返回 [标称幅度]。
    /// 非法项抛 FormatException。
    /// </summary>
    public List<double> ParseAmplitudes()
    {
        if (!MultiAmplitude)
        {
            double nom = NominalVpp;
            if (!double.IsFinite(nom) || nom <= 0 || nom > 5.0) throw new FormatException("标称幅度必须在 0~5 Vpp 内");
            return new List<double> { nom };
        }
        var raw = CalAmpsBox.Text ?? "";
        var tokens = raw.Split(new[] { ',', ';', '，', '；', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var list = new List<double>();
        foreach (var token in tokens)
        {
            var tk = token.Trim();
            if (tk.Contains(':') || tk.Contains('：'))
            {
                var parts = tk.Replace('：', ':').Split(':', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 3) throw new FormatException($"幅度区间 \"{token}\" 必须为 起:步:止 三段（例 0.1:0.1:3.8）");
                double a = ParseAmpToken(parts[0], token), step = ParseAmpToken(parts[1], token), c = ParseAmpToken(parts[2], token);
                if (!(step > 0)) throw new FormatException($"幅度区间 \"{token}\" 步长必须大于 0");
                if (c < a - 1e-12) throw new FormatException($"幅度区间 \"{token}\" 终止值小于起始值");
                int n = (int)Math.Floor((c - a) / step + 1e-9) + 1;
                if (n > 200) throw new FormatException($"幅度区间 \"{token}\" 共 {n} 档，超过上限 200");
                for (int i = 0; i < n; i++) list.Add(Math.Round(a + i * step, 6));
            }
            else list.Add(ParseAmpToken(tk, token));
            if (list.Count > 200) throw new FormatException("幅度列表超过上限 200 档");
        }
        if (list.Count == 0) throw new FormatException("幅度列表为空（示例：0.1:0.1:3.8 或 0.1, 0.5, 1, 2）");
        foreach (var v in list)
            if (!(v >= 0.001 && v <= 5.0)) throw new FormatException($"幅度 {v:0.######} Vpp 超出允许范围 0.001~5 Vpp");
        return list;
    }

    private static double ParseAmpToken(string raw, string tokenForErr)
    {
        var t = raw.Trim();
        double mul = 1;
        if (t.EndsWith("mV", StringComparison.OrdinalIgnoreCase)) { mul = 1e-3; t = t[..^2]; }
        else if (t.EndsWith("V", StringComparison.OrdinalIgnoreCase)) { t = t[..^1]; }
        if (!double.TryParse(t.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v))
            throw new FormatException($"幅度列表里的 \"{tokenForErr}\" 不是有效数字（示例：0.1:0.1:3.8）");
        return v * mul;
    }

    private string ArmModeTag => (CalArmModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

    /// <summary>电路模式：差分双通道（默认，本电路）、单通道（只校准示波器一路）或 [12-19] 双通道耦合（DG CH1/CH2 直通）。</summary>
    public CalibrationMode SelectedMode
        => ArmModeTag switch
        {
            "single" => CalibrationMode.Single,
            "couple" => CalibrationMode.Couple,
            _ => CalibrationMode.Differential,
        };

    /// <summary>单通道模式下被测的示波器通道（1 = CH1，2 = CH2）；差分模式忽略。</summary>
    public int TargetScopeChannel => CalScopeChBox.SelectedIndex == 1 ? 2 : 1;

    /// <summary>
    /// 电路适配每臂系数（每臂目标 = 标称幅度 × 该系数）：默认 0.5 = 本电路单端转差分（1 Vpp 标称 → 两臂各 0.5 Vpp）；
    /// 通用模式 1.0（每臂 = 标称）；自定义模式取右侧系数框；单通道模式恒 1.0（目标 = 该路 Vpp 等于标称）。
    /// 非法值回退 <see cref="CalibrationAdapter.CircuitPerArmRatio"/>。
    /// </summary>
    public double PerArmRatio
    {
        get
        {
            if (SelectedMode == CalibrationMode.Single) return CalibrationAdapter.DirectPerArmRatio;
            if (SelectedMode == CalibrationMode.Couple) return CalibrationAdapter.CircuitPerArmRatio;
            if (IsCustomArmMode)
                return CalibrationAdapter.NormalizeRatio(ParseDoubleOr(CalArmRatioBox.Text, _ui.PerArmRatio));
            var tag = ArmModeTag;
            return CalibrationAdapter.NormalizeRatio(ParseDoubleOr(tag, CalibrationAdapter.CircuitPerArmRatio));
        }
    }

    /// <summary>目标 Vpp = 差分模式：标称（差分峰峰值）× 每臂系数；单通道模式：标称（该路峰峰值）。</summary>
    public double PerArmTargetVpp => CalibrationAdapter.PerArmTarget(NominalVpp, PerArmRatio);

    private bool IsCustomArmMode => string.Equals(ArmModeTag, "custom", StringComparison.OrdinalIgnoreCase);

    private void OnArmModeChanged()
    {
        if (_loading) return;
        bool single = SelectedMode == CalibrationMode.Single;
        // [12-19 couple] 双通道耦合：DG CH1/CH2 直通示波器 CH1/CH2，每臂固定 0.5×标称（差分对两臂）。
        if (SelectedMode == CalibrationMode.Couple)
        {
            CalArmRatioBox.Text = CalibrationAdapter.CircuitPerArmRatio.ToString("0.######", CultureInfo.InvariantCulture);
            CalArmRatioBox.IsEnabled = false;
            CalScopeChBox.IsEnabled = false;
            CalNominalLabel.Text = "标称幅度（差分 Vpp）";
            CalNominalBox.ToolTip = "双通道耦合模式：DG CH1/CH2 分别直通示波器 CH1/CH2，两臂目标 = 标称 × 0.5（频率/相位耦合开启，差值默认 180° 由校准器自动矫正）";
            PersistUiQuietly();
            return;
        }
        if (single)
        {
            CalArmRatioBox.Text = CalibrationAdapter.DirectPerArmRatio.ToString("0.######", CultureInfo.InvariantCulture);
            CalArmRatioBox.IsEnabled = false;
            CalScopeChBox.IsEnabled = true;
            CalNominalLabel.Text = "标称幅度（单路 Vpp）";
            CalNominalBox.ToolTip = "单通道模式：希望所选示波器通道测得的峰峰值（Vpp）；均值目标 0 V，每臂系数不适用（目标 = 标称）";
        }
        else
        {
            bool custom = IsCustomArmMode;
            if (!custom)
            {
                if (double.TryParse(ArmModeTag, NumberStyles.Float, CultureInfo.InvariantCulture, out var ratio))
                    CalArmRatioBox.Text = CalibrationAdapter.NormalizeRatio(ratio).ToString("0.######", CultureInfo.InvariantCulture);
            }
            CalArmRatioBox.IsEnabled = custom;
            CalScopeChBox.IsEnabled = false;
            CalNominalLabel.Text = "标称幅度（差分 Vpp）";
            CalNominalBox.ToolTip = "差分双通道模式：希望差分输出 XI_P−XI_N 得到的峰峰值（= 单端输入信号幅度），每臂目标 = 标称 × 每臂系数（本电路 0.5）";
        }
        PersistUiQuietly();
    }

    /// <summary>按电路模式/每臂系数设电路适配控件（差分：0.5→本电路，1→通用，其他→自定义；单通道→第 4 项）。</summary>
    private void SetArmControls(double ratio, CalibrationMode mode = CalibrationMode.Differential, int targetScopeChannel = 1)
    {
        mode = CalibrationAdapter.NormalizeMode(mode);
        bool single = mode == CalibrationMode.Single;
        // [12-19 couple] 双通道耦合选项（CalArmModeBox 第 5 项，Tag=couple）。
        bool couple = mode == CalibrationMode.Couple;
        ratio = single ? CalibrationAdapter.DirectPerArmRatio
              : couple ? CalibrationAdapter.CircuitPerArmRatio
              : CalibrationAdapter.NormalizeRatio(ratio);
        int idx = single ? 3
                : couple ? 4
                : Math.Abs(ratio - CalibrationAdapter.CircuitPerArmRatio) < 1e-6 ? 0
                : Math.Abs(ratio - CalibrationAdapter.DirectPerArmRatio) < 1e-6 ? 1 : 2;
        CalArmModeBox.SelectedIndex = idx;
        CalArmRatioBox.Text = ratio.ToString("0.######", CultureInfo.InvariantCulture);
        CalArmRatioBox.IsEnabled = idx == 2;
        CalScopeChBox.IsEnabled = single;
        CalScopeChBox.SelectedIndex = CalibrationAdapter.NormalizeTargetChannel(mode, targetScopeChannel) == 2 ? 1 : 0;
        CalNominalLabel.Text = single ? "标称幅度（单路 Vpp）" : "标称幅度（差分 Vpp）";
        CalNominalBox.ToolTip = single
            ? "单通道模式：希望所选示波器通道测得的峰峰值（Vpp）；均值目标 0 V，每臂系数不适用（目标 = 标称）"
            : couple
            ? "双通道耦合模式：DG CH1/CH2 分别直通示波器 CH1/CH2，两臂目标 = 标称 × 0.5（频率/相位耦合开启，差值默认 180° 由校准器自动矫正）"
            : "差分双通道模式：希望差分输出 XI_P−XI_N 得到的峰峰值（= 单端输入信号幅度），每臂目标 = 标称 × 每臂系数（本电路 0.5）";
    }

    /// <summary>手动覆盖阈值：Vpp 偏离百分比 / 偏置毫伏。</summary>
    public (double VppPct, double OffsetMv) ManualThresholds()
    {
        double pct = ParseDoubleOr(CalManualVppBox.Text, 5.0);
        double mv = ParseDoubleOr(CalManualOffsetBox.Text, 20.0);
        if (!double.IsFinite(pct) || pct <= 0) pct = 5.0;
        if (!double.IsFinite(mv) || mv <= 0) mv = 20.0;
        return (Math.Clamp(pct, 0.1, 100), Math.Clamp(mv, 0.1, 1000));
    }

    /// <summary>解析频率列表（逗号/空格/分号分隔，支持 1k / 1M 后缀）。非法项抛 FormatException。</summary>
    public List<double> ParseFrequencies()
    {
        var raw = CalFreqsBox.Text ?? "";
        var tokens = raw.Split(new[] { ',', ';', '，', '；', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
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
            if (!double.TryParse(t.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v) || !(v > 0))
                throw new FormatException($"频率列表里的 \"{token}\" 不是有效频率（示例：10, 100, 1k, 10k, 100k, 1M）");
            list.Add(v * mul);
        }
        return list;
    }

    /// <summary>从界面读取容差（百分比/毫伏 换算成相对量/伏）。</summary>
    public CalibrationTolerances ReadTolerances()
    {
        double vppPct = ParseRequired(CalTolVppBox, "幅度误差容差(%)");
        double offMv = ParseRequired(CalTolOffsetBox, "偏置容差(mV)");
        double imbPct = ParseRequired(CalTolImbalanceBox, "不平衡容差(%)");
        double phaseDeg = ParseRequired(CalTolPhaseBox, "相位容差(°)");
        double freqPct = ParseRequired(CalTolFreqBox, "频率容差(%)");
        if (vppPct <= 0 || offMv <= 0 || imbPct <= 0 || phaseDeg <= 0 || freqPct <= 0)
            throw new FormatException("容差阈值必须都大于 0");
        var tol = new CalibrationTolerances
        {
            VppRelative = vppPct / 100.0,
            OffsetAbsV = offMv / 1000.0,
            ImbalanceRelative = imbPct / 100.0,
            PhaseDeg = phaseDeg,
            FrequencyRelative = freqPct / 100.0,
        };
        tol.Normalize();
        return tol;
    }

    /// <summary>读取运行参数（迭代/点数/容差）；非法值抛 FormatException。</summary>
    public CalibrationRunOptions ReadRunOptions()
    {
        int maxIter = (int)Math.Round(ParseRequired(CalMaxIterBox, "最大迭代"));
        int points = (int)Math.Round(ParseRequired(CalPointsBox, "采样点数"));
        if (maxIter < 1 || maxIter > 30) throw new FormatException("最大迭代必须在 1~30 内");
        if (points < 100 || points > 1000) throw new FormatException("采样点数必须在 100~1000 内");
        return new CalibrationRunOptions
        {
            MaxIterations = maxIter,
            Points = points,
            Tolerances = ReadTolerances(),
            Mode = SelectedMode,
            TargetScopeChannel = TargetScopeChannel,
            ArmRatio = PerArmRatio,
        };
    }

    // ---------------- 状态 / 运行 ----------------

    /// <summary>
    /// 供自动测试页「缺失信号源自校准记录」跳转用：把 DG 通道=CH1、本电路差分模式、标称幅度与
    /// 缺失频点列表填进校准参数（不自动开始校准，仍由用户点「开始校准」）。
    /// </summary>
    public void PrepareForCalibration(double nominalVpp, IEnumerable<double> frequenciesHz)
    {
        _loading = true;
        try
        {
            CalChanBox.SelectedIndex = 0;
            CalNominalBox.SetBaseValue(nominalVpp, silent: true, preferredUnit: "V");
            SetArmControls(CalibrationAdapter.CircuitPerArmRatio, CalibrationMode.Differential, 1);
            CalFreqsBox.Text = string.Join(", ", frequenciesHz.Select(f => CalibrationRunner.FreqLabel(f)));
        }
        finally { _loading = false; }
        PersistUiQuietly();
        SetStatus(string.Create(CultureInfo.InvariantCulture,
            $"已按自动测试缺失点填入：CH1 标称差分 {nominalVpp:G6} Vpp（每臂 0.5），请点「开始校准」完成信号源自校准"));
    }

    /// <summary>
    /// [12-19] 最小容差：五个容差框回填为可达下限（页面口径：幅度/不平衡/频率为 %，偏置为 mV，相位为 °）。
    /// 双通道耦合模式下 CH1/CH2 分别调控，实测收敛能力（1Vpp@1kHz 三轮压测）：幅度差 ~0.014%、
    /// 偏置 ~0.05mV、**相位差 178.9~179.3°（偏 0.7~1.1°，含测量抖动 ±0.3° 与折叠偏移漂移）**——
    /// 相位 0.5° 容差实测不可稳定达成，可达下限定为 **1.0°**。
    /// </summary>
    private void ApplyMinimalTolerances()
    {
        CalTolVppBox.Text = "0.02";        // 幅度误差 ≤ 0.02%
        CalTolOffsetBox.Text = "0.2";      // 偏置 ≤ 0.2 mV
        CalTolImbalanceBox.Text = "0.02";  // 不平衡 ≤ 0.02%
        CalTolPhaseBox.Text = "1.0";       // 相位偏差 ≤ 1.0°（实测可达下限；0.5° 被测量抖动淹没）
        CalTolFreqBox.Text = "0.05";       // 频率误差 ≤ 0.05%
        PersistUiQuietly();
        SetStatus("已回填最小容差：幅度 0.02%、偏置 0.2mV、不平衡 0.02%、相位 1.0°、频率 0.05%（可再手动微调）");
    }

    public void SetStatus(string text)
    {
        CalStatusText.Text = text;
        CalStatusText.ToolTip = string.IsNullOrEmpty(text) ? null : text;
    }

    public void SetRunning(bool running, string? status = null)
    {
        CalRunButton.IsEnabled = !running;
        CalStopButton.IsEnabled = running;
        if (status != null) SetStatus(status);
    }

    // ---------------- 逐频点结果表 ----------------

    public int ResultRowCount => _results.Count;

    public void ClearResults()
    {
        _results.Clear();
        _resultIndex.Clear();
    }

    private static string F(double v, string fmt) => v.ToString(fmt, CultureInfo.InvariantCulture);
    private static string F6(double v) => F(v, "0.######");
    private static string F5(double v) => F(v, "0.#####");
    private static string F4(double v) => F(v, "0.#####");

    private void UpsertResultRow(string key, CalResultRow row)
    {
        if (_resultIndex.TryGetValue(key, out var idx) && idx >= 0 && idx < _results.Count)
            _results[idx] = row;
        else
        {
            _resultIndex[key] = _results.Count;
            _results.Add(row);
        }
    }

    private static string ResultKey(int channel, double nominalVpp, double armRatio, double freq,
        CalibrationMode mode = CalibrationMode.Differential, int targetScopeChannel = 0)
    {
        mode = CalibrationAdapter.NormalizeMode(mode);
        int target = CalibrationAdapter.NormalizeTargetChannel(mode, targetScopeChannel);
        return string.Create(CultureInfo.InvariantCulture,
            $"{channel}|{CalibrationAdapter.ModeToken(mode)}|{target}|{nominalVpp:R}|{CalibrationAdapter.NormalizeRatio(armRatio):R}|{freq:R}");
    }

    private static string Offenders(CalibrationMetrics m)
    {
        var list = new List<string>();
        if (m.NormVpp > 1) list.Add("幅度");
        if (m.NormImbalance > 1) list.Add("不平衡");
        if (m.NormOffset > 1) list.Add("偏置");
        if (m.NormPhase > 1) list.Add("相位");
        if (m.NormFrequency > 1) list.Add("频率");
        return list.Count == 0 ? "" : string.Join("/", list);
    }

    /// <summary>收到一次迭代测量（后台线程回调已由主窗切到 UI 线程）。</summary>
    public void OnIteration(int channel, double nominalVpp, double armRatio, CalibrationIterationInfo info)
    {
        var m = info.Metrics;
        double freq = m.TargetFrequencyHz;
        var mode = CalibrationAdapter.NormalizeMode(m.Mode);
        int targetScope = CalibrationAdapter.NormalizeTargetChannel(mode, m.TargetScopeChannel);
        bool single = mode == CalibrationMode.Single;
        bool show1 = !single || targetScope == 1;
        bool show2 = !single || targetScope == 2;
        double effRatio = single ? CalibrationAdapter.DirectPerArmRatio : armRatio;
        string key = ResultKey(channel, nominalVpp, effRatio, freq, mode, targetScope);
        string offenders = m.Success ? Offenders(m) : "";
        var row = new CalResultRow
        {
            Key = key,
            Freq = CalibrationRunner.FreqLabel(freq) + "Hz",
            PerArm = F5(CalibrationAdapter.PerArmTarget(nominalVpp, effRatio)),
            Iter = (info.Index + 1).ToString(CultureInfo.InvariantCulture),
            DgVpp = F6(info.DgVpp),
            DgOffset = F6(info.DgOffset),
            // [12-19 couple] DG CH2 与耦合差值（仅 couple 迭代信息有值）。
            Dg2Vpp = info.Dg2Vpp > 0 ? F6(info.Dg2Vpp) : "—",
            Dg2Offset = info.Dg2Vpp > 0 ? F6(info.Dg2Offset) : "—",
            Dev = info.Dg2Vpp > 0 ? F(info.CoupleDevDeg, "0.0") : "—",
            Ch1Vpp = m.Success && show1 ? F5(m.Ch1Vpp) : "—",
            Ch2Vpp = m.Success && show2 ? F5(m.Ch2Vpp) : "—",
            Mean1 = m.Success && show1 ? F4(m.Ch1Mean) : "—",
            Mean2 = m.Success && show2 ? F4(m.Ch2Mean) : "—",
            Phase = m.Success && !single ? F(m.PhaseDiffDeg, "0.0") : "—",
            Score = m.Success ? F(m.Score, "0.000") : "—",
            Result = !m.Success
                ? "失败：" + (m.Error ?? "未知")
                : m.Pass ? "达标（达到容差）"
                : "未达标" + (offenders.Length > 0 ? $"（{offenders}超差）" : "") + " → 迭代",
        };
        UpsertResultRow(key, row);
    }

    /// <summary>单频点最终结果（主窗在一轮校准结束后逐条回填）。</summary>
    public void OnPointResult(CalibrationPointResult r)
    {
        var mode = CalibrationAdapter.NormalizeMode(r.Mode);
        int targetScope = CalibrationAdapter.NormalizeTargetChannel(mode, r.TargetScopeChannel);
        bool single = mode == CalibrationMode.Single;
        bool show1 = !single || targetScope == 1;
        bool show2 = !single || targetScope == 2;
        double effRatio = single ? CalibrationAdapter.DirectPerArmRatio : r.ArmRatio;
        string key = ResultKey(r.Channel, r.NominalVpp, effRatio, r.FrequencyHz, mode, targetScope);
        string perArm = F5(CalibrationAdapter.PerArmTarget(r.NominalVpp, effRatio));
        var last = r.Iterations.Count > 0 ? r.Iterations[^1] : null;
        if (r.Success && r.Entry != null)
        {
            var e = r.Entry;
            var e2 = r.ExtraEntries.Count > 0 ? r.ExtraEntries[0] : null;
            UpsertResultRow(key, new CalResultRow
            {
                Key = key,
                Freq = CalibrationRunner.FreqLabel(r.FrequencyHz) + "Hz",
                PerArm = perArm,
                Iter = e.Iterations.ToString(CultureInfo.InvariantCulture),
                DgVpp = F6(e.DgVpp),
                DgOffset = F6(e.DgOffset),
                // [12-19 couple] DG CH2 与耦合差值（ExtraEntries[0] = DG CH2 记录）。
                Dg2Vpp = e2 != null ? F6(e2.DgVpp) : "—",
                Dg2Offset = e2 != null ? F6(e2.DgOffset) : "—",
                Dev = e2 != null ? F(e2.CoupleDevDeg, "0.0") : "—",
                Ch1Vpp = show1 ? F5(e.Ch1Vpp) : "—",
                Ch2Vpp = show2 ? F5(e.Ch2Vpp) : "—",
                Mean1 = show1 ? F5(e.Ch1Mean) : "—",
                Mean2 = show2 ? F5(e.Ch2Mean) : "—",
                Phase = single ? "—" : F(e.PhaseDiffDeg, "0.0"),
                Score = F(e.Score, "0.000"),
                Result = (e.Pass ? "完成 · 达标" : "完成 · 未达标") + (string.IsNullOrEmpty(r.StopReason) ? "" : $"（{r.StopReason}）"),
            });
        }
        else
        {
            bool lmOk = last?.Metrics.Success == true;
            UpsertResultRow(key, new CalResultRow
            {
                Key = key,
                Freq = CalibrationRunner.FreqLabel(r.FrequencyHz) + "Hz",
                PerArm = perArm,
                Iter = r.Iterations.Count.ToString(CultureInfo.InvariantCulture),
                DgVpp = last != null ? F6(last.DgVpp) : "—",
                DgOffset = last != null ? F6(last.DgOffset) : "—",
                Ch1Vpp = lmOk && show1 ? F5(last!.Metrics.Ch1Vpp) : "—",
                Ch2Vpp = lmOk && show2 ? F5(last!.Metrics.Ch2Vpp) : "—",
                Mean1 = lmOk && show1 ? F5(last!.Metrics.Ch1Mean) : "—",
                Mean2 = lmOk && show2 ? F5(last!.Metrics.Ch2Mean) : "—",
                Phase = lmOk && !single ? F(last!.Metrics.PhaseDiffDeg, "0.0") : "—",
                Score = lmOk ? F(last!.Metrics.Score, "0.000") : "—",
                Result = "失败：" + (r.Error ?? "未知"),
            });
        }
    }

    // ---------------- 校准表 ----------------

    public void AttachTable(CalibrationTable table, string? path)
    {
        _table = table ?? new CalibrationTable();
        _tablePath = path;
        RefreshTable();
    }

    public CalibrationTable Table => _table;
    public CalibrationEntry? SelectedTableEntry => (CalTableList.SelectedItem as CalTableRow)?.Entry;

    public bool SelectTableIndex(int index)
    {
        if (index < 0 || index >= CalTableList.Items.Count) return false;
        CalTableList.SelectedIndex = index;
        CalTableList.ScrollIntoView(CalTableList.Items[index]);
        return true;
    }

    private string TablePathDisplay => string.IsNullOrWhiteSpace(_tablePath) ? CalibrationStore.DefaultPath : _tablePath!;

    public void RefreshTable()
    {
        var keep = SelectedTableEntry;
        var rows = new List<CalTableRow>();
        foreach (var e in CalibrationStore.Sorted(_table))
        {
        var mode = CalibrationAdapter.NormalizeMode(e.Mode);
        bool single = mode == CalibrationMode.Single;
        bool couple = mode == CalibrationMode.Couple;
        int target = CalibrationAdapter.NormalizeTargetChannel(mode, e.TargetScopeChannel);
            bool show1 = !single || target == 1;
            bool show2 = !single || target == 2;
            rows.Add(new CalTableRow
            {
                Entry = e,
                Channel = "CH" + e.Channel.ToString(CultureInfo.InvariantCulture),
                Mode = couple ? "耦合" : single ? "单CH" + target.ToString(CultureInfo.InvariantCulture) : "差分",
                Nominal = F6(e.NominalVpp),
                ArmRatio = F6(CalibrationAdapter.EffectiveArmRatio(mode, e.ArmRatio)),
                Freq = F6(e.FrequencyHz),
                DgVpp = F6(e.DgVpp),
                DgOffset = F6(e.DgOffset),
                CoupleDev = couple ? F(e.CoupleDevDeg, "0.0") : "—",
                Ch1Vpp = show1 ? F5(e.Ch1Vpp) : "—",
                Ch2Vpp = show2 ? F5(e.Ch2Vpp) : "—",
                Phase = single ? "—" : F(e.PhaseDiffDeg, "0.0"),
                Score = F(e.Score, "0.000"),
                Pass = e.Pass ? "是" : "否",
                Iter = e.Iterations.ToString(CultureInfo.InvariantCulture),
                Updated = e.UpdatedAt,
                Source = e.Source ?? "",
            });
        }
        _tableRows.Clear();
        foreach (var r in rows) _tableRows.Add(r);
        CalTableInfoText.Text = $"校准表：{TablePathDisplay}（{_tableRows.Count} 条）";
        CalTableInfoText.ToolTip = TablePathDisplay;
        if (keep != null)
        {
            for (int i = 0; i < _tableRows.Count; i++)
            {
                if (ReferenceEquals(_tableRows[i].Entry, keep))
                {
                    CalTableList.SelectedIndex = i;
                    break;
                }
            }
        }
        if (CalTableList.SelectedItem == null) FillEditBoxes();
    }

    private void SaveTable()
    {
        if (!CalibrationStore.Save(_table, _tablePath))
            SetStatus("校准表保存失败（见存储告警）");
    }

    private void FillEditBoxes()
    {
        var e = SelectedTableEntry;
        if (e == null)
        {
            CalEditChanBox.SelectedIndex = 0;
            CalEditNominalBox.Text = "";
            CalEditArmRatioBox.Text = "";
            CalEditArmRatioBox.IsEnabled = true;
            CalEditFreqBox.Text = "";
            CalEditDgVppBox.Text = "";
            CalEditDgOffsetBox.Text = "";
            return;
        }
        var mode = CalibrationAdapter.NormalizeMode(e.Mode);
        CalEditChanBox.SelectedIndex = e.Channel == 2 ? 1 : 0;
        CalEditNominalBox.Text = e.NominalVpp.ToString("0.######", CultureInfo.InvariantCulture);
        CalEditArmRatioBox.Text = CalibrationAdapter.EffectiveArmRatio(mode, e.ArmRatio).ToString("0.######", CultureInfo.InvariantCulture);
        CalEditArmRatioBox.IsEnabled = mode != CalibrationMode.Single;
        CalEditFreqBox.Text = CalibrationRunner.FreqLabel(e.FrequencyHz);
        CalEditDgVppBox.Text = e.DgVpp.ToString("0.######", CultureInfo.InvariantCulture);
        CalEditDgOffsetBox.Text = e.DgOffset.ToString("0.######", CultureInfo.InvariantCulture);
    }

    /// <summary>把编辑框内容写回选中记录（改键时覆盖同键旧记录），并落盘。模式与单通道目标通道沿用该行。</summary>
    public void SaveEdited()
    {
        var e = SelectedTableEntry;
        if (e == null) { SetStatus("请先在校准表里选中一行再保存修改"); return; }
        try
        {
            int ch = CalEditChanBox.SelectedIndex == 1 ? 2 : 1;
            double nominal = ParseInv(CalEditNominalBox.Text, "标称幅度");
            var mode = CalibrationAdapter.NormalizeMode(e.Mode);
            bool single = mode == CalibrationMode.Single;
            int targetScope = CalibrationAdapter.NormalizeTargetChannel(mode, e.TargetScopeChannel);
            double armRatio = single
                ? CalibrationAdapter.DirectPerArmRatio
                : ParseInv(CalEditArmRatioBox.Text, "每臂系数");
            double freq = ParseFreqToken(CalEditFreqBox.Text);
            double dgVpp = ParseInv(CalEditDgVppBox.Text, "DG Vpp");
            double dgOff = ParseInv(CalEditDgOffsetBox.Text, "DG 偏置");
            if (!(nominal > 0)) throw new FormatException("标称幅度必须大于 0");
            if (!single && !(armRatio > 0)) throw new FormatException("每臂系数必须大于 0（本电路 0.5，通用 1.0）");
            if (!single) armRatio = CalibrationAdapter.NormalizeRatio(armRatio);
            if (dgVpp < 0.001 || dgVpp > DgController.MaxVpp) throw new FormatException($"DG Vpp 必须在 0.001~{DgController.MaxVpp} 内");
            double offLimit = 5.0 - dgVpp / 2.0;
            if (Math.Abs(dgOff) > offLimit + 1e-9) throw new FormatException($"DG 偏置超出 ±(5−Vpp/2) = ±{offLimit:0.###} V");
            var dup = _table.Entries.FirstOrDefault(x => !ReferenceEquals(x, e) && x != null
                && CalibrationStore.SameKey(x, ch, nominal, freq, armRatio, mode, targetScope));
            if (dup != null) _table.Entries.Remove(dup);
            e.Channel = ch;
            e.Mode = mode;
            e.TargetScopeChannel = targetScope;
            e.NominalVpp = nominal;
            e.ArmRatio = armRatio;
            e.FrequencyHz = freq;
            e.DgVpp = dgVpp;
            e.DgOffset = dgOff;
            e.UpdatedAt = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);
            e.Source = "manual";
            SaveTable();
            RefreshTable();
            string desc = single
                ? string.Create(CultureInfo.InvariantCulture, $"单通道 CH{targetScope} 标称 {nominal:G6} Vpp（均值目标 0V）")
                : string.Create(CultureInfo.InvariantCulture, $"CH{ch} 标称差分 {nominal:G6} Vpp × {armRatio:G6}（每臂 {CalibrationAdapter.PerArmTarget(nominal, armRatio):G6} Vpp）");
            var msg = string.Create(CultureInfo.InvariantCulture,
                $"校准表已修改：{desc} @ {CalibrationRunner.FreqLabel(freq)}Hz → DG {dgVpp:G6} Vpp / 偏置 {dgOff:G6} V");
            Log?.Invoke(msg);
            SetStatus(msg);
        }
        catch (Exception ex)
        {
            SetStatus("修改无效：" + ex.Message);
        }
    }

    public void DeleteSelected()
    {
        var row = CalTableList.SelectedItem as CalTableRow;
        if (row?.Entry == null) { SetStatus("请先在校准表里选中一行再删除"); return; }
        var e = row.Entry;
        CalibrationStore.RemoveEntry(_table, e);
        SaveTable();
        RefreshTable();
        var mode = CalibrationAdapter.NormalizeMode(e.Mode);
        string desc = mode == CalibrationMode.Single
            ? string.Create(CultureInfo.InvariantCulture, $"单通道 CH{CalibrationAdapter.NormalizeTargetChannel(mode, e.TargetScopeChannel)} 标称 {e.NominalVpp:G6} Vpp")
            : string.Create(CultureInfo.InvariantCulture, $"标称差分 {e.NominalVpp:G6} Vpp × {CalibrationAdapter.NormalizeRatio(e.ArmRatio):G6}");
        var msg = string.Create(CultureInfo.InvariantCulture,
            $"校准表已删除：CH{e.Channel} {desc} @ {CalibrationRunner.FreqLabel(e.FrequencyHz)}Hz");
        Log?.Invoke(msg);
        SetStatus(msg);
    }

    /// <summary>从 CSV 导入并合并（无对话框版本，供自动化/CLI 式测试用）。</summary>
    public (int added, int replaced) ImportFrom(string path)
    {
        var (added, replaced, entries) = CalibrationStore.ImportCsv(_table, path);
        if (entries.Count > 0) SaveTable();
        RefreshTable();
        var msg = $"校准表导入完成：新增 {added}，覆盖 {replaced}（共 {_table.Entries.Count} 条）";
        Log?.Invoke(msg);
        SetStatus(msg);
        return (added, replaced);
    }

    /// <summary>导出校准表到 CSV（无对话框版本）。返回导出条数。</summary>
    public int ExportTo(string path)
    {
        CalibrationStore.ExportCsv(_table, path);
        var n = CalibrationStore.Sorted(_table).Count;
        var msg = $"校准表已导出 {n} 条 → {path}";
        Log?.Invoke(msg);
        SetStatus(msg);
        return n;
    }

    private void ExportWithDialog()
    {
        var dlg = new SaveFileDialog { Filter = "CSV|*.csv", FileName = "calibration.csv", Title = "导出校准表 CSV" };
        var owner = Window.GetWindow(this);
        bool? ok = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
        if (ok != true) return;
        try { ExportTo(dlg.FileName); }
        catch (Exception ex) { SetStatus("导出失败：" + ex.Message); }
    }

    private void ImportWithDialog()
    {
        var dlg = new OpenFileDialog { Filter = "CSV|*.csv", Title = "导入校准表 CSV（同键覆盖）" };
        var owner = Window.GetWindow(this);
        bool? ok = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
        if (ok != true) return;
        try { ImportFrom(dlg.FileName); }
        catch (Exception ex) { SetStatus("导入失败：" + ex.Message); }
    }

    // ---------------- 界面参数持久化 ----------------

    private void ApplyUiSettings(CalibrationUiSettings s)
    {
        _loading = true;
        try
        {
            CalChanBox.SelectedIndex = s.Channel == 2 ? 1 : 0;
            CalNominalBox.SetBaseValue(s.NominalVpp, silent: true, preferredUnit: "V");
            CalMultiAmpCheck.IsChecked = s.MultiAmplitude;
            CalAmpsBox.Text = s.AmplitudeList;
            SetArmControls(s.PerArmRatio, s.Mode, s.TargetScopeChannel);
            CalFreqsBox.Text = s.FrequencyList;
            CalMaxIterBox.Text = s.MaxIterations.ToString(CultureInfo.InvariantCulture);
            CalPointsBox.Text = s.Points.ToString(CultureInfo.InvariantCulture);
            var t = s.Tolerances ?? new CalibrationTolerances();
            t.Normalize();
            CalTolVppBox.Text = (t.VppRelative * 100).ToString("0.######", CultureInfo.InvariantCulture);
            CalTolOffsetBox.Text = (t.OffsetAbsV * 1000).ToString("0.######", CultureInfo.InvariantCulture);
            CalTolImbalanceBox.Text = (t.ImbalanceRelative * 100).ToString("0.######", CultureInfo.InvariantCulture);
            CalTolPhaseBox.Text = t.PhaseDeg.ToString("0.######", CultureInfo.InvariantCulture);
            CalTolFreqBox.Text = (t.FrequencyRelative * 100).ToString("0.######", CultureInfo.InvariantCulture);
            CalManualVppBox.Text = s.ManualVppThresholdPct.ToString("0.######", CultureInfo.InvariantCulture);
            CalManualOffsetBox.Text = s.ManualOffsetThresholdMv.ToString("0.######", CultureInfo.InvariantCulture);
            CalLinkCheck.IsChecked = s.LinkEnabled;
            CalLinkStatusText.Text = s.LinkEnabled ? "联动 开启" : "联动 关闭";
        }
        finally { _loading = false; }
        UpdateMultiAmpEnabled();
    }

    private void OnLinkToggled(bool enabled)
    {
        if (_loading) return;
        CalLinkStatusText.Text = enabled ? "联动 开启" : "联动 关闭";
        _ui.LinkEnabled = enabled;
        PersistUiQuietly();
        LinkChanged?.Invoke(enabled);
    }

    /// <summary>把当前界面值写回页面参数文件（解析失败的项保留旧值，不报错）。</summary>
    public void PersistUiQuietly()
    {
        if (_loading) return;
        try
        {
            _ui.Channel = SelectedChannel;
            _ui.Mode = SelectedMode;
            _ui.TargetScopeChannel = TargetScopeChannel;
            _ui.NominalVpp = NominalVpp;
            _ui.MultiAmplitude = MultiAmplitude;
            _ui.AmplitudeList = (CalAmpsBox.Text ?? "").Trim();
            _ui.PerArmRatio = PerArmRatio;
            _ui.FrequencyList = (CalFreqsBox.Text ?? "").Trim();
            _ui.MaxIterations = (int)Math.Clamp(ParseDoubleOr(CalMaxIterBox.Text, _ui.MaxIterations), 1, 30);
            _ui.Points = (int)Math.Clamp(ParseDoubleOr(CalPointsBox.Text, _ui.Points), 100, 1000);
            try { _ui.Tolerances = ReadTolerances(); } catch { /* 保留旧容差 */ }
            _ui.LinkEnabled = LinkEnabled;
            _ui.ManualVppThresholdPct = ParseDoubleOr(CalManualVppBox.Text, _ui.ManualVppThresholdPct);
            _ui.ManualOffsetThresholdMv = ParseDoubleOr(CalManualOffsetBox.Text, _ui.ManualOffsetThresholdMv);
            _ui.Save();
        }
        catch { /* 配置保存失败只影响下次默认值，不打断操作 */ }
    }

    // ---------------- 解析工具 ----------------

    private static double ParseDoubleOr(string? raw, double fallback)
        => double.TryParse((raw ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : fallback;

    private static double ParseRequired(TextBox box, string name)
    {
        if (!double.TryParse((box.Text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v))
            throw new FormatException($"{name} 不是有效数字: \"{box.Text}\"");
        return v;
    }

    private static double ParseInv(string? raw, string name)
    {
        if (!double.TryParse((raw ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v))
            throw new FormatException($"{name} 不是有效数字: \"{raw}\"");
        return v;
    }

    private static double ParseFreqToken(string? raw)
    {
        var t = (raw ?? "").Trim();
        double mul = 1;
        if (t.EndsWith("MHz", StringComparison.OrdinalIgnoreCase)) { mul = 1e6; t = t[..^3]; }
        else if (t.EndsWith("kHz", StringComparison.OrdinalIgnoreCase)) { mul = 1e3; t = t[..^3]; }
        else if (t.EndsWith("Hz", StringComparison.OrdinalIgnoreCase)) { t = t[..^2]; }
        else if (t.EndsWith("M", StringComparison.OrdinalIgnoreCase)) { mul = 1e6; t = t[..^1]; }
        else if (t.EndsWith("k", StringComparison.OrdinalIgnoreCase)) { mul = 1e3; t = t[..^1]; }
        if (!double.TryParse(t.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v) || !(v > 0))
            throw new FormatException($"频率不是有效数字: \"{raw}\"");
        return v * mul;
    }
}

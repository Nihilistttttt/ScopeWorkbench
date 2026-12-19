using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ScopeWorkbench.Controls;

/// <summary>
/// 数值输入框 + 单位选择框。
/// </summary>
/// <remarks>
/// <para>
/// <b>不变式（B2 起唯一自洽的口径，勿修改）</b>：<c>Text ≡ 显示值 × Factor(Unit)</c>。
/// <c>Text</c> 永远是"基准单位"的真值（V / Hz / s / deg / V/div），界面显示与下发值任何时候都同步，
/// 不会出现「界面 1.11 V、下发 1.11 mV」这类静默错值。
/// </para>
/// <list type="bullet">
///   <item><b>手动切单位 = 只换标签</b>：保留用户看到的数字（<c>1 mV</c> 切 <c>uV</c> → 显示 <c>1 uV</c>），
///   因此物理值会变 1000 倍（<c>Text</c> 跟着重算）。这是产品明确要求的行为。</item>
///   <item><b>提交（LostFocus / Enter）= 自动换算到工程档位</b>：<c>Text</c>（真值）不变，
///   只重算 <c>Unit</c> 与显示串（<c>1110 mV → 1.11 V</c>），并受 <see cref="AutoConvert"/> 的三道守门约束。</item>
/// </list>
/// </remarks>
public partial class NumberUnitBox : UserControl
{
    // ================= 值 / 单位 =================

    /// <summary>基准单位的真值（字符串形式，保留用户输入的精度）。</summary>
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(NumberUnitBox),
        new PropertyMetadata("0", (d, _) => ((NumberUnitBox)d).SyncFromTextProperty()));

    /// <summary>当前显示单位（V / mV / uV / kHz ...）。</summary>
    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit), typeof(string), typeof(NumberUnitBox),
        new PropertyMetadata("V", (d, _) => ((NumberUnitBox)d).SyncFromUnitProperty()));

    /// <summary>逗号分隔的单位表，例如 "V,mV,uV"、"Hz,kHz,MHz"、"s,ms,us,ns"。</summary>
    public static readonly DependencyProperty UnitsProperty = DependencyProperty.Register(
        nameof(Units), typeof(string), typeof(NumberUnitBox),
        new PropertyMetadata("V,mV,uV", (d, _) => ((NumberUnitBox)d).RebuildUnits()));

    /// <summary>基准单位：V / V/div / Hz / s / min / deg。</summary>
    public static readonly DependencyProperty BaseUnitProperty = DependencyProperty.Register(
        nameof(BaseUnit), typeof(string), typeof(NumberUnitBox),
        new PropertyMetadata("V"));

    /// <summary>基准单位的真值（数值形式）。与 <see cref="Text"/> 双向同步，写入时按 Min/Max 夹取。</summary>
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(NumberUnitBox),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            (d, e) => ((NumberUnitBox)d).SyncFromValueProperty((double)e.NewValue),
            (d, v) => ((NumberUnitBox)d).CoerceToRange((double)v)));

    // ================= 范围 / 有效性 =================

    /// <summary>最小值（基准单位）。<see cref="double.NaN"/> = 不限。</summary>
    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(NumberUnitBox),
        new PropertyMetadata(double.NaN, (d, _) => ((NumberUnitBox)d).OnRangeChanged()));

    /// <summary>最大值（基准单位）。<see cref="double.NaN"/> = 不限。</summary>
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(NumberUnitBox),
        new PropertyMetadata(double.NaN, (d, _) => ((NumberUnitBox)d).OnRangeChanged()));

    /// <summary>当前值是否落在合法范围内（只读，供界面标红用）。</summary>
    private static readonly DependencyPropertyKey IsValidPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsValid), typeof(bool), typeof(NumberUnitBox), new PropertyMetadata(true));

    /// <summary>当前值是否合法（只读）。</summary>
    public static readonly DependencyProperty IsValidProperty = IsValidPropertyKey.DependencyProperty;

    /// <summary>提交时是否把越界值夹到边界（默认 true；false 时只标红不改值）。</summary>
    public static readonly DependencyProperty ClampOnCommitProperty = DependencyProperty.Register(
        nameof(ClampOnCommit), typeof(bool), typeof(NumberUnitBox), new PropertyMetadata(true));

    /// <summary>小数位上限，换算"无损"判据用（默认 6）。</summary>
    public static readonly DependencyProperty DecimalsProperty = DependencyProperty.Register(
        nameof(Decimals), typeof(int), typeof(NumberUnitBox), new PropertyMetadata(6));

    /// <summary>提交时是否自动换算到工程档位（默认 true）。</summary>
    public static readonly DependencyProperty AutoConvertProperty = DependencyProperty.Register(
        nameof(AutoConvert), typeof(bool), typeof(NumberUnitBox), new PropertyMetadata(true));

    // ================= 尺寸参数（B1：宽度一律按内容实测） =================

    /// <summary>数字区宽度（px）。0（默认）= 按 5 个字符实测（max(64, 实测)）。</summary>
    public static readonly DependencyProperty NumberWidthProperty = DependencyProperty.Register(
        nameof(NumberWidth), typeof(double), typeof(NumberUnitBox),
        new PropertyMetadata(0.0, OnPartSizeChanged));

    /// <summary>单位下拉宽度（px）。0（默认）= 按最长单位实测。26 会截断 kHz，已废弃。</summary>
    public static readonly DependencyProperty UnitWidthProperty = DependencyProperty.Register(
        nameof(UnitWidth), typeof(double), typeof(NumberUnitBox),
        new PropertyMetadata(0.0, OnPartSizeChanged));

    /// <summary>控件高度（px），数字框与单位框同高。</summary>
    public static readonly DependencyProperty FieldHeightProperty = DependencyProperty.Register(
        nameof(FieldHeight), typeof(double), typeof(NumberUnitBox),
        new PropertyMetadata(32.0, OnPartSizeChanged));

    /// <summary>数字字号。</summary>
    public static readonly DependencyProperty NumberFontSizeProperty = DependencyProperty.Register(
        nameof(NumberFontSize), typeof(double), typeof(NumberUnitBox), new PropertyMetadata(13.5));

    /// <summary>单位字号。</summary>
    public static readonly DependencyProperty UnitFontSizeProperty = DependencyProperty.Register(
        nameof(UnitFontSize), typeof(double), typeof(NumberUnitBox), new PropertyMetadata(12.0));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
    public string Units { get => (string)GetValue(UnitsProperty); set => SetValue(UnitsProperty, value); }
    public string BaseUnit { get => (string)GetValue(BaseUnitProperty); set => SetValue(BaseUnitProperty, value); }

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public bool IsValid => (bool)GetValue(IsValidProperty);
    public bool ClampOnCommit { get => (bool)GetValue(ClampOnCommitProperty); set => SetValue(ClampOnCommitProperty, value); }
    public int Decimals { get => (int)GetValue(DecimalsProperty); set => SetValue(DecimalsProperty, value); }
    public bool AutoConvert { get => (bool)GetValue(AutoConvertProperty); set => SetValue(AutoConvertProperty, value); }

    public double NumberWidth { get => (double)GetValue(NumberWidthProperty); set => SetValue(NumberWidthProperty, value); }
    public double UnitWidth { get => (double)GetValue(UnitWidthProperty); set => SetValue(UnitWidthProperty, value); }
    public double FieldHeight { get => (double)GetValue(FieldHeightProperty); set => SetValue(FieldHeightProperty, value); }
    public double NumberFontSize { get => (double)GetValue(NumberFontSizeProperty); set => SetValue(NumberFontSizeProperty, value); }
    public double UnitFontSize { get => (double)GetValue(UnitFontSizeProperty); set => SetValue(UnitFontSizeProperty, value); }

    private static void OnPartSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((NumberUnitBox)d).InvalidateMeasure();

    /// <summary>带单位的完整显示文本（显示值，不是基准值），用于日志与文件名。</summary>
    public string Display => (NumberBox?.Text ?? Text).Trim() + " " + Unit;

    public event TextChangedEventHandler? TextChanged;
    public event EventHandler? UnitChanged;

    private bool _internal;
    // 用户正在键盘编辑：期间不做范围夹取，否则刚敲 "9" 就被夹成 "4"，红边也永远出不来。
    private bool _typing;
    // 独立于 _internal 的重入守卫：DP 回调 / 事件处理器互相触发时用，
    // 防止 UnitChanged → 联动 → SetBaseValue → UnitProperty → UnitChanged 形成无限递归导致栈溢出闪退。
    private int _reentry;
    private string _lastUnit = "V";
    // [12-19 用户要求] 仅显示紧凑舍入：开启时 NumberBox.Text 在不撑宽输入框（5 字标准宽）的前提下
    // 尽量保留小数位（放不下才逐位减少）；Text/Value 真值保持完整精度（应用/保存仍下发真值）。
    // 自动校准联动/回读回填时启用，用户手动编辑该框自动恢复完整显示。
    private bool _compactDisplay;

    private bool Enter()
    {
        if (_reentry > 0) return false;
        _reentry++;
        return true;
    }

    private void Exit() => _reentry--;

    public NumberUnitBox()
    {
        InitializeComponent();
        _internal = true;
        try
        {
            RebuildUnits();
            if (UnitBox.Items.Count > 0)
            {
                object? target = null;
                foreach (var item in UnitBox.Items)
                    if (string.Equals(item?.ToString(), Unit, StringComparison.OrdinalIgnoreCase))
                    { target = item; break; }
                UnitBox.SelectedItem = target ?? UnitBox.Items[0];
            }
            _lastUnit = UnitBox.SelectedItem?.ToString() ?? Unit;
            NumberBox.Text = Format(ValueOf(Text) / Factor(Unit));
        }
        finally { _internal = false; }

        // 提交时机：焦点真正离开本控件才提交；焦点落到单位下拉时不算提交，
        // 否则会「先自动换算、再切单位」，用户看到的数字会被悄悄改掉。
        NumberBox.LostFocus += (_, _) =>
        {
            if (!IsKeyboardFocusWithin) Commit();
        };
        NumberBox.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Return)
            {
                Commit();
                NumberBox.SelectAll();
                e.Handled = true;
            }
        };
    }

    // ================= 测量 =================

    /// <summary>
    /// 宽度一律按"内容实测"给：数字区 = max(64, 5 字实测)，单位区 = 最长单位实测。
    /// 旧实现里的 SyncTotalWidth 已删除——它在 <c>ReadLocalValue(Width) != Unset</c> 后永不更新（自锁根因），
    /// 且与 MeasureOverride 互相打架。
    /// </summary>
    /// <param name="constraint">父级给的可用尺寸。</param>
    protected override Size MeasureOverride(Size constraint)
    {
        ApplyPartWidths();
        base.MeasureOverride(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return new Size(ContentWidth(), FieldHeight > 0 ? FieldHeight : 32);
    }

    /// <summary>控件需要的自然宽度（数字区 + 间隙 5 + 单位区）。用于星号列里当 MaxWidth 上限。</summary>
    public double ContentWidth() => NumberAreaWidth() + 5 + UnitAreaWidth();

    /// <summary>数字区宽度：0 表示按 5 字实测（且不低于 64），并跟随实际 DPI / 模板内边距。</summary>
    private double NumberAreaWidth()
        => NumberWidth > 0 ? NumberWidth : Math.Max(64, UiHelpers.MeasureInputWidth(NumberBox));

    /// <summary>
    /// 单位区宽度：0 表示按最长单位实测（口径 = 文字宽 + <see cref="TextMetrics.UnitComboChrome"/> 10，再 ceil8），
    /// 避免 kHz / deg 被截断，同时不让 "V" 框两侧留下大片空白。
    /// </summary>
    private double UnitAreaWidth()
        => UnitWidth > 0 ? UnitWidth : TextMetrics.UnitComboWidth(UnitBox);

    /// <summary>把算出来的两个分区宽度落到子控件上（单位框在 Auto 列，必须显式给宽）。</summary>
    private void ApplyPartWidths()
    {
        if (UnitBox != null)
        {
            double uw = UnitAreaWidth();
            if (!UnitBox.Width.Equals(uw)) UnitBox.Width = uw;
        }
        if (NumberBox != null)
        {
            double nw = NumberAreaWidth();
            if (!NumberBox.MinWidth.Equals(nw)) NumberBox.MinWidth = nw;
        }
    }

    // ================= 单位表 =================

    private static IEnumerable<string> ParseUnits(string raw) =>
        (raw ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim()).Where(s => s.Length > 0);

    private void RebuildUnits()
    {
        if (UnitBox == null) return;
        _internal = true;
        try
        {
            var wanted = Unit;
            UnitBox.Items.Clear();
            foreach (var u in ParseUnits(Units)) UnitBox.Items.Add(u);
            object? target = null;
            foreach (var item in UnitBox.Items)
                if (string.Equals(item?.ToString(), wanted, StringComparison.OrdinalIgnoreCase))
                { target = item; break; }
            UnitBox.SelectedItem = target ?? (UnitBox.Items.Count > 0 ? UnitBox.Items[0] : null);
            _lastUnit = UnitBox.SelectedItem?.ToString() ?? wanted;
            InvalidateMeasure();   // 单位列表变了 → 单位区宽度要按新的最长单位重算
        }
        finally { _internal = false; }
    }

    // ================= Text / Value 双向同步 =================

    private void SyncFromTextProperty()
    {
        if (NumberBox == null || _internal || !Enter()) return;
        try
        {
            double truth = ValueOf(Text);
            // Text 是基准单位的值；显示要按当前单位换算后再填入。
            var shown = FormatShown(truth / Factor(Unit));
            _internal = true;
            if (!string.Equals(NumberBox.Text, shown, StringComparison.Ordinal)) NumberBox.Text = shown;
            if (!Value.Equals(truth)) SetCurrentValue(ValueProperty, truth);
            _internal = false;
        }
        finally { Exit(); }
    }

    /// <summary>外部写 <see cref="Value"/> 时：连同 Text 与显示串一起刷新。</summary>
    private void SyncFromValueProperty(double value)
    {
        if (NumberBox == null || _internal || !Enter()) return;
        try
        {
            _internal = true;
            var text = Format(value);
            if (!string.Equals(Text, text, StringComparison.Ordinal)) SetCurrentValue(TextProperty, text);
            var shown = FormatShown(value / Factor(Unit));
            if (!string.Equals(NumberBox.Text, shown, StringComparison.Ordinal)) NumberBox.Text = shown;
            _internal = false;
        }
        finally { Exit(); }
    }

    /// <summary>外部改 <see cref="Unit"/>（代码 / 绑定）= 一次"手动切单位"：数字不动、真值按新单位重算。</summary>
    private void SyncFromUnitProperty()
    {
        if (UnitBox == null || _internal) return;

        var wanted = Unit;
        bool alreadyApplied = string.Equals(wanted, _lastUnit, StringComparison.OrdinalIgnoreCase)
                              && string.Equals(UnitBox.SelectedItem?.ToString(), wanted, StringComparison.OrdinalIgnoreCase);

        // 只负责把下拉的选择同步过去；数值重算走 ApplyUnitSwitch。
        // 这里不能用 Enter() 占重入位，否则选择变更事件会被吞掉（旧实现的隐藏 bug）。
        _internal = true;
        try
        {
            foreach (var item in UnitBox.Items)
                if (string.Equals(item?.ToString(), wanted, StringComparison.OrdinalIgnoreCase))
                { UnitBox.SelectedItem = item; break; }
        }
        finally { _internal = false; }

        if (!alreadyApplied) ApplyUnitSwitch(wanted);
    }

    private void NumberBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_internal || !Enter()) return;
        try
        {
            _typing = true;
            _compactDisplay = false; // 用户手动输入 → 恢复完整精度显示（真值按输入值正常更新）
            try
            {
                // NumberBox 里是当前单位下的显示值，必须先换算成基准单位再存入 Text。
                // 例如 mV 下输入 500，Text 应为 0.5（基准 V）；少了这一步联动会算出 250 V 这种错值。
                double truth = ValueOf(NumberBox.Text) * Factor(Unit);
                _internal = true;
                var baseText = Format(truth);
                if (!string.Equals(Text, baseText, StringComparison.Ordinal)) SetCurrentValue(TextProperty, baseText);
                if (!Value.Equals(truth)) SetCurrentValue(ValueProperty, truth);
                _internal = false;

                // 边打边提示越界（不夹值、不跳数）。
                bool inRange = NearlyEqual(truth, ClampToRange(truth));
                MarkValid(inRange, inRange ? null : RangeHint());
            }
            finally { _typing = false; }
        }
        finally { Exit(); }
        TextChanged?.Invoke(this, e);
    }

    /// <summary>
    /// 手动切单位 = **只换标签**（数字不动）：把显示串原样搬到新单位下，再按新单位反算真值。
    /// 随后**立刻**跑一次钳位——这是本次唯一的高危路径（mV→V 会把值放大 1000 倍）。
    /// 不占 <c>_reentry</c>：调用方（事件处理器 / Unit DP 回调）自己负责守卫。
    /// </summary>
    /// <param name="newUnit">目标单位。</param>
    private void ApplyUnitSwitch(string newUnit)
    {
        // [12-19] 显示被舍入且用户没改过数字：按完整真值换单位（否则把显示串当数值会放大/缩小真值）。
        bool roundedUntouched = _compactDisplay
            && string.Equals(NumberBox.Text, FormatShown(Value / Factor(Unit)), StringComparison.Ordinal);
        double shown = ValueOf(NumberBox.Text);           // 数字保持不动
        double truth = roundedUntouched ? Value : shown * Factor(newUnit); // 真值跟着单位重算（不变式）
        if (!roundedUntouched) _compactDisplay = false;  // 用户自己改的数字按完整精度显示
        double clampedTruth = ClampToRange(truth);
        bool hitLimit = !NearlyEqual(truth, clampedTruth);

        _internal = true;
        try
        {
            if (hitLimit) NumberBox.Text = FormatShown(clampedTruth / Factor(newUnit));
            if (!string.Equals(Text, Format(clampedTruth), StringComparison.Ordinal))
                SetCurrentValue(TextProperty, Format(clampedTruth));
            if (!Value.Equals(clampedTruth)) SetCurrentValue(ValueProperty, clampedTruth);
        }
        finally { _internal = false; }

        _lastUnit = newUnit;
        MarkValid(!hitLimit, hitLimit ? RangeHint() : null);
    }

    private void UnitBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_internal || UnitBox?.SelectedItem == null || !Enter()) return;
        try
        {
            var newUnit = UnitBox.SelectedItem.ToString() ?? Unit;
            ApplyUnitSwitch(newUnit);
            if (!string.Equals(Unit, newUnit, StringComparison.OrdinalIgnoreCase))
                SetCurrentValue(UnitProperty, newUnit);
        }
        finally { Exit(); }
        UnitChanged?.Invoke(this, EventArgs.Empty);
    }

    // ================= 提交：钳位 + 自动换算 =================

    /// <summary>
    /// 提交当前显示值：解析 → 反算真值 → 夹取 → 自动换算到工程档位。
    /// 幂等：连续提交不会二次漂移（换算后 Text 不变，显示串已是最优档位）。
    /// </summary>
    public void Commit()
    {
        if (_internal || !Enter()) return;
        try
        {
            if (!double.TryParse(NumberBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double shown)
                || !double.IsFinite(shown))
            {
                MarkValid(false, "不是合法数字");
                return;
            }

            // [12-19] 仅显示舍入且用户没改显示串：保持真值不动（显示 "0.5" 不能把回填的 0.503789 真值抹成 0.5）。
            if (_compactDisplay
                && string.Equals(NumberBox.Text, FormatShown(Value / Factor(Unit)), StringComparison.Ordinal))
            {
                bool ok0 = NearlyEqual(Value, ClampToRange(Value));
                MarkValid(ok0, ok0 ? null : RangeHint());
                return;
            }
            _compactDisplay = false; // 用户手动改过 → 之后按完整精度显示

            double truth = shown * Factor(Unit);
            double clamped = ClampToRange(truth);
            bool hitLimit = !NearlyEqual(truth, clamped);

            _internal = true;
            if (ClampOnCommit && hitLimit) NumberBox.Text = Format(clamped / Factor(Unit));
            if (!string.Equals(Text, Format(clamped), StringComparison.Ordinal))
                SetCurrentValue(TextProperty, Format(clamped));
            if (!Value.Equals(clamped)) SetCurrentValue(ValueProperty, clamped);
            _internal = false;

            MarkValid(!hitLimit, hitLimit ? RangeHint() : null);
            if (AutoConvert && !hitLimit) AutoConvertToEngineeringUnit();
        }
        finally { Exit(); }
    }

    /// <summary>
    /// 自动换算：真值不变，只把 <c>Unit</c> + 显示串换到工程档位。三道守门（缺一不换）：
    /// ① 目标单位下数值 ∈ [1,1000)；② 换算无损（<see cref="Decimals"/> 内精确）；③ 换后不得变长。
    /// 另外：单位表不是 1000 的幂链（如 s↔min、deg↔rad）一律不换。
    /// </summary>
    private void AutoConvertToEngineeringUnit()
    {
        double truth = Value;
        if (truth == 0 || !IsDecimalPrefixChain()) return;

        var units = ParseUnits(Units).ToList();
        if (units.Count < 2) return;

        bool isVoltBase = (BaseUnit ?? "V").Trim().Equals("V", StringComparison.OrdinalIgnoreCase);
        string currentShown = Format(truth / Factor(Unit));
        string? bestUnit = null;
        string? bestText = null;

        foreach (var u in units)
        {
            double v = truth / Factor(u);
            double abs = Math.Abs(v);
            // 用户 12-16：V 量纲下 0.5 V 及以上允许用 V 表示（0.5 V 不往下换成 500 mV），
            // 其余仍按 [1,1000) 工程档位；向上换算（如 500 mV 提交 → 0.5 V）照常。
            bool voltHalfUp = isVoltBase && u.Equals("V", StringComparison.OrdinalIgnoreCase) && abs >= 0.5 && abs < 1000;
            if (!(abs >= 1 && abs < 1000) && !voltHalfUp) continue;

            string t = FormatWithDecimals(v);
            if (!IsLossless(t, v)) continue;
            // 守门③：不得变长；但 0.5 V 及以上优先用 V（0.55 V 从 550 mV 上来多 1 个字符也允许）
            if (t.Length > currentShown.Length && !voltHalfUp) continue;

            bestUnit = u;
            bestText = t;
            break;
        }

        if (bestUnit == null || bestText == null) return;
        if (string.Equals(bestUnit, Unit, StringComparison.OrdinalIgnoreCase)
            && string.Equals(bestText, currentShown, StringComparison.Ordinal))
        {
            return; // 已经是最优档位（幂等）
        }

        _internal = true;
        try
        {
            foreach (var item in UnitBox.Items)
                if (string.Equals(item?.ToString(), bestUnit, StringComparison.OrdinalIgnoreCase))
                { UnitBox.SelectedItem = item; break; }
            NumberBox.Text = bestText;
            _lastUnit = bestUnit;
            if (!string.Equals(Unit, bestUnit, StringComparison.OrdinalIgnoreCase))
                SetCurrentValue(UnitProperty, bestUnit);
            // Text（真值）不动 —— 这里只是换了个标签。
        }
        finally { _internal = false; }
    }

    /// <summary>单位表是否是 1000 的幂链（只有 SI 前缀链才允许自动换算）。</summary>
    private bool IsDecimalPrefixChain()
    {
        var factors = ParseUnits(Units).Select(Factor).Where(f => f > 0).Distinct().ToList();
        if (factors.Count < 2) return false;

        foreach (var a in factors)
        {
            foreach (var b in factors)
            {
                if (NearlyEqual(a, b)) continue;
                double ratio = a / b;
                double exp = Math.Log10(ratio) / 3.0;   // 1000^n
                if (Math.Abs(exp - Math.Round(exp)) > 1e-6) return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 换算是否无损：格式化后回算必须**精确**等于原值（相对误差 1e-12）。
    /// 用相对误差而不是 <see cref="Decimals"/> 的绝对半位，是因为前者能挡住"1.1111111 → 1.111111"这类丢位，
    /// 又不会误伤 0.3658/1e-3 = 365.80000000000004 这种浮点除法噪声。
    /// </summary>
    private static bool IsLossless(string formatted, double value)
    {
        if (!double.TryParse(formatted, NumberStyles.Float, CultureInfo.InvariantCulture, out double back)) return false;
        double tolerance = Math.Abs(value) * 1e-12 + 1e-15;
        return Math.Abs(back - value) <= tolerance;
    }

    // ================= 范围 =================

    private double CoerceToRange(double value)
        => _typing || double.IsNaN(value) ? value : ClampToRange(value);

    private double ClampToRange(double value)
    {
        if (double.IsNaN(value)) return value;
        // P1-3：±Infinity 不能当合法数传下去（否则会被格式化成 Infinity 下发设备）。
        if (double.IsInfinity(value))
            throw new ArgumentOutOfRangeException(nameof(value), "数值必须是有限数");
        if (!double.IsNaN(Minimum) && value < Minimum) return Minimum;
        if (!double.IsNaN(Maximum) && value > Maximum) return Maximum;
        return value;
    }

    private void OnRangeChanged()
    {
        // 范围变了：把当前值重新夹一次（例如 Vpp 变大后，偏置上限变小）。
        double v = Value;
        double clamped = ClampToRange(v);
        if (!NearlyEqual(v, clamped))
        {
            SetCurrentValue(ValueProperty, clamped);
            MarkValid(false, RangeHint());
        }
        else
        {
            MarkValid(true, null);
        }
        CoerceValue(ValueProperty);
    }

    private string RangeHint()
    {
        string UnitText(double v) => Format(v / Factor(Unit)) + " " + Unit;
        if (!double.IsNaN(Minimum) && !double.IsNaN(Maximum))
            return $"超出允许范围（{UnitText(Minimum)} ~ {UnitText(Maximum)}），已夹到边界";
        if (!double.IsNaN(Minimum)) return $"低于下限 {UnitText(Minimum)}，已夹到边界";
        if (!double.IsNaN(Maximum)) return $"高于上限 {UnitText(Maximum)}，已夹到边界";
        return "超出允许范围";
    }

    /// <summary>标红 + ToolTip 说明；合法时恢复主题边框（清除本地值，让样式生效）。</summary>
    /// <param name="ok">是否合法。</param>
    /// <param name="reason">不合法原因，合法时传 null。</param>
    private void MarkValid(bool ok, string? reason)
    {
        SetValue(IsValidPropertyKey, ok);
        if (NumberBox == null) return;

        if (ok)
        {
            NumberBox.ClearValue(BorderBrushProperty);
            NumberBox.ClearValue(ToolTipProperty);
        }
        else
        {
            NumberBox.BorderBrush = TryFindResource("ErrSolid") as Brush ?? Brushes.IndianRed;
            NumberBox.ToolTip = reason;
        }
    }

    // ================= 取值 / 设值 =================

    /// <summary>返回基准单位的真值（= <see cref="Value"/>）。</summary>
    /// <remarks>B2 起原 <c>Value(double)</c> 方法改名 <c>BaseValue()</c>，避免与 <see cref="Value"/> 依赖属性重名。</remarks>
    public double BaseValue() => Value;

    /// <summary>
    /// [12-19 用户要求] 仅显示紧凑舍入设值：按当前文本框的标准宽度（5 字）自动决定小数位数——
    /// 放得下就保留更多位，放不下才逐位四舍五入减少，保证不把输入框撑宽；
    /// <see cref="Text"/>/<see cref="Value"/> 真值保持完整精度（应用/保存仍用真值）；用户手动编辑该框时恢复完整显示。
    /// </summary>
    public void SetBaseValueCompact(double baseValue, bool silent = true, string? preferredUnit = null)
    {
        _compactDisplay = true;
        SetBaseValue(baseValue, silent, preferredUnit);
    }

    /// <summary>[12-19] 取消仅显示紧凑舍入（不改真值）。</summary>
    public void ClearDisplayRounding()
    {
        if (!_compactDisplay) return;
        _compactDisplay = false;
        if (NumberBox != null && !_internal)
        {
            var shown = Format(Value / Factor(Unit));
            if (!string.Equals(NumberBox.Text, shown, StringComparison.Ordinal)) NumberBox.Text = shown;
        }
        InvalidateMeasure();
    }

    /// <summary>
    /// 按当前显示模式格式化"显示值"（当前单位下的数值）：
    /// 紧凑模式 = 完整精度放得下就用完整精度，放不下从 5 位小数往下试到刚好放得进标准宽度；
    /// 未启用时走完整精度 <see cref="Format"/>。
    /// </summary>
    private string FormatShown(double shown)
    {
        string full = Format(shown);
        if (!_compactDisplay) return full;
        double abs = Math.Abs(shown);
        if (abs < 0.0001 || abs >= 1e7) return full; // 科学计数区间沿用原格式化
        if (FitsStandardWidth(full)) return full;
        for (int d = 5; d >= 0; d--)
        {
            double rounded = Math.Round(shown, d, MidpointRounding.AwayFromZero);
            if (rounded == 0) rounded = 0; // 去掉 -0
            string s = rounded.ToString(d == 0 ? "0" : "0." + new string('#', d), CultureInfo.InvariantCulture);
            if (FitsStandardWidth(s)) return s;
        }
        double r0 = Math.Round(shown, 0, MidpointRounding.AwayFromZero);
        return (r0 == 0 ? 0 : r0).ToString("0", CultureInfo.InvariantCulture);
    }

    /// <summary>该显示串是否不超过输入框标准宽度（= 5 字宽口径，超过即会触发 MeasureInputWidth 扩宽）。</summary>
    private bool FitsStandardWidth(string s)
    {
        if (NumberBox == null) return true;
        double allowed = TextMetrics.InputWidth(TextMetrics.InputChars, NumberBox) - TextMetrics.InputChrome;
        double w = TextMetrics.TextWidth(s, TextMetrics.TypefaceOf(NumberBox), NumberBox.FontSize, TextMetrics.Dpi(NumberBox));
        return w <= allowed + 0.01;
    }

    /// <summary>用基准单位的值设置显示，自动挑选合适的单位。</summary>
    /// <param name="baseValue">基准单位真值。</param>
    /// <param name="silent">true 时不触发 TextChanged/UnitChanged。</param>
    /// <param name="preferredUnit">优先使用的单位；为空或不合法时自动挑。</param>
    public void SetBaseValue(double baseValue, bool silent = true, string? preferredUnit = null)
    {
        var unit = preferredUnit;
        if (unit == null || !ParseUnits(Units).Contains(unit))
        {
            // 用户 12-16：0.5 V 及以上不往 mV 换算（0.5 V 显示 0.5 V，不显示 500 mV）
            var baseUnit = (BaseUnit ?? "V").Trim();
            if (baseUnit.Equals("V", StringComparison.OrdinalIgnoreCase) && Math.Abs(baseValue) >= 0.5 - 1e-12)
            {
                var volt = ParseUnits(Units).FirstOrDefault(u => u.Equals("V", StringComparison.OrdinalIgnoreCase));
                if (volt != null) unit = volt;
            }
            unit ??= ParseUnits(Units).FirstOrDefault(u => Math.Abs(baseValue / Factor(u)) >= 1
                                                       && Math.Abs(baseValue / Factor(u)) < 1000)
                   ?? ParseUnits(Units).FirstOrDefault(u => Math.Abs(Factor(u) - 1) < 1e-12)
                   ?? ParseUnits(Units).FirstOrDefault() ?? Unit;
        }

        // 外部设值同样要夹（预设/回读都可能越界）。
        double clamped = ClampToRange(baseValue);
        bool hitLimit = !NearlyEqual(baseValue, clamped);

        var shown = FormatShown(clamped / Factor(unit));
        var unitChanged = !string.Equals(Unit, unit, StringComparison.OrdinalIgnoreCase);
        var textChanged = !string.Equals(Text, Format(clamped), StringComparison.Ordinal);
        if (!Enter()) return;
        _internal = true;
        try
        {
            if (UnitBox != null && UnitBox.Items.Contains(unit)) UnitBox.SelectedItem = unit;
            _lastUnit = unit;
            NumberBox.Text = shown;
            if (unitChanged) SetCurrentValue(UnitProperty, unit);
            // Text 存基准值，NumberBox 存按单位换算后的显示值。
            if (textChanged) SetCurrentValue(TextProperty, Format(clamped));
            if (!Value.Equals(clamped)) SetCurrentValue(ValueProperty, clamped);
        }
        finally
        {
            _internal = false;
            Exit();
        }

        MarkValid(!hitLimit, hitLimit ? RangeHint() : null);

        if (!silent)
        {
            if (unitChanged) UnitChanged?.Invoke(this, EventArgs.Empty);
            if (textChanged) TextChanged?.Invoke(this, new TextChangedEventArgs(TextBox.TextChangedEvent, UndoAction.None));
        }
    }

    /// <summary>从另一个 NumberUnitBox 复制真值（保留来源当前显示单位，例如批量条的 V 复制到通道行仍是 V）。</summary>
    /// <param name="other">来源控件。</param>
    public void CopyValueFrom(NumberUnitBox other) =>
        SetBaseValue(other.BaseValue(), silent: false, preferredUnit: string.IsNullOrEmpty(other.Unit) ? null : other.Unit);

    private static bool NearlyEqual(double a, double b)
    {
        if (double.IsNaN(a) || double.IsNaN(b)) return double.IsNaN(a) && double.IsNaN(b);
        double scale = Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b)));
        return Math.Abs(a - b) <= 1e-12 * scale;
    }

    private static double ValueOf(string raw) =>
        double.TryParse((raw ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
        && double.IsFinite(v) ? v : 0;

    private static string Format(double value)
    {
        var abs = Math.Abs(value);
        if (abs >= 0.0001 && abs < 1e7)
            return value.ToString("0.######", CultureInfo.InvariantCulture);
        return value.ToString("G6", CultureInfo.InvariantCulture);
    }

    /// <summary>按 <see cref="Decimals"/> 位小数格式化（换算守门②用）。</summary>
    private string FormatWithDecimals(double value)
    {
        int d = Math.Clamp(Decimals, 0, 15);
        var abs = Math.Abs(value);
        if (abs >= 0.0001 && abs < 1e7)
            return value.ToString("0." + new string('#', d), CultureInfo.InvariantCulture);
        return value.ToString("G6", CultureInfo.InvariantCulture);
    }

    private double Factor(string rawUnit)
    {
        var u = (rawUnit ?? string.Empty).Trim();
        var baseUnit = (BaseUnit ?? "V").Trim();

        if (baseUnit.Equals("min", StringComparison.OrdinalIgnoreCase))
            return u.Equals("min", StringComparison.OrdinalIgnoreCase) ? 1
                 : u.Equals("s", StringComparison.OrdinalIgnoreCase) ? 1.0 / 60.0
                 : SiFactor(u);

        if (baseUnit.Equals("deg", StringComparison.OrdinalIgnoreCase)
            || baseUnit.Contains("°"))
            return u.Equals("deg", StringComparison.OrdinalIgnoreCase) || u.Contains("°") ? 1
                 : u.Equals("rad", StringComparison.OrdinalIgnoreCase) ? 180.0 / Math.PI
                 : SiFactor(u);

        if (baseUnit.Equals("Hz", StringComparison.OrdinalIgnoreCase))
            return u.Equals("Hz", StringComparison.OrdinalIgnoreCase) ? 1 : SiFactor(u);

        // 电压与 V/div：去掉 "/div" 后缀后按 SI 前缀处理。
        if (u.EndsWith("/div", StringComparison.OrdinalIgnoreCase))
            u = u[..^4];
        return SiFactor(u);
    }

    private static double SiFactor(string unit)
    {
        var u = unit.Trim();
        if (u.StartsWith("µ") || u.StartsWith("u")) return 1e-6;
        if (u.StartsWith("m")) return 1e-3;
        if (u.StartsWith("n")) return 1e-9;
        if (u.StartsWith("k")) return 1e3;
        if (u.StartsWith("M")) return 1e6;
        return 1;
    }
}

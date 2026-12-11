using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace ScopeWorkbench.Controls;

/// <summary>
/// 数值输入框 + 单位选择框。对外 Text 始终表示“基准单位”的值
/// （电压 V、频率 Hz、时间 s / min、相位 deg、每格 V/div），
/// 内部按所选单位换算显示，避免把单位写死在标签里。
/// </summary>
public partial class NumberUnitBox : UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(NumberUnitBox),
        new PropertyMetadata("0", (d, _) => ((NumberUnitBox)d).SyncFromTextProperty()));

    public static readonly DependencyProperty UnitProperty = DependencyProperty.Register(
        nameof(Unit), typeof(string), typeof(NumberUnitBox),
        new PropertyMetadata("V", (d, _) => ((NumberUnitBox)d).SyncFromUnitProperty()));

    public static readonly DependencyProperty UnitsProperty = DependencyProperty.Register(
        nameof(Units), typeof(string), typeof(NumberUnitBox),
        new PropertyMetadata("V,mV,uV", (d, _) => ((NumberUnitBox)d).RebuildUnits()));

    public static readonly DependencyProperty BaseUnitProperty = DependencyProperty.Register(
        nameof(BaseUnit), typeof(string), typeof(NumberUnitBox),
        new PropertyMetadata("V"));

    // ---- 尺寸参数：数字框、单位框分别可调，不必再靠整体 Width 凑 ----

    /// <summary>数字区宽度（px）。整体 Width 未显式指定时，控件宽 = NumberWidth + UnitWidth + 2。</summary>
    public static readonly DependencyProperty NumberWidthProperty = DependencyProperty.Register(
        nameof(NumberWidth), typeof(double), typeof(NumberUnitBox),
        new PropertyMetadata(64.0, OnPartSizeChanged));

    /// <summary>单位下拉宽度（px）。</summary>
    public static readonly DependencyProperty UnitWidthProperty = DependencyProperty.Register(
        nameof(UnitWidth), typeof(double), typeof(NumberUnitBox),
        new PropertyMetadata(52.0, OnPartSizeChanged));

    /// <summary>单位下拉最小宽度（px），防止 kHz / deg 被截断。</summary>
    public static readonly DependencyProperty UnitMinWidthProperty = DependencyProperty.Register(
        nameof(UnitMinWidth), typeof(double), typeof(NumberUnitBox),
        new PropertyMetadata(40.0));

    /// <summary>控件高度（px），数字框与单位框同高。</summary>
    public static readonly DependencyProperty FieldHeightProperty = DependencyProperty.Register(
        nameof(FieldHeight), typeof(double), typeof(NumberUnitBox),
        new PropertyMetadata(32.0));

    /// <summary>数字字号。</summary>
    public static readonly DependencyProperty NumberFontSizeProperty = DependencyProperty.Register(
        nameof(NumberFontSize), typeof(double), typeof(NumberUnitBox),
        new PropertyMetadata(13.5));

    /// <summary>单位字号。</summary>
    public static readonly DependencyProperty UnitFontSizeProperty = DependencyProperty.Register(
        nameof(UnitFontSize), typeof(double), typeof(NumberUnitBox),
        new PropertyMetadata(12.0));

    public double NumberWidth { get => (double)GetValue(NumberWidthProperty); set => SetValue(NumberWidthProperty, value); }
    public double UnitWidth { get => (double)GetValue(UnitWidthProperty); set => SetValue(UnitWidthProperty, value); }
    public double UnitMinWidth { get => (double)GetValue(UnitMinWidthProperty); set => SetValue(UnitMinWidthProperty, value); }
    public double FieldHeight { get => (double)GetValue(FieldHeightProperty); set => SetValue(FieldHeightProperty, value); }
    public double NumberFontSize { get => (double)GetValue(NumberFontSizeProperty); set => SetValue(NumberFontSizeProperty, value); }
    public double UnitFontSize { get => (double)GetValue(UnitFontSizeProperty); set => SetValue(UnitFontSizeProperty, value); }

    private static void OnPartSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((NumberUnitBox)d).SyncTotalWidth();

    /// <summary>没有显式给 Width 时，整体宽度按「数字宽 + 单位宽 + 2px 间隙」自动算。</summary>
    private void SyncTotalWidth()
    {
        // 显式给了 Width 或要求横向拉伸（Stretch）时，不去覆盖布局。
        if (ReadLocalValue(WidthProperty) != DependencyProperty.UnsetValue) return;
        if (HorizontalAlignment == HorizontalAlignment.Stretch) return;
        Width = NumberWidth + UnitWidth + 2;
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string Unit
    {
        get => (string)GetValue(UnitProperty);
        set => SetValue(UnitProperty, value);
    }

    /// <summary>逗号分隔的单位列表，例如 "V,mV,uV" 或 "Hz,kHz,MHz"。</summary>
    public string Units
    {
        get => (string)GetValue(UnitsProperty);
        set => SetValue(UnitsProperty, value);
    }

    /// <summary>基准单位：V / V/div / Hz / s / min / deg。</summary>
    public string BaseUnit
    {
        get => (string)GetValue(BaseUnitProperty);
        set => SetValue(BaseUnitProperty, value);
    }

    /// <summary>带单位的完整显示文本（显示值，不是基准值），用于日志与文件名。</summary>
    public string Display => (NumberBox?.Text ?? Text).Trim() + " " + Unit;

    public event TextChangedEventHandler? TextChanged;
    public event EventHandler? UnitChanged;

    private bool _internal;
    // 独立于 _internal 的重入守卫：DP 回调 / 事件处理器互相触发时用，
    // 防止 UnitChanged → 联动 → SetBaseValue → UnitProperty → UnitChanged 形成无限递归导致栈溢出闪退。
    private int _reentry;
    private string _lastUnit = "V";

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
        Loaded += (_, _) => SyncTotalWidth();   // 没有显式 Width 时按数字宽+单位宽自动定宽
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
    }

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
        }
        finally { _internal = false; }
    }

    private void SyncFromTextProperty()
    {
        if (NumberBox == null || _internal || !Enter()) return;
        try
        {
            // Text 是基准单位的值；显示要按当前单位换算后再填入。
            var shown = Format(ValueOf(Text) / Factor(Unit));
            if (!string.Equals(NumberBox.Text, shown, StringComparison.Ordinal))
                NumberBox.Text = shown;
        }
        finally { Exit(); }
    }

    private void SyncFromUnitProperty()
    {
        if (UnitBox == null || _internal || !Enter()) return;
        try
        {
            foreach (var item in UnitBox.Items)
                if (string.Equals(item?.ToString(), Unit, StringComparison.OrdinalIgnoreCase))
                { UnitBox.SelectedItem = item; break; }
        }
        finally { Exit(); }
    }

    private void NumberBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_internal || !Enter()) return;
        try
        {
            // NumberBox 里是当前单位下的显示值，必须先换算成基准单位再存入 Text。
            // 例如 mV 下输入 500，Text 应为 0.5（基准 V）；少了这一步联动会算出 250 V 这种错值。
            var baseText = Format(ValueOf(NumberBox.Text) * Factor(Unit));
            if (!string.Equals(Text, baseText, StringComparison.Ordinal))
                SetCurrentValue(TextProperty, baseText);
        }
        finally { Exit(); }
        TextChanged?.Invoke(this, e);
    }

    private void UnitBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_internal || UnitBox?.SelectedItem == null || !Enter()) return;
        try
        {
            var newUnit = UnitBox.SelectedItem.ToString() ?? Unit;
            var oldFactor = Factor(_lastUnit);
            var newFactor = Factor(newUnit);
            if (oldFactor > 0 && newFactor > 0 && double.TryParse(
                    NumberBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var shown))
            {
                var baseValue = shown * oldFactor;
                NumberBox.Text = Format(baseValue / newFactor);
            }
            _lastUnit = newUnit;
            if (!string.Equals(Unit, newUnit, StringComparison.OrdinalIgnoreCase))
                SetCurrentValue(UnitProperty, newUnit);
        }
        finally { Exit(); }
        UnitChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>返回基准单位的值（Text 已经是基准值，不再做换算）。</summary>
    public double Value(double fallback = 0)
    {
        return double.TryParse(Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v
            : fallback;
    }

    /// <summary>用基准单位的值设置显示，自动挑选合适的单位。</summary>
    public void SetBaseValue(double baseValue, bool silent = true, string? preferredUnit = null)
    {
        var unit = preferredUnit;
        if (unit == null || !ParseUnits(Units).Contains(unit))
        {
            unit = ParseUnits(Units).FirstOrDefault(u => Math.Abs(baseValue / Factor(u)) >= 1
                                                       && Math.Abs(baseValue / Factor(u)) < 1000)
                   ?? ParseUnits(Units).FirstOrDefault(u => Math.Abs(Factor(u) - 1) < 1e-12)
                   ?? ParseUnits(Units).FirstOrDefault() ?? Unit;
        }
        var shown = Format(baseValue / Factor(unit));
        var unitChanged = !string.Equals(Unit, unit, StringComparison.OrdinalIgnoreCase);
        var textChanged = !string.Equals(Text, Format(baseValue), StringComparison.Ordinal);
        if (!Enter()) return;
        _internal = true;
        try
        {
            if (UnitBox != null && UnitBox.Items.Contains(unit)) UnitBox.SelectedItem = unit;
            _lastUnit = unit;
            NumberBox.Text = shown;
            if (unitChanged) SetCurrentValue(UnitProperty, unit);
            // Text 存基准值，NumberBox 存按单位换算后的显示值。
            if (textChanged) SetCurrentValue(TextProperty, Format(baseValue));
        }
        finally
        {
            _internal = false;
            Exit();
        }
        if (!silent)
        {
            if (unitChanged) UnitChanged?.Invoke(this, EventArgs.Empty);
            if (textChanged) TextChanged?.Invoke(this, new TextChangedEventArgs(TextBox.TextChangedEvent, UndoAction.None));
        }
    }

    public void CopyValueFrom(NumberUnitBox other) => SetBaseValue(other.Value(), silent: false);

    private static double ValueOf(string raw) =>
        double.TryParse((raw ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static string Format(double value)
    {
        var abs = Math.Abs(value);
        if (abs >= 0.0001 && abs < 1e7)
            return value.ToString("0.######", CultureInfo.InvariantCulture);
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

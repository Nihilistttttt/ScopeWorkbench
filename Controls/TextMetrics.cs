using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ScopeWorkbench.Controls;

/// <summary>
/// 控件宽度的唯一来源：按"文字实测像素"定宽，禁止任何硬编码宽度。
/// </summary>
/// <remarks>
/// <para>
/// 口径（与产品确认过）：
/// <list type="bullet">
///   <item>输入框：固定按 <see cref="InputChars"/> 个字符算（5 字），保证同排输入框等宽、数字不跳；</item>
///   <item>选择框：按**最长选项**的实测宽度算，所以「上升沿 POS」比「POS」宽；</item>
///   <item>两者都 <c>ceil</c> 到 8 的倍数（U = 8px 栅格），避免半像素抖动。</item>
/// </list>
/// </para>
/// <para>
/// Chrome（非文字部分）常量说明：
/// <list type="bullet">
///   <item><see cref="ComboChrome"/> = 9(Padding 左) + 9(Padding 右) + 20(箭头位，模板里 ToggleButton 覆盖整框但
///   文字区要给圆角和箭头留白) + 2(边框) + 2(安全余量) = 33；</item>
///   <item><see cref="UnitComboChrome"/> = 4(Padding 左) + 2(Padding 右) + 2(边框) + 2(安全余量) = 10
///   （<see cref="NumberUnitBox"/> 内单位下拉的模板口径，Padding 比通用选择框小）；</item>
///   <item><see cref="RowComboChrome"/> = 1(Padding 左) + 1(Padding 右) + 2(边框) + 2(安全余量) = 6
///   （卡片行内选择框 RowFieldCombo，贴边紧致，不留两侧空白）；</item>
///   <item><see cref="InputChrome"/> = 10 + 10(Padding 10,0) + 2(边框) + 2(光标/闪烁余量) = 24。</item>
/// </list>
/// </para>
/// </remarks>
public static class TextMetrics
{
    /// <summary>选择框的非文字宽度（Padding + 箭头位 + 边框 + 余量）。</summary>
    public const double ComboChrome = 33;

    /// <summary>
    /// 卡片行内选择框的非文字宽度：Padding(1+1) + 边框 2 + 余量 2 = 6。
    /// 行内 ComboBox 用 <c>Themes/Controls.xaml</c> 的 <c>RowFieldCombo</c> 样式（Padding="1,0"，
    /// 模板无箭头），既不用给箭头留 20 DIP，也不留两侧对称空白——
    /// 框宽 ≈ 最长选项文字 + 最小必要内边距："200M"(32.69) + 6 → ceil8 = 40，
    /// 文字两侧各只剩 3.7 DIP，肉眼看不到留白（旧口径 56 会留 7.7 DIP 一侧）。
    /// </summary>
    public const double RowComboChrome = 6;

    /// <summary>
    /// <see cref="NumberUnitBox"/> 内单位下拉的非文字宽度：Padding(4+2) + 边框 2 + 余量 2 = 10。
    /// 单位下拉的模板 Padding 是 "4,0,2,0"（见 NumberUnitBox.xaml），比通用选择框的 9,0 小，
    /// 旧代码沿用 <see cref="ComboChrome"/>(33) 会多算 23 DIP，表现为 "V" 框两侧大片留白。
    /// </summary>
    public const double UnitComboChrome = 10;

    /// <summary>
    /// 输入框的非文字宽度 = 边框 2 + Padding 20（10+10）+ TextBoxView 自身左右各 2 的光标余量 2 = 26。
    /// 运行时还有 <c>UiHelpers.EffectiveInputChrome</c> 自校正（模板若额外占宽自动补上）。
    /// </summary>
    public const double InputChrome = 26;

    /// <summary>输入框按几个字符定宽（产品口径：5）。</summary>
    public const int InputChars = 5;

    /// <summary>栅格单位：宽度一律上取整到它的倍数。</summary>
    public const double Grid = 8;

    /// <summary>没有控件可参考时的默认字号（= DesignTokens.F_Body）。</summary>
    private const double DefaultFontSize = 13.5;

    /// <summary>没有控件可参考时的默认字体。</summary>
    private static readonly FontFamily DefaultFontFamily = new("Segoe UI, Microsoft YaHei UI");

    /// <summary>取元素所在 DPI 的比例（用于 FormattedText，保证 125%/150% 缩放下不截断）。</summary>
    /// <param name="element">参考元素，可为 null。</param>
    /// <returns>每 DIP 的像素数，取不到时返回 1.0。</returns>
    public static double Dpi(DependencyObject? element)
    {
        if (element is not Visual visual) return 1.0;
        try
        {
            return VisualTreeHelper.GetDpi(visual).PixelsPerDip;
        }
        catch (InvalidOperationException)
        {
            return 1.0; // 元素还没进入可视树（构造期调用），退化为 1.0
        }
    }

    /// <summary>取控件的实际 Typeface（字体族/字重/字形都用控件上的真实值）。</summary>
    /// <param name="control">参考控件，可为 null。</param>
    public static Typeface TypefaceOf(Control? control)
    {
        if (control is null) return new Typeface(DefaultFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        return new Typeface(control.FontFamily, control.FontStyle, control.FontWeight, control.FontStretch);
    }

    /// <summary>实测一段文字的宽度（含尾随空白）。</summary>
    /// <param name="text">文字，null 视为空串。</param>
    /// <param name="typeface">字体。</param>
    /// <param name="fontSize">字号（DIP）。</param>
    /// <param name="dpi">每 DIP 像素数。</param>
    /// <returns>宽度（DIP）。</returns>
    public static double TextWidth(string? text, Typeface typeface, double fontSize, double dpi)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize <= 0 ? DefaultFontSize : fontSize,
            Brushes.Black,
            dpi <= 0 ? 1.0 : dpi);
        return ft.WidthIncludingTrailingWhitespace;
    }

    /// <summary>
    /// 让控件自己在"无宽度约束"下测量一次，返回它**真实渲染管线**算出的自然宽度。
    /// </summary>
    /// <remarks>
    /// 为什么需要：<see cref="FormattedText"/> 与 TextBox/ComboBox 的 TextBoxView 在
    /// <c>TextFormattingMode="Display"</c> + 非 96 DPI 时字宽会差几个像素（Display 模式按目标 DPI 取整）。
    /// 光靠 FormattedText 会算出"差 1~2px"的宽度导致末尾字符被裁，所以这里用控件自身的
    /// DesiredSize 做一次校正（真实布局引擎的口径），取两者较大值即可保证不截断。
    /// 调用时机：只能在布局回合之外（Loaded / LostFocus / ItemsChanged）调用。
    /// </remarks>
    /// <param name="element">目标元素。</param>
    /// <returns>自然宽度（DIP），测量失败返回 0。</returns>
    public static double NaturalWidth(FrameworkElement? element)
    {
        if (element == null) return 0;

        double oldWidth = element.Width;
        double oldMaxWidth = element.MaxWidth;
        double oldMinWidth = element.MinWidth;
        try
        {
            element.Width = double.NaN;                    // 交给内容决定
            element.MaxWidth = double.PositiveInfinity;
            element.MinWidth = 0;
            element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double w = element.DesiredSize.Width;
            return double.IsInfinity(w) || double.IsNaN(w) || w < 0 ? 0 : w;
        }
        finally
        {
            element.Width = oldWidth;
            element.MaxWidth = oldMaxWidth;
            element.MinWidth = oldMinWidth;
        }
    }

    /// <summary>把宽度上取整到 8 的倍数。</summary>
    /// <param name="value">原始宽度。</param>
    public static double Ceil8(double value) => Math.Ceiling(value / Grid) * Grid;

    /// <summary>
    /// 选择框宽度 = 最长选项实测宽 + <see cref="ComboChrome"/>，再 ceil 到 8。
    /// 选项含 <see cref="ComboBoxItem"/> 时取其 Content 文本；无选项时退化为"5 个字"。
    /// </summary>
    /// <param name="combo">目标下拉框。</param>
    /// <returns>建议宽度（DIP）。</returns>
    public static double ComboWidth(ComboBox? combo) => ComboWidthCore(combo, ComboChrome);

    /// <summary>
    /// 卡片行内选择框宽度 = 最长选项实测宽 + <see cref="RowComboChrome"/>，再 ceil 到 8。
    /// 用于 CH/MATH 行与批量条的带宽/耦合/探头/源A/运算/源B：模板无箭头、Padding 只有 2,0，
    /// 框宽贴着最长选项（"200M" → 40 DIP），内部不再留两侧空白。
    /// </summary>
    /// <param name="combo">目标下拉框。</param>
    /// <returns>建议宽度（DIP）。</returns>
    public static double RowComboWidth(ComboBox? combo) => ComboWidthCore(combo, RowComboChrome);

    /// <summary>
    /// <see cref="NumberUnitBox"/> 内单位下拉宽度 = 最长单位实测宽 + <see cref="UnitComboChrome"/>，再 ceil 到 8。
    /// 例如 "V,mV,uV" 取 "mV"(17.79) + 10 → ceil8 = 32（旧口径 56，多出的 24 DIP 全是留白）。
    /// </summary>
    /// <param name="combo">单位下拉框。</param>
    /// <returns>建议宽度（DIP）。</returns>
    public static double UnitComboWidth(ComboBox? combo) => ComboWidthCore(combo, UnitComboChrome);

    /// <summary>按给定的非文字宽度计算选择框宽度（两种口径共用同一套实测逻辑）。</summary>
    private static double ComboWidthCore(ComboBox? combo, double chrome)
    {
        if (combo is null) return Ceil8(TextWidth("88888", TypefaceOf(null), DefaultFontSize, 1.0) + chrome);

        var typeface = TypefaceOf(combo);
        double fontSize = combo.FontSize;
        double dpi = Dpi(combo);

        double max = 0;
        foreach (object? item in combo.Items)
        {
            string text = ItemText(item);
            if (text.Length == 0) continue;
            double w = TextWidth(text, typeface, fontSize, dpi);
            if (w > max) max = w;
        }

        // 没有选项（还没填充）时按 5 字宽兜底，避免刚建出来时宽度为 0 再跳一下。
        if (max <= 0) max = TextWidth("88888", typeface, fontSize, dpi);

        return Ceil8(max + chrome);
    }

    /// <summary>
    /// 输入框宽度 = <paramref name="chars"/> 个字符的最坏情况实测宽 + <see cref="InputChrome"/>，再 ceil 到 8。
    /// 5 个字符（默认）实测为 64。
    /// </summary>
    /// <param name="chars">按几个字符算，&lt;1 时用 <see cref="InputChars"/>。</param>
    /// <param name="like">参考控件（取其字体/字号/DPI），可为 null。</param>
    /// <returns>建议宽度（DIP）。</returns>
    public static double InputWidth(int chars = InputChars, FrameworkElement? like = null)
    {
        int n = chars < 1 ? InputChars : chars;
        var typeface = TypefaceOf(like as Control);
        double fontSize = like is Control c && c.FontSize > 0 ? c.FontSize : DefaultFontSize;
        double dpi = Dpi(like);

        double max = 0;
        foreach (string probe in InputProbes(n))
        {
            double w = TextWidth(probe, typeface, fontSize, dpi);
            if (w > max) max = w;
        }

        return Ceil8(max + InputChrome);
    }

    /// <summary>
    /// 生成 n 字符的"最坏情况"探针串：全数字、负号、小数点、末尾 0 都要覆盖，
    /// 因为 '-' '.' '0' 比 '8' 窄，必须取所有形态里的最大值。
    /// </summary>
    /// <param name="chars">字符数。</param>
    private static IEnumerable<string> InputProbes(int chars)
    {
        if (chars <= 0) yield break;
        yield return new string('8', chars);
        if (chars >= 2) yield return "-" + new string('8', chars - 1);
        if (chars >= 3) yield return "0." + new string('8', chars - 2);
        if (chars >= 5) yield return "0.000";
        if (chars >= 6) yield return "-0." + new string('8', chars - 3);
    }

    /// <summary>取下拉项要显示的文本（兼容 ComboBoxItem / 字符串 / 其它对象）。</summary>
    /// <param name="item">下拉项。</param>
    private static string ItemText(object? item) => item switch
    {
        ComboBoxItem ci => ci.Content?.ToString() ?? string.Empty,
        null => string.Empty,
        _ => item.ToString() ?? string.Empty,
    };
}

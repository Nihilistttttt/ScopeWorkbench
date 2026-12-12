using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScopeWorkbench.Services;

namespace ScopeWorkbench.Controls;

/// <summary>
/// 统一应用「按文字实测定宽 + 文字居中」等界面参数。宽度一律交给 <see cref="TextMetrics"/>，不允许硬编码。
/// </summary>
/// <remarks>
/// 规范要点：
/// <list type="bullet">
///   <item>选择框宽度 = 最长选项实测宽 + Chrome（随内容变化，「上升沿 POS」比「POS」宽）；</item>
///   <item>输入框宽度 = 至少 5 个字符宽；当前文本更长时按文本撑开，保证不截断（IP、路径等）；</item>
///   <item>显式 <c>Width</c> 默认被覆盖（新规范禁硬编码）；个别必须固定宽度的控件用
///   <c>UiHelpers.AutoWidth="Off"</c> 附加属性豁免；</item>
///   <item><see cref="HorizontalAlignment.Stretch"/> 的控件不再放弃定宽（旧 bug：直接 return，宽度退回硬编码），
///   改为用 <see cref="FrameworkElement.MaxWidth"/> 卡住"内容宽度"，既能在星号列里拉伸铺满，又不会被拉成一大条。</item>
/// </list>
/// </remarks>
public static class UiHelpers
{
    /// <summary>输入框定宽的三档分类：默认按内容，长文本/路径类退出自动定宽。</summary>
    public enum AutoWidthMode
    {
        /// <summary>默认：按内容实测（输入框 ≥5 字、选择框 = 最长选项 + ComboChrome）。</summary>
        On = 0,

        /// <summary>退出自动定宽：宽度交给 XAML 的 <c>MinWidth</c> / <c>*</c> 列决定（自由文本、路径）。</summary>
        Off = 1,

        /// <summary>
        /// 行内选择框口径：宽度 = 最长选项实测 + <see cref="TextMetrics.RowComboChrome"/>（贴边紧致）。
        /// 用于卡片行/批量条的带宽、耦合、探头、源A、运算、源B —— 它们是 <c>RowFieldCombo</c>
        /// 样式（Padding=1,0），比通用选择框少 27 DIP 的空白。宽度仍由本类在 Loaded / 字号变化时
        /// 重算，所以「界面参数」里调大字号后框会跟着变宽，不需要在 XAML 里写死。
        /// </summary>
        Row = 2,
    }

    /// <summary>
    /// 附加属性：是否自动按内容定宽（默认 <see cref="AutoWidthMode.On"/>）。
    /// 自由文本（SCPI 命令、路径、名称）设 <c>UiHelpers.AutoWidth="Off"</c>，
    /// 再配 <c>HorizontalAlignment="Stretch"</c>（+ 长文本给 <c>MinWidth</c>）表达"长文本/路径"两档；
    /// 卡片行内选择框设 <c>UiHelpers.AutoWidth="Row"</c>，用贴边口径定宽（见 <see cref="AutoWidthMode.Row"/>）。
    /// </summary>
    public static readonly DependencyProperty AutoWidthProperty = DependencyProperty.RegisterAttached(
        "AutoWidth", typeof(AutoWidthMode), typeof(UiHelpers), new PropertyMetadata(AutoWidthMode.On));

    /// <summary>内部标记：是否已挂过重算钩子（避免重复订阅泄漏）。</summary>
    private static readonly DependencyProperty HookedProperty = DependencyProperty.RegisterAttached(
        "Hooked", typeof(bool), typeof(UiHelpers), new PropertyMetadata(false));

    /// <summary>附加属性写入口。</summary>
    public static void SetAutoWidth(DependencyObject element, AutoWidthMode mode) => element.SetValue(AutoWidthProperty, mode);

    /// <summary>附加属性读入口（分类）。</summary>
    public static AutoWidthMode GetAutoWidthMode(DependencyObject element) => (AutoWidthMode)element.GetValue(AutoWidthProperty);

    /// <summary>该控件是否参与自动定宽（<see cref="AutoWidthMode.On"/> 与 <see cref="AutoWidthMode.Row"/> 都参与，只有 Off 退出）。</summary>
    /// <param name="element">目标元素。</param>
    public static bool WantsAutoWidth(DependencyObject element) => GetAutoWidthMode(element) != AutoWidthMode.Off;

    /// <summary>对整棵可视树应用当前保存的界面参数。</summary>
    public static void ApplyCenteringAndComboWidths(DependencyObject root) => ApplyTo(root, UiSettings.Load());

    /// <summary>
    /// 对整棵可视树应用界面参数：下拉框字号/高度/对齐 + 定宽，输入框字号/对齐 + 定宽。
    /// <see cref="NumberUnitBox"/> 内部的 TextBox/ComboBox 跳过（宽度由它自己的 MeasureOverride 决定）。
    /// </summary>
    /// <param name="root">根元素，null 时直接返回。</param>
    /// <param name="s">界面参数，null 时直接返回。</param>
    public static void ApplyTo(DependencyObject root, UiSettings s)
    {
        if (root == null || s == null) return;

        foreach (var cb in FindVisualChildren<ComboBox>(root))
        {
            if (HasNumberUnitBoxAncestor(cb)) continue;
            AutoSizeCombo(cb, s);
        }

        foreach (var tb in FindVisualChildren<TextBox>(root))
        {
            if (HasNumberUnitBoxAncestor(tb)) continue;
            tb.FontSize = s.InputFontSize;
            if (!tb.AcceptsReturn) tb.TextAlignment = ToTextAlign(s.InputTextAlign);
            AutoSizeInput(tb);
        }
    }

    /// <summary>用默认参数重算某个下拉框宽度。</summary>
    public static void AutoSizeCombo(ComboBox cb) => AutoSizeCombo(cb, UiSettings.Load());

    /// <summary>
    /// 应用外观参数并重算宽度。<see cref="HorizontalAlignment.Stretch"/> 时改写 <see cref="FrameworkElement.MaxWidth"/>，
    /// 非拉伸时改写 <see cref="FrameworkElement.Width"/>；<c>AutoWidth="Off"</c> 时两者都不动。
    /// </summary>
    /// <param name="cb">目标下拉框。</param>
    /// <param name="s">界面参数。</param>
    public static void AutoSizeCombo(ComboBox cb, UiSettings s)
    {
        if (cb == null || s == null) return;

        // 外观项（字号/高度/对齐）总是应用：它们不涉及宽度。
        cb.FontSize = s.ComboFontSize;
        if (s.ComboHeight > 0) cb.Height = s.ComboHeight;
        cb.HorizontalContentAlignment = ToHAlign(s.ComboTextAlign);

        HookCombo(cb);
        if (!WantsAutoWidth(cb)) return;
        ApplyComboWidth(cb);
    }

    /// <summary>
    /// 按当前选项重算一个下拉框的宽度（不改外观）。口径按 <see cref="AutoWidthMode"/> 选：
    /// <see cref="AutoWidthMode.Row"/> 用行内口径（<see cref="TextMetrics.RowComboWidth"/>，贴边），
    /// 其余用通用口径（<see cref="TextMetrics.ComboWidth"/>）。
    /// </summary>
    /// <param name="cb">目标下拉框。</param>
    public static void ApplyComboWidth(ComboBox cb)
    {
        if (cb == null) return;
        // 一律给 Width：即使 HorizontalAlignment=Stretch 也要有确定的内容宽，
        // 否则在 Auto 列里会塌成几像素（旧实现"Stretch 直接 return"的另一种表现形式）。
        // 需要"星号列里铺满"的行内控件由 StretchCtl 负责（它会 ClearValue(Width) 并给 MaxWidth）。
        cb.Width = GetAutoWidthMode(cb) == AutoWidthMode.Row
            ? TextMetrics.RowComboWidth(cb)
            : TextMetrics.ComboWidth(cb);
    }

    /// <summary>按当前文本重算一个输入框的宽度（不改外观）。</summary>
    /// <param name="tb">目标输入框。</param>
    public static void ApplyInputWidth(TextBox tb)
    {
        if (tb == null || tb.AcceptsReturn || tb.IsReadOnly) return; // 多行/只读（日志）不参与定宽
        if (!WantsAutoWidth(tb)) return;
        tb.Width = MeasureInputWidth(tb);
    }

    /// <summary>
    /// 算出某个输入框应有的宽度：至少 5 个字符宽，当前文本更长时按文本撑开，全部 ceil 到 8。
    /// </summary>
    /// <param name="tb">目标输入框。</param>
    /// <returns>建议宽度（DIP）。</returns>
    public static double MeasureInputWidth(TextBox tb)
    {
        if (tb == null) return TextMetrics.InputWidth(TextMetrics.InputChars);

        double chrome = EffectiveInputChrome(tb);
        double minContent = TextMetrics.InputWidth(TextMetrics.InputChars, tb) - TextMetrics.InputChrome;
        double textContent = TextMetrics.TextWidth(tb.Text, TextMetrics.TypefaceOf(tb), tb.FontSize, TextMetrics.Dpi(tb));
        double content = Math.Max(minContent, textContent);

        // ceil 到 8；若上取整后仍然放不下（chrome 恰好吃掉余量），再上一个 8。
        double width = TextMetrics.Ceil8(content + chrome);
        if (width - chrome < content) width += TextMetrics.Grid;
        return width;
    }

    /// <summary>
    /// 输入框的"非文字"宽度：理论值 <see cref="TextMetrics.InputChrome"/> 与**实测值**取大者。
    /// </summary>
    /// <remarks>
    /// 实测项：TextBox 模板里 <c>PART_ContentHost</c>（ScrollViewer）的可用视口比控件窄
    /// （Padding 20 + 边框 2 之外，滚动视口还会再让出约 24px）。光按 Padding 算会算出"差 1~2 个字"的宽度，
    /// 渲染时末尾字符被裁。这里直接问控件：<c>ActualWidth - ViewportWidth</c> 就是它真实的非文字占宽。
    /// 布局前取不到时退化为理论值，Loaded 后会自动再校正一次。
    /// </remarks>
    private static double EffectiveInputChrome(TextBox tb)
    {
        if (tb.Template?.FindName("PART_ContentHost", tb) is ScrollViewer host
            && host.ViewportWidth > 0 && tb.ActualWidth > 0)
        {
            return Math.Max(TextMetrics.InputChrome, tb.ActualWidth - host.ViewportWidth);
        }
        return TextMetrics.InputChrome;
    }

    /// <summary>输入框定宽 + 文本变长后（失焦时）重算，避免长 IP/路径被截断。</summary>
    private static void AutoSizeInput(TextBox tb)
    {
        if (tb == null || tb.AcceptsReturn || tb.IsReadOnly) return;
        if (!WantsAutoWidth(tb)) return;

        ApplyInputWidth(tb);

        if ((bool)tb.GetValue(HookedProperty)) return;
        tb.SetValue(HookedProperty, true);
        // 失焦（= 提交）时按最终文本再算一次；不在每次按键重算，避免打字时宽度抖动。
        tb.LostFocus += (_, _) => ApplyInputWidth(tb);
        tb.Loaded += (_, _) => ApplyInputWidth(tb);
    }

    /// <summary>给下拉框挂"内容变了就重算"的钩子：Loaded / 选项变化 / 字体变化。</summary>
    /// <remarks>
    /// 钩子里必须**再判一次** <see cref="WantsAutoWidth"/>：<c>AutoWidth="Off"</c> 的控件
    /// （宽度由 XAML 的 MinWidth / * 列 / 显式 Width 决定）如果在 Loaded 或字号变化时被
    /// 无条件重算，就会立刻被改回"按内容定宽"，等于 Off 失效 ——
    /// 实测：测量卡横排格子的两个下拉设了 Off + 显式 Width=86/62，首格在 Loaded 后被改回 104/80，
    /// 一行只放得下 3 格（"≥4 格/行"失效）。
    /// </remarks>
    private static void HookCombo(ComboBox cb)
    {
        if (cb == null || (bool)cb.GetValue(HookedProperty)) return;
        cb.SetValue(HookedProperty, true);

        cb.Loaded += (_, _) => { if (WantsAutoWidth(cb)) ApplyComboWidth(cb); };
        cb.ItemContainerGenerator.ItemsChanged += (_, _) => { if (WantsAutoWidth(cb)) ApplyComboWidth(cb); };

        // 字号/字体变化（含「界面参数」里改字号）也要重算，否则文字会被裁掉。
        foreach (DependencyProperty prop in new[] { Control.FontSizeProperty, Control.FontFamilyProperty })
        {
            var dpd = DependencyPropertyDescriptor.FromProperty(prop, typeof(ComboBox));
            dpd?.AddValueChanged(cb, (_, _) => { if (WantsAutoWidth(cb)) ApplyComboWidth(cb); });
        }
    }

    /// <summary>元素是否在某个 <see cref="NumberUnitBox"/> 内部（它的宽度由 MeasureOverride 统一决定）。</summary>
    private static bool HasNumberUnitBoxAncestor(DependencyObject element)
    {
        DependencyObject? cur = element;
        while (cur != null)
        {
            if (cur is NumberUnitBox) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static TextAlignment ToTextAlign(string a) =>
        a == "Left" ? TextAlignment.Left : a == "Right" ? TextAlignment.Right : TextAlignment.Center;

    private static HorizontalAlignment ToHAlign(string a) =>
        a == "Left" ? HorizontalAlignment.Left : a == "Right" ? HorizontalAlignment.Right : HorizontalAlignment.Center;

    /// <summary>深度遍历可视树，返回所有 <typeparamref name="T"/>。</summary>
    /// <param name="root">根元素。</param>
    public static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        if (root == null) yield break;
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var d in FindVisualChildren<T>(child)) yield return d;
        }
    }
}

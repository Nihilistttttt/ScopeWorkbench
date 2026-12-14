using System;
using System.Windows;
using System.Windows.Controls;

namespace ScopeWorkbench.Controls;

/// <summary>
/// B0（样式上移）配套守卫：让"独立窗口"的观感与 B0 之前完全一致。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要</b>：B0 把原 <c>MainWindow.xaml</c> 的 &lt;Window.Resources&gt; 上移到了 App 级
/// （<c>Themes/Controls.xaml</c>），这是把 13 张卡拆成 UserControl 的硬性前置条件——UserControl
/// 在解析期看不到 Window 级资源，会抛 <see cref="System.Windows.Markup.XamlParseException"/>。
/// </para>
/// <para>
/// <b>副作用与精度要求</b>：B0 之前的资源分布是"两层"——
/// ① App 级只有 <c>Themes/DesignTokens.xaml</c> 与旧 App.xaml 那个隐式 ComboBox（"无箭头"款）；
/// ② 其余全部隐式样式（TextBlock / TextBox / Button / CheckBox / ComboBoxItem / GroupBox）
/// 只存在于 MainWindow 级，独立窗口用的是 WPF 默认外观。
/// 上移后这些隐式样式会对独立窗口"顺带改版"，故：
/// </para>
/// <list type="bullet">
///   <item>对②里的类型放**空隐式样式**，屏蔽 App 级那一个 → 回到 WPF 默认外观（= B0 之前）；</item>
///   <item>ComboBox 不能屏蔽，因为独立窗口**本来就在用**旧 App 级那款，所以改为显式
///   <c>BasedOn</c> 到 <c>Themes/Controls.xaml</c> 的 <c>NoArrowComboBox</c>（逐字搬过来的同一款）。</item>
/// </list>
/// <para>
/// <b>原理</b>：隐式样式查找由近及远 —— 元素自身 Resources → 逻辑树祖先 → 窗口
/// <see cref="FrameworkElement.Resources"/> → <see cref="Application.Resources"/> → 其 MergedDictionaries。
/// 窗口级放一个同类型 <see cref="Style"/> 就会先命中，从而屏蔽 App 级那一个。
/// </para>
/// <para>
/// <b>不需要本守卫的窗口</b>：<c>MainWindow</c>（它就是这些样式的来源，观感必须不变）；
/// <c>SignalGeneratorWindow</c>（XAML 里就地守卫，它还必须保留 <c>NoArrowComboBox</c> 口径——
/// 包括 <c>NumberUnitBox</c> 内部的单位下拉）；<c>WaveformWindow</c>（无 ComboBox，只需挡 TextBlock/Button）。
/// </para>
/// </remarks>
internal static class WindowStyleScope
{
    /// <summary>
    /// B0 之后会从 App 级"泄漏"进独立窗口、但历史上从未在这些窗口生效的隐式样式类型。
    /// （只列无 x:Key 的样式；带 x:Key 的样式必须显式引用，不会自动生效。）
    /// </summary>
    private static readonly Type[] LegacyDefaultStyleTypes =
    {
        typeof(TextBlock),
        typeof(TextBox),
        typeof(Button),
        typeof(CheckBox),
        typeof(ComboBoxItem),
        typeof(GroupBox),
    };

    /// <summary>
    /// 统一设置窗口图标（12-13：用户提供的图片生成的 Assets/app.ico，主窗/各独立窗口共用）。
    /// 图标资源缺失只降级不抛错，不影响功能。
    /// </summary>
    public static void ApplyAppIcon(Window window)
    {
        try
        {
            window.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(
                new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute));
        }
        catch
        {
            // 资源缺失/解码失败：保持 WPF 默认图标，不影响功能
        }
    }

    /// <summary>
    /// 让 <paramref name="window"/> 恢复到 B0 之前的皮肤：
    /// 屏蔽 B0 新增的 App 级隐式样式，ComboBox 则回到旧的"无箭头"口径（<c>NoArrowComboBox</c>）。
    /// 必须在窗口内容创建（XAML 的 InitializeComponent 或代码构建 UI）**之前**调用。
    /// </summary>
    /// <param name="window">目标窗口，不能为 null。</param>
    /// <exception cref="InvalidOperationException">App 资源里缺少 <c>NoArrowComboBox</c>（说明 App.xaml 没合并 Themes/Controls.xaml）。</exception>
    public static void PreserveLegacyLook(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        foreach (Type type in LegacyDefaultStyleTypes)
        {
            // new Style(type) 没有任何 Setter：等于把该类型还原成 WPF 默认外观。
            window.Resources[type] = new Style(type);
        }

        if (Application.Current?.TryFindResource("NoArrowComboBox") is not Style legacyCombo)
        {
            // 宁可启动即报错，也不要静默退化成 WPF 默认下拉（那是肉眼可见的观感变化）。
            throw new InvalidOperationException(
                "找不到 App 级资源 NoArrowComboBox：请确认 App.xaml 已按顺序合并 Themes/DesignTokens → Themes/Palette → Themes/Controls。");
        }

        window.Resources[typeof(ComboBox)] = new Style(typeof(ComboBox)) { BasedOn = legacyCombo };
    }
}

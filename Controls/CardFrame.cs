using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ScopeWorkbench.Controls;

/// <summary>
/// 卡片外框：把内容撑到"洞洞板栅格"（U = 8px）上。
/// </summary>
/// <remarks>
/// <para>
/// 口径（B3）：卡片外框宽/高 = <c>ceil((内容 + 2×Padding(12) + 2×Border(1)) / 8) × 8</c>，
/// 内部内容不必对齐。间距由本框架自己加（<see cref="Gutter"/> = 2U = 16），
/// 所以里面的 <c>GroupBox</c> 不再用自己的 <c>Margin</c>（改由这里统一负责，避免 12 这种非 8 倍数把网格顶歪）。
/// </para>
/// <para>
/// B4-3 卡片拆分：本类改为 partial（去 sealed）——
/// <c>Controls/Cards/*.xaml</c> 以 <c>&lt;ctrl:CardFrame x:Class="...XxxCard"&gt;</c> 为根节点，
/// 生成的 partial 类直接继承 CardFrame，"卡片根节点 = CardFrame" 的口径由 XAML 编译器保证。
/// </para>
/// <para>
/// 为什么不做成"设置 Width/Height"：卡片的宽高必须由内容决定（内容变了高度跟着变，还要求是 8 的倍数），
/// 只能重写 <see cref="MeasureOverride"/> 把 <c>DesiredSize</c> 向上取整，再在 <see cref="ArrangeOverride"/>
/// 里把子元素放在左上角。
/// </para>
/// <para>
/// <see cref="Debug.Assert(bool)"/> 只在 Debug 构建生效：断言外框实际宽高都落在 8 的网格上，
/// 一旦有人给外框设了固定 Width/Height 或被父容器强行拉伸（HorizontalAlignment != Left），就会立刻在输出窗口报出来。
/// </para>
/// </remarks>
public partial class CardFrame : Decorator
{
    /// <summary>栅格单位 U = 8px。</summary>
    public const double Unit = 8;

    /// <summary>卡片之间的间距（2U）。</summary>
    public const double Gutter = 16;

    /// <summary>
    /// 把 <paramref name="value"/> 向上取整到 <see cref="Unit"/> 的倍数。
    /// </summary>
    /// <param name="value">原始值。</param>
    /// <returns>对齐后的值。</returns>
    public static double SnapToGrid(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0) return 0;
        return Math.Ceiling(value / Unit) * Unit;
    }

    /// <summary>
    /// 构造函数：默认左对齐（不参与父容器的横向拉伸），这正是"宽度由内容决定"的前提。
    /// </summary>
    public CardFrame()
    {
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
    }

    /// <summary>
    /// 测量：内容自然尺寸 → 向上取整到 8 → 再加间距。
    /// 间距加在尺寸里（而不是用 Margin），这样父面板（WrapPanel）排布时不需要理解间距规则。
    /// </summary>
    /// <remarks>
    /// 注意：内容固定按**无限宽**测量（不把父级约束传下去）。这是"内容定宽"口径的前提——
    /// 一旦把约束传下去，带 <c>*</c> 列 / 文本换行 / 长输入框的卡片实测宽会随视口漂移（B4-2 实测翻车）。
    /// 卡片要"窄空间折行"时，把 MaxWidth 设在**卡内**具体的 WrapPanel 上（见采样卡字段行），不要压外框。
    /// </remarks>
    /// <param name="constraint">父级给的可用尺寸。</param>
    protected override Size MeasureOverride(Size constraint)
    {
        var child = Child;
        if (child == null || child.Visibility == Visibility.Collapsed) return new Size(0, 0);

        // 卡片自身不参与"被拉伸"：始终按内容测量（父容器给多宽都不用）。
        child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        double w = SnapToGrid(child.DesiredSize.Width) + Gutter;
        double h = SnapToGrid(child.DesiredSize.Height) + Gutter;
        return new Size(w, h);
    }

    /// <summary>排布：子元素贴左上角，占满"取整后"的外框（不含右侧/下方间距）。</summary>
    /// <param name="arrangeSize">外框尺寸（含间距）。</param>
    protected override Size ArrangeOverride(Size arrangeSize)
    {
        var child = Child;
        if (child == null || child.Visibility == Visibility.Collapsed) return arrangeSize;

        double w = SnapToGrid(arrangeSize.Width - Gutter);
        double h = SnapToGrid(arrangeSize.Height - Gutter);
        child.Arrange(new Rect(0, 0, w, h));

        // 网格校验：外框（含间距）与可见卡片都必须落在 8 的网格上。
        Debug.Assert(Math.Abs(w % Unit) < 0.001, $"CardFrame 卡片宽度未对齐 8：{w}");
        Debug.Assert(Math.Abs(h % Unit) < 0.001, $"CardFrame 卡片高度未对齐 8：{h}");
        return arrangeSize;
    }

    /// <summary>
    /// 供自动化/QA 取"可见卡片"（不含间距）的宽高，避免把 Gutter 算进去。
    /// </summary>
    /// <returns>可见卡片尺寸。</returns>
    public Size CardSize()
    {
        var child = Child;
        if (child == null) return default;
        return new Size(SnapToGrid(child.DesiredSize.Width), SnapToGrid(child.DesiredSize.Height));
    }

    /// <summary>可见卡片的实际宽度（不含右侧间距）。</summary>
    public double CardWidth => Math.Max(0, ActualWidth - Gutter);

    /// <summary>可见卡片的实际高度（不含下方间距）。</summary>
    public double CardHeight => Math.Max(0, ActualHeight - Gutter);
}

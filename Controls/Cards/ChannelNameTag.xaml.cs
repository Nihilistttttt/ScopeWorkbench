using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScopeWorkbench.Controls;

namespace ScopeWorkbench.Controls.Cards;

/// <summary>
/// CH / MATH 行共用的名称列部件：彩色竖条 + 通道文字。
/// 列宽统一由 <see cref="NameColumnWidth"/> 给定，文字左对齐，
/// 保证所有行的色条与文字起点完全一致。
/// </summary>
public partial class ChannelNameTag : UserControl
{
    /// <summary>名称文字的字体口径（与原行内 TextBlock 一致）。</summary>
    private static readonly Typeface NameTypeface = new(
        new FontFamily("Segoe UI, Microsoft YaHei UI"),
        FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    /// <summary>
    /// 名称列统一宽度：按最长可能名字 MATH4 实测一次
    /// （TextWidth(Segoe UI SemiBold 13) + 色条 3 + 左右留白 16），向上取整到 8。
    /// CH/MATH 五行共用该值，避免名字长短影响文字起点。
    /// </summary>
    public static readonly double NameColumnWidth = TextMetrics.Ceil8(
        TextMetrics.TextWidth("MATH4", NameTypeface, 13.0, 1.0) + 3.0 + 16.0);

    /// <summary>初始化名称列部件。</summary>
    public ChannelNameTag()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 设置名称列：文字、色条颜色、文字颜色。
    /// </summary>
    /// <param name="text">行名（CH1..CH4 / MATH1..MATH4）。</param>
    /// <param name="barHex">色条颜色（#RRGGBB）。</param>
    /// <param name="textHex">文字颜色（#RRGGBB）。</param>
    public void SetTitle(string text, string barHex, string textHex)
    {
        NameText.Text = text;
        NameBar.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(barHex));
        NameText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(textHex));
    }
}

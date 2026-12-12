using System.Windows;
using System.Windows.Media;
using ScopeWorkbench.Controls;

namespace ScopeWorkbench.Controls.Cards;

/// <summary>
/// CH 通道行（B4-3 追加：由 MainWindow.BuildChRow 的代码拼列翻译为 XAML）。纯视图；
/// 名称列与配色由 <see cref="SetTitle"/> 设置，控件 MinWidth（原 StretchCtl）与
/// 全部事件挂接留在 MainWindow.xaml.cs。
/// </summary>
public partial class ChannelRow
{
    public ChannelRow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 设置名称列：文字、色条颜色、文字颜色。列宽按文字实测 ceil8
    /// （与原 MakeName 同一公式：TextWidth(Segoe UI SemiBold 13) + 色条 3 + 左右留白 16）。
    /// </summary>
    /// <param name="text">行名（CH1..CH4）。</param>
    /// <param name="barHex">色条颜色（#RRGGBB）。</param>
    /// <param name="textHex">文字颜色（#RRGGBB）。</param>
    public void SetTitle(string text, string barHex, string textHex)
    {
        double nameWidth = TextMetrics.Ceil8(
            TextMetrics.TextWidth(text, new Typeface(new FontFamily("Segoe UI, Microsoft YaHei UI"),
                FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), 13, 1.0)
            + 3 /* 色条 */ + 16 /* 色条左右留白 */);
        NameHost.Width = nameWidth;
        NameBar.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(barHex));
        NameText.Text = text;
        NameText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(textHex));
    }
}

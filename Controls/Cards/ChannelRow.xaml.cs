namespace ScopeWorkbench.Controls.Cards;

/// <summary>
/// CH 通道行（B4-3 追加：由 MainWindow.BuildChRow 的代码拼列翻译为 XAML）。纯视图；
/// 名称列与配色由 <see cref="SetTitle"/> 委托给 <see cref="ChannelNameTag"/> 设置，
/// 控件 MinWidth（原 StretchCtl）与全部事件挂接留在 MainWindow.xaml.cs。
/// </summary>
public partial class ChannelRow
{
    public ChannelRow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 设置名称列：文字、色条颜色、文字颜色。宽度由共用部件的固定列宽统一控制。
    /// </summary>
    /// <param name="text">行名（CH1..CH4）。</param>
    /// <param name="barHex">色条颜色（#RRGGBB）。</param>
    /// <param name="textHex">文字颜色（#RRGGBB）。</param>
    public void SetTitle(string text, string barHex, string textHex)
    {
        NameTag.SetTitle(text, barHex, textHex);
    }
}

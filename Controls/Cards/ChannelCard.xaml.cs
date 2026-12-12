using System.Windows;

namespace ScopeWorkbench.Controls.Cards;

/// <summary>
/// 通道 / 数学通道卡（B4-3 卡片拆分）。纯视图：通道矩阵行由 MainWindow 动态生成；
/// 批量条与四个动作按钮的事件由 MainWindow 挂接。
/// </summary>
public partial class ChannelCard
{
    public ChannelCard()
    {
        InitializeComponent();
    }
}

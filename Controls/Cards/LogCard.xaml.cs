using System.Windows;

namespace ScopeWorkbench.Controls.Cards;

/// <summary>
/// 运行日志卡（B4-3 卡片拆分）。纯视图：只承载 XAML 生成的控件字段；
/// 业务事件全部挂接在 <c>MainWindow.xaml.cs</c>。
/// </summary>
public partial class LogCard
{
    public LogCard()
    {
        InitializeComponent();
    }
}

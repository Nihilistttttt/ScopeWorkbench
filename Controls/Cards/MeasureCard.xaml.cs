using System.Windows;

namespace ScopeWorkbench.Controls.Cards;

/// <summary>
/// 测量 / DVM / MATH1 卡（B4-3 卡片拆分）。纯视图：测量项行由 MainWindow 动态生成；
/// 方案/统计/SCPI/DVM/计数器事件由 MainWindow 挂接。
/// </summary>
public partial class MeasureCard
{
    public MeasureCard()
    {
        InitializeComponent();
    }
}

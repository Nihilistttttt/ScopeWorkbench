using System.Windows;

namespace ScopeWorkbench.Controls.Cards;

/// <summary>
/// 信号发生器 DG4102 卡（B4-3 卡片拆分）。纯视图；应用/输出/读取及
/// Vpp↔高/低 联动事件全部由 MainWindow 挂接。
/// </summary>
public partial class GeneratorCard
{
    public GeneratorCard()
    {
        InitializeComponent();
    }
}

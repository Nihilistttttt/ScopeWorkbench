using System.Windows;

namespace ScopeWorkbench.Controls.Cards;

/// <summary>
/// 触发与复位捕获卡（B4-3 卡片拆分，含 ESP8266 复位控制子面板）。纯视图；事件全部由 MainWindow 挂接。
/// </summary>
public partial class TriggerCard
{
    public TriggerCard()
    {
        InitializeComponent();
    }
}

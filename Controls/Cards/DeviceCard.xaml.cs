using System.Windows;

namespace ScopeWorkbench.Controls.Cards;

/// <summary>
/// 设备连接卡（B4-3 卡片拆分，含「设备连接详情」Popup）。纯视图；连接/扫描/枚举/测试事件由 MainWindow 挂接。
/// </summary>
public partial class DeviceCard
{
    public DeviceCard()
    {
        InitializeComponent();
    }
}

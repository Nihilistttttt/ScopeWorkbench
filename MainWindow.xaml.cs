using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ScopeWorkbench.Analysis;
using ScopeWorkbench.Controls;
using ScopeWorkbench.Services;

namespace ScopeWorkbench;

public partial class MainWindow : Window
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private ScopeClient? _scope;
    private DgController? _dg;
    // SPD3303X-E 电源控制器（2026-12-14 电源控制卡；VXI-11 单连接长持有，见 SpdController 注释）
    private SpdController? _spd;
    // 电源跟踪模式的"最后已知值"（可经 SYST:STAT? bit2-3 回读同步）；0=分开 1=串联 2=并联
    private int _powerTrack = 0;
    // 电源输出状态（发生器同款按键的字段跟踪；CH1/CH2 可回读同步）。
    // CH3 行已移除（2026-12-14 用户要求）：本机固件不实现 CH3 远程开关，timer 也只作用于 CH1/CH2
    private readonly bool?[] _powerOut = { false, false };
    // ---- 电源实机同步（2026-12-16 用户要求：电源状态也实时回读实机状态，和信号发生器「实机同步」一样）----
    /// <summary>轮询在途标记（同一时刻只允许一轮电源实机回读）。</summary>
    private bool _powerPolling;
    /// <summary>最近一次电源实机回读基线；null = 尚无基线（或刚做过写操作/手动读取，下一轮只安静建基线）。</summary>
    private PowerReading? _powerLastHw;
    /// <summary>基线失效/写操作时递增；在途轮询结果跨过它就视为过期并丢弃。</summary>
    private int _powerHwEpoch;
    /// <summary>轮询连续回读失败次数（日志节流用）。</summary>
    private int _powerPollFailCount;
    /// <summary>电源用户操作进行中的嵌套深度（应用/输出切换/切模式/读取/刷新/方案）：>0 时轮询让路。</summary>
    private int _powerOpDepth;
    // CH3 固件能力提示只打一次日志的标记（连接后 ApplyPowerConnectedUi 检查）
    private bool _powerCh3Warned;
    private RemoteServer? _remote;
    private readonly SemaphoreSlim _remoteLifecycle = new(1, 1);
    // P0-3：远程状态快照。采集循环在后台单飞运行，HTTP 只读快照，不在请求线程或 UI 线程碰仪器。
    private readonly object _remoteStatusSync = new();
    private JsonObject? _remoteStatusSnapshot;
    private DateTimeOffset _remoteStatusCapturedAtUtc;
    private string? _remoteStatusError;
    private CancellationTokenSource? _remoteStatusCts;
    private static readonly TimeSpan RemoteStatusInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RemoteStatusStaleAfter = TimeSpan.FromSeconds(5);
    private AppSettings _settings = AppSettings.Load();
    private CancellationTokenSource? _singleWatchCts;
    // [12-13] 单次完成时要恢复的"常规触发"配置快照（StartSingleWatcher 在 UI 线程取好，
    // watcher 后台线程只读这三个字段，恢复触发时不再写死 CH3）
    private string _normalTrigSrc = "CH3";
    private string _normalTrigEdge = "POS";
    private double _normalTrigLevel;
    private bool _restoringSettings;


    private readonly string[] _coupling = { "", "DC", "DC", "DC", "DC" };    private readonly string[] _probe = { "", "1X", "1X", "1X", "1X" };
    private readonly bool[] _inverted = new bool[5];
    private readonly bool[] _pending = new bool[5];
    private bool _suppressChannelDirty;

    private bool _dgOutputOn;
    private bool _dgLinking;

    // ---- 实机同步（2026-12-15 用户要求：实机上手动调信号发生器时软件自动跟上读数；开了跟随源时联动更新）----
    /// <summary>轮询在途标记（同一时刻只允许一轮实机回读）。</summary>
    private bool _dgPolling;
    /// <summary>最近一次实机回读的基线（按通道；null = 尚无基线，下一轮只建基线不报变化）。</summary>
    private readonly DgReading?[] _dgLastHw = new DgReading?[2];
    /// <summary>权威回读（手动读取/应用/输出切换/校准同步）写基线时递增；轮询结果跨过它就视为过期并丢弃。</summary>
    private int _dgHwEpoch;
    /// <summary>轮询连续回读失败次数（日志节流用）。</summary>
    private int _dgPollFailCount;
    /// <summary>信号源「完整功能…」模态窗口打开期间置 true（窗口自己在操作同一台 DG，轮询让路）。</summary>
    private bool _genFullWindowOpen;
    private List<PresetProfile> _presets = new();
    private List<MeasureSet> _measureSets = new();
    private UiSettings _uiSettings = UiSettings.Load();
    private readonly List<MeasureRowUi> _measureRows = new();
    private readonly List<ChanRow> _chanRows = new();

    // ---------------- 信号发生器双通道（2026-12-15 用户要求） ----------------
    /// <summary>
    /// 单个通道的界面状态快照：卡上一次只编辑一个通道，切换时把当前控件值存回快照、
    /// 从另一份快照恢复——两个通道的波形/全部参数/输出状态/应用基线分别记忆。
    /// 切换不发任何 SCPI；点「读取」才同步仪器真实状态。
    /// </summary>
    private sealed class GenChState
    {
        public string Wave = DgCommandBuilder.ShapeSin;
        public double Freq = 10, Phase, Vpp = 1, Offset, High = 0.5, Low = -0.5;
        public double? Duty = 50, PulseWidth = 0.0005, Symmetry = 50, Lead = 1e-9;
        public bool OutputOn;
        public double LastAppliedFreq = double.NaN;   // ESP 跟随源的频率基线（按通道记）
        public double LastAppliedVpp = double.NaN;    // 方案A 参数变化判定基线（幅度/偏置）
        public double LastAppliedOffset = double.NaN;
        public string StatusText = "未连接";           // 卡头 chip 文本

        // ---- 自动校准联动状态（按通道独立记忆，切通道保留）----
        /// <summary>最近一次关联的标称幅度（联动开关下"我改的是希望示波器测到的标称值"）；NaN = 尚未关联。</summary>
        public double NominalVpp = double.NaN;
        /// <summary>当前 Vpp/偏置显示是否为校准表/校准结果给出的 DG 实际值（false = 显示的只是普通设定值/标称值）。</summary>
        public bool ShowingDgActual;
        /// <summary>用户手动大幅改过 Vpp 或偏置（超过第二页阈值）：视为手动接管，改频率时不再自动套用校准表，直到重新输入命中校准表的标称或重新校准。</summary>
        public bool ManualOverride;
        /// <summary>最近一次由联动/校准程序写入卡片的 DG 实际 Vpp / 偏置（手动大幅修改判定基准）。</summary>
        public double LinkedVpp = double.NaN;
        public double LinkedOffset = double.NaN;
    }

    private readonly GenChState[] _genCh = { new(), new() };
    /// <summary>当前编辑通道（0 = CH1，1 = CH2）。</summary>
    private int _genChActive;

    // ---------------- 自动校准（第二页 + 首页信号源卡入口） ----------------
    /// <summary>校准表（通道 × 标称幅度 × 频点 → DG 实际 Vpp/偏置 + 实测），与第二页共用同一实例。</summary>
    private CalibrationTable _calTable = new();
    private readonly string _calTablePath = CalibrationStore.DefaultPath;
    private CancellationTokenSource? _calCts;
    private bool _calRunning;
    /// <summary>程序正在把联动/校准结果写入信号源卡片（期间提交钩子不响应）。</summary>
    private bool _calApplying;
    /// <summary>当前页：0 = 主工作台，1 = 自动校准。</summary>
    private int _currentPage;
    /// <summary>SyncPageUi 回写页签勾选状态期间置位（防止 Checked/Unchecked 递归）。</summary>
    private bool _pageSyncing;

    // 状态实时刷新：定期查 :TRIG:STAT?，避免界面停留在旧值（例如设备已 STOP 仍显示 TD）。
    private DispatcherTimer? _statusTimer;
    private bool _statusPolling;
    // SW-07: 心跳判离线后置 true，用于"只提示一次"以及恢复时把状态文字换回来。
    private bool _scopeOfflineNotified;
    // P1-F1: 自动重连节流（每 5 s 最多试一次）与失败次数（用于日志节流）。
    private DateTime _lastReconnectTry = DateTime.MinValue;
    private int _reconnectFailCount;
    private bool _espOnline;
    private string _espHost = "";
    private bool _espHigh;
    // P0-5：桌面保存与远程 save 共用同一把保存锁，避免 STOP/RUN 互相踩踏。
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    // [12-19 M2] 托盘图标（托盘模式才有实例； normal 模式恒 null）。
    private Controls.TrayIcon? _trayIcon;
    // 上次成功应用的频率（Hz 基值）按通道记在 _genCh[n].LastAppliedFreq（双通道各自有基线），
    // ESP 跟随源增强用它判断"频率是否变化"。

    private enum ChState { NotRead, Pending, Writing, Ok, Fail }

    // ---------------- B4-3 卡片拆分：卡内控件转发属性 ----------------
    // 卡片拆到 Controls/Cards/*.xaml 后，x:Name 生成的 internal 字段归属各卡片类。
    // MainWindow 既有代码通过下列同名私有属性继续按原名访问控件（_xxxCard.控件名 的浅封装），零改动迁移。
    private System.Windows.Controls.TextBox LogBox => LogCard.LogBox;

    private System.Windows.Controls.TextBlock SelfCalStatusText => SelfCalCard.SelfCalStatusText;
    private System.Windows.Controls.CheckBox SelfCalAllowCheck => SelfCalCard.SelfCalAllowCheck;
    private Controls.NumberUnitBox SelfCalWaitBox => SelfCalCard.SelfCalWaitBox;

    private System.Windows.Controls.TextBlock RemoteStatusText => RemoteCard.RemoteStatusText;
    private System.Windows.Controls.TextBlock RemoteUrlText => RemoteCard.RemoteUrlText;
    private System.Windows.Controls.TextBlock RemoteTokenText => RemoteCard.RemoteTokenText;
    private System.Windows.Controls.ComboBox RemoteBindBox => RemoteCard.RemoteBindBox;

    private System.Windows.Controls.TextBlock PresetCountText => PresetCard.PresetCountText;
    private System.Windows.Controls.ComboBox PresetSelectBox => PresetCard.PresetSelectBox;

    private System.Windows.Controls.TextBlock SaveStatusText => SaveCard.SaveStatusText;
    private System.Windows.Controls.TextBox SaveDirBox => SaveCard.SaveDirBox;
    private System.Windows.Controls.TextBox SavePrefixBox => SaveCard.SavePrefixBox;
    // [12-19] RAW/屏幕保存模式开关（SaveCard 内控件，转发到本类供保存链与后门 /save 读取）。
    private System.Windows.Controls.CheckBox SaveRawModeCheck => SaveCard.SaveRawModeCheck;

    /// <summary>
    /// [12-19 M2] 托盘模式：Loaded 后安装托盘图标并隐藏主窗口（不进任务栏）。
    /// 托盘安装失败时降级：窗口仍可经后门 /show 调出，功能不受影响。
    /// </summary>
    public void EnableTrayHide()
    {
        Loaded += (_, _) =>
        {
            bool ok = EnsureTrayIcon();
            Hide();
            if (ok)
                _trayIcon!.ShowBalloon("ScopeWorkbench 已最小化到托盘", "双击托盘图标或调用后门 /show 恢复完整界面。");
            else
                Log("托盘图标安装失败（降级）：可用后门 /show 调出主窗口");
        };
    }

    /// <summary>[12-19 审计修复] 幂等安装托盘图标：正常模式启动后经 /uimode tray 切到托盘也需要它（否则窗口隐藏后无图标可恢复）。</summary>
    public bool EnsureTrayIcon()
    {
        if (_trayIcon != null) return true;
        var icon = new Controls.TrayIcon();
        bool ok = icon.Install(this,
            showMainWindow: null,
            quitApplication: () =>
            {
                App.TrayQuitRequested = true;
                Application.Current.Shutdown();
            });
        if (ok)
        {
            _trayIcon = icon;
            return true;
        }
        icon.Dispose();
        return false;
    }

    private System.Windows.Controls.TextBlock GenStatusText => GeneratorCard.GenStatusText;
    private System.Windows.Controls.ComboBox GenWaveCombo => GeneratorCard.GenWaveCombo;
    private System.Windows.Controls.ComboBox GenChannelCombo => GeneratorCard.GenChannelCombo;
    private Controls.NumberUnitBox GenFreqBox => GeneratorCard.GenFreqBox;
    private Controls.NumberUnitBox GenPhaseBox => GeneratorCard.GenPhaseBox;
    private Controls.NumberUnitBox GenVppBox => GeneratorCard.GenVppBox;
    private Controls.NumberUnitBox GenOffsetBox => GeneratorCard.GenOffsetBox;
    private Controls.NumberUnitBox GenHighBox => GeneratorCard.GenHighBox;
    private Controls.NumberUnitBox GenLowBox => GeneratorCard.GenLowBox;
    // [12-19] 通道耦合勾选（发生器卡行 A 尾部）：随「应用」统一下发 :COUPling 组。
    private System.Windows.Controls.CheckBox GenCoupleFreqCheck => GeneratorCard.GenCoupleFreqCheck;
    private System.Windows.Controls.CheckBox GenCouplePhaseCheck => GeneratorCard.GenCouplePhaseCheck;
    // [12-19] 三个耦合差值框与幅度耦合开关（行 A 尾部 + 按钮行）。
    private System.Windows.Controls.CheckBox GenCoupleAmplCheck => GeneratorCard.GenCoupleAmplCheck;
    private Controls.NumberUnitBox GenCoupleFreqDevBox => GeneratorCard.GenCoupleFreqDevBox;
    private Controls.NumberUnitBox GenCouplePhaseDevBox => GeneratorCard.GenCouplePhaseDevBox;
    private Controls.NumberUnitBox GenCoupleAmplDevBox => GeneratorCard.GenCoupleAmplDevBox;
    private Controls.NumberUnitBox GenDutyBox => GeneratorCard.GenDutyBox;
    private Controls.NumberUnitBox GenPulseWidthBox => GeneratorCard.GenPulseWidthBox;
    private Controls.NumberUnitBox GenSymmetryBox => GeneratorCard.GenSymmetryBox;
    private Controls.NumberUnitBox GenLeadBox => GeneratorCard.GenLeadBox;
    private System.Windows.Controls.Button GenOutputButton => GeneratorCard.GenOutputButton;
    private System.Windows.Controls.Button GenReadButton => GeneratorCard.GenReadButton;
    private System.Windows.Controls.CheckBox GenLiveSyncCheck => GeneratorCard.GenLiveSyncCheck;
    private System.Windows.Controls.CheckBox PowerLiveSyncCheck => PowerCard.PowerLiveSyncCheck;
    private System.Windows.Controls.Button GenCalibButton => GeneratorCard.GenCalibButton;

    private System.Windows.Controls.TextBlock TimebaseStatusText => TimebaseCard.TimebaseStatusText;
    private Controls.NumberUnitBox FreqBox => TimebaseCard.FreqBox;
    private System.Windows.Controls.TextBox PeriodsBox => TimebaseCard.PeriodsBox;
    private Controls.NumberUnitBox TimebaseBox => TimebaseCard.TimebaseBox;
    private System.Windows.Controls.CheckBox FollowDgFreqCheck => TimebaseCard.FollowDgFreqCheck;

    private System.Windows.Controls.TextBlock AcqStatusText => AcqCard.AcqStatusText;
    private System.Windows.Controls.ComboBox AcqModeBox => AcqCard.AcqModeBox;
    private System.Windows.Controls.ComboBox AcqDispBox => AcqCard.AcqDispBox;
    private System.Windows.Controls.ComboBox MemoryDepthBox => AcqCard.MemoryDepthBox;
    private System.Windows.Controls.TextBox AcqAvgBox => AcqCard.AcqAvgBox;
    // [12-19] 采样卡「抗混叠 / 微调」开关（随「应用采样」下发，读取时回填）。
    private System.Windows.Controls.CheckBox AcqAaliasCheck => AcqCard.AcqAaliasCheck;
    private System.Windows.Controls.CheckBox AcqVernierCheck => AcqCard.AcqVernierCheck;
    private System.Windows.Controls.WrapPanel AcqFieldsPanel => AcqCard.AcqFieldsPanel;

    private System.Windows.Controls.TextBlock TriggerStatusText => TrigCard.TriggerStatusText;
    private System.Windows.Controls.ComboBox TrigSourceBox => TrigCard.TrigSourceBox;
    private System.Windows.Controls.ComboBox TrigEdgeBox => TrigCard.TrigEdgeBox;
    private Controls.NumberUnitBox TrigLevelBox => TrigCard.TrigLevelBox;
    // [12-13 用户要求] 第二行（单次/复位专用）触发配置
    private System.Windows.Controls.ComboBox TrigSingleSourceBox => TrigCard.TrigSingleSourceBox;
    private System.Windows.Controls.ComboBox TrigSingleEdgeBox => TrigCard.TrigSingleEdgeBox;
    private Controls.NumberUnitBox TrigSingleLevelBox => TrigCard.TrigSingleLevelBox;
    private System.Windows.Controls.CheckBox TrigSingleFollowCheck => TrigCard.TrigSingleFollowCheck;
    private System.Windows.Controls.Button RunStopButton => TrigCard.RunStopButton;
    private System.Windows.Controls.TextBlock RunStopHint => TrigCard.RunStopHint;
    private System.Windows.Shapes.Ellipse EspLevelDot => TrigCard.EspLevelDot;
    private System.Windows.Controls.TextBlock EspLevelText => TrigCard.EspLevelText;
    private Controls.NumberUnitBox EspFreqBox => TrigCard.EspFreqBox;
    private System.Windows.Controls.TextBox EspCycleBox => TrigCard.EspCycleBox;
    private System.Windows.Controls.TextBlock EspIntervalPreview => TrigCard.EspIntervalPreview;
    private System.Windows.Controls.CheckBox EspFollowFreqCheck => TrigCard.EspFollowFreqCheck;
    private System.Windows.Controls.Primitives.ToggleButton EspOutputToggle => TrigCard.EspOutputToggle;
    private System.Windows.Controls.CheckBox AutoSaveResetCheck => TrigCard.AutoSaveResetCheck;
    private System.Windows.Controls.Primitives.ToggleButton ResetPhaseGateToggle => TrigCard.ResetPhaseGateToggle;
    private System.Windows.Controls.TextBox EspIntervalBox => TrigCard.EspIntervalBox;
    private System.Windows.Controls.TextBlock EspInfoText => TrigCard.EspInfoText;

    private System.Windows.Controls.TextBlock CursorStatusText => CursorCard.CursorStatusText;
    private System.Windows.Controls.ComboBox CursorModeBox => CursorCard.CursorModeBox;
    private System.Windows.Controls.ComboBox CursorTypeBox => CursorCard.CursorTypeBox;
    private System.Windows.Controls.ComboBox CursorSourceBox => CursorCard.CursorSourceBox;
    private System.Windows.Controls.TextBox CurAXBox => CursorCard.CurAXBox;
    private System.Windows.Controls.TextBox CurAYBox => CursorCard.CurAYBox;
    private System.Windows.Controls.TextBox CurBXBox => CursorCard.CurBXBox;
    private System.Windows.Controls.TextBox CurBYBox => CursorCard.CurBYBox;
    private System.Windows.Controls.TextBlock CursorResultText => CursorCard.CursorResultText;

    private System.Windows.Shapes.Ellipse ScopeRowDot => DeviceCard.ScopeRowDot;
    private System.Windows.Controls.TextBlock ScopeRowText => DeviceCard.ScopeRowText;
    private System.Windows.Controls.Button ConnectScopeRowButton => DeviceCard.ConnectScopeRowButton;
    private System.Windows.Shapes.Ellipse DgRowDot => DeviceCard.DgRowDot;
    private System.Windows.Controls.TextBlock DgRowText => DeviceCard.DgRowText;
    private System.Windows.Controls.Primitives.ToggleButton DeviceDetailBtn => DeviceCard.DeviceDetailBtn;
    private System.Windows.Controls.StackPanel DeviceDetailPanel => DeviceCard.DeviceDetailPanel;
    private System.Windows.Controls.Primitives.Popup DeviceDetailPopup => DeviceCard.DeviceDetailPopup;
    private System.Windows.Controls.TextBox ScopeIpBox => DeviceCard.ScopeIpBox;
    private System.Windows.Controls.TextBox DgResourceBox => DeviceCard.DgResourceBox;
    private System.Windows.Controls.TextBlock ScopeInfoText => DeviceCard.ScopeInfoText;
    private System.Windows.Controls.TextBlock DgInfoText => DeviceCard.DgInfoText;
    private System.Windows.Controls.TextBox EspIpBox => DeviceCard.EspIpBox;
    private System.Windows.Controls.TextBlock EspDetailText => DeviceCard.EspDetailText;

    private System.Windows.Controls.TextBlock PendingCountText => ChannelCard.PendingCountText;
    private System.Windows.Controls.StackPanel ChannelRowsPanel => ChannelCard.ChannelRowsPanel;
    private System.Windows.Controls.ComboBox BatchBw => ChannelCard.BatchBw;
    private Controls.NumberUnitBox BatchScale => ChannelCard.BatchScale;
    private Controls.NumberUnitBox BatchOffset => ChannelCard.BatchOffset;
    private System.Windows.Controls.ComboBox BatchCoupling => ChannelCard.BatchCoupling;
    private System.Windows.Controls.ComboBox BatchProbe => ChannelCard.BatchProbe;
    private System.Windows.Controls.CheckBox BatchInvert => ChannelCard.BatchInvert;
    private System.Windows.Controls.CheckBox BatchFollow => ChannelCard.BatchFollow;

    private System.Windows.Controls.TextBlock MathResultText => MeasureCard.MathResultText;
    private System.Windows.Controls.ComboBox MeasurePresetSelectBox => MeasureCard.MeasurePresetSelectBox;
    private System.Windows.Controls.TextBlock MeasureCountText => MeasureCard.MeasureCountText;
    private System.Windows.Controls.WrapPanel MeasureItemsPanel => MeasureCard.MeasureItemsPanel;
    private System.Windows.Controls.Button StatToggleButton => MeasureCard.StatToggleButton;
    private System.Windows.Controls.TextBox StatCountBox => MeasureCard.StatCountBox;
    // 用户 12-13 条：StatResultText 已随 MeasureCard 中的统计数值 TextBlock 一并删除
    // 用户第 13 条：SCPI 调试行并入运行日志卡，控件挂在 LogCard 上
    private System.Windows.Controls.TextBox ScpiCommandBox => LogCard.ScpiCommandBox;
    private System.Windows.Controls.TextBlock ScpiResultText => LogCard.ScpiResultText;
    private System.Windows.Controls.ComboBox DvmSourceBox => MeasureCard.DvmSourceBox;
    private System.Windows.Controls.ComboBox DvmModeBox => MeasureCard.DvmModeBox;
    private System.Windows.Controls.ComboBox CounterSourceBox => MeasureCard.CounterSourceBox;
    private System.Windows.Controls.TextBlock DvmCounterText => MeasureCard.DvmCounterText;

    private static readonly Color IdleDot = Color.FromRgb(0x5A, 0x6B, 0x84);
    private static readonly Color OnlineDot = Color.FromRgb(0x15, 0x80, 0x3D);

    public MainWindow()
    {
        InitializeComponent();

        // P2-F3: 持久化层的告警（配置文件损坏已备份 / 读取失败 / 保存失败）以前只写 Debug，
        // 用户完全看不到。这里接到运行日志。注意字段初始化阶段（AppSettings/UiSettings.Load）
        // 早于本构造函数体，那些消息已由 JsonFileStore 排队，订阅这一刻会一次性补发出来。
        JsonFileStore.Notice = message => Log("[存储] " + message);

        Loaded += MainWindow_Loaded;
        Loaded += (_, _) => ApplyUiSettings(_uiSettings);

        // [12-19 M2] 托盘模式：点 X = 隐藏到托盘（不退出、不关设备）；退出只走托盘菜单或后门 /quit。
        Closing += (_, e) =>
        {
            if (!App.TrayMode || App.TrayQuitRequested) return;
            e.Cancel = true;
            Hide();
            _trayIcon?.ShowBalloon("ScopeWorkbench 已最小化到托盘", "双击托盘图标或调用后门 /show 恢复完整界面。");
        };
        Closing += MainWindow_Closing;

        // [诊断插桩]（用户报告：关闭波形预览后主窗变单列，探针未复现掉最大化）：
        // 记录每一次 WindowState 变化（掉没掉最大化、何时恢复），时间戳进 Log 卡，
        // 用户下次复现时能看到完整链条。与 SyncPageWidth/SyncGenBand 的 [诊断] 日志配套。
        StateChanged += (_, _) => Log($"[诊断] 主窗窗口状态变化 → {WindowState}");

        BuildDefaultRows();

        // B4-4：列组两个 MaxWidth 是拿**实测卡片宽**算的，而实测值在首帧并不稳定
        // （ApplyUiSettings 在 Loaded 里才把控件宽从初值改成定宽，时基卡实测 392 → 424，
        //  算出来的列组宽就差了 32 DIP，冷启动时列组被压成 688 而不是 720，发生器因此换错行）。
        // 所以卡片自身尺寸一变就重算一次；SyncGenBand 按**值**比较写 MaxWidth，收敛后不再触发布局。
        foreach (var card in new System.Windows.FrameworkElement[] { TimebaseCard, AcqCard, GeneratorCard })
            card.SizeChanged += (_, _) => SyncPageWidth();

        // DG：Vpp/偏置 与 高/低电平双向联动，任意一侧改动都同步另一侧。
        GenVppBox.TextChanged += (_, _) => { DgLinkFromVppOffset(); SyncSingleTrigFollow(); };
        GenOffsetBox.TextChanged += (_, _) => DgLinkFromVppOffset();
        GenHighBox.TextChanged += (_, _) => DgLinkFromHighLow(GenHighBox);
        GenLowBox.TextChanged += (_, _) => DgLinkFromHighLow(GenLowBox);
        GenVppBox.UnitChanged += (_, _) => DgLinkFromVppOffset();
        GenOffsetBox.UnitChanged += (_, _) => DgLinkFromVppOffset();
        GenHighBox.UnitChanged += (_, _) => DgLinkFromHighLow(GenHighBox);
        GenLowBox.UnitChanged += (_, _) => DgLinkFromHighLow(GenLowBox);

        // B2：信号源电压框钳位（防止输出过大）。UI 层先夹住，DgController 里的抛异常只作最后防线。
        //   Vpp      : [0.001, 4.0]（DgController.MaxVpp）
        //   偏置     : ±(5 − Vpp/2)，随 Vpp 动态收窄
        //   高/低电平: ±5，且必须 高 > 低、高−低 ≤ 4（双值约束在 DgLinkFromHighLow 里二次夹取）
        GenVppBox.Minimum = 0.001;
        GenVppBox.Maximum = DgController.MaxVpp;
        GenHighBox.Minimum = -5;
        GenHighBox.Maximum = 5;
        GenLowBox.Minimum = -5;
        GenLowBox.Maximum = 5;
        ApplyDgOffsetRange(D(GenVppBox, 1));

        // 波形专属参数钳位（与 DgCommandBuilder 里的夹取范围同源，界面先夹住，纯函数再兜一次）。
        GenDutyBox.Minimum = DgCommandBuilder.MinDutyPct;
        GenDutyBox.Maximum = DgCommandBuilder.MaxDutyPct;
        GenSymmetryBox.Minimum = 0;
        GenSymmetryBox.Maximum = 100;
        GenPulseWidthBox.Minimum = 1e-9;
        GenLeadBox.Minimum = 0;

        // 切换波形只更新灰化矩阵，不发任何 SCPI（下发只在「应用」里发生）。
        GenWaveCombo.SelectionChanged += (_, _) => UpdateGenFieldEnable();
        UpdateGenFieldEnable();

        // 时基频率 / ESP 频率都可选跟随信号源频率。
        GenFreqBox.TextChanged += (_, _) => { SyncFollowFreq(); SyncEspFollowFreq(); };
        FollowDgFreqCheck.Checked += (_, _) => { SyncFollowFreq(); Fire(ApplyFollowAsync); };
        EspFollowFreqCheck.Checked += (_, _) => SyncEspFollowFreq();
        // 单次源「跟随源」：勾选后单次触发电平 = 信号源 Vpp / 4（Vpp 改变由 GenVppBox.TextChanged 跟）。
        TrigSingleFollowCheck.Checked += (_, _) => SyncSingleTrigFollow();
        EspFreqBox.TextChanged += (_, _) => UpdateEspIntervalPreview();
        EspCycleBox.TextChanged += (_, _) => UpdateEspIntervalPreview();
        EspIntervalBox.TextChanged += (_, _) => UpdateEspIntervalPreview();

        // B4-3 卡片拆分：卡片 XAML 里的 Click/Checked 事件特性已全部删除，处理器留驻本文件，
        // 在这里挂到对应卡片的控件上（卡内 x:Name 生成 internal 字段，经转发属性访问）。
        SelfCalCard.SelfCalRunButton.Click += SelfCal_Click;
        RemoteCard.RemoteStartButton.Click += StartRemote_Click;
        RemoteCard.RemoteStopButton.Click += StopRemote_Click;
        RemoteCard.RemoteCopyButton.Click += CopyRemoteUrl_Click;
        RemoteCard.RemoteCopyTokenButton.Click += CopyRemoteToken_Click;
        PresetCard.PresetApplyButton.Click += ApplyPreset_Click;
        PresetCard.PresetSaveButton.Click += SavePresetCurrent_Click;
        PresetCard.PresetNewButton.Click += NewPreset_Click;
        PresetCard.PresetEditButton.Click += EditPreset_Click;
        PresetCard.PresetDeleteButton.Click += DeletePreset_Click;
        SaveCard.SaveBrowseButton.Click += BrowseSaveDir_Click;
        SaveCard.SaveAllButton.Click += SaveAll_Click;
        SaveCard.SaveShotButton.Click += SaveScreenshot_Click;
        SaveCard.SaveWaveButton.Click += ShowWaveform_Click;
        SaveCard.SaveRefreshPrefixButton.Click += RefreshPrefix_Click;
        // 电源卡（2026-12-14 用户要求：保存卡下方加电源控制卡，功能全放上）
        // 连接入口 2026-12-14 挪到设备连接卡（与示波器/信号源并排）
        DeviceCard.ConnectPowerButton.Click += ConnectPower_Click;
        DeviceCard.DevPowerStatusButton.Click += RefreshPowerMeas_Click; // 状态钮：回读 SYST:STAT? 同步输出/模式
        PowerCard.PowerApplyButton.Click += ApplyPower_Click;
        PowerCard.PowerReadButton.Click += ReadPower_Click;
        PowerCard.PowerOut1Button.Click += PowerOutButton_Click;
        PowerCard.PowerOut2Button.Click += PowerOutButton_Click;
        PowerCard.PowerTrackBox.SelectionChanged += PowerTrack_Changed;
        PowerCard.PowerLiveSyncCheck.Checked += PowerLiveSync_Toggled;
        PowerCard.PowerLiveSyncCheck.Unchecked += PowerLiveSync_Toggled;
        PowerCard.PowerRefreshMeasButton.Click += RefreshPowerMeas_Click;
        ApplyPowerTrackLimits(_powerTrack); // 与 XAML 默认值对齐（分开模式 32V/3A，CH2 可用）
        GeneratorCard.GenApplyButton.Click += ApplyGenerator_Click;
        GeneratorCard.GenOutputButton.Click += GenOutputButton_Click;
        GeneratorCard.GenReadButton.Click += ReadDgWave_Click;
        GeneratorCard.GenOpenFullButton.Click += OpenSignalGenerator_Click;
        GeneratorCard.GenCalibButton.Click += GenCalibButton_Click;
        GeneratorCard.GenChannelCombo.SelectionChanged += GenChannelCombo_SelectionChanged;
        GeneratorCard.GenLiveSyncCheck.Checked += GenLiveSync_Toggled;
        GeneratorCard.GenLiveSyncCheck.Unchecked += GenLiveSync_Toggled;
        // [12-19] 耦合开关勾选/取消 → 对应差值框启用/置灰（与占空比/脉宽同口径的灰化）。
        GeneratorCard.GenCoupleFreqCheck.Checked += (_, _) => UpdateGenFieldEnable();
        GeneratorCard.GenCoupleFreqCheck.Unchecked += (_, _) => UpdateGenFieldEnable();
        GeneratorCard.GenCouplePhaseCheck.Checked += (_, _) => UpdateGenFieldEnable();
        GeneratorCard.GenCouplePhaseCheck.Unchecked += (_, _) => UpdateGenFieldEnable();
        GeneratorCard.GenCoupleAmplCheck.Checked += (_, _) => UpdateGenFieldEnable();
        GeneratorCard.GenCoupleAmplCheck.Unchecked += (_, _) => UpdateGenFieldEnable();

        // 自动校准（第二页）：页面事件与校准表；联动提交钩子挂在 Vpp/偏置/频率框（LostFocus / Enter / 切单位）
        _calTable = CalibrationStore.Load(_calTablePath);
        AutoCalibPage.Log = msg => Log("[校准] " + msg);
        AutoCalibPage.RunRequested += () => Fire(RunAutoCalibrationAsync, "自动校准");
        AutoCalibPage.StopRequested += StopAutoCalibration;
        AutoCalibPage.LinkChanged += CalLinkChanged;
        AutoCalibPage.AttachTable(_calTable, _calTablePath);
        InitAutoTest();
        HookCalLinkCommit(GenVppBox, CalOnVppCommitted);
        HookCalLinkCommit(GenOffsetBox, CalOnOffsetCommitted);
        HookCalLinkCommit(GenFreqBox, CalOnFreqCommitted);
        SyncPageUi();
        TimebaseCard.TbAutoButton.Click += AutoTimebase_Click;
        TimebaseCard.TbMinusButton.Click += NudgeTimebaseMinus_Click;
        TimebaseCard.TbPlusButton.Click += NudgeTimebasePlus_Click;
        TimebaseCard.TbSetButton.Click += SetTimebase_Click;
        AcqCard.AcqReadButton.Click += ReadAcquisition_Click;
        AcqCard.AcqApplyButton.Click += ApplyAcquisition_Click;
        TrigCard.TrigApplyButton.Click += ApplyTrigger_Click;
        TrigCard.TrigMenuOffButton.Click += MenuOff_Click;
        TrigCard.TrigSingleButton.Click += Single_Click;
        TrigCard.TrigResetCaptureButton.Click += ResetCapture_Click;
        TrigCard.RunStopButton.Click += RunStop_Click;
        TrigCard.EspOutputToggle.Checked += EspOutputToggled;
        TrigCard.EspOutputToggle.Unchecked += EspOutputToggled;
        TrigCard.EspReadLevelButton.Click += TestEsp_Click;
        TrigCard.EspBurstButton.Click += EspBurst_Click;
        CursorCard.CursorApplyButton.Click += ApplyCursor_Click;
        CursorCard.CursorReadButton.Click += ReadCursor_Click;
        DeviceCard.ConnectScopeRowButton.Click += ConnectScope_Click;
        DeviceCard.DevConnectDgButton.Click += ConnectDg_Click;
        DeviceCard.DevScanScopeButton.Click += DiscoverScopes_Click;
        DeviceCard.DevScopeStatusButton.Click += ReadScopeStatus_Click;
        DeviceCard.DevEnumerateDgButton.Click += DiscoverDg_Click;
        DeviceCard.DevScanDgLanButton.Click += DiscoverDgLan_Click;
        DeviceCard.DevDgStatusButton.Click += ReadDgStatus_Click;
        DeviceCard.DevScanEspButton.Click += DiscoverEsp_Click;
        DeviceCard.DevTestEspButton.Click += TestEsp_Click;
        ChannelCard.ChannelOverwriteButton.Click += OverwriteChannels_Click;
        ChannelCard.ChannelApplyButton.Click += ApplyAllChannels_Click;
        ChannelCard.ChannelReadButton.Click += ReadChannels_Click;
        ChannelCard.ChannelAddMathButton.Click += AddMathRow_Click;
        ChannelCard.BatchFollow.Checked += (_, _) => Fire(ApplyFollowAsync);
        ChannelCard.BatchFollow.Unchecked += (_, _) => { };
        MeasureCard.MeasApplySetButton.Click += ApplyMeasureSet_Click;
        MeasureCard.MeasSaveSetButton.Click += SaveMeasureSetCurrent_Click;
        MeasureCard.MeasNewSetButton.Click += NewMeasureSet_Click;
        MeasureCard.MeasDeleteSetButton.Click += DeleteMeasureSet_Click;
        // 用户第 14 条：「+ 添加测量项」按钮删除 —— 默认铺 10 项，删空显示「无」
        MeasureCard.StatToggleButton.Click += ApplyStatistics_Click;
        MeasureCard.MeasResetStatButton.Click += ResetStatistics_Click;
        // 用户第 13 条：SCPI 调试行并入运行日志卡；「读取统计」按钮删除（打开/复位后本就回读一次）
        LogCard.ScpiCommandBox.KeyDown += ScpiCommandBox_KeyDown;
        LogCard.MeasSendScpiButton.Click += SendScpi_Click;
        MeasureCard.MeasReadDvmButton.Click += ReadDvm_Click;
        MeasureCard.MeasReadCounterButton.Click += ReadCounter_Click;

        // Keep the log box from dragging the page scroll position to the bottom.
        LogBox.AddHandler(FrameworkElement.RequestBringIntoViewEvent,
            new RequestBringIntoViewEventHandler((_, ev) => ev.Handled = true), true);
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _settings = AppSettings.Load();
        // 信号源实机同步开关（默认开；与 settings.json 的 DgLiveSync 对齐；事件里同值不重复写盘/记日志）
        GenLiveSyncCheck.IsChecked = _settings.DgLiveSync;
        // 电源实机同步开关（默认开；与 settings.json 的 PowerLiveSync 对齐）
        PowerLiveSyncCheck.IsChecked = _settings.PowerLiveSync;
        ScopeIpBox.Text = _settings.ScopeHost;
        DgResourceBox.Text = _settings.DgResource;
        EspIpBox.Text = _settings.EspHost;
        DeviceCard.PowerIpBox.Text = _settings.PowerHost;
        SaveDirBox.Text = _settings.SaveDirectory;
        // SW-14: 控件 SelfCalWaitBox 的单位是分钟（Units="min" BaseUnit="min"），字段口径也是分钟。
        SelfCalWaitBox.Text = _settings.SelfCalTimeoutMinutes.ToString(CultureInfo.InvariantCulture);
        InitializeRemoteUi();
        UpdatePrefix();
        UpdatePendingCount();
        UpdateChannelSummaries();
        UpdateEspLevelUi();
        UpdateEspIntervalPreview();
        _presets = PresetStore.Load();
        RefreshPresetCombo();
        // 2026-12-14 用户要求：开软件后自动应用默认方案。仪器可能还没连接——
        // 失败只进日志提示（自动连接完成后也会再尝试一次）。
        // 注意：必须在这里直接 await（本方法就是 Loaded 处理器）；若再注册一个 Loaded 监听，
        // Loaded 对 Window 只触发一次，新监听永远轮不到执行（实测启动日志无任何输出）。
        await ApplyDefaultPresetAfterStartupAsync();
        _measureSets = MeasurePresetStore.Load();
        RefreshMeasurePresetCombo();
        // 用户第 16 条：初始 10 格全部「无 / —」（不测量）；测量 = 直接点选格子里的通道/参数下拉
        for (int i = 0; i < 10; i++)
            AddMeasureItemRow(null);
        MainScroll.ScrollToTop();
        ShowStartupStorageWarningIfNeeded();

        // 状态实时刷新：1.5s 查一次示波器 :TRIG:STAT?；同一拍里做信号源实机同步回读（手动调实机时软件跟上读数 +
        // 跟随源联动），两者互不阻塞（并行等待，各自有在途保护）。
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _statusTimer.Tick += async (_, _) => await Task.WhenAll(PollScopeStatusAsync(), PollDgStatusAsync(), PollPowerStatusAsync());
        _statusTimer.Start();
        StartTestHook();   // 本地测试后门（127.0.0.1:TestHookPort，供 AI/脚本读写界面状态）

        await Task.CompletedTask;
    }

    private void ShowStartupStorageWarningIfNeeded()
    {
        var files = new[]
        {
            AppSettings.FilePath,
            PresetStore.FilePath,
            MeasurePresetStore.FilePath,
            UiSettings.FilePath,
        };
        var blocked = files.Where(JsonFileStore.IsWriteProtected).ToList();
        if (blocked.Count == 0)
            return;

        var names = string.Join("\n", blocked.Select(p => "• " + Path.GetFileName(p)));
        Log("[存储] 本次会话对以下文件启用只读保护，不会把默认值写回: " +
            string.Join(", ", blocked.Select(Path.GetFileName)));
        MessageBox.Show(this,
            "以下配置文件加载失败，本次会话已启用只读保护，不会把默认值写回：\n\n" +
            names +
            "\n\n可能原因：文件被其他程序独占、无权限，或内容损坏。" +
            "\n请关闭占用程序或修复权限后重启；损坏文件已备份为 .bad-*，" +
            "如需恢复，可在确认内容后手动用同名 .bak 替换原文件。",
            "ScopeWorkbench 配置保护",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    // P1-9：触发状态文案的结构化来源——流程提示（单次/复位/离线重连）持有期间轮询不覆盖，
    // 带过期时间避免永远卡住；替代原来对中文文案做 Contains("WAIT"/"捕获中") 的判断。
    private string? _triggerNotice;
    private DateTime _triggerNoticeUntilUtc;

    private bool HasActiveTriggerNotice =>
        _triggerNotice != null && DateTime.UtcNow < _triggerNoticeUntilUtc;

    private void SetTriggerNotice(string text, TimeSpan hold)
    {
        _triggerNotice = text;
        _triggerNoticeUntilUtc = DateTime.UtcNow + hold;
        TriggerStatusText.Text = text;
    }

    /// <summary>轮询/回读写入普通状态，并清除旧的流程提示标记。</summary>
    private void SetTriggerPolled(string text)
    {
        _triggerNotice = null;
        _triggerNoticeUntilUtc = default;
        TriggerStatusText.Text = text;
    }

    // 轮询示波器实时状态，刷新 RUN/STOP 按钮与状态 chip；失败静默（设备忙时跳过）。
    //
    // SW-03: 状态查询改用 TryQuery——长任务（如 MATH 收敛循环约 6 s）持锁时本轮直接跳过，不排队。
    // SW-07: 每轮先 Ping（300 ms，查 :TRIG:STAT? 不吃错误队列）做心跳；连续 5 次失败（≈7.5s）IsConnected 变 false。
    //
    // P1-F1 修复：判离线后**不能**把轮询停掉，也不能只 Ping 不重连——清零 _failCount 只有
    // "Ping 成功"或"重新连接"两条路，设备只要忙 7.5 s 答不上 300 ms 心跳就会永久卡在"未连接"，
    // RequireScope() 对所有操作抛异常，用户必须手动点连接（比修前更糟）。
    // 现在的离线分支：提示一次 → 每 5 s 节流尝试一次真·重连（同一个客户端实例、独占租约内换 socket）
    // → 成功则恢复完整轮询；失败只记日志（日志本身也节流，避免每 5 s 刷屏）。
    private async Task PollScopeStatusAsync()
    {
        if (_statusPolling || _selfCalRunning)
            return;
        _statusPolling = true;
        try
        {
            var scope = _scope;
            if (scope == null)
                return; // 还没建会话：等用户连接

            var wasConnected = scope.IsConnected;
            await Task.Run(() => scope.Ping());

            if (!scope.IsConnected)
            {
                if (wasConnected || !_scopeOfflineNotified)
                {
                    _scopeOfflineNotified = true;
                    UpdateHeader(); // chip/圆点按 IsConnected 显示"示波器 未连接"
                    SetTriggerNotice("示波器未连接", TimeSpan.FromMinutes(10));
                    TimebaseStatusText.Text = "示波器未连接";
                    Log("示波器心跳连续失败（5 次），已判定为离线：暂停状态查询，每 5 秒自动重连一次");
                }
                await TryReconnectScopeAsync(scope);
                return; // 离线期间不查状态
            }

            if (_scopeOfflineNotified)
            {
                // 心跳恢复：把之前改成"未连接"的两行状态文字换回来（下一段会用真实状态覆盖）。
                _scopeOfflineNotified = false;
                UpdateHeader();
                Log("示波器心跳恢复，已回到在线状态并继续状态轮询");
            }

            string? status = null;
            var got = await Task.Run(() =>
            {
                var ok = scope.TryQuery(":TRIG:STAT?", 1500, out var text);
                status = text;
                return ok;
            });
            if (!got || string.IsNullOrWhiteSpace(status))
                return; // 锁被占用或设备忙：跳过本轮，界面保持上一次的状态

            UpdateRunStopUi(status);
            // P1-9：只有没有活跃的流程提示（结构化标记，不再按中文文案包含判断）时才覆盖，
            // 避免冲掉单次布防/复位捕获/重连提示。
            if (!HasActiveTriggerNotice)
                SetTriggerPolled($"触发状态: {status}");
            TimebaseStatusText.Text = $"状态 {status} / {ComboText(AcqModeBox)}";
        }
        catch
        {
            // 单次监视/自校正期间短超时是正常的，静默跳过。
        }
        finally
        {
            _statusPolling = false;
        }
    }

    /// <summary>
    /// P1-F1: 离线后的自动重连。每 5 s 最多一次；重连本身在 <see cref="ScopeClient.LockExclusive"/>
    /// 租约内做，避免 Connect 内部的 Dispose 把别的线程正在跑的下发批次从中间掐断（会换掉 socket）。
    /// 失败不抛异常（轮询不能因为重连失败而中断），只按节流记日志。
    /// </summary>
    private async Task TryReconnectScopeAsync(ScopeClient scope)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastReconnectTry).TotalSeconds < 5)
            return; // 节流：5 s 内只试一次
        _lastReconnectTry = now;

        var host = !string.IsNullOrWhiteSpace(scope.Host) ? scope.Host
                 : (!string.IsNullOrWhiteSpace(ScopeIpBox.Text) ? ScopeIpBox.Text.Trim() : _settings.ScopeHost);
        if (string.IsNullOrWhiteSpace(host))
        {
            Log("示波器离线且没有可用 IP，无法自动重连");
            return;
        }

        var error = await Task.Run(() =>
        {
            try
            {
                // 独占租约内换 socket：期间 TryQuery/Ping 自动跳过，不会读到半换的状态
                using (scope.LockExclusive(TimeSpan.FromSeconds(2)))
                    scope.Connect(host);
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        });

        if (error == null)
        {
            _scopeOfflineNotified = false;
            StartStatusPolling();
            UpdateHeader();
            SetTriggerNotice($"示波器已重连: {host}", TimeSpan.FromSeconds(10));
            TimebaseStatusText.Text = "已重连，等待状态…";
            _reconnectFailCount = 0;
            Log($"示波器已自动重连: {host}");
            return;
        }

        _reconnectFailCount++;
        // 日志节流：第 1 次和之后每 6 次（≈30 s）记一条，避免 5 s 一条把日志刷满。
        if (_reconnectFailCount == 1 || _reconnectFailCount % 6 == 0)
            Log($"示波器自动重连失败（第 {_reconnectFailCount} 次）: {error}");
    }

    // SW-07: 重新连接时保证状态轮询在跑（离线降级期间定时器本来就没停，这里只是幂等兜底）。
    private void StartStatusPolling()
    {
        _scopeOfflineNotified = false; // 新连接视为在线，别把上一轮的"离线已提示"带过来
        _statusTimer?.Start();
    }

    // P1-7：应用级取消令牌——关窗时先取消它，后台采样/监视循环据此退出；延时任务注册用。
    private readonly CancellationTokenSource _appLifetimeCts = new();

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // [12-19 审计修复] 托盘模式点 X 只是隐藏：WPF 的 Closing 是广播给所有处理器，e.Cancel=true
        // 不会阻止后面的 MainWindow_Closing 继续跑——不提前返回会把连接/令牌/定时器全清掉（隐藏即断连）。
        if (e.Cancel) return;
        // P1-7：先取消应用级令牌并停掉轮询/监视，再释放远程服务、关闭两路输出与设备连接。
        try { _appLifetimeCts.Cancel(); } catch { }
        _statusTimer?.Stop();
        // 单次监视任务在自身 finally 里 Dispose 自己的 CTS；这里只取消，避免在途循环用到已释放的 CTS。
        var singleWatch = _singleWatchCts;
        _singleWatchCts = null;
        try { singleWatch?.Cancel(); } catch { }
        StopRemoteStatusSampler();
        var remote = _remote;
        _remote = null;
        try { remote?.Dispose(); } catch { }

        // 关窗时默认关闭信号源两个通道的输出，避免无人值守时继续往被测板灌信号（P1-7：原来只关 CH1）。
        try
        {
            if (_dg?.IsOpen == true)
            {
                try { _dg.SetOutput(false, 1); } catch { }
                try { _dg.SetOutput(false, 2); } catch { }
                foreach (var g in _genCh) g.OutputOn = false;
                _dgOutputOn = false;
            }
        }
        catch
        {
            // 设备已断开时忽略；不能让关闭流程被异常打断。
        }

        // P1-7：解除静态存储告警订阅（Lambda 捕获 this，不解除会持有已关闭窗口）。
        JsonFileStore.Notice = null;
        // [12-19 审计修复] 退出时移除托盘图标（否则进程结束后图标残留到鼠标划过）。
        try { _trayIcon?.Dispose(); } catch { }
        _trayIcon = null;
        _dg?.Dispose();
        _spd?.Dispose(); // 电源 VXI-11 连接也要 destroy_link 收尾（设备单线程，残留 link 会卡死服务）
        _scope?.Dispose();
        _settings.Save();
    }

    private void Log(string message)
    {
        // [12-19 审计修复] 先切 UI 线程再写环形缓冲：原来后台线程先 TestLogAppend 一次，
        // BeginInvoke 回 UI 线程又调用 Log 再 Append 一次 → /logs 每条后台日志都是双份。
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Log(message));
            return;
        }
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        TestLogAppend(line);   // 测试后门 /logs 的环形缓冲（线程安全）
        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    private static string ComboText(ComboBox box)
    {
        return (box.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? box.Text ?? "";
    }

    private static void SetComboText(ComboBox box, string value)
    {
        foreach (var item in box.Items)
        {
            if (item is ComboBoxItem cbi &&
                string.Equals(cbi.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = cbi;
                return;
            }
        }
    }

    // ---------------- 采样模式：界面中文 / SCPI 令牌 双向映射 ----------------
    // 用户第 11 条：采样模式选项改中文。AcqCard.xaml 里 ComboBoxItem 的 Content 是中文，
    // 旧方案（JSON 里存的 "NORM"/"HRES"/"PEAK"/"AVER"）也必须能恢复和下发，所以映射
    // 同时认中文与旧令牌两套写法；新存方案一律存中文（CaptureCurrentAsPreset）。
    /// <summary>界面显示值（或旧 SCPI 短令牌）→ :ACQ:TYPE 全称。</summary>
    private static string AcqModeFull(string mode) => mode switch
    {
        "常规" or "NORM" => "NORMal",
        "高分辨率" or "HRES" => "HRESolution",
        "峰值检测" or "PEAK" => "PEAK",
        "平均" or "AVER" => "AVERages",
        _ => "NORMal"
    };

    /// <summary>方案数据值（可能来自旧版 SCPI 短令牌）→ 界面显示中文。</summary>
    private static string AcqModeDisplay(string? mode) => mode switch
    {
        "NORM" => "常规",
        "HRES" => "高分辨率",
        "PEAK" => "峰值检测",
        "AVER" => "平均",
        null or "" => "常规",
        _ => mode
    };

    // ---------------- 显示方式：YT / XY / 滚动 ↔ :TIMebase:MODE ----------------
    // 用户第 17 条：MSO5000 编程手册 2-174，:TIMebase:MODE {MAIN|XY|ROLL}，MAIN = YT（默认）。
    // 挂在采样卡「应用采样」一起下发、随「读取」回填；方案不存它（用户没要求持久化）。
    /// <summary>界面显示值 → :TIMebase:MODE 全称。</summary>
    private static string TimebaseModeFull(string display) => display switch
    {
        "XY" => "XY",
        "滚动" => "ROLL",
        _ => "MAIN"
    };

    /// <summary>:TIMebase:MODE? 回读值 → 界面显示（回读是全称 MAIN/XY/ROLL）。</summary>
    private static string TimebaseModeDisplay(string? token) => (token?.Trim().ToUpperInvariant()) switch
    {
        "XY" => "XY",
        "ROLL" => "滚动",
        _ => "YT"
    };

    private static double D(TextBox box, double fallback = 0)
    {
        return double.TryParse(box.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }

    // 数值+单位控件：Text 始终是基准单位的值，直接复用同一解析规则。
    private static double D(NumberUnitBox box, double fallback = 0)
    {
        return double.TryParse(box.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    }

    private static void SetBase(NumberUnitBox box, double value) => box.SetBaseValue(value);
    /// <summary>[12-19 用户要求] 发生器卡回填显示走紧凑舍入：在输入框标准宽度内尽量保留小数位（不撑宽卡片、不挤乱布局），
    /// Text/Value 真值保持完整精度，不影响应用/保存实际下发值。</summary>
    private static void SetGenDisplay(NumberUnitBox box, double value) => box.SetBaseValueCompact(value);

    private static bool TryNum(string? raw, out double value)
    {
        return double.TryParse((raw ?? string.Empty).Trim().Trim('"'), NumberStyles.Float,
            CultureInfo.InvariantCulture, out value) && Math.Abs(value) < 9e36;
    }

    // 设备可能回读 CHAN1 / CH1 / "CHAN1"，统一取通道号。
    private static string MathSourceChan(string raw)
    {
        foreach (var c in raw ?? string.Empty)
            if (c >= '1' && c <= '4') return "CHAN" + c;
        return "CHAN1";
    }

    // 触发源必须用长格式 CHAN1..CHAN4：实测 :TRIG:EDGE:SOUR CH1 返回 -100 Command err，
    // 源不会改变（所以界面上选了 CH1 但示波器没反应）。这里统一把 CHn / CHANn / 数字都归一成 CHANn。
    private static string ChanName(string raw)
    {
        foreach (var c in (raw ?? string.Empty).Trim())
            if (c >= '1' && c <= '4') return "CHAN" + c;
        return "CHAN1";
    }

    private static string MathSourceCombo(string raw)
    {
        foreach (var c in raw ?? string.Empty)
            if (c >= '1' && c <= '4') return "CH" + c;
        return "CH1";
    }

    // UI 用 + − × ÷ 符号，SCPI 用 ADD/SUBT/MULT/DIV；两种写法都能解析。
    private static string MathOp(string raw)
    {
        var s = (raw ?? string.Empty).Trim().ToUpperInvariant();
        if (s.Contains("+") || s.Contains("ADD")) return "ADD";
        if (s.Contains("−") || s.Contains("-") || s.Contains("SUB")) return "SUBT";
        if (s.Contains("×") || s.Contains("*") || s.Contains("MUL")) return "MULT";
        if (s.Contains("÷") || s.Contains("/") || s.Contains("DIV")) return "DIV";
        return "ADD";
    }

    private static string MathSymbol(string scpi) => MathOp(scpi) switch
    {
        "SUBT" => "−",
        "MULT" => "×",
        "DIV" => "÷",
        _ => "+"
    };

    private static string Inv(double value) => value.ToString("G12", CultureInfo.InvariantCulture);

    // 仪器回读多为 "2.0E-1" 这类科学计数法，界面显示改成普通小数
    private static string FmtNum(string raw)
    {
        raw = raw.Trim();
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
        {
            if (Math.Abs(v) > 9e36)
                return "无效值";
            var abs = Math.Abs(v);
            if (abs >= 0.001 && abs < 100000)
                return v.ToString("0.######", CultureInfo.InvariantCulture);
            return v.ToString("G6", CultureInfo.InvariantCulture);
        }
        return raw;
    }

    private static string FmtSeconds(double s)
    {
        var abs = Math.Abs(s);
        if (abs >= 1) return s.ToString("0.###", CultureInfo.InvariantCulture) + " s";
        if (abs >= 1e-3) return (s * 1e3).ToString("0.###", CultureInfo.InvariantCulture) + " ms";
        if (abs >= 1e-6) return (s * 1e6).ToString("0.###", CultureInfo.InvariantCulture) + " us";
        return (s * 1e9).ToString("0.###", CultureInfo.InvariantCulture) + " ns";
    }

    private ScopeClient RequireScope()
    {
        if (_scope?.IsConnected != true)
            throw new InvalidOperationException("示波器未连接（正在自动重试，稍等几秒或点【自动连接】）");
        return _scope;
    }

    private DgController RequireDg()
    {
        if (_dg?.IsOpen != true)
            throw new InvalidOperationException("信号发生器未连接");
        return _dg;
    }

    private async Task RunUiAsync(Func<Task> action, string? success = null)
    {
        try
        {
            await action();
            if (success != null)
                Log(success);
        }
        catch (Exception ex)
        {
            Log("错误: " + ex.Message);
            // 12-13 用户要求：传输类错误不许以英文原文弹窗（误报观感）。
            // ScopeClient 已在传输层做过"重连一次+重发"，能走到这里的是真断了 —— 给中文提示。
            MessageBox.Show(this, FriendlyError(ex), "ScopeWorkbench", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private Task OnUiAsync(Action action)
    {
        if (Dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.InvokeAsync(action).Task;
    }

    private Task<T> OnUiAsync<T>(Func<T> func)
    {
        if (Dispatcher.CheckAccess())
            return Task.FromResult(func());
        return Dispatcher.InvokeAsync(func).Task;
    }

    private Task OnUiTaskAsync(Func<Task> action)
    {
        if (Dispatcher.CheckAccess())
            return action();
        return Dispatcher.InvokeAsync(action).Task.Unwrap();
    }

    private Task<T> OnUiTaskAsync<T>(Func<Task<T>> func)
    {
        if (Dispatcher.CheckAccess())
            return func();
        return Dispatcher.InvokeAsync(func).Task.Unwrap();
    }

    /// <summary>把传输层英文原文（socket 10060/10054 等）翻译成一句可操作的中文，其余异常原样返回。</summary>
    private static string FriendlyError(Exception ex)
    {
        var msg = ex.Message ?? "";
        if (msg.Contains("transport connection") || msg.Contains("连接方") || msg.Contains("没有正确答复")
            || ex.InnerException is System.Net.Sockets.SocketException)
        {
            return "与设备的连接出现传输中断（长采集期间设备可能暂时不应答）。自动恢复失败，" +
                   "请点【连示波器】/【连信号源】重连。\n\n技术细节: " + msg;
        }
        return msg;
    }

    // 即发即忘的异步调用统一走这里：异常就地捕获并记日志，不往上冒。
    // 直接写 `_ = XxxAsync()` 时，内部 Task.Run 抛出的 socket 超时没人接收，
    // 会以 TaskScheduler.UnobservedTaskException 的形式落进 crash.log（12-11 日志里那 8 条就是这个）。
    private void Fire(Func<Task> action, string? context = null)
        => _ = FireCoreAsync(action, context);

    private async Task FireCoreAsync(Func<Task> action, string? context)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Log($"后台任务失败{(context == null ? "" : "（" + context + "）")}: {ex.Message}");
        }
    }

    private void UpdateHeader()
    {
        bool scopeOn = _scope?.IsConnected == true;
        bool dgOn = _dg?.IsOpen == true;
        ScopeDot.Fill = new SolidColorBrush(scopeOn ? OnlineDot : IdleDot);
        DgDot.Fill = new SolidColorBrush(dgOn ? OnlineDot : IdleDot);
        HeaderScopeText.Text = scopeOn ? "示波器在线" : "示波器 未连接";
        HeaderDgText.Text = dgOn ? "信号源在线" : "信号源 未连接";
        RemoteHeaderText.Text = _remote?.IsRunning == true ? "手机服务在线" : "手机服务 未启动";
        if (EspDot != null)
            EspDot.Fill = new SolidColorBrush(_espOnline ? OnlineDot : IdleDot);
        if (HeaderEspText != null)
        {
            HeaderEspText.Text = _espOnline ? "ESP 在线" : "ESP 未连接";
            HeaderEspText.ToolTip = _espOnline ? "已连接 " + _espHost : "未连接（可选设备，接上后点自动连接或在设备详情里扫描）";
        }
        ConnectMainButton.Content = scopeOn ? "重新自动连接" : "自动连接";
        HeaderScopeText.ToolTip = scopeOn ? "已连接 " + _scope!.Host : "未连接；点右侧按钮连接";
        HeaderDgText.ToolTip = dgOn ? "已连接 " + DgResourceBox.Text.Trim() : "未连接";
        RemoteHeaderText.ToolTip = RemoteUrlText.Text;

        ScopeRowDot.Fill = new SolidColorBrush(scopeOn ? OnlineDot : IdleDot);
        DgRowDot.Fill = new SolidColorBrush(dgOn ? OnlineDot : IdleDot);
        ScopeRowText.Text = scopeOn ? _scope!.Host : (string.IsNullOrWhiteSpace(ScopeIpBox.Text) ? "未连接" : ScopeIpBox.Text.Trim());
        DgRowText.Text = dgOn ? ShortVisa(DgResourceBox.Text) :
            (string.IsNullOrWhiteSpace(DgResourceBox.Text) ? "未连接" : ShortVisa(DgResourceBox.Text));
        ScopeRowText.ToolTip = ScopeRowText.Text;
        DgRowText.ToolTip = DgResourceBox.Text;

        // 电源行（2026-12-14 并入设备卡；状态灯与地址文本同步）
        bool powerOn = _spd is { IsConnected: true };
        DeviceCard.PowerRowDot.Fill = new SolidColorBrush(powerOn ? OnlineDot : IdleDot);
        DeviceCard.PowerRowText.Text = powerOn ? _spd!.Host
            : (string.IsNullOrWhiteSpace(DeviceCard.PowerIpBox.Text) ? "未连接" : DeviceCard.PowerIpBox.Text.Trim());
        DeviceCard.PowerRowText.ToolTip = DeviceCard.PowerRowText.Text;
        ApplyPowerConnectedUi(powerOn, powerOn ? _spd!.Idn : "未连接");
        // 顶部电源指示（用户要求：信号源与 ESP 之间）
        HeaderPowerDot.Fill = new SolidColorBrush(powerOn ? OnlineDot : IdleDot);
        HeaderPowerText.Text = powerOn ? "电源在线" : "电源 未连接";
        HeaderPowerText.ToolTip = powerOn ? "已连接 " + _spd!.Host : "未连接；点自动连接（会带上电源）或在设备连接卡点「连电源」";

        // 展开态：两个设备都连上后才收起细节；未连接时保持展开，按钮始终在第一行
        DeviceDetailPanel.Visibility = (scopeOn && dgOn) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string ShortVisa(string? visa)
    {
        var v = (visa ?? string.Empty).Trim();
        if (v.Length <= 22) return string.IsNullOrEmpty(v) ? "未连接" : v;
        return v.Substring(0, 20) + "…";
    }

    // ---------------- Device ----------------

    // ---------- 自动连接：示波器 + 信号源 + ESP ----------

    /// <summary>默认方案是否已在本会话自动应用过（用户 12-16：只在第一次点自动连接完成后应用，后续再点不再重置现场）。</summary>
    private bool _defaultPresetAutoApplied;

    private async void AutoConnect_Click(object sender, RoutedEventArgs e)
    {
        ConnectMainButton.IsEnabled = false;
        try
        {
            Log("自动连接：开始扫描仪器…");
            await AutoConnectAllAsync();
            // 2026-12-14 用户要求：仪器就绪后自动应用默认方案。
            // 2026-12-16 用户修订：只在第一次点「自动连接」完成后应用一次；后续再点只做重连，不再重置当前仪器/界面设置。
            if (_defaultPresetAutoApplied)
                Log("默认方案已自动应用过，本次重新连接不再重复应用（需要时请在方案组手动选择并应用）");
            else
                await ApplyDefaultPresetAfterStartupAsync();
        }
        catch (Exception ex)
        {
            Log("自动连接异常: " + ex.Message);
        }
        finally
        {
            ConnectMainButton.IsEnabled = true;
            UpdateHeader();
        }
    }

    private async Task AutoConnectAllAsync()
    {
        // 四件事并行，各自失败不影响其它（电源 2026-12-14 起纳入自动连接）。
        var scopeTask = AutoConnectScopeAsync();
        var dgTask = AutoConnectDgAsync();
        // 热点未开 → 先拉起用户 Misc 里的热点脚本（不阻塞等待 ps1 联网），再扫描 ESP
        await EnsureHotspotAsync();
        var espTask = AutoScanEspAsync();
        var powerTask = AutoConnectPowerAsync();
        await Task.WhenAll(scopeTask, dgTask, espTask, powerTask);
    }

    /// <summary>自动连接时的热点守卫（2026-12-16）：已有 192.168.137.x 热点网卡直接过；
    /// 否则启动 D:\Libraries\Misc\热点启动\startCheckMobileHotspot.vbs，最多等 20 s 看热点网卡出现
    /// （ps1 会先等系统联网，离线时等不到只记日志，不阻塞连接流程）。</summary>
    private async Task EnsureHotspotAsync()
    {
        try
        {
            if (HotspotLauncher.HotspotPresent)
            {
                Log("热点：已检测到 192.168.137.x 网段，无需开启");
                return;
            }
            if (!HotspotLauncher.TryLaunch(Log))
            {
                Log("热点：未能启动热点启动脚本（ESP 扫描可能找不到 192.168.137.x 网段）");
                return;
            }
            Log("热点：等待电脑热点网卡出现（最多 20 s；离线时脚本会先等联网）…");
            for (int i = 0; i < 20; i++)
            {
                await Task.Delay(1000);
                if (HotspotLauncher.HotspotPresent)
                {
                    Log("热点：已开启（检测到 192.168.137.x）");
                    return;
                }
            }
            Log("热点：20 s 内未检测到 192.168.137.x（脚本仍在后台等待联网；继续扫描现有连接）");
        }
        catch (Exception ex)
        {
            Log("热点检查异常（不影响其它设备）: " + ex.Message);
        }
    }

    /// <summary>心跳/探活异常摘要：超时统一写“超时”，AggregateException 取内层消息。</summary>
    private static string DescribeProbeError(Exception ex)
    {
        if (ex is AggregateException ae && ae.InnerException != null) return DescribeProbeError(ae.InnerException);
        if (ex is TimeoutException) return "等待应答超时";
        return $"{ex.GetType().Name}: {ex.Message}";
    }

    /// <summary>自动连接电源（设备连接卡里的 IP；VXI-11，见 SpdController）。失败只记日志。</summary>
    private async Task AutoConnectPowerAsync()
    {
        try
        {
            if (_spd?.IsConnected == true)
            {
                // 2026-12-16 用户要求：已连接的设备不能直接跳过，先发心跳（*IDN?）确认还活着。
                var probe = _spd;
                try
                {
                    await Task.Run(() => probe.Query("*IDN?")).WaitAsync(TimeSpan.FromMilliseconds(3000));
                    Log("电源已连接（心跳正常），跳过");
                    return;
                }
                catch (Exception ex)
                {
                    Log($"电源心跳无应答（{DescribeProbeError(ex)}），连接已失效，重新连接…");
                    try { probe.Dispose(); } catch { }
                    if (ReferenceEquals(_spd, probe))
                    {
                        _spd = null;
                        ResetPowerPollBaseline();
                        await OnUiAsync(UpdateHeader);
                    }
                }
            }
            var host = await OnUiAsync(() => DeviceCard.PowerIpBox.Text.Trim());
            if (string.IsNullOrWhiteSpace(host))
            {
                Log("电源跳过：设备连接卡未配置电源 IP");
                return;
            }
            Log($"自动连接电源（{host}，VXI-11）…");
            var spd = new SpdController();
            bool swapped = false;
            try
            {
                await Task.Run(() => spd.Connect(host));
                var old = _spd;
                _spd = spd;
                ResetPowerPollBaseline();
                swapped = true;
                old?.Dispose();
                await OnUiAsync(() =>
                {
                    DeviceCard.PowerIpBox.Text = spd.Host;
                    UpdateHeader();
                });
                _settings.PowerHost = spd.Host;
                _settings.Save();
                Log("电源已连接: " + spd.Idn);
                await RefreshPowerMeasCoreAsync(); // 回读 SYST:STAT? 同步输出/模式
            }
            catch
            {
                if (!swapped) spd.Dispose();
                await OnUiAsync(UpdateHeader);
                throw;
            }
        }
        catch (Exception ex)
        {
            Log("电源连接失败（不影响其它设备）: " + ex.Message);
        }
    }

    private async Task AutoConnectScopeAsync()
    {
        try
        {
            if (_scope?.IsConnected == true)
            {
                // 2026-12-16 用户要求：已连接的示波器先发心跳（*IDN?）确认还活着，不再盲目跳过。
                var probe = _scope;
                try
                {
                    await Task.Run(() => probe.Query("*IDN?", 1500)).WaitAsync(TimeSpan.FromMilliseconds(2500));
                    Log("示波器已连接（心跳正常），跳过");
                    return;
                }
                catch (Exception ex)
                {
                    Log($"示波器心跳无应答（{DescribeProbeError(ex)}），连接已失效，重新连接…");
                    try { probe.Dispose(); } catch { }
                    if (ReferenceEquals(_scope, probe))
                    {
                        _scope = null;
                        await OnUiAsync(UpdateHeader);
                    }
                }
            }
            var candidates = new List<string>();
            var configured = await OnUiAsync(() => ScopeIpBox.Text.Trim());
            if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured);
            // APIPA 常见地址优先试，避免一上来就全网段 6 万地址扫描。
            foreach (var ip in new[] { "169.254.196.3", "169.254.10.201", "169.254.94.201", "169.254.130.253" })
                if (!candidates.Contains(ip)) candidates.Add(ip);

            foreach (var ip in candidates)
            {
                var client = new ScopeClient();
                bool swapped = false;
                try
                {
                    await Task.Run(() => client.Connect(ip, 5555, 1200));
                    var idn = await Task.Run(() => client.Query("*IDN?"));
                    var old = _scope;
                    _scope = client;
                    swapped = true;
                    old?.Dispose();
                    await OnUiAsync(() =>
                    {
                        ScopeIpBox.Text = ip;
                        ScopeInfoText.Text = idn;
                        UpdateHeader();
                    });
                    _settings.ScopeHost = ip;
                    _settings.Save();
                    Log("示波器已连接: " + idn);
                    await ReadChannelsCoreAsync();
                    await ReadScopeStatusCoreAsync();
                    await ReadMathCoreAsync();
                    await OnUiAsync(StartStatusPolling); // SW-07: 之前因心跳失败停掉的轮询，重新连上后要恢复
                    return;
                }
                catch
                {
                    if (!swapped) client.Dispose();
                    // 试下一个候选地址
                }
            }

            Log("候选地址均失败，开始扫描 APIPA 网段（可能需十几秒）…");
            var list = await Task.Run(() => DeviceDiscovery.FindScopesAsync(new Progress<string>(Log)));
            if (list.Count == 0)
            {
                await OnUiAsync(UpdateHeader);
                Log("未发现示波器，请确认网线连接或在设置里填 IP");
                return;
            }
            var fresh = new ScopeClient();
            bool freshSwapped = false;
            try
            {
                await Task.Run(() => fresh.Connect(list[0].Host));
                var old = _scope;
                _scope = fresh;
                freshSwapped = true;
                old?.Dispose();
                await OnUiAsync(() =>
                {
                    ScopeIpBox.Text = list[0].Host;
                    ScopeInfoText.Text = list[0].Idn;
                    UpdateHeader();
                });
                _settings.ScopeHost = list[0].Host;
                _settings.Save();
                Log("示波器已连接: " + list[0].Idn);
                await ReadChannelsCoreAsync();
                await ReadScopeStatusCoreAsync();
                await ReadMathCoreAsync();
                await OnUiAsync(StartStatusPolling); // SW-07: 扫描连上后同样恢复状态轮询
                // 连上后同步一次统计开关状态，避免界面显示「打开统计」而仪器其实开着（状态不同步）。
                try { await ReadStatisticsCoreAsync(); } catch { }
            }
            catch
            {
                if (!freshSwapped) fresh.Dispose();
                await OnUiAsync(UpdateHeader);
                throw;
            }
        }
        catch (Exception ex)
        {
            Log("示波器自动连接失败: " + ex.Message);
        }
    }

    private async Task AutoConnectDgAsync()
    {
        try
        {
            if (_dg?.IsOpen == true)
            {
                // 2026-12-16 用户要求：已连接的信号源先发心跳（*IDN?）确认还活着；LAN 断线后 IsOpen 仍为 true，
                // 不探活就会一直「已连接，跳过」后面写命令才报“远程主机强迫关闭连接”。
                var probe = _dg;
                try
                {
                    await Task.Run(() => probe.Query("*IDN?")).WaitAsync(TimeSpan.FromMilliseconds(4500));
                    Log("信号源已连接（心跳正常），跳过");
                    return;
                }
                catch (Exception ex)
                {
                    Log($"信号源心跳无应答（{DescribeProbeError(ex)}），连接已失效，重新连接…");
                    try { probe.Dispose(); } catch { }
                    if (ReferenceEquals(_dg, probe))
                    {
                        _dg = null;
                        ResetDgPollBaseline();
                        await OnUiAsync(UpdateHeader);
                    }
                }
            }
            var resources = new List<string>();
            var configured = await OnUiAsync(() => DgResourceBox.Text.Trim());
            if (!string.IsNullOrWhiteSpace(configured)) resources.Add(configured);
            var found = await Task.Run(() => DgController.FindDgResources());
            foreach (var r in found)
                if (!resources.Contains(r)) resources.Add(r);
            if (!resources.Contains(DgController.DefaultResource)) resources.Add(DgController.DefaultResource);

            foreach (var res in resources)
            {
                var dg = new DgController();
                bool swapped = false;
                try
                {
                    await Task.Run(() => dg.Open(res));
                    var old = _dg;
                    _dg = dg;
                    ResetDgPollBaseline();
                    swapped = true;
                    old?.Dispose();
                    await OnUiAsync(() =>
                    {
                        DgResourceBox.Text = _dg.Resource;
                        DgInfoText.Text = _dg.Idn;
                        UpdateHeader();
                    });
                    _settings.DgResource = _dg.Resource;
                    _settings.Save();
                    Log("信号源已连接: " + _dg.Idn);
                    await ReadDgStatusCoreAsync();
                    return;
                }
                catch (Exception ex)
                {
                    if (!swapped) dg.Dispose();
                    // 记录每个资源的失败原因（驱动占用/未绑定常见），否则只剩一句“未找到”没法排查。
                    Log($"信号源尝试失败 [{ShortVisa(res)}]: {ex.Message}");
                }
            }

            // 网线回退（2026-12-14）：USB 全失败后扫 LAN:5555 找 DG（信号发生器改网线接入的常见场景）。
            Log("USB 未成功，尝试网线扫描信号发生器…");
            var dgLan = await DeviceDiscovery.FindDgLanAsync(new Progress<string>(Log));
            if (dgLan.Count > 0)
            {
                var lanRes = $"TCPIP::{dgLan[0].Host}::{DgController.LanPort}::SOCKET";
                var dg2 = new DgController();
                bool swapped2 = false;
                try
                {
                    await Task.Run(() => dg2.Open(lanRes));
                    var old = _dg;
                    _dg = dg2;
                    ResetDgPollBaseline();
                    swapped2 = true;
                    old?.Dispose();
                    await OnUiAsync(() =>
                    {
                        DgResourceBox.Text = _dg.Resource;
                        DgInfoText.Text = _dg.Idn;
                        UpdateHeader();
                    });
                    _settings.DgResource = _dg.Resource;
                    _settings.Save();
                    Log("信号源已连接(网线): " + _dg.Idn);
                    await ReadDgStatusCoreAsync();
                    return;
                }
                catch
                {
                    if (!swapped2) dg2.Dispose();
                    await OnUiAsync(UpdateHeader);
                    throw;
                }
            }
            await OnUiAsync(UpdateHeader);
            Log("信号源未连接：所有候选资源均打开失败，请检查 USB 线/VISA 驱动绑定，或网线接入后点「扫网线」");
        }
        catch (Exception ex)
        {
            Log("信号源自动连接失败: " + ex.Message);
        }
    }

    private async Task AutoScanEspAsync()
    {
        try
        {
            var hot = DeviceDiscovery.GetHotspotAddress();
            if (hot == null)
            {
                Log("ESP 扫描跳过：未检测到 192.168.137.x 热点网段");
                await OnUiAsync(MarkEspOffline);
                return;
            }
            Log("扫描 ESP8266（192.168.137.0/24:8080）…");
            var list = await Task.Run(() => DeviceDiscovery.FindEspAsync(new Progress<string>(Log)));
            if (list.Count == 0)
            {
                Log("未发现 ESP8266（可选设备，不影响主流程）");
                await OnUiAsync(MarkEspOffline);
                return;
            }
            _settings.EspHost = list[0];
            _settings.Save();
            await OnUiAsync(() =>
            {
                EspIpBox.Text = list[0];
                MarkEspOnline(list[0]);
            });
            Log($"发现 ESP8266: {list[0]}");
        }
        catch (Exception ex)
        {
            Log("ESP 扫描失败: " + ex.Message);
        }
    }

    // P1-8：设备连接/替换的防重入闸门（同一时刻只允许一个连接流程）。
    private readonly SemaphoreSlim _connectGate = new(1, 1);

    private async void ConnectScope_Click(object sender, RoutedEventArgs e)
    {
        if (!await _connectGate.WaitAsync(0)) { Log("设备连接正在进行中，请稍候"); return; }
        try
        {
            await RunUiAsync(async () =>
            {
                var ip = ScopeIpBox.Text.Trim();
                // P1-8：先连新连接，成功后再替换/释放旧连接；失败时旧连接和界面状态保持不变。
                var client = new ScopeClient();
                bool swapped = false;
                try
                {
                    await Task.Run(() => client.Connect(ip));
                    var idn = await Task.Run(() => client.Query("*IDN?"));
                    var old = _scope;
                    _scope = client;
                    swapped = true;
                    old?.Dispose();
                    ScopeInfoText.Text = idn;
                    _settings.ScopeHost = ip;
                    _settings.Save();
                    UpdateHeader();
                    Log("示波器已连接: " + idn);
                    await ReadChannelsCoreAsync();
                    await ReadScopeStatusCoreAsync();
                    await ReadMathCoreAsync();
                    StartStatusPolling(); // SW-07: 手动连接成功也要恢复（心跳判离线会停掉轮询）
                }
                catch
                {
                    if (!swapped) client.Dispose();
                    UpdateHeader(); // P1-8：失败也要刷新头栏/卡片连接态
                    throw;
                }
            });
        }
        finally { _connectGate.Release(); }
    }

    private async void DiscoverScopes_Click(object sender, RoutedEventArgs e)
    {
        if (!await _connectGate.WaitAsync(0)) { Log("设备连接正在进行中，请稍候"); return; }
        try
        {
            await RunUiAsync(async () =>
            {
                Log("开始扫描示波器，APIPA 网段较大，可能需要十几秒…");
                var progress = new Progress<string>(Log);
                var list = await Task.Run(() => DeviceDiscovery.FindScopesAsync(progress));
                if (list.Count == 0)
                {
                    Log("未发现示波器");
                    return;
                }
                ScopeIpBox.Text = list[0].Host;
                ScopeInfoText.Text = OneLine(string.Join("；", list.Select(x => $"{x.Host}  {x.Idn}")), 120);
                Log($"发现 {list.Count} 台示波器，已填入 {list[0].Host}");
                var client = new ScopeClient();
                bool swapped = false;
                try
                {
                    await Task.Run(() => client.Connect(list[0].Host));
                    var old = _scope;
                    _scope = client;
                    swapped = true;
                    old?.Dispose();
                    UpdateHeader();
                    await ReadChannelsCoreAsync();
                    await ReadScopeStatusCoreAsync();
                    await ReadMathCoreAsync();
                    StartStatusPolling(); // SW-07: 扫描后连接同样恢复状态轮询
                }
                catch
                {
                    if (!swapped) client.Dispose();
                    UpdateHeader();
                    throw;
                }
            });
        }
        finally { _connectGate.Release(); }
    }

    private async void ReadScopeStatus_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(ReadScopeStatusCoreAsync);
    }

    private async Task ReadScopeStatusCoreAsync()
    {
        var scope = RequireScope();
        var status = await Task.Run(() => scope.Query(":TRIG:STAT?"));
        var tb = await Task.Run(() => scope.Query(":TIM:SCAL?"));
        var sweep = await Task.Run(() => scope.Query(":TRIG:SWE?"));
        await OnUiAsync(() =>
        {
            TimebaseBox.SetBaseValue(TryNum(tb, out var sec) ? sec : 0);
            TimebaseStatusText.Text = $"状态 {status} / {sweep}";
            SetTriggerPolled($"触发状态: {status}");
            UpdateRunStopUi(status);
            ScopeInfoText.Text = $"已连接 {scope.Host}";
        });
        Log($"示波器状态: {status}, 时基 {tb} s/div, {sweep}");
    }

    private async void ConnectDg_Click(object sender, RoutedEventArgs e)
    {
        if (!await _connectGate.WaitAsync(0)) { Log("设备连接正在进行中，请稍候"); return; }
        try
        {
            await RunUiAsync(async () =>
            {
                // P1-8：新连接打开成功后再替换旧连接；失败时不破坏现有连接并刷新界面状态。
                var dgResource = DgResourceBox.Text.Trim();
                var dg = new DgController();
                bool swapped = false;
                try
                {
                    await Task.Run(() => dg.Open(dgResource));
                    var old = _dg;
                    _dg = dg;
                    ResetDgPollBaseline();
                    swapped = true;
                    old?.Dispose();
                    DgResourceBox.Text = _dg.Resource;
                    DgInfoText.Text = _dg.Idn;
                    _settings.DgResource = _dg.Resource;
                    _settings.Save();
                    UpdateHeader();
                    Log("信号源已连接: " + _dg.Idn);
                    await ReadDgStatusCoreAsync();
                }
                catch
                {
                    if (!swapped) dg.Dispose();
                    UpdateHeader();
                    throw;
                }
            });
        }
        finally { _connectGate.Release(); }
    }

    // ---------------- 电源控制卡（2026-12-14，SPD3303X-E / VXI-11） ----------------

    private SpdController RequirePower()
    {
        if (_spd is not { IsConnected: true })
            throw new InvalidOperationException("电源未连接，请先在设备连接卡点「连电源」");
        return _spd;
    }

    private async void ConnectPower_Click(object sender, RoutedEventArgs e)
    {
        if (!await _connectGate.WaitAsync(0)) { Log("设备连接正在进行中，请稍候"); return; }
        try
        {
            await RunUiAsync(async () =>
            {
                // P1-8：先连新连接，成功后再替换/释放旧连接；失败时旧连接保持。
                var host = DeviceCard.PowerIpBox.Text.Trim();
                if (host.Length == 0)
                    throw new InvalidOperationException("请先在设备连接卡填写电源 IP 地址");
                var spd = new SpdController();
                bool swapped = false;
                try
                {
                    // Connect 内部：portmap 探测(失败回落9009) → create_link → *IDN? 验活
                    await Task.Run(() => spd.Connect(host));
                    var old = _spd;
                    _spd = spd;
                    ResetPowerPollBaseline();
                    swapped = true;
                    old?.Dispose();
                    DeviceCard.PowerIpBox.Text = spd.Host;
                    _settings.PowerHost = spd.Host;
                    _settings.Save();
                    Log("电源已连接: " + spd.Idn);
                    UpdateHeader();
                    await RefreshPowerMeasCoreAsync(); // 顺带回读 SYST:STAT? 同步输出/模式状态
                }
                catch
                {
                    if (!swapped) spd.Dispose();
                    UpdateHeader();
                    throw;
                }
            });
        }
        finally { _connectGate.Release(); }
    }

    /// <summary>电源卡 chip/信息行的连接态显示（连接态变更时调用）。</summary>
    private void ApplyPowerConnectedUi(bool connected, string info)
    {
        PowerCard.PowerDot.Fill = new SolidColorBrush(connected ? OnlineDot : IdleDot);
        PowerCard.PowerStatusText.Text = connected ? "已连接" : "未连接";
        PowerCard.PowerStatusText.ToolTip = info;
        DeviceCard.PowerInfoText.Text = connected ? info : "电源未连接";
        // CH3 行已移除（2026-12-14）：本机固件不实现 CH3 远程开关（1.01.01.02.03 起才有），
        // timer 也只作用于 CH1/CH2。旧固件时提示一次，避免用户在面板外找 CH3 控制。
        if (connected && _spd is { } s && !s.SupportsCh3Output && !_powerCh3Warned)
        {
            _powerCh3Warned = true;
            Log("电源固件不支持 CH3 远程开关（<1.01.01.02.03），CH3 请用面板 On/Off 键");
        }
    }

    /// <summary>
    /// 输出按键的显示同步（发生器 ApplyDgOutputState 同款写法）：
    /// 开启=红描边「关闭输出」、关闭=绿描边「开启输出」。
    /// </summary>
    private void ApplyPowerOutState(int channel, bool on)
    {
        Button b = channel switch
        {
            1 => PowerCard.PowerOut1Button,
            _ => PowerCard.PowerOut2Button,
        };
        b.Content = on ? "关闭输出" : "开启输出";
        try
        {
            b.Style = (Style)FindResource(on ? "DangerOutlineButton" : "GoodOutlineButton");
        }
        catch
        {
            // 资源缺失时保留当前样式，避免影响设备操作。
        }
    }

    /// <summary>
    /// 用 SYST:STAT? 回读值同步界面：CH1/CH2 输出（bit4/5）、跟踪模式（bit2-3）。
    /// 寄存器读不到时保持现状不误判。
    /// 只能在 UI 线程调用（会改控件），寄存器由调用方在后台线程读取。
    /// </summary>
    private void SyncPowerStatusUi(int? stat)
    {
        if (stat is int s)
        {
            _powerOut[0] = (s & 0x10) != 0;
            _powerOut[1] = (s & 0x20) != 0;
            ApplyPowerOutState(1, _powerOut[0] == true);
            ApplyPowerOutState(2, _powerOut[1] == true);
            int mode = s & 0x0C;
            int track = mode == 0x04 ? 0 : mode == 0x0C ? 1 : mode == 0x08 ? 2 : _powerTrack;
            if (track != _powerTrack)
            {
                _powerTrack = track;
                PowerCard.PowerTrackBox.SelectedIndex = track;
                ApplyPowerTrackLimits(track);
            }
        }
    }

    /// <summary>
    /// 按跟踪模式调整数值框上限与 CH2 可用性。
    /// 串联：CH1:VOLT 为两路之和（0~64V）；并联：CH1:CURR 为两路之和（0~6A）。
    /// 设备对越界值不报错而是自行钳制，UI 先夹住，避免"设了没生效"的疑惑。
    /// 串联/并联下两路输出联动（实测寄存器 bit4+bit5 同置位），CH2 输出开关一并禁用
    /// （2026-12-14 用户要求；并联与串联机制相同，一并禁用避免误操作）。
    /// </summary>
    private void ApplyPowerTrackLimits(int track)
    {
        PowerCard.PowerV1Box.Maximum = track == 1 ? 64 : 32;
        PowerCard.PowerI1Box.Maximum = track == 2 ? 6 : 3;
        bool ch2Independent = track == 0;
        PowerCard.PowerV2Box.IsEnabled = ch2Independent;
        PowerCard.PowerI2Box.IsEnabled = ch2Independent;
        PowerCard.PowerOut2Button.IsEnabled = ch2Independent;
        PowerCard.PowerTrackHint.Text = track switch
        {
            1 => "串联：总电压/电流由 CH1 控制（V 最高 64V），输出开关随 CH1",
            2 => "并联：总电流由 CH1 控制（最高 6A），输出开关随 CH1",
            _ => "两路独立控制",
        };
    }

    /// <summary>把电源“写入+回读校验”的结果显式显示在卡片和状态 tooltip 上。</summary>
    private void SetPowerVerificationState(string? error)
    {
        if (_spd is not { IsConnected: true } spd)
            return;

        if (string.IsNullOrWhiteSpace(error))
        {
            PowerCard.PowerStatusText.Text = "已连接";
            PowerCard.PowerStatusText.ToolTip = spd.Idn;
            DeviceCard.PowerInfoText.Text = spd.Idn;
            DeviceCard.PowerInfoText.ToolTip = spd.Idn;
        }
        else
        {
            PowerCard.PowerStatusText.Text = "校验失败";
            PowerCard.PowerStatusText.ToolTip = error;
            DeviceCard.PowerInfoText.Text = "电源设定失败: " + error;
            DeviceCard.PowerInfoText.ToolTip = error;
        }
    }

    private async void PowerTrack_Changed(object sender, SelectionChangedEventArgs e)
    {
        var box = (ComboBox)sender;
        int want = box.SelectedIndex;
        if (want == _powerTrack)
            return; // 初始触发或失败回弹，不是用户切换
        BeginPowerOp();   // 切模式期间实机同步轮询让路
        try
        {
            await RunUiAsync(async () =>
            {
                var spd = RequirePower();
                await Task.Run(() =>
                {
                    // 切模式前先关两路输出：串联/并联下两路联动，带输出切换不安全
                    spd.SetOutput(1, false);
                    spd.SetOutput(2, false);
                    spd.SetTrack(want);
                });
                _powerTrack = want;
                _powerOut[0] = false;
                _powerOut[1] = false;
                ApplyPowerOutState(1, false);
                ApplyPowerOutState(2, false);
                ApplyPowerTrackLimits(want);
                Log($"电源模式: {ComboText(box)}（输出已关闭）");
            });
        }
        finally { EndPowerOp(); }
        // RunUiAsync 吞异常：以 _powerTrack 是否更新为准回弹下拉框
        if (box.SelectedIndex != _powerTrack)
            box.SelectedIndex = _powerTrack;
    }

    /// <summary>
    /// 电源「应用」（发生器同款）：把数值框的值统一下发。
    /// 分开模式发 CH1+CH2；串联/并联只发 CH1（两路由设备联动）。
    /// 下发后回读设定值写日志确认（CH{n}:VOLT?/CURR? 前缀式回读，真机实测可用；
    /// 后缀式 VOLT? CH2 会忽略通道返回当前通道值，已在 2026-12-15 修正）。
    /// </summary>
    /// <summary>
    /// 电源「应用」核心（「应用」按钮与 CH1/CH2 输出键共用；2026-12-14 用户要求：
    /// 没开输出时调好的参数，点「开启输出」要直接按新参数输出——开输出前先走一遍应用）。
    /// 校验失败/下发失败返回 false（调用方据此决定是否继续开输出），错误只进日志不弹模态框。
    /// </summary>
    // P1-9：设备操作统一 busy 闸门（方案/信号源/电源的「应用」互斥，不允许并发下发）。
    private readonly SemaphoreSlim _deviceOpGate = new(1, 1);

    private async Task<bool> ApplyPowerCoreAsync()
    {
        if (!await _deviceOpGate.WaitAsync(0))
        {
            Log("设备操作进行中，请稍候再应用电源");
            return false;
        }
        try
        {
        BeginPowerOp();   // 应用期间实机同步轮询让路 + 基线作废（完成后安静重建）
        PowerCard.PowerV1Box.Commit();
        PowerCard.PowerI1Box.Commit();
        PowerCard.PowerV2Box.Commit();
        PowerCard.PowerI2Box.Commit();
        if (!PowerCard.PowerV1Box.IsValid || !PowerCard.PowerI1Box.IsValid
            || (_powerTrack == 0 && (!PowerCard.PowerV2Box.IsValid || !PowerCard.PowerI2Box.IsValid)))
        {
            Log("电源设定值越界（框已标红），请修正后再应用");
            return false;
        }
        double v1 = PowerCard.PowerV1Box.BaseValue();
        double i1 = PowerCard.PowerI1Box.BaseValue();
        double v2 = PowerCard.PowerV2Box.BaseValue();
        double i2 = PowerCard.PowerI2Box.BaseValue();
        int track = _powerTrack;
        try
        {
            var spd = RequirePower();
            var applied = await Task.Run(() =>
            {
                var list = new List<SpdSettingReadback>
                {
                    spd.ApplyVoltageCurrentVerified(1, v1, i1),
                };
                if (track == 0)
                {
                    list.Add(spd.ApplyVoltageCurrentVerified(2, v2, i2));
                }
                return list;
            });
            if (track == 0)
            {
                var r1 = applied[0];
                var r2 = applied[1];
                Log($"电源已应用并校验: CH1 电压 {v1:0.###} V（回读 {r1.Voltage:0.###} V）、电流 {i1:0.###} A（回读 {r1.Current:0.###} A）；" +
                    $"CH2 电压 {v2:0.###} V（回读 {r2.Voltage:0.###} V）、电流 {i2:0.###} A（回读 {r2.Current:0.###} A）");
            }
            else
            {
                var r1 = applied[0];
                Log($"电源已应用并校验: CH1 电压 {v1:0.###} V（回读 {r1.Voltage:0.###} V）、电流 {i1:0.###} A（回读 {r1.Current:0.###} A）" +
                    $"（{(_powerTrack == 1 ? "串联" : "并联")}模式下两路联动）");
            }
            SetPowerVerificationState(null);
            return true;
        }
        catch (Exception ex)
        {
            SetPowerVerificationState(ex.Message);
            Log("电源应用失败: " + ex.Message);
            return false;
        }
        }
        finally
        {
            EndPowerOp();
            _deviceOpGate.Release();
        }
    }

    private async void ApplyPower_Click(object sender, RoutedEventArgs e)
        => await ApplyPowerCoreAsync();

    /// <summary>电源「读取」（发生器同款）：回读设备设定值填回数值框。</summary>
    private async void ReadPower_Click(object sender, RoutedEventArgs e)
    {
        BeginPowerOp();   // 读取期间实机同步轮询让路（避免同时回填同一批数值框）
        try
        {
            await RunUiAsync(async () =>
            {
                var spd = RequirePower();
                var v1 = await Task.Run(() => spd.QueryVoltageSetting(1));
                var i1 = await Task.Run(() => spd.QueryCurrentSetting(1));
                var v2 = await Task.Run(() => spd.QueryVoltageSetting(2));
                var i2 = await Task.Run(() => spd.QueryCurrentSetting(2));
                SetPowerBox(PowerCard.PowerV1Box, v1);
                SetPowerBox(PowerCard.PowerI1Box, i1);
                SetPowerBox(PowerCard.PowerV2Box, v2);
                SetPowerBox(PowerCard.PowerI2Box, i2);
                Log($"电源设定读取: CH1 {v1} V / {i1} A，CH2 {v2} V / {i2} A");
            });
        }
        finally { EndPowerOp(); }
    }

    /// <summary>把设备回读文本（如 "3.30"）安全填进 NumberUnitBox；解析失败填 0。</summary>
    private static void SetPowerBox(Controls.NumberUnitBox box, string text)
    {
        var s = (text ?? "").Trim();
        if (double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v))
            box.SetBaseValue(v);
        else
            box.SetBaseValue(0);
    }

    /// <summary>
    /// 电源输出按键（发生器同款：普通 Button + 内容/样式切换）。
    /// 与发生器一样以字段记录最近状态决定目标值；CH1/CH2 状态可回读，刷新实测时校正。
    /// </summary>
    private async void PowerOutButton_Click(object sender, RoutedEventArgs e)
    {
        int ch = ReferenceEquals(sender, PowerCard.PowerOut1Button) ? 1 : 2;
        bool turnOn = _powerOut[ch - 1] != true;
        BeginPowerOp();   // 输出切换（含先应用）期间实机同步轮询让路
        try
        {
            await RunUiAsync(async () =>
            {
                var spd = RequirePower();
                if (turnOn)
                {
                    // 2026-12-14 用户要求：没开输出时调好的参数，点「开启输出」直接按新参数输出——
                    // 先走一遍与「应用」完全相同的下发流程，失败则不打开输出。
                    bool applied = await ApplyPowerCoreAsync();
                    if (!applied)
                    {
                        Log("电源参数未生效，已取消本次开启输出");
                        return;
                    }
                }
                try
                {
                    await Task.Run(() => spd.SetOutput(ch, turnOn));
                    _powerOut[ch - 1] = turnOn;
                    ApplyPowerOutState(ch, turnOn);
                    SetPowerVerificationState(null);
                    Log($"电源 CH{ch} 输出 {(turnOn ? "ON（已先应用当前参数）" : "OFF")}");
                }
                catch (Exception ex)
                {
                    SetPowerVerificationState(ex.Message);
                    throw;
                }
            });
        }
        finally { EndPowerOp(); }
    }

    private async void RefreshPowerMeas_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(RefreshPowerMeasCoreAsync);
    }

    private async Task RefreshPowerMeasCoreAsync()
    {
        BeginPowerOp();   // 电源用户操作进行中：实机同步轮询让路（并让在途结果作废）
        try
        {
            var spd = RequirePower();
            // 6 次串行查询 + 1 次状态寄存器（设备单线程）；实测每次 ~30ms，总量 <0.5s
            var v1 = await Task.Run(() => spd.Measure('V', 1));
            var i1 = await Task.Run(() => spd.Measure('I', 1));
            var p1 = await Task.Run(() => spd.Measure('P', 1));
            var v2 = await Task.Run(() => spd.Measure('V', 2));
            var i2 = await Task.Run(() => spd.Measure('I', 2));
            var p2 = await Task.Run(() => spd.Measure('P', 2));
            await OnUiAsync(() =>
            {
                PowerCard.PowerMeasText.Text = $"CH1 {v1}V {i1}A {p1}W   CH2 {v2}V {i2}A {p2}W";
                PowerCard.PowerMeasText.ToolTip = PowerCard.PowerMeasText.Text;
            });
            // SYST:STAT? 回读：同步 CH1/CH2 输出与跟踪模式（未文档化寄存器，见 SpdController 位图注释）
            int? stat = await Task.Run(() => spd.QueryStatus());
            Log(stat is int s
                ? $"电源状态同步: SYST:STAT? = 0x{s:X2}（CH1 {((s & 0x10) != 0 ? "ON" : "OFF")} / CH2 {((s & 0x20) != 0 ? "ON" : "OFF")}）"
                : "电源状态回读: SYST:STAT? 无应答，保持界面现状");
            await OnUiAsync(() => SyncPowerStatusUi(stat));
        }
        finally { EndPowerOp(); }
    }

    // ---------------- 电源实机同步（2026-12-16 用户要求：电源状态也实时回读实机状态，和信号发生器一样） ----------------

    /// <summary>换/连到新电源时清掉实机同步基线（新设备第一次轮询只建基线，不报「实机变化」）。</summary>
    private void ResetPowerPollBaseline()
    {
        _powerLastHw = null;
        _powerHwEpoch++;
        _powerPollFailCount = 0;
    }

    /// <summary>电源用户操作开始：轮询让路 + 基线作废（操作完成后下一轮安静重建基线，不误报「实机变化」）。可嵌套。</summary>
    private void BeginPowerOp()
    {
        _powerOpDepth++;
        _powerLastHw = null;
        _powerHwEpoch++;
    }

    private void EndPowerOp()
    {
        if (_powerOpDepth > 0) _powerOpDepth--;
    }

    /// <summary>「实机同步」开关（电源卡复选框）：持久化到 settings.json，默认开。</summary>
    private void PowerLiveSync_Toggled(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        bool on = PowerCard.PowerLiveSyncCheck.IsChecked == true;
        if (_settings.PowerLiveSync == on) return;   // Loaded 里按配置回写勾选框时的同值触发不重复处理
        _settings.PowerLiveSync = on;
        _settings.Save();
        Log(on
            ? "电源实机同步：已开启（每 1.5 秒自动回读设定/输出/模式并刷新实测电压电流功率；面板手动改动时软件自动跟上）"
            : "电源实机同步：已关闭（只在点「读取」/「刷新」/「应用」时回读电源）");
    }

    /// <summary>一次后台读取（11 条查询，SpdController 内部锁保证单条原子）：设定 V/I 两路 + SYST:STAT? + 六项实测。</summary>
    private static PowerReading ReadPowerSnapshot(SpdController spd)
    {
        static double Set(string? text) => SpdController.TryParseSetting(text, out var v) ? v : double.NaN;
        double v1 = Set(spd.QueryVoltageSetting(1));
        double i1 = Set(spd.QueryCurrentSetting(1));
        double v2 = Set(spd.QueryVoltageSetting(2));
        double i2 = Set(spd.QueryCurrentSetting(2));
        int? stat = spd.QueryStatus();
        string mv1 = (spd.Measure('V', 1) ?? "").Trim();
        string mi1 = (spd.Measure('I', 1) ?? "").Trim();
        string mp1 = (spd.Measure('P', 1) ?? "").Trim();
        string mv2 = (spd.Measure('V', 2) ?? "").Trim();
        string mi2 = (spd.Measure('I', 2) ?? "").Trim();
        string mp2 = (spd.Measure('P', 2) ?? "").Trim();
        return new PowerReading(v1, i1, v2, i2, stat, mv1, mi1, mp1, mv2, mi2, mp2);
    }

    /// <summary>
    /// 电源实机同步轮询（随 1.5 s 状态定时器一起跑）：回读设定/输出/跟踪模式并刷新实测行；
    /// 面板上手动改电压/电流/输出/模式时软件卡片读数自动跟上（只读不写电源）。
    /// </summary>
    /// <remarks>
    /// 不占设备闸门：用户操作（应用/输出切换/切模式/读取/刷新/方案，闸门或 _powerOpDepth）在进行时整轮跳过；
    /// 在途轮询结果若跨过 _powerHwEpoch（操作开始/换设备）则丢弃，避免旧读数盖掉刚写入的新值。
    /// </remarks>
    private async Task PollPowerStatusAsync()
    {
        if (_powerPolling || _powerOpDepth > 0 || _calApplying) return;
        if (_appLifetimeCts.IsCancellationRequested || _settings == null || !_settings.PowerLiveSync) return;
        var spd = _spd;
        if (spd is not { IsConnected: true }) return;
        if (_deviceOpGate.CurrentCount == 0) return;

        _powerPolling = true;
        try
        {
            int epoch = _powerHwEpoch;
            var read = await Task.Run(() =>
            {
                try { return (ok: true, r: ReadPowerSnapshot(spd)); }
                catch { return (ok: false, r: default(PowerReading)); }
            });

            if (!read.ok)
            {
                _powerPollFailCount++;
                // 日志节流：第 1 次和之后每 20 次（≈30 s）记一条
                if (_powerPollFailCount == 1 || _powerPollFailCount % 20 == 0)
                    Log($"电源实机同步：回读失败（连续第 {_powerPollFailCount} 次），下一轮自动重试；若一直失败请检查电源连接");
                return;
            }
            _powerPollFailCount = 0;

            // 回读期间有用户操作/换设备/开始校准/关窗 → 本轮结果过期，丢弃
            if (epoch != _powerHwEpoch || !ReferenceEquals(_spd, spd) || !spd.IsConnected) return;
            if (_appLifetimeCts.IsCancellationRequested || _powerOpDepth > 0 || _calApplying) return;
            if (_settings == null || !_settings.PowerLiveSync || _deviceOpGate.CurrentCount == 0) return;

            var cur = read.r;
            var prev = _powerLastHw;
            _powerLastHw = cur;
            _powerHwEpoch++;
            if (prev.HasValue && !PowerLiveFollow.SameState(prev.Value, cur))
            {
                Log($"电源实机同步：检测到实机变化（手动调节/面板操作）{PowerLiveFollow.DescribeChange(prev.Value, cur)}；软件读数已跟上");
            }
            ApplyPowerHardwareReading(prev, cur);
        }
        finally
        {
            _powerPolling = false;
        }
    }

    /// <summary>
    /// 电源实机同步的 UI 落地：输出/跟踪状态复用 SyncPowerStatusUi（只改界面），
    /// 设定值只回填「本次实机确实变了」的那几个框（不碰用户正在改、未应用的其他框），实测行有变才刷新。
    /// </summary>
    private void ApplyPowerHardwareReading(PowerReading? prev, PowerReading cur)
    {
        if (cur.Stat.HasValue) SyncPowerStatusUi(cur.Stat);
        if (prev.HasValue)
        {
            var p = prev.Value;
            if (double.IsFinite(cur.V1Set) && !PowerLiveFollow.SameSetting(p.V1Set, cur.V1Set))
                SetBase(PowerCard.PowerV1Box, cur.V1Set);
            if (double.IsFinite(cur.I1Set) && !PowerLiveFollow.SameSetting(p.I1Set, cur.I1Set))
                SetBase(PowerCard.PowerI1Box, cur.I1Set);
            if (double.IsFinite(cur.V2Set) && !PowerLiveFollow.SameSetting(p.V2Set, cur.V2Set))
                SetBase(PowerCard.PowerV2Box, cur.V2Set);
            if (double.IsFinite(cur.I2Set) && !PowerLiveFollow.SameSetting(p.I2Set, cur.I2Set))
                SetBase(PowerCard.PowerI2Box, cur.I2Set);
        }
        var meas = PowerLiveFollow.FormatMeas(cur);
        if (!string.Equals(PowerCard.PowerMeasText.Text, meas, StringComparison.Ordinal))
        {
            PowerCard.PowerMeasText.Text = meas;
            PowerCard.PowerMeasText.ToolTip = meas;
        }
    }

    private async void DiscoverDg_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            var list = await Task.Run(() => DgController.FindDgResources());
            if (list.Count == 0)
            {
                Log("VISA 未找到 USB 仪器；将使用默认资源");
                DgResourceBox.Text = DgController.DefaultResource;
                return;
            }
            DgResourceBox.Text = list[0];
            Log("发现 VISA 资源: " + string.Join(", ", list));
        });
    }

    /// <summary>扫描网线接入的 DG 信号发生器（2026-12-14 用户要求：信号源加网线连接支持）。</summary>
    private async void DiscoverDgLan_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            Log("扫描网线信号发生器（169.254.0.0/16 与本机网段 :5555）…");
            var list = await DeviceDiscovery.FindDgLanAsync(new Progress<string>(Log));
            if (list.Count == 0)
            {
                Log("网线扫描未发现 DG 信号发生器（确认网线已接、信号发生器 LAN 已启用）");
                return;
            }
            var hit = list[0];
            DgResourceBox.Text = $"TCPIP::{hit.Host}::{DgController.LanPort}::SOCKET";
            Log($"发现网线信号发生器: {hit.Idn} @ {hit.Host}（点「连信号源」连接）");
        });
    }

    private async void ReadDgStatus_Click(object sender, RoutedEventArgs e)
    {
        if (!await _deviceOpGate.WaitAsync(0))
        {
            Log("设备操作进行中，请稍候再读取信号源");
            return;
        }
        SetGenChannelLocked(true);
        try { await RunUiAsync(() => ReadDgStatusCoreAsync()); }
        finally { SetGenChannelLocked(false); _deviceOpGate.Release(); }
    }

    private void ApplyDgOutputState(bool outputOn)
    {
        _dgOutputOn = outputOn;
        _genCh[_genChActive].OutputOn = outputOn;   // 双通道：输出状态记进当前编辑通道的快照
        GenOutputButton.Content = outputOn ? "关闭输出" : "开启输出";
        try
        {
            GenOutputButton.Style = (Style)FindResource(outputOn ? "DangerOutlineButton" : "GoodOutlineButton");
        }
        catch
        {
            // 资源缺失时保留当前样式，避免影响设备操作。
        }
    }

    private async Task ReadDgStatusCoreAsync(int genIndex = -1)
    {
        // P1-10：先捕获本次读取的通道号；完成时若用户已切到别的通道，
        // 只把回读值写进被读取通道的快照（切回来时 LoadGenSnapshotToUi 会用上），不碰界面控件。
        if (genIndex < 0) genIndex = _genChActive;
        int ch = genIndex + 1;
        var dg = RequireDg();
        // [12-19 复核] 回读波形同时回读设备级通道耦合状态（读取/连接/输出切换/实机同步都会走到这里），
        // 让卡片三开关+三差值与实机一致，不再是「界面勾选只是摆设」；耦合查询失败不影响波形回读。
        DgCouplingState? coupling = null;
        var s = await Task.Run(() =>
        {
            var r = dg.ReadAll(ch);
            try { coupling = dg.ReadCoupling(); }
            catch { /* 耦合回读失败忽略 */ }
            return r;
        });
        await OnUiAsync(() =>
        {
            if (coupling is { } csBack) ApplyGenCouplingToUi(csBack);
            // 手动读取只回读基础六项（不带 :FUNC?）：基线里保留已有波形令牌，没有则留空（未知，轮询会补学）
            var reading = new DgReading(s.freq, s.vpp, s.offset, s.phase, s.output, s.high, s.low, _dgLastHw[genIndex]?.Func ?? "");
            _dgLastHw[genIndex] = reading;
            _dgHwEpoch++;   // 权威回读：在途的实机同步轮询结果作废（避免旧读数盖掉刚应用的新值）
            var text = DgLiveFollow.FormatStatus(ch, reading);
            var st = _genCh[genIndex];
            st.Freq = s.freq;
            st.Vpp = s.vpp;
            st.Offset = s.offset;
            st.Phase = s.phase;
            st.High = s.high;
            st.Low = s.low;
            st.OutputOn = s.output;
            st.StatusText = text;
            if (_genChActive != genIndex) return;
            _dgLinking = true;
            try
            {
                SetGenDisplay(GenFreqBox, s.freq);
                SetGenDisplay(GenVppBox, s.vpp);
                SetGenDisplay(GenOffsetBox, s.offset);
                SetGenDisplay(GenPhaseBox, s.phase);
                SetGenDisplay(GenHighBox, s.high);
                SetGenDisplay(GenLowBox, s.low);
            }
            finally { _dgLinking = false; }
            ApplyDgOutputState(s.output);
            GenStatusText.Text = text;
            SyncFollowFreq();
            SyncEspFollowFreq();
            UpdateEspIntervalPreview();
            UpdatePrefix();
        });
    }

    // ---------------- 信号源实机同步（2026-12-15 用户要求：实机手动调 DG，软件跟上读数 + 跟随源联动） ----------------

    /// <summary>换/连到新信号源时清掉实机同步基线（新设备第一次轮询只建基线，不报「实机变化」）。</summary>
    private void ResetDgPollBaseline()
    {
        _dgLastHw[0] = null;
        _dgLastHw[1] = null;
        _dgHwEpoch++;
        _dgPollFailCount = 0;
    }

    /// <summary>「实机同步」开关（卡上复选框）：持久化到 settings.json，默认开。</summary>
    private void GenLiveSync_Toggled(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        bool on = GenLiveSyncCheck.IsChecked == true;
        if (_settings.DgLiveSync == on) return;   // Loaded 里按配置回写勾选框时的同值触发不重复处理
        _settings.DgLiveSync = on;
        _settings.Save();
        Log(on
            ? "信号源实机同步：已开启（每 1.5 秒自动回读 CH1/CH2；实机面板手动调节时软件读数和跟随源自动跟上）"
            : "信号源实机同步：已关闭（只在点「读取」/「应用」/切换输出时回读信号源）");
    }

    /// <summary>一次后台读取：波形令牌（:FUNC?）+ 基础六项（ReadAll）。任一查询失败即抛（由调用方整轮丢弃）。</summary>
    private static DgReading ReadDgChannelSnapshot(DgController dg, int ch)
    {
        var func = dg.Query(DgCommandBuilder.QueryFunctionFor(ch));
        var s = dg.ReadAll(ch);
        return new DgReading(s.freq, s.vpp, s.offset, s.phase, s.output, s.high, s.low, DgLiveFollow.NormalizeFunc(func));
    }

    /// <summary>
    /// 实机同步轮询（随 1.5 s 状态定时器一起跑）：回读 DG CH1/CH2，与上次实机基线比较；
    /// 有变化（= 实机面板手动调节/其他程序下发）就把读数写回卡片（当前编辑通道）与快照（两通道都记），
    /// 并按「跟随源」开关联动：时基频率、批量挡位（重新下发示波器）、ESP 频率与间隔预览。
    /// </summary>
    /// <remarks>
    /// <para>只读不写信号源；不占设备闸门（_deviceOpGate）：用户点「应用/读取/输出切换」时轮询直接让路，
    /// 正在进行的设备操作（闸门被占）、校准（_calRunning/_selfCalRunning）、完整功能页打开时整轮跳过。</para>
    /// <para>与用户操作并发时用 _dgHwEpoch 判定过期：回读期间只要有权威回读/设备更换（epoch 变了）就丢弃本轮结果，
    /// 避免旧读数盖掉刚应用的新值。</para>
    /// </remarks>
    private async Task PollDgStatusAsync()
    {
        if (_dgPolling || _selfCalRunning || _calRunning || _calApplying || _dgLinking || _genFullWindowOpen) return;
        if (_appLifetimeCts.IsCancellationRequested || _settings == null || !_settings.DgLiveSync) return;
        var dg = _dg;
        if (dg?.IsOpen != true) return;
        // 有用户设备操作在跑（应用/读取/切换输出/电源/校准）：不插队，等下一轮
        if (_deviceOpGate.CurrentCount == 0) return;

        _dgPolling = true;
        bool followNeeded = false;
        try
        {
            int epoch = _dgHwEpoch;
            var read = await Task.Run(() =>
            {
                try
                {
                    var a = ReadDgChannelSnapshot(dg, 1);
                    var b = ReadDgChannelSnapshot(dg, 2);
                    return (ok: true, a, b);
                }
                catch
                {
                    return (ok: false, a: default(DgReading), b: default(DgReading));
                }
            });

            if (!read.ok)
            {
                _dgPollFailCount++;
                // 日志节流：第 1 次和之后每 20 次（≈30 s）记一条，避免设备离线时刷屏
                if (_dgPollFailCount == 1 || _dgPollFailCount % 20 == 0)
                    Log($"信号源实机同步：回读失败（连续第 {_dgPollFailCount} 次），下一轮自动重试；若一直失败请检查信号源连接");
                return;
            }
            _dgPollFailCount = 0;

            // 回读期间有权威回读/换设备/开始校准/开始用户操作/关窗 → 本轮结果过期，丢弃
            if (epoch != _dgHwEpoch || !ReferenceEquals(_dg, dg) || dg.IsOpen != true) return;
            if (_appLifetimeCts.IsCancellationRequested) return;
            if (_selfCalRunning || _calRunning || _calApplying || _dgLinking || _genFullWindowOpen) return;
            if (_settings == null || !_settings.DgLiveSync || _deviceOpGate.CurrentCount == 0) return;

            var readings = new[] { read.a, read.b };
            var funcChangedChannels = new List<int>();
            var oldFuncs = new Dictionary<int, string>();
            for (int genIndex = 0; genIndex < 2; genIndex++)
            {
                var cur = readings[genIndex];
                var prev = _dgLastHw[genIndex];
                if (prev.HasValue && DgLiveFollow.SameReading(prev.Value, cur))
                {
                    // 数值没变：若基线缺波形令牌（手动读取只回读基础六项），安静补学一次；不算变化、不报日志
                    if (DgLiveFollow.NormalizeFunc(prev.Value.Func).Length == 0 && DgLiveFollow.NormalizeFunc(cur.Func).Length > 0)
                        _dgLastHw[genIndex] = cur;
                    continue;
                }
                bool first = !prev.HasValue;
                string oldFunc = prev?.Func ?? "";
                var (needFollow, funcChanged) = ApplyDgHardwareReading(genIndex, prev ?? cur, cur, first);
                followNeeded |= needFollow;
                if (funcChanged)
                {
                    funcChangedChannels.Add(genIndex);
                    oldFuncs[genIndex] = oldFunc;
                }
                _dgHwEpoch++;
            }

            // 波形被实机换掉：复用「读取」的完整回读（波形专属参数、灰化矩阵、日志口径与手动读取一致）
            foreach (int idx in funcChangedChannels)
            {
                try
                {
                    await ReadDgWaveCoreAsync(idx);
                }
                catch (Exception ex)
                {
                    // 回读失败：把基线波形令牌退回旧值，让下一轮轮询还能检测到「波形变了」再重试
                    if (_dgLastHw[idx] is { } curBase)
                        _dgLastHw[idx] = curBase with { Func = oldFuncs.TryGetValue(idx, out var of) ? of : "" };
                    Log($"信号源 CH{idx + 1} 实机同步：检测到波形变化但参数回读失败（{ex.Message}），下一轮重试");
                }
            }
        }
        finally
        {
            _dgPolling = false;
        }

        // 跟随源联动放在 finally 之后（_dgPolling 已复位；ApplyFollowAsync 自己写示波器、不读 DG，不需要闸门）
        if (followNeeded && _scope?.IsConnected == true && !_selfCalRunning && !_calRunning)
            await ApplyFollowAsync();
    }

    /// <summary>
    /// 实机同步的 UI 落地：把一次实机回读写进通道快照与（当前编辑通道的）卡片、做联动接管判定。
    /// 返回（是否需要触发跟随源下发， 是否波形变化需要重读波形参数）。
    /// </summary>
    private (bool FollowNeeded, bool FuncChanged) ApplyDgHardwareReading(int genIndex, DgReading prev, DgReading cur, bool first)
    {
        int ch = genIndex + 1;
        var st = _genCh[genIndex];
        var text = DgLiveFollow.FormatStatus(ch, cur);
        st.Freq = cur.Freq;
        st.Vpp = cur.Vpp;
        st.Offset = cur.Offset;
        st.Phase = cur.Phase;
        st.High = cur.High;
        st.Low = cur.Low;
        st.OutputOn = cur.Output;
        st.StatusText = text;
        _dgLastHw[genIndex] = cur;

        bool active = _genChActive == genIndex;
        string pFunc = DgLiveFollow.NormalizeFunc(prev.Func), cFunc = DgLiveFollow.NormalizeFunc(cur.Func);
        bool funcChanged = !first && pFunc.Length > 0 && cFunc.Length > 0
                           && !string.Equals(pFunc, cFunc, StringComparison.Ordinal);
        bool followNeeded = false;

        if (!first)
        {
            bool freqChanged = !DgLiveFollow.NearlyEqual(prev.Freq, cur.Freq);
            bool vppChanged = !DgLiveFollow.NearlyEqual(prev.Vpp, cur.Vpp);
            bool offsetChanged = !DgLiveFollow.NearlyEqual(prev.Offset, cur.Offset);
            // 联动开关下实机手动改 Vpp/偏置：与卡片里手改同口径（超阈值 = 手动接管，阈值内保留实机读数）
            OnDgHardwareVppOffsetEdited(genIndex, prev, cur, vppChanged, offsetChanged);
            if (active)
            {
                if (freqChanged && FollowDgFreqCheck?.IsChecked == true) followNeeded = true;
                if (vppChanged && BatchFollow?.IsChecked == true) followNeeded = true;
            }
            Log(string.Create(CultureInfo.InvariantCulture,
                $"信号源 CH{ch} 实机同步：检测到实机变化（手动调节/面板操作）{DgLiveFollow.DescribeChange(prev, cur)}；软件读数已跟上{(active ? "" : "〔非当前编辑通道，仅更新快照〕")}"));
        }
        else if (active)
        {
            // 首次建基线（如刚连接/刚换设备后第一次轮询）：若开了跟随源，也让示波器对齐一次
            followNeeded = FollowDgFreqCheck?.IsChecked == true || BatchFollow?.IsChecked == true;
        }

        if (active)
        {
            // _dgLinking：回填期间 Vpp/偏置/高/低 的 UI 联动钩子与联动提交钩子全部静默（与手动读取一致）
            _dgLinking = true;
            try
            {
                SetGenDisplay(GenFreqBox, cur.Freq);
                SetGenDisplay(GenVppBox, cur.Vpp);
                SetGenDisplay(GenOffsetBox, cur.Offset);
                SetGenDisplay(GenPhaseBox, cur.Phase);
                SetGenDisplay(GenHighBox, cur.High);
                SetGenDisplay(GenLowBox, cur.Low);
            }
            finally { _dgLinking = false; }
            ApplyDgOutputState(cur.Output);
            GenStatusText.Text = text;
            SyncFollowFreq();          // 时基「频率」框跟随 DG 频率（勾了跟随才动）
            SyncEspFollowFreq();       // ESP 频率框跟随 DG 频率（勾了跟随才动）
            UpdateEspIntervalPreview();
            UpdatePrefix();
        }
        return (followNeeded, funcChanged);
    }

    /// <summary>
    /// 联动开关下检测到实机手动改 Vpp/偏置：与卡片里手动改同口径——偏离联动基线的幅度超阈值判「手动接管」
    /// （之后改频率不再自动套用校准表），阈值内保留实机读数并继续按标称套表。只改联动状态与日志，不碰界面。
    /// </summary>
    private void OnDgHardwareVppOffsetEdited(int genIndex, DgReading prev, DgReading cur, bool vppChanged, bool offsetChanged)
    {
        if (!vppChanged && !offsetChanged) return;
        if (!AutoCalibPage.LinkEnabled) return;
        var st = _genCh[genIndex];
        if (!st.ShowingDgActual) return;   // 显示的不是联动表给的 DG 实际值时无需判定
        var (vppPctLimit, offMvLimit) = AutoCalibPage.ManualThresholds();
        double baseVpp = double.IsFinite(st.LinkedVpp) && st.LinkedVpp > 0 ? st.LinkedVpp : prev.Vpp;
        double baseOff = double.IsFinite(st.LinkedOffset) ? st.LinkedOffset : prev.Offset;
        double pct = baseVpp > 0 ? Math.Abs(cur.Vpp - baseVpp) / baseVpp * 100.0 : 0.0;
        double deltaMv = Math.Abs(cur.Offset - baseOff) * 1000.0;
        bool big = (vppChanged && pct > vppPctLimit) || (offsetChanged && deltaMv > offMvLimit);
        st.ShowingDgActual = false;
        if (big) st.ManualOverride = true;
        string tail = big
            ? string.Create(CultureInfo.InvariantCulture, $"偏离超阈值，视为手动接管：保持实机读数 {cur.Vpp:G6} Vpp / {cur.Offset:G6} V；之后改频率不再自动套用校准表（重新输入命中校准表的标称或重新校准后恢复）")
            : string.Create(CultureInfo.InvariantCulture, $"偏离在阈值内，保留实机读数 {cur.Vpp:G6} Vpp / {cur.Offset:G6} V；改频率仍会按记忆的标称幅度套用校准表");
        Log(string.Create(CultureInfo.InvariantCulture,
            $"[校准] 联动：检测到 CH{genIndex + 1} 实机手动修改 Vpp/偏置（相对联动值偏离 {pct:0.#}% / {deltaMv:0.##} mV，阈值 {vppPctLimit:0.##}% / {offMvLimit:0.##} mV）→ {tail}"));
    }

    private async void DiscoverEsp_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            Log("扫描电脑热点网段 192.168.137.0/24 的 ESP…");
            var list = await Task.Run(() => DeviceDiscovery.FindEspAsync(new Progress<string>(Log)));
            if (list.Count == 0)
            {
                Log("未发现 ESP 控制端口 8080");
                return;
            }
            EspIpBox.Text = list[0];
            EspInfoText.Text = OneLine("找到: " + string.Join(", ", list), 60);
            _settings.EspHost = list[0];
            _settings.Save();
            MarkEspOnline(list[0]);
            Log("ESP 已找到: " + string.Join(", ", list));
        });
    }

    private async void TestEsp_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            var host = EspIpBox.Text.Trim();
            var esp = new EspClient(host);
            var reply = await Task.Run(() => esp.Command("MODE ?"));
            EspInfoText.Text = OneLine(reply);
            MarkEspOnline(host);
            Log("ESP: " + reply);
        });
    }

    private void MarkEspOnline(string host)
    {
        _espOnline = !string.IsNullOrWhiteSpace(host);
        _espHost = host ?? "";
        UpdateHeader();
    }

    /// <summary>
    /// ESP 扫描/重扫确认网段内没有 8080 设备，或自动测试握手全部失败时调用：把顶栏从“ESP 在线”改回“ESP 未连接”。
    /// 之前只有 MarkEspOnline、没有反向下线，ESP 掉电后顶栏会一直显示“ESP 在线”误导排查（12-17 09:00 掉线即如此）。
    /// </summary>
    private void MarkEspOffline()
    {
        _espOnline = false;
        UpdateHeader();
    }

    // 时基频率跟随信号源：勾选后 FreqBox 始终等于 DG 频率（物理值，非显示单位）。
    private void SyncFollowFreq()
    {
        if (FollowDgFreqCheck == null || FreqBox == null) return;
        if (FollowDgFreqCheck.IsChecked != true) return;
        var freq = D(GenFreqBox, 0);
        if (freq > 0) FreqBox.SetBaseValue(freq);
    }

    // ESP 频率可选跟随信号源频率。
    private void SyncEspFollowFreq()
    {
        if (EspFollowFreqCheck?.IsChecked != true || EspFreqBox == null) return;
        var freq = D(GenFreqBox, 0);
        if (freq > 0) EspFreqBox.SetBaseValue(freq);
    }

    // 单次源（SINGLE / 自动捕获复位专用）触发电平跟随信号源幅度：电平 = Vpp / 4。
    // 依据：UO 高电平 ≈ Vpp/2（峰值检测输出），Vpp/4 正好落在高电平一半，CH4 下降沿最稳；
    // 1 Vpp → 0.25 V（与默认值一致），3.7 Vpp → 0.925 V，2.9 Vpp → 0.725 V。
    private void SyncSingleTrigFollow()
    {
        if (TrigSingleFollowCheck?.IsChecked != true || TrigSingleLevelBox == null) return;
        var vpp = D(GenVppBox, 0);
        if (vpp > 0) TrigSingleLevelBox.SetBaseValue(vpp / 4.0);
    }

    private const double EspMinIntervalMs = 0.005;         // ESP.ino: MIN_INTERVAL_US = 5
    private const double EspMaxIntervalMs = 3_600_000;     // ESP.ino: MAX_INTERVAL_US = 1 h

    // 间隔覆盖（ms）；留空返回 NaN，表示用「频率 × 周期」计算。
    private double ParseEspIntervalOverrideMs()
    {
        var raw = (EspIntervalBox?.Text ?? "").Trim();
        if (raw.Length == 0) return double.NaN;
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0
            ? v
            : double.NaN;
    }

    // 复刻 ESP.ino：intervalUs = cycles * 1e6 / frequency；直接间隔模式等价于 freq = 1000/ms、cycles=1。
    private string BuildEspPulseCommand(out double intervalMs)
    {
        var overrideMs = ParseEspIntervalOverrideMs();
        if (!double.IsNaN(overrideMs))
        {
            if (overrideMs < EspMinIntervalMs || overrideMs > EspMaxIntervalMs)
                throw new InvalidOperationException($"间隔超出 ESP 支持范围（{EspMinIntervalMs} ms ~ {EspMaxIntervalMs / 3600000:0} h）");
            intervalMs = overrideMs;
            var f = 1000.0 / overrideMs;
            return "P " + f.ToString("0.#########", CultureInfo.InvariantCulture) + " 1";
        }

        var freq = D(EspFreqBox, 0);
        var cycles = D(EspCycleBox, 1);
        if (freq <= 0 || cycles < 1)
            throw new InvalidOperationException("ESP 频率必须大于 0，周期数至少为 1");
        intervalMs = cycles * 1000.0 / freq;
        if (intervalMs < EspMinIntervalMs || intervalMs > EspMaxIntervalMs)
            throw new InvalidOperationException($"等效间隔 {intervalMs:G6} ms 超出 ESP 支持范围（5 ms ~ 1 h）");
        return "P " + freq.ToString("0.#########", CultureInfo.InvariantCulture) + " " + (int)cycles;
    }

    private void UpdateEspIntervalPreview()
    {
        if (EspIntervalPreview == null) return;
        try
        {
            BuildEspPulseCommand(out var ms);
            EspIntervalPreview.Text = ms >= 1000 ? (ms / 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + " s"
                                                 : ms.ToString("0.###", CultureInfo.InvariantCulture) + " ms";
        }
        catch (Exception ex)
        {
            EspIntervalPreview.Text = "无效：" + ex.Message;
        }
    }

    private bool _espUiSyncing;

    private void UpdateEspLevelUi()
    {
        if (EspOutputToggle != null)
        {
            // 程序回写 IsChecked 时会触发 Checked/Unchecked，必须挡住否则会自己发命令。
            _espUiSyncing = true;
            try { EspOutputToggle.IsChecked = _espHigh; }
            finally { _espUiSyncing = false; }
            EspOutputToggle.Content = _espHigh ? "输出高电平" : "输出低电平";
        }
        if (EspLevelText != null) EspLevelText.Text = _espHigh ? "GPIO0 = HIGH" : "GPIO0 = LOW";
        if (EspLevelDot != null) EspLevelDot.Fill = new SolidColorBrush(_espHigh ? OnlineDot : IdleDot);
    }

    // 与安卓端 requestToggle 一致：开=发 "1"(HIGH)，关=发 "2"(LOW)；失败回滚开关。
    // 用 Checked/Unchecked 而不是 Click：鼠标、键盘空格、UIA TogglePattern 都能触发；
    // 只绑 Click 时，自动化/键盘切换会改掉开关外观但不会真的下发命令。
    private async void EspOutputToggled(object sender, RoutedEventArgs e)
    {
        if (_espUiSyncing) return;
        bool target = EspOutputToggle.IsChecked == true;
        try
        {
            var esp = new EspClient(EspIpBox.Text.Trim());
            var reply = await Task.Run(() => esp.Command(target ? "1" : "2"));
            _espHigh = reply.Contains("HIGH", StringComparison.OrdinalIgnoreCase);
            UpdateEspLevelUi();
            MarkEspOnline(EspIpBox.Text.Trim());
            EspInfoText.Text = OneLine(reply);
            Log($"ESP 电平 → {reply}");
        }
        catch (Exception ex)
        {
            _espUiSyncing = true;
            try { EspOutputToggle.IsChecked = !target; }
            finally { _espUiSyncing = false; }
            Log("ESP 电平切换失败: " + ex.Message);
            MessageBox.Show(this, ex.Message, "ESP8266", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void EspBurst_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            var cmd = BuildEspPulseCommand(out var ms);
            var esp = new EspClient(EspIpBox.Text.Trim());
            // 等 PULSE DONE，超时按脉冲时长放宽（与安卓端 doneTimeout 同思路）。
            var reply = await Task.Run(() => esp.Command(cmd, waitForPulse: true));
            _espHigh = reply.TrimEnd().EndsWith("HIGH", StringComparison.OrdinalIgnoreCase);
            UpdateEspLevelUi();
            MarkEspOnline(EspIpBox.Text.Trim());
            EspInfoText.Text = OneLine(reply);
            Log($"ESP 连按 {cmd}（{ms:G6} ms）: {reply}");
        });
    }

    // ---------------- 界面参数微调 ----------------

    // 统一的工具窗口模态打开：Owner=主窗 + ShowDialog + 关闭后核对主窗窗口状态。
    // 背景（用户报告）：打开波形预览、关闭后主窗口变回单列——子窗模态关闭后主窗从最大化
    // 掉回还原态（RestoreBounds 1240×860，宽 1280 < 底部多列所需的 ~1480），
    // 底部卡片 WrapPanel 就重排成单列。自动化探针（模态子窗代码 Close / WM_CLOSE 两种方式）
    // 在本机未复现掉最大化，但真实用户环境发生了；这里按 Win32 模态对话框的保险修法，
    // 关闭后把主窗放回打开前的 WindowState（不同才恢复，幂等，不影响用户手动还原）。
    // 所有 Window.ShowDialog 调用点一律走本方法；MessageBox（非 Window）与
    // Microsoft.Win32 文件对话框不受影响，不在此列。
    //
    // 兜底（用户已授权）：即使 WindowState 没变，也**无条件**重算一次页面宽度（viewport/
    // 列组形态/采样折行）并强制 UpdateLayout——覆盖"窗口状态正常但 viewport/形态卡在窄档"
    // 的未知路径。SyncPageWidth 的首帧保护（viewport<=0 直接 return）原样保留。
    private bool? ShowModalOwned(Window w)
    {
        var stateBefore = WindowState;
        w.Owner = this;
        var result = w.ShowDialog();
        if (WindowState != stateBefore)
        {
            WindowState = stateBefore;
            Log($"[诊断] 模态窗口「{w.Title}」关闭后主窗窗口状态被改动，已恢复为 {stateBefore}");
        }
        SyncPageWidth();
        MainScroll?.UpdateLayout();
        Log($"[诊断] 模态窗口「{w.Title}」关闭，已执行布局复位（viewport {MainScroll?.ViewportWidth:F1}，列组形态 {_genBandState}）");
        return result;
    }

    private void OpenUiSettings_Click(object sender, RoutedEventArgs e)
    {
        var w = new UiSettingsWindow(_uiSettings, s => ApplyUiSettings(s));
        ShowModalOwned(w);
    }

    private void ApplyUiSettings(UiSettings s)
    {
        _uiSettings = s ?? new UiSettings();
        _uiSettings.Save();
        UiHelpers.ApplyTo(this, _uiSettings);
    }

    // ---------------- Channels / timebase / acquisition ----------------

    // 通道表中一行：CH 行或 MATH 行（动态生成、可增删）。
    private sealed class ChanRow
    {
        public bool IsMath;
        public int Index;
        public CheckBox En = null!;
        public ComboBox Bw = null!;          // CH
        public NumberUnitBox Scale = null!;
        public NumberUnitBox Offset = null!;
        public ComboBox Coup = null!;         // CH
        public ComboBox Probe = null!;        // CH
        public CheckBox Inv = null!;          // CH / MATH 反相

        public ComboBox Oper = null!;         // MATH
        public ComboBox SrcA = null!;         // MATH
        public ComboBox SrcB = null!;         // MATH
        public Border Chip = null!;
        public System.Windows.Shapes.Ellipse Dot = null!;
        public TextBlock Status = null!;
        public FrameworkElement Panel = null!;
    }

    private static readonly string[] ChColors = { "", "#E0A31F", "#22A5B8", "#8B5CF6", "#3B82F6" };
    private static readonly string[] ChTextColors = { "", "#8A6100", "#0E7490", "#6D28D9", "#1D4ED8" };

    private bool _followApplying;

    // 根据源幅度选“整数 mV 挡位”，让波形约占 6 格，既不削顶也不过小。
    // 不用 1-2-5 的粗序列；≥10mV 以 10mV 为步进向上取整（如 120/130/140/170mV），极小信号用 1mV 步进。
    // 公式收口到 ScopeRanging.ScaleForVpp，自动校准也走同一实现（避免另一套 1-2-5 粗挡位）。
    private static double NiceScaleForVpp(double vpp) => ScopeRanging.ScaleForVpp(vpp);

    // 跟随源：垂直挡位按信号源 Vpp 自动选挡并下发；时基跟随则按信号源频率重算并下发。
    // 仅在信号源参数实际变化后调用（应用信号源 / 应用方案），无需用户再点“下发”。
    private async Task ApplyFollowAsync()
    {
        if (_followApplying) return;
        if (_scope?.IsConnected != true) return;
        // 自校正/自动校准期间任何多余 SCPI 都会打乱校准流程，跟随源必须让路。
        if (_selfCalRunning || _calRunning) { Log("自校正/自动校准进行中，已跳过「跟随源」下发"); return; }

        double vpp = D(GenVppBox, 1);
        double freq = D(GenFreqBox, 10);

        bool followOn = BatchFollow.IsChecked == true;
        var chRows = new List<ChanRow>();
        var mathRows = new List<ChanRow>();
        if (followOn)
        {
            foreach (var r in _chanRows)
            {
                if (r.En.IsChecked != true) continue;
                if (r.IsMath) mathRows.Add(r); else chRows.Add(r);
            }
        }

        double scale = NiceScaleForVpp(vpp);
        if (followOn)
        {
            // 用户 12-13 条：勾了批量跟随源时，批量栏的挡位参数本身也要跟着源 Vpp 变——
            // 这样随后点「覆盖并应用」写入的就是跟随挡位，而不是批量框里残留的旧值。
            if (Math.Abs(BatchScale.Value - scale) > Math.Max(1e-6, scale * 0.005))
                BatchScale.SetBaseValue(scale);
        }

        if (chRows.Count > 0 || mathRows.Count > 0)
        {
            // 用户 12-13 条：1Vpp → 1.001Vpp 这类不改变选挡结果的输入，不要再整套下发一遍
            //（MATH 挡位下发还带 1.2s 异步重设收敛，纯属白抖）。挡位不变 → 只记日志跳过。
            // 用户 12-16 条：跟随源同时要把示波器通道直流偏置（垂直偏移）默认归 0，不再保留旧偏置。
            bool scaleChanged = chRows.Concat(mathRows)
                .Any(r => r.Scale == null ||
                          Math.Abs(r.Scale.Value - scale) > Math.Max(1e-6, scale * 0.005));
            bool offsetNonZero = chRows.Concat(mathRows)
                .Any(r => r.Offset == null || Math.Abs(r.Offset.Value) > 1e-12);
            if (!scaleChanged && !offsetNonZero)
            {
                Log($"跟随源：源 {vpp:G6} Vpp → 挡位 {scale:G4} V/div 不变，跳过下发");
            }
            else
            {
                _followApplying = true;
                try
                {
                    foreach (var r in chRows)
                    {
                        r.Scale.SetBaseValue(scale);
                        r.Offset?.SetBaseValue(0);
                        await ApplyChannelCoreAsync(r.Index, r.En.IsChecked == true, ComboText(r.Bw), scale, 0,
                            ComboText(r.Coup), ComboText(r.Probe), r.Inv.IsChecked == true);
                    }
                    // 数字通道垂直挡位同样随源幅度变化；MATH 必须走带延时的方法
                    // （OPER/SOUR 后示波器异步自动重设，等 1.2s 再写 SCAL/OFFS，否则会被覆盖）。
                    foreach (var r in mathRows)
                    {
                        r.Scale.SetBaseValue(scale);
                        r.Offset?.SetBaseValue(0);
                        await ApplyMathRowAsync(r);
                    }
                    // 批量条自身的“偏移”也同步归 0，避免下次「覆盖并应用」再把旧偏置带回来
                    if (BatchOffset != null && Math.Abs(BatchOffset.BaseValue()) > 1e-12)
                        BatchOffset.SetBaseValue(0);
                    string changedNote = scaleChanged
                        ? $"挡位 {scale:G4} V/div"
                        : $"挡位 {scale:G4} V/div 不变";
                    Log($"跟随源：源 {vpp:G6} Vpp → {changedNote}（CH {chRows.Count} / MATH {mathRows.Count}）；直流偏置默认归 0");
                }
                finally
                {
                    _followApplying = false;
                }
            }
        }

        if (FollowDgFreqCheck.IsChecked == true && freq > 0)
        {
            double periods = D(PeriodsBox, 5);
            if (periods > 0)
            {
                double seconds = ScopeRanging.TimebaseForFrequency(freq, periods);
                // 同一原则：时基算出来没变（或差异 <0.5%）也不重复下发
                double curTb = double.TryParse(TimebaseBox.Text.Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : double.NaN;
                if (!double.IsNaN(curTb) && Math.Abs(curTb - seconds) <= Math.Max(1e-9, seconds * 0.005))
                {
                    Log($"时基跟随：{freq:G6} Hz → {seconds:G6} s/div 不变，跳过下发");
                }
                else
                {
                    await SetTimebaseCoreAsync(seconds);
                    Log($"时基跟随：{freq:G6} Hz, {periods} 周期 → {seconds:G6} s/div");
                }
            }
        }
    }

    private void BuildDefaultRows()
    {
        for (int ch = 1; ch <= 4; ch++) BuildChRow(ch);
        BuildMathRow(1);
        UpdateChannelSummaries();
        UpdatePendingCount();
    }

    /// <summary>
    /// B3.1 / 第二轮：行内控件的横向对齐由 XAML 负责（<c>HorizontalAlignment="Center"</c>，
    /// 列宽 = 控件宽 + 8），代码里**不再**介入 ——— 这里保留的只是"为什么不能插一手"的结论。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 早期版本在构建行的代码里给控件设 <c>MinWidth</c>（按内容实测），和控件自身的定宽逻辑打架，
    /// 用户两次反馈的「选择框太宽 / 两侧留白」都是这条打架链导致的：
    /// </para>
    /// <list type="bullet">
    ///   <item>选择框（带宽/耦合/探头/源A/运算/源B）：XAML 标了
    ///   <c>ctrl:UiHelpers.AutoWidth="Row"</c>，由 <see cref="UiHelpers.ApplyComboWidth"/>
    ///   在 Loaded / 字号变化时按 <see cref="TextMetrics.RowComboWidth"/> 定宽（贴边口径）。
    ///   构建期元素还没进可视树、字号与 DPI 都没解析，量到的是"无选项兜底 5 字宽"48 DIP，
    ///   写成 MinWidth 后 XAML 里按真实选项算出的 40 就永远生效不了
    ///   （实测带宽框被顶宽 8 DIP、每侧多出约 4 DIP 空白）。</item>
    ///   <item>数值框：<see cref="NumberUnitBox"/> 自己重写 MeasureOverride 按内容定宽，
    ///   再给 MinWidth 会把它钉在"构建期固定点"108.8，而同列的批量条数值框是 100.8。</item>
    ///   <item>横向对齐同理：这里若把控件设成 Left，XAML 里的 Center 会被覆盖，
    ///   控件就退回"贴列左缘 + 右侧余量"的旧视觉 —— 表头居中后与控件中心错开。</item>
    /// </list>
    /// </remarks>
    private static void StretchCtl(FrameworkElement c)
    {
        c.HorizontalAlignment = HorizontalAlignment.Center;
    }

    // B4-3 追加：CH/MATH 行的列结构、控件、边距已翻译成 Controls/Cards/ChannelRow.xaml /
    // MathRow.xaml（10 列全 Auto、MakeField 右距 12、chip 固定槽 W_RowStatusSlot 等口径照搬）。
    // 本方法只负责：new 行实例 → SetTitle/设色 → 挂事件（处理器一律留驻本文件）→ 登记进 _chanRows。
    private void BuildChRow(int ch)
    {
        var rowCtl = new Controls.Cards.ChannelRow();
        rowCtl.SetTitle("CH" + ch, ChColors[ch], ChTextColors[ch]);

        var row = new ChanRow
        {
            IsMath = false, Index = ch, En = rowCtl.EnCheck, Bw = rowCtl.BwCombo, Scale = rowCtl.ScaleBox,
            Offset = rowCtl.OffsetBox, Coup = rowCtl.CoupCombo, Probe = rowCtl.ProbeCombo, Inv = rowCtl.InvertCheck,
            Chip = rowCtl.StatusChip, Dot = rowCtl.StatusDot, Status = rowCtl.StatusText, Panel = rowCtl
        };
        _chanRows.Add(row);

        // 行内控件横向对齐 = 列内居中（XAML 已写 Center，此处只做统一兜底；不给 MinWidth）
        StretchCtl(rowCtl.ScaleBox);
        StretchCtl(rowCtl.OffsetBox);
        StretchCtl(rowCtl.BwCombo);
        StretchCtl(rowCtl.CoupCombo);
        StretchCtl(rowCtl.ProbeCombo);

        int cap = ch;
        rowCtl.ScaleBox.TextChanged += (_, _) => MarkChannelPending(cap);
        rowCtl.OffsetBox.TextChanged += (_, _) => MarkChannelPending(cap);
        rowCtl.BwCombo.SelectionChanged += (_, _) => MarkChannelPending(cap);
        rowCtl.CoupCombo.SelectionChanged += (_, _) => MarkChannelPending(cap);
        rowCtl.ProbeCombo.SelectionChanged += (_, _) => MarkChannelPending(cap);
        rowCtl.InvertCheck.Checked += (_, _) => MarkChannelPending(cap);
        rowCtl.InvertCheck.Unchecked += (_, _) => MarkChannelPending(cap);
        rowCtl.EnCheck.Checked += (_, _) => { if (!_suppressChannelDirty) UpdateChannelSummaries(); };
        rowCtl.EnCheck.Unchecked += (_, _) => { if (!_suppressChannelDirty) UpdateChannelSummaries(); };

        ChannelRowsPanel.Children.Add(rowCtl);

        // 与 BuildMathRow 末尾同理（见那里的长注释）：行入树后要在 Loaded 时自己走一遍
        // "界面参数 + 定宽"。CH 行目前都在启动时建、会被 Loaded 里那次整树 ApplyTo 覆盖，
        // 这里补上是为了让"建行"的两条路径口径一致，将来动态加 CH 行不会踩同一个坑。
        rowCtl.Loaded += (_, _) => UiHelpers.ApplyTo(rowCtl, _uiSettings);
    }

    private void BuildMathRow(int n)
    {
        var rowCtl = new Controls.Cards.MathRow();
        rowCtl.SetTitle("MATH" + n, "#0EA5E9", "#0369A1");

        var row = new ChanRow
        {
            IsMath = true, Index = n, En = rowCtl.EnCheck, Oper = rowCtl.OpCombo,
            SrcA = rowCtl.SourceA, SrcB = rowCtl.SourceB,
            Scale = rowCtl.ScaleBox, Offset = rowCtl.OffsetBox, Inv = rowCtl.InvertCheck,
            Chip = rowCtl.StatusChip, Dot = rowCtl.StatusDot, Status = rowCtl.StatusText, Panel = rowCtl
        };
        _chanRows.Add(row);

        // ✕ 删除：整行从面板与登记表里移除（无 SCPI 下发，应用改动时才生效）
        rowCtl.DelButton.Click += (_, _) => { ChannelRowsPanel.Children.Remove(rowCtl); _chanRows.Remove(row); };
        // MATH 行任何改动 → 状态置"待应用"（CH 行走 MarkChannelPending，口径不同）
        rowCtl.EnCheck.Checked += (_, _) => { rowCtl.StatusText.Text = "待应用"; };
        rowCtl.EnCheck.Unchecked += (_, _) => { rowCtl.StatusText.Text = "待应用"; };
        rowCtl.InvertCheck.Checked += (_, _) => { rowCtl.StatusText.Text = "待应用"; };
        rowCtl.InvertCheck.Unchecked += (_, _) => { rowCtl.StatusText.Text = "待应用"; };
        rowCtl.OpCombo.SelectionChanged += (_, _) => { rowCtl.StatusText.Text = "待应用"; };
        rowCtl.SourceA.SelectionChanged += (_, _) => { rowCtl.StatusText.Text = "待应用"; };
        rowCtl.SourceB.SelectionChanged += (_, _) => { rowCtl.StatusText.Text = "待应用"; };
        rowCtl.ScaleBox.TextChanged += (_, _) => { rowCtl.StatusText.Text = "待应用"; };
        rowCtl.OffsetBox.TextChanged += (_, _) => { rowCtl.StatusText.Text = "待应用"; };

        ChannelRowsPanel.Children.Add(rowCtl);

        // 运行期新增的行必须自己走一遍"界面参数 + 定宽"口径：
        // 启动时 Loaded 里那句 UiHelpers.ApplyTo(this, _uiSettings) 只遍历当时已在树中的行
        // （CH1-4 + MATH1）。此后点「+ 添加数学通道」或恢复方案新增的 MATH2-4 从未被遍历，
        // 四个 ComboBox 会一直保持 XAML 初值 Width=W_RowFieldCombo(40)（运算框本该 16），
        // 源A/运算/源B/✕ 合计 160 > col5~col8 的可用区间 136 → 溢出 24 DIP，✕ 被卡片右缘裁掉。
        //
        // ⚠ 必须在 **Loaded** 里做，不能在 Children.Add 之后立即调：UserControl 的可视子树
        // 要等第一次布局才建出来，此刻 UiHelpers.ApplyTo 内部的 FindVisualChildren 一个
        // ComboBox 都找不到（实测：立即调用后 MATH2-4 四框仍是 40）。Loaded 时元素已进树、
        // 已量过一轮，TextMetrics 也能取到真实 DPI（96 DPI 兜底会算窄）。
        rowCtl.Loaded += (_, _) => UiHelpers.ApplyTo(rowCtl, _uiSettings);
    }

    private ChanRow? FindChRow(int ch)
    {
        foreach (var r in _chanRows) if (!r.IsMath && r.Index == ch) return r;
        return null;
    }

    private ChanRow? FindMathRow(int n)
    {
        foreach (var r in _chanRows) if (r.IsMath && r.Index == n) return r;
        return null;
    }

    private void AddMathRow_Click(object sender, RoutedEventArgs e)
    {
        int n = -1;
        for (int i = 1; i <= 4; i++)
        {
            bool used = false;
            foreach (var r in _chanRows) if (r.IsMath && r.Index == i) { used = true; break; }
            if (!used) { n = i; break; }
        }
        if (n < 0) { MessageBox.Show(this, "MATH1–MATH4 已全部添加。"); return; }
        BuildMathRow(n);
        Log($"已添加 MATH{n} 行（默认 CH1−CH2，点「应用改动」下发到示波器）");
    }

    // MATH 下发核心（所有路径共用：应用改动 / 覆盖并应用 / 跟随源 / 恢复方案）。
    //
    // 已知坑（12-10 实机复现）：写 :MATHn:OPERator / SOURce 后，示波器会在约 1 秒后
    // 异步自动重设该 MATH 的垂直挡位和偏移。只"等 1.2 s 再写"是赌时序：实际使用中
    // 这次重设偶尔会更晚落地（RUN 状态下、信号幅度变化、DISP 刚打开时），表现就是
    // 「刚设好 0.2 V/div，过一会儿自己变成 0.17」。
    //
    // 现在改成收敛循环：写 SCAL/OFFS → 静置 → 回读，**连续两次回读都与目标一致**
    // 才认为异步重设已经过去；不一致就重写重读，最多占用约 6 s。
    // 返回 true 表示已收敛；false 表示仍在被覆盖（调用方会提示用户）。
    private async Task<bool> ApplyMathCoreAsync(int n, bool en, string op, string a, string b,
        double scale, double offset, bool invert)
    {
        var scope = RequireScope();
        return await Task.Run(() =>
        {
            bool NearS(string rb) => scale <= 0 || (TryNum(rb, out var g) && Math.Abs(g - scale) <= Math.Max(1e-4, Math.Abs(scale) * 0.005));
            bool NearO(string rb) => TryNum(rb, out var g) && Math.Abs(g - offset) <= Math.Max(2e-4, Math.Abs(offset) * 0.02);

            scope.Write($":MATH{n}:DISP " + (en ? "ON" : "OFF"));
            if (en)
            {
                scope.Write($":MATH{n}:OPERator " + op);
                scope.Write($":MATH{n}:SOURce1 " + a);
                scope.Write($":MATH{n}:SOURce2 " + b);
                System.Threading.Thread.Sleep(1200);   // 先让第一轮自动重设过去
            }

            int streak = 0;
            long deadline = Environment.TickCount64 + 6000;
            while (Environment.TickCount64 < deadline)
            {
                if (scale > 0) scope.Write($":MATH{n}:SCALe " + Inv(scale));
                scope.Write($":MATH{n}:OFFSet " + Inv(offset));
                System.Threading.Thread.Sleep(700);
                var rbS = scope.Query($":MATH{n}:SCAL?");
                var rbO = scope.Query($":MATH{n}:OFFS?");
                streak = (NearS(rbS) && NearO(rbO)) ? streak + 1 : 0;
                if (streak >= 2) break;   // 连续两次一致 → 视为稳定
            }

            // 反相放在最后（对 FFT 无效）。写完再确认一次，被冲掉就补写一遍。
            scope.Write($":MATH{n}:INVert " + (invert ? "ON" : "OFF"));
            System.Threading.Thread.Sleep(300);
            if (!(NearS(scope.Query($":MATH{n}:SCAL?")) && NearO(scope.Query($":MATH{n}:OFFS?"))))
            {
                if (scale > 0) scope.Write($":MATH{n}:SCALe " + Inv(scale));
                scope.Write($":MATH{n}:OFFSet " + Inv(offset));
                streak = 1;
            }

            // 2026-12-14 用户要求：MATH 参数下发时示波器会自动弹出屏幕右侧的菜单侧栏，
            // 全部命令结束后补一枪前面板 Menu off 键（:SYST:KEY:PRES MOFF，手册键名表实测
            // MSO5354 0A.01.03.00.01 接受、SYST:ERR? 无错）把菜单收掉。菜单开合是仪器本地
            // UI 行为，命令写入即生效，无需额外等待；失败只影响屏幕观感，不影响参数功能。
            try { scope.Write(":SYST:KEY:PRES MOFF"); } catch { /* 收尾动作，吞异常 */ }
            return streak >= 2;
        });
    }

    private async Task ApplyMathRowAsync(ChanRow r)
    {
        bool en = r.En.IsChecked == true;
        string op = MathOp(ComboText(r.Oper));
        string a = MathSourceChan(ComboText(r.SrcA));
        string b = MathSourceChan(ComboText(r.SrcB));
        double scale = D(r.Scale, 0.2);
        double offset = D(r.Offset, 0);
        bool invert = r.Inv.IsChecked == true;
        r.Status.Text = "写入中";
        int n = r.Index;
        bool ok = await ApplyMathCoreAsync(n, en, op, a, b, scale, offset, invert);
        r.Status.Text = ok ? "已同步" : "挡位被覆盖";
        if (!ok)
            Log($"MATH{n} 的挡位/偏移仍被示波器自动重设覆盖（已重写 6 s），请待波形稳定后再点一次「应用改动」");
    }

    private async Task ReadMathRowAsync(ChanRow r)
    {
        var scope = RequireScope();
        int n = r.Index;
        var values = await Task.Run(() => new[]
        {
            scope.Query($":MATH{n}:DISP?"),
            scope.Query($":MATH{n}:OPER?"),
            scope.Query($":MATH{n}:SOUR1?"),
            scope.Query($":MATH{n}:SOUR2?"),
            scope.Query($":MATH{n}:SCAL?"),
            scope.Query($":MATH{n}:OFFS?"),
            scope.Query($":MATH{n}:INVert?")
        });
        await OnUiAsync(() =>
        {
            var disp = values[0];
            var oper = values[1];
            var s1 = values[2];
            var s2 = values[3];
            var scal = values[4];
            var offs = values[5];
            var inv = values[6];
            r.En.IsChecked = disp.Trim() == "1" || disp.Trim().Equals("ON", StringComparison.OrdinalIgnoreCase);
            SetComboText(r.Oper, MathSymbol(oper));
            SetComboText(r.SrcA, MathSourceCombo(s1));
            SetComboText(r.SrcB, MathSourceCombo(s2));
            r.Inv.IsChecked = inv.Trim() == "1" || inv.Trim().Equals("ON", StringComparison.OrdinalIgnoreCase);
            r.Scale.SetBaseValue(TryNum(scal, out var mv) ? mv : 0);
            r.Offset.SetBaseValue(TryNum(offs, out var mo) ? mo : 0);
            r.Status.Text = r.En.IsChecked == true ? "已同步" : "已关闭";
        });
    }


    private (CheckBox en, ComboBox bw, NumberUnitBox scale, NumberUnitBox offset, ComboBox coup, ComboBox probe, CheckBox inv, TextBlock status) ChannelControls(int ch)
    {
        var r = FindChRow(ch) ?? throw new InvalidOperationException("CH" + ch + " 行不存在");
        return (r.En, r.Bw, r.Scale, r.Offset, r.Coup, r.Probe, r.Inv, r.Status);
    }

    private async void ApplyAllChannels_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            foreach (var r in _chanRows)
            {
                if (!r.IsMath)
                {
                    await ApplyChannelCoreAsync(r.Index, r.En.IsChecked == true, ComboText(r.Bw),
                        D(r.Scale, 0.2), D(r.Offset, 0), ComboText(r.Coup), ComboText(r.Probe), r.Inv.IsChecked == true);
                }
            }
            foreach (var r in _chanRows)
            {
                if (r.IsMath) await ApplyMathRowAsync(r);
            }
            await ReadChannelsCoreAsync();
            UpdatePrefix();
        }, "表格改动已应用（CH + MATH）");
    }

    private async void ReadChannels_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(ReadChannelsCoreAsync);
    }

    // 覆盖到四通道 = 覆盖表格 + 直接下发 + 回读，一步到位（仅作用于 CH1-4）。
    // 覆盖并应用 = 把批量值写到所有“显示开”的通道（含 MATH），并立即下发 + 回读。
    private async void OverwriteChannels_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            var bw = ComboText(BatchBw);
            var coup = ComboText(BatchCoupling);
            var probe = ComboText(BatchProbe);
            var inv = BatchInvert.IsChecked == true;

            var targets = new List<ChanRow>();
            foreach (var r in _chanRows) if (r.En.IsChecked == true) targets.Add(r);
            if (targets.Count == 0) { MessageBox.Show(this, "没有打开的通道（请先勾选“显示”）。"); return; }

            _suppressChannelDirty = true;
            try
            {
                foreach (var r in targets)
                {
                    r.Scale.CopyValueFrom(BatchScale);
                    r.Offset.CopyValueFrom(BatchOffset);
                    r.Inv.IsChecked = inv;
                    if (!r.IsMath)
                    {
                        SetComboText(r.Bw, bw);
                        SetComboText(r.Coup, coup);
                        SetComboText(r.Probe, probe);
                    }
                }
            }
            finally
            {
                _suppressChannelDirty = false;
            }

            int nCh = 0, nM = 0;
            foreach (var r in targets)
            {
                if (r.IsMath) { await ApplyMathRowAsync(r); nM++; }
                else
                {
                    await ApplyChannelCoreAsync(r.Index, r.En.IsChecked == true, ComboText(r.Bw),
                        D(r.Scale, 0.2), D(r.Offset, 0), ComboText(r.Coup), ComboText(r.Probe), r.Inv.IsChecked == true);
                    nCh++;
                }
            }
            await ReadChannelsCoreAsync();
            UpdatePrefix();
            Log($"覆盖并应用：CH {nCh} 个 / MATH {nM} 个（仅“显示开”的通道）");
        }, "覆盖并应用（开着的通道）");
    }

    private (Border chip, System.Windows.Shapes.Ellipse dot, TextBlock text) ChipControls(int ch)
    {
        var r = FindChRow(ch) ?? throw new InvalidOperationException("CH" + ch + " 行不存在");
        return (r.Chip, r.Dot, r.Status);
    }

    // 五态 chip：文字 + 点形态双通道，不只靠颜色
    private void SetChannelState(int ch, ChState state, string? text = null)
    {
        var (chip, dot, tb) = ChipControls(ch);
        dot.BeginAnimation(UIElement.OpacityProperty, null);
        dot.Opacity = 1;

        Color bg, fg, ring;
        bool hollow;
        switch (state)
        {
            case ChState.Pending:
                bg = Color.FromRgb(0xFE, 0xF3, 0xC7); fg = Color.FromRgb(0x92, 0x40, 0x0E);
                ring = Color.FromRgb(0xB4, 0x53, 0x09); hollow = true; break;
            case ChState.Writing:
                bg = Color.FromRgb(0xEF, 0xF6, 0xFF); fg = Color.FromRgb(0x1D, 0x4E, 0xD8);
                ring = Color.FromRgb(0x25, 0x63, 0xEB); hollow = false; break;
            case ChState.Ok:
                bg = Color.FromRgb(0xDC, 0xFC, 0xE7); fg = Color.FromRgb(0x16, 0x65, 0x34);
                ring = Color.FromRgb(0x15, 0x80, 0x3D); hollow = false; break;
            case ChState.Fail:
                bg = Color.FromRgb(0xFE, 0xE2, 0xE2); fg = Color.FromRgb(0x99, 0x1B, 0x1B);
                ring = Color.FromRgb(0xB9, 0x1C, 0x1C); hollow = false; break;
            default:
                bg = Color.FromRgb(0xF1, 0xF5, 0xF9); fg = Color.FromRgb(0x5A, 0x6B, 0x84);
                ring = Color.FromRgb(0x84, 0x90, 0xA0); hollow = true; break;
        }

        chip.Background = new SolidColorBrush(bg);
        tb.Foreground = new SolidColorBrush(fg);
        tb.Text = (state == ChState.Fail ? "⚠ " : string.Empty) + (text ?? state switch
        {
            ChState.Pending => "待应用",
            ChState.Writing => "写入中",
            ChState.Ok => "已同步",
            ChState.Fail => "失败",
            _ => "未读取"
        });

        if (hollow)
        {
            dot.Fill = Brushes.Transparent;
            dot.Stroke = new SolidColorBrush(ring);
            dot.StrokeThickness = 1.4;
        }
        else
        {
            dot.Fill = new SolidColorBrush(ring);
            dot.Stroke = null;
        }

        if (state == ChState.Writing)
        {
            dot.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0.2,
                TimeSpan.FromMilliseconds(600))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever
            });
        }
    }

    private void MarkChannelPending(int ch)
    {
        if (_suppressChannelDirty) return;
        _pending[ch] = true;
        SetChannelState(ch, ChState.Pending);
        UpdatePendingCount();
    }

    private void UpdatePendingCount()
    {
        int n = 0;
        for (int ch = 1; ch <= 4; ch++)
            if (_pending[ch]) n++;
        PendingCountText.Text = n == 0 ? "表格已同步" : $"{n} 项待应用";
    }

    private void ClearPending()
    {
        for (int ch = 1; ch <= 4; ch++)
            _pending[ch] = false;
        UpdatePendingCount();
    }

    // （单通道详情弹窗已移除；耦合/探头/反相 已内联到通道表每行）

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape && DeviceDetailPopup.IsOpen)
        {
            DeviceDetailPopup.IsOpen = false;
            e.Handled = true;
        }
    }

    // B4 栅格开关：只切垫底 Rectangle 的 Visibility，不改布局。
    private void PegboardToggle_Click(object sender, RoutedEventArgs e)
    {
        if (PegboardBackdrop == null || PegboardToggle == null) return;
        PegboardBackdrop.Visibility = PegboardToggle.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }



    private void MainScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 视口宽度变了（首次布局 / 窗口缩放）→ 重算页面宽度，让洞洞板栅格知道"哪里该换行"
        if (e.ViewportWidthChange != 0) SyncPageWidth();

        if (e.VerticalChange == 0)
            return;

        if (DeviceDetailPopup.IsOpen)
            DeviceDetailPopup.IsOpen = false;
    }

    private void MainScroll_SizeChanged(object sender, SizeChangedEventArgs e) => SyncPageWidth();

    /// <summary>
    /// B3：给页面一个明确宽度，洞洞板栅格才知道"该在哪里换行"。
    /// </summary>
    /// <remarks>
    /// 为什么要这段代码：横向滚动改成 <c>Auto</c> 之后，ScrollViewer 用**无限宽**去测量内容，
    /// 于是 <c>WrapPanel</c> 永远不会换行（所有卡排成一行），右侧卡被推到屏幕外。
    /// 这里按"优先填满视口，视口过窄时才允许横向滚动"给 PageGrid 定宽：
    /// <c>宽度 = max(视口宽, 最宽的那张卡的外框宽)</c>。
    /// 最宽的卡 = 通道/数学通道那张（取它的 DesiredSize；第二轮列宽收紧后 624，含 2U 间距 640）。
    /// </remarks>
    private bool _syncingPageWidth;

    /// <summary>布局回调入口（P1-11）：同步防重入——搬卡/MaxWidth 改动会再次触发 SizeChanged，不允许嵌套。</summary>
    private void SyncPageWidth()
    {
        if (_syncingPageWidth) return;
        _syncingPageWidth = true;
        try
        {
            SyncPageWidthCore();
        }
        finally
        {
            _syncingPageWidth = false;
        }
    }

    private void SyncPageWidthCore()
    {
        if (MainScroll == null || PageGrid == null) return;

        double viewport = MainScroll.ViewportWidth;
        if (viewport <= 0 || double.IsNaN(viewport)) return;   // 还没完成首次布局

        // B3.1：取消左右两栏后，页面下限就是"最宽的那张卡"。
        // 通道卡两轮收缩：936 → 712（表头化）→ 624（列宽 = 控件宽 + 8 + 控件居中，外框 640）。
        // 1280 视口（1232）永远装得下，绝不会出现横向滚动条。
        // 上限 960 保留为兜底：万一某天卡内容异常膨胀（例如界面参数字号调得很大），页面也不会失控。
        double widestCard = 640;
        if (ChannelCard != null)
        {
            var size = ChannelCard.CardSize();
            if (size.Width > 0) widestCard = Math.Min(960, size.Width + CardFrame.Gutter);
        }

        double minWidth = widestCard;
        double target = Math.Max(viewport, minWidth);
        if (!PageGrid.Width.Equals(target)) PageGrid.Width = target;

        // B4-4：通道卡右侧列组按视口在三种形态间切换（详见 SyncGenBand）。
        SyncGenBand(viewport, widestCard);

        // B4-2：采样卡"窄空间自动折行"（阈值随列宽变化重核）。
        // 装箱实测（单位 DIP，均含 2U 间距）：通道卡 640 + 时基卡 264 = 904
        //   → 1232 视口下两者同排，余量 328；
        //   采样卡 520 + 触发卡 584 = 1104 → 同排刚好装下，触发卡不会独行留空洞。
        // 也就是说 1280 视口（1232，= MinWidth 下的最小视口）以上**不再触发折行**，
        // 折行分支只剩兜底作用：视口低于「通道卡 + 时基卡」时，时基卡会被挤到第二排，
        // 此时把采样卡字段行压到 MaxWidth=262 能让第二排更紧凑（采样卡外框 520 → 304）。
        // 阈值用实测值推导而不是写死（时基卡宽度也会随单位下拉收紧变）。
        // ⚠ MaxWidth 不能设 NaN（ArgumentException，会在 Loaded 期间的同步布局里打断 Loaded），
        // "不设上限"的正确写法是 PositiveInfinity（MaxWidth 的默认值）。
        // [12-19] 采样卡恢复基线 WrapPanel 两行结构（与提交 3cb1864 一致），折行联动一并恢复。
        double packFloor = widestCard + Footprint(TimebaseCard);
        double acqFieldsMax = viewport < packFloor ? 262 : double.PositiveInfinity;
        if (!AcqFieldsPanel.MaxWidth.Equals(acqFieldsMax)) AcqFieldsPanel.MaxWidth = acqFieldsMax;
    }

    /// <summary>卡片外框宽（含 2U 间距）；卡片尚未布局完时返回 0。</summary>
    /// <param name="card">目标卡片。</param>
    private static double Footprint(Controls.CardFrame? card)
    {
        if (card == null) return 0;
        var size = card.CardSize();
        return size.Width > 0 ? size.Width + CardFrame.Gutter : 0;
    }

    // ---------------- 通道卡右侧列组（B4-4） ----------------

    /// <summary>列组形态：0 = 窄（发生器在 PageGrid 里流动），1 = 上下（时基|采样 上、发生器 下），2 = 左右（发生器在右）。</summary>
    /// <remarks>
    /// 初值必须是 -1（"未初始化"），不能写成某个真实形态：冷启动时卡片还没量出来，
    /// <see cref="SyncPageWidth"/> 会先空跑几帧；若初值恰好等于首帧算出的目标形态，
    /// 那个"形态没变就直接 return"的短路会让两个 MaxWidth 一次都没被设置，
    /// 列组保持 XAML 的 ∞ → 时基/采样/发生器排成一长条换到通道卡下方（实测 1471 冷启动复现）。
    /// </remarks>
    private int _genBandState = -1;

    /// <summary>
    /// 通道卡右侧列组按视口在三种形态间切换。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 三张卡（时基 424×152 / 采样 296×152 / 发生器 656×256，均为含 16 DIP 间距的外框尺寸，
    /// 实测值随卡片内容变）在通道卡(616)右侧怎么摆，取决于右侧还剩多少：
    /// </para>
    /// <list type="number">
    ///   <item><b>形态 2（需 视口 ≥ 616+1080 = 1696，实际升档阈值 1704）</b>：
    ///     左列 时基/采样 竖排 424，右列 发生器 656，整组 1080×384
    ///     —— 高度等于通道卡，通道卡右侧**零竖向空洞**。</item>
    ///   <item><b>形态 1（需 视口 ≥ 616+720 = 1336，实际升档阈值 1344）</b>：
    ///     上排 时基|采样 720×152，下排 发生器 656，整组 720×408。
    ///     发生器落在时基/采样正下方，把原来那块 720×152 的空洞填掉。</item>
    ///   <item><b>形态 0（更窄，例如 1280 视口 1200.8）</b>：右侧只剩 584，720（也小于发生器 656）都装不下。
    ///     采样折到时基下方 → 列组 424×304，
    ///     发生器**移出列组**、作为普通卡在 PageGrid 里紧跟列组流动 ——
    ///     否则列组会被撑成 656 宽、整组换到通道卡下方，通道卡右侧直接空出一整块。</item>
    /// </list>
    /// <para>
    /// 实现只用两个 <c>MaxWidth</c>（外层决定"发生器换不换行"、内层决定"采样换不换行"）
    /// 加一次 <c>Children</c> 搬移；不重建卡片、不动任何卡片内容。卡片之间的 16 DIP 间距由
    /// <see cref="CardFrame"/> 自带，这里不加 Margin。
    /// </para>
    /// <para>
    /// 形态 1 的列组宽取 <c>max(时基+采样, 发生器)</c>：上排是时基|采样，下排是发生器自己一行，
    /// 任一边更宽都得让列组跟上，否则 WrapPanel 会按 MaxWidth 把更宽的那张卡再挤一行，列组高度失控。
    /// </para>
    /// <para>
    /// 形态 1 的底行还带「方案组（一键切换）」卡（用户第 8 条意见：把方案切换放进"发生器右侧、
    /// 采样下方"那块空区）。那块空区只有 ~161×256（1536 视口实测），所以 PresetCard 被改成
    /// 竖排 + 3 行 × 2 列按钮（136×216，外框 152×232）。它**不是无条件**进列组的：
    /// 只有"通道卡 + 列组(含方案组) ≤ 页内容宽"时才进（1536 视口刚好够：1424 ≤ 1432.8），
    /// 窄一档（1471）就退回 PageGrid 的原有位置（运行日志之后），不会顶出横向滚动条。
    /// </para>
    /// <para>
    /// 切换带 8/24 DIP 迟滞（升档 8、降档 24，宽 32 DIP 死区）：形态变化会让页面变高/变矮、
    /// 竖向滚动条随之出现/消失（视口宽跳 17 DIP），死区比这 17 DIP 宽，收敛后不会再翻回去。
    /// </para>
    /// </remarks>
    /// <param name="viewport">页面视口宽度。</param>
    /// <param name="widestCard">最宽卡片的外框宽（通道卡）。</param>
    private void SyncGenBand(double viewport, double widestCard)
    {
        if (GenBand == null || GenBandTop == null || GeneratorCard == null) return;

        double tb = Footprint(TimebaseCard);
        double acq = Footprint(AcqCard);
        double gen = Footprint(GeneratorCard);
        double preset = Footprint(PresetCard);
        // 首帧卡片还没量出来时不要做任何切换（否则会把 MaxWidth 设成 0，整列塌掉）。
        if (tb <= 0 || acq <= 0 || gen <= 0) return;

        double stacked = Math.Max(tb, acq);      // 时基/采样 竖排宽度 = 424
        double sideBySide = tb + acq;            // 时基|采样 并排宽度 = 720
        double widthState2 = stacked + gen;      // 竖排 + 发生器在右 = 424 + 发生器宽
        // 形态 1 的列组宽必须取「时基|采样」和「发生器」两者的 max：
        // 上排是 时基|采样(720)，下排是发生器自己一行。列组宽小于发生器宽时，发生器会被
        //   WrapPanel 按 MaxWidth 挤成两行 → 列组变高、通道卡右侧反而多出一条新洞。
        // 发生器卡按语义重排成 4 组×3 行后宽度涨到 ~656（> 原来的 504，仍 < 720），
        // 所以这里写 max 是给"以后发生器再变宽"兜底；当前实测 max() 取到的仍是 720。
        double widthState1 = Math.Max(sideBySide, gen);   // 发生器在第二行 = max(720, 发生器宽)

        double threshold1 = widestCard + widthState1;   // 616 + 720 = 1336
        double threshold2 = widestCard + widthState2;   // 616 + 424 + 发生器宽

        // 迟滞口径：升档多留 4 DIP、降档要退 24 DIP（死区 28 DIP > 滚动条 17 DIP）。
        // [12-19] 升档余量从 8 收到 4：采样/发生器卡右缘对齐测量卡后列组正好 864（左列 616 + 864 = 1480，
        // 全屏 1920@125% 视口 ≈1487 只剩 7 DIP），旧的 +8 会把形态 1 挡在门外（1488 > 1487）。
        const double UpSlack = 4;
        const double DownSlack = 24;
        int target = viewport >= threshold2 + (_genBandState >= 2 ? -DownSlack : UpSlack) ? 2
                   : viewport >= threshold1 + (_genBandState >= 1 ? -DownSlack : UpSlack) ? 1
                   : 0;

        // P1-11：布局路径不再写日志/诊断文件（原 [诊断] 形态切换日志会触发 Log 卡 UI 更新并重排）。
        // 形态只用来做迟滞记忆，**不能**用它短路后面的写入：两个 MaxWidth 是由实测卡片宽算出来的，
        // 即使形态没变、卡片宽也可能变（首帧 392 → 定宽后 424，或用户切单位导致卡片变宽），
        // 短路会让列组一直停在旧宽度上（冷启动实测：列组 688 而不是 720，发生器换错行）。
        // 下面按"值变了才写"收敛，重复调用是无副作用的。
        _genBandState = target;

        // 内层：形态 2 竖排（采样折到下方），形态 1 并排。
        double topMax = target == 1 ? double.PositiveInfinity : stacked;
        if (!GenBandTop.MaxWidth.Equals(topMax)) GenBandTop.MaxWidth = topMax;

        // 方案组（一键切换）卡：挂进形态 1 的**底行**（发生器右侧），填掉"发生器右侧、采样下方"那格。
        // 三条判定，全用实测值，没有写死数字：
        //   1) 只有形态 1 才有底行（形态 0 列组只有 424 宽；形态 2 是"左列竖排 + 右列发生器"的单行）；
        //   2) 底行宽 = 发生器 + 方案组，列组宽要跟着更宽的那边走；
        //   3) 通道卡 + 列组必须留在**页内容右缘**以内，否则会顶出横向滚动条 / 越出页边距。
        // ⚠ 这条判定**不能**反过来喂给 threshold1/threshold2：列组变宽 → 阈值变 → 形态变 →
        //   方案组又进又出 —— 那就是反馈环（在临界宽度上必然来回翻）。所以形态只用"不含方案组"的
        //   宽度算，方案组进来只把**同一个形态**的列组 MaxWidth 放宽。
        // ⚠ 右边界回到全页统一的网格边距口径（用户第 9 条明确要求撤掉"延展一部分"的写法：
        //   "不再使用加一个延展一部分的方案，而是默认就是留好了面积的方案"）。
        //   网格边距只留 4 DIP（用户第 11 条：全屏 1920 右侧还有很多空白）——真正的右留白 =
        //   网格 4 + ScrollViewer 右 Padding 8 + 竖向滚动条 ~13 ≈ 25，与左侧 24 基本对称；
        //   旧口径 24 会在这之上再叠一层，全屏时右侧留白多出 ~66 DIP。
        //   所以方案组卡的宽度必须自己收进这个口径；收不进就退回 PageGrid，不做越界。
        double contentRight = PageGrid.Width - 4;                     // 页内容右缘（网格边距 4）
        double bottomRow = gen + preset;                              // 底行 = 发生器 + 方案组
        double bandState1 = Math.Max(sideBySide, bottomRow);          // 形态 1 带方案组的列组宽
        bool presetFits = preset > 0 && target == 1 &&
                          widestCard + bandState1 <= contentRight;

        // 外层：形态 2 让发生器留在第一行（右列），形态 1 让它换到第二行，形态 0 移出列组。
        double bandMax = target switch
        {
            2 => widthState2,
            1 => presetFits ? bandState1 : widthState1,
            _ => stacked,
        };
        if (!GenBand.MaxWidth.Equals(bandMax)) GenBand.MaxWidth = bandMax;

        bool genBelongsInBand = target != 0;
        if (genBelongsInBand)
        {
            if (!ReferenceEquals(GeneratorCard.Parent, GenBand))
            {
                if (GeneratorCard.Parent is System.Windows.Controls.Panel old) old.Children.Remove(GeneratorCard);
                GenBand.Children.Add(GeneratorCard);
            }
        }
        else
        {
            if (!ReferenceEquals(GeneratorCard.Parent, RightCol))
            {
                if (GeneratorCard.Parent is System.Windows.Controls.Panel old) old.Children.Remove(GeneratorCard);
                // 形态 0：发生器移出列组，插回右列（列组下方、测量卡上方）——右列是纵排 StackPanel，
                // 与列组/测量卡的间距恒为 2U，不受左列通道卡高度影响。
                int bandIndex = RightCol.Children.IndexOf(GenBand);
                RightCol.Children.Insert(bandIndex >= 0 ? bandIndex + 1 : RightCol.Children.Count, GeneratorCard);
            }
        }

        // 方案组：进得去就插在 GeneratorCard 之后（同一底行），进不去就回 PageGrid 原来那一带
        // （运行日志之后、测量之前 —— 与 XAML 里的声明顺序一致，别让它掉到页面最底）。
        if (PresetCard == null) return;
        if (presetFits)
        {
            if (!ReferenceEquals(PresetCard.Parent, GenBand))
            {
                if (PresetCard.Parent is System.Windows.Controls.Panel old) old.Children.Remove(PresetCard);
                int genIndex = GenBand.Children.IndexOf(GeneratorCard);
                GenBand.Children.Insert(genIndex >= 0 ? genIndex + 1 : GenBand.Children.Count, PresetCard);
            }
        }
        else
        {
            if (!ReferenceEquals(PresetCard.Parent, PageGrid))
            {
                if (PresetCard.Parent is System.Windows.Controls.Panel old) old.Children.Remove(PresetCard);
                int logIndex = PageGrid.Children.IndexOf(LogCard);
                PageGrid.Children.Insert(logIndex >= 0 ? logIndex + 1 : PageGrid.Children.Count, PresetCard);
            }
        }
    }

    private void UpdateChannelSummaries()
    {
        foreach (var r in _chanRows)
        {
            if (r.IsMath) continue;
            var scaleText = TryNum(r.Scale.Text, out var scaleV) ? FmtNum(Inv(scaleV)) : "无效";
            var offsetText = TryNum(r.Offset.Text, out var offsetV) ? FmtNum(Inv(offsetV)) : "无效";
            var text =
                $"CH{r.Index} · 显示 {(r.En.IsChecked == true ? "开" : "关")} · {ComboText(r.Bw)} · {scaleText} V/div · 偏移 {offsetText} V\n" +
                $"{ComboText(r.Coup)} 耦合 · 探头 {ComboText(r.Probe)} · {(r.Inv.IsChecked == true ? "反相" : "未反相")}";
            r.Chip.ToolTip = text;
            System.Windows.Automation.AutomationProperties.SetHelpText(r.Chip, text);
        }
    }

    private async Task ApplyChannelCoreAsync(int ch, bool? enabled, string? bw, double? scale, double? offset,
        string? coupling = null, string? probe = null, bool? invert = null)
    {
        var scope = RequireScope();
        await OnUiAsync(() => SetChannelState(ch, ChState.Writing));
        try
        {
            // SW-08 / P1-F2: 排空 + 下发 + 写后校验放在**同一个独占租约**里。
            // 只放同一个 Task.Run 不够：Write/Query 各自进出锁，轮询线程能插进来"弹走"错误码
            // （QA 实测被插 28 次）。持租约期间 TryQuery/Ping 的 TryEnter(...,0) 必然失败 → 跳过，
            // 错误队列只归本批所有。注意块内不能有 await（Monitor 有线程亲和性）。
            // 租约 12s：覆盖 Query 最坏 8s（4s 读超时 + 4s 重试）。MATH 收敛循环本身不连续持锁
            // （逐条命令往返 + Sleep 之间是释放的），正常等锁上限只有 Sleep 的 ~1.2s，
            // 用 5s 会在"设备正在读超时"时误报"示波器忙（等锁超时）"。
            string err = "";
            await Task.Run(() =>
            {
                using (scope.LockExclusive(TimeSpan.FromSeconds(12)))
                {
                    // SW-08 补充：:SYST:ERR? 是共享队列，历史遗留错误（SCPI 控制台试错、上次失败没人读）
                    // 会让每次下发都误报"失败"。所以先最多读 4 次把队列排空，读到 No error 即停。
                    bool drained = false;
                    for (int i = 0; i < 4; i++)
                    {
                        if (IsScpiNoError(scope.Query(":SYST:ERR?")))
                        {
                            drained = true;
                            break;
                        }
                    }
                    if (!drained)
                        Log($"CH{ch} 下发前错误队列未清空（连读 4 次仍有历史错误），本次错误码可能是旧的");

                    if (enabled.HasValue)
                        scope.Write($":CHAN{ch}:DISP {(enabled.Value ? "ON" : "OFF")}");
                    if (!string.IsNullOrWhiteSpace(bw))
                        scope.Write($":CHAN{ch}:BWL {bw}");
                    if (scale.HasValue && scale.Value > 0)
                        scope.Write($":CHAN{ch}:SCAL {Inv(scale.Value)}");
                    if (offset.HasValue)
                        scope.Write($":CHAN{ch}:OFFS {Inv(offset.Value)}");
                    if (!string.IsNullOrWhiteSpace(coupling))
                        scope.Write($":CHAN{ch}:COUP {coupling}");
                    if (!string.IsNullOrWhiteSpace(probe))
                        scope.Write($":CHAN{ch}:PROB {probe.Replace("X", "")}");
                    if (invert.HasValue)
                        scope.Write($":CHAN{ch}:INV {(invert.Value ? "ON" : "OFF")}");

                    // SW-08: 写完这 7 条命令后回读一次错误队列。设备对非法参数会返 -100/-113
                    // （例如带宽/耦合 token 不被接受），以前不管结果一律置"已同步"，等于谎报成功。
                    err = scope.Query(":SYST:ERR?");
                }
            });

            await OnUiAsync(() =>
            {
                if (coupling != null) _coupling[ch] = coupling;
                if (probe != null) _probe[ch] = probe;
                if (invert.HasValue) _inverted[ch] = invert.Value;

                if (!IsScpiNoError(err))
                {
                    // 失败时明确"本行仍未应用"：置 pending + 刷新计数。
                    // （原来只写注释不动 _pending，若该通道此前是 false，chip 显示"失败"而
                    //  底部仍显示"表格已同步"，两处自相矛盾。）
                    _pending[ch] = true;
                    SetChannelState(ch, ChState.Fail, "失败 " + ScpiErrorCode(err));
                    UpdatePendingCount();
                    Log($"CH{ch} 下发后设备报错: {err}（已回读 :SYST:ERR?，未标记已同步）");
                }
                else
                {
                    _pending[ch] = false;
                    SetChannelState(ch, ChState.Ok);
                    UpdatePendingCount();
                }
            });
            if (!IsScpiNoError(err))
                return;
        }
        catch
        {
            await OnUiAsync(() => SetChannelState(ch, ChState.Fail));
            throw;
        }
    }

    // SW-08: :SYST:ERR? 的正常回包是 `0,"No error"`。只认错误码为 0；
    // 空回包（个别机型/超时前撕掉）也按"无错误"处理，避免每行都误报失败。
    private static bool IsScpiNoError(string? raw)
    {
        var s = (raw ?? string.Empty).Trim();
        if (s.Length == 0)
            return true;
        var comma = s.IndexOf(',');
        var code = (comma > 0 ? s[..comma] : s).Trim().Trim('"');
        return code == "0";
    }

    // 取错误队列回包里的错误码部分（`-113,"Undefined header"` → `-113`），用于界面显示「失败 -113」。
    private static string ScpiErrorCode(string? raw)
    {
        var s = (raw ?? string.Empty).Trim();
        var comma = s.IndexOf(',');
        var code = (comma > 0 ? s[..comma] : s).Trim().Trim('"');
        return string.IsNullOrWhiteSpace(code) ? "?" : code;
    }

    private async Task ReadChannelsCoreAsync()
    {
        var scope = RequireScope();
        var rows = new List<ChanRow>();
        await OnUiAsync(() =>
        {
            _suppressChannelDirty = true;
            rows = _chanRows.Where(r => !r.IsMath).ToList();
        });
        try
        {
            foreach (var r in rows)
            {
                int ch = r.Index;
                var values = await Task.Run(() => new[]
                {
                    scope.Query($":CHAN{ch}:DISP?"),
                    scope.Query($":CHAN{ch}:BWL?"),
                    scope.Query($":CHAN{ch}:SCAL?"),
                    scope.Query($":CHAN{ch}:OFFS?"),
                    scope.Query($":CHAN{ch}:COUP?"),
                    scope.Query($":CHAN{ch}:PROB?"),
                    scope.Query($":CHAN{ch}:INV?")
                });
                await OnUiAsync(() =>
                {
                    var en = values[0];
                    var bw = values[1];
                    var sc = values[2];
                    var of = values[3];
                    var cp = values[4];
                    var pr = values[5];
                    var iv = values[6];
                    r.En.IsChecked = en.Trim() == "1";
                    SetComboText(r.Bw, bw.Trim());
                    r.Scale.Text = FmtNum(sc);
                    r.Offset.Text = FmtNum(of);
                    SetComboText(r.Coup, CouplingCombo(cp));
                    SetComboText(r.Probe, ProbeCombo(pr));
                    r.Inv.IsChecked = iv.Trim() == "1" || iv.Trim().Equals("ON", StringComparison.OrdinalIgnoreCase);
                    _coupling[ch] = CouplingCombo(cp);
                    _probe[ch] = ProbeCombo(pr);
                    _inverted[ch] = r.Inv.IsChecked == true;
                    SetChannelState(ch, ChState.Ok, en.Trim() == "1" ? "已同步" : "已关闭");
                });
            }
        }
        finally
        {
            await OnUiAsync(() => _suppressChannelDirty = false);
        }
        await OnUiAsync(ClearPending);

        var mathRows = new List<ChanRow>();
        await OnUiAsync(() =>
        {
            foreach (var r in _chanRows) if (r.IsMath) mathRows.Add(r);
        });
        foreach (var r in mathRows)
        {
            try { await ReadMathRowAsync(r); }
            catch (Exception ex)
            {
                await OnUiAsync(() => r.Status.Text = "读取失败");
                Log($"MATH{r.Index} 读取失败: {ex.Message}");
            }
        }

        await OnUiAsync(() =>
        {
            UpdateChannelSummaries();
            UpdatePrefix();
        });
    }

    // 设备回读（耦合 DC/AC/GND；探头 1/10/100）→ 下拉显示项。
    private static string CouplingCombo(string raw)
    {
        var s = (raw ?? "").Trim().ToUpperInvariant();
        if (s.Contains("GND")) return "GND";
        if (s.Contains("AC")) return "AC";
        return "DC";
    }

    private static string ProbeCombo(string raw)
    {
        var s = (raw ?? "").Trim().ToUpperInvariant().TrimEnd('X');
        if (s == "100") return "100X";
        if (s == "10") return "10X";
        return "1X";
    }

    // 自动匹配：算完直接下发到示波器，不再只是填输入框。
    private async void AutoTimebase_Click(object sender, RoutedEventArgs e)
    {
        var freq = D(FreqBox, 10);
        var periods = D(PeriodsBox, 5);
        if (freq <= 0 || periods <= 0)
        {
            MessageBox.Show(this, "频率和周期数必须大于 0");
            return;
        }
        var seconds = ScopeRanging.TimebaseForFrequency(freq, periods);
        TimebaseBox.SetBaseValue(seconds);
        Log($"自动时基: {freq} Hz, {periods} 周期 -> {seconds:G6} s/div");
        try
        {
            await SetTimebaseCoreAsync(seconds);
        }
        catch (Exception ex)
        {
            Log("自动时基下发失败: " + ex.Message);
            MessageBox.Show(this, ex.Message, "ScopeWorkbench", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void SetTimebase_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () => await SetTimebaseCoreAsync(D(TimebaseBox, 0.05)));
    }

    private async Task SetTimebaseCoreAsync(double seconds)
    {
        var scope = RequireScope();
        await Task.Run(() => scope.Write(":TIM:SCAL " + Inv(seconds)));
        var readback = await Task.Run(() => scope.Query(":TIM:SCAL?"));
        await OnUiAsync(() =>
        {
            TimebaseBox.SetBaseValue(double.TryParse(readback, NumberStyles.Float, CultureInfo.InvariantCulture, out var tbSec0) ? tbSec0 : 0);
            TimebaseStatusText.Text = FmtSeconds(double.TryParse(readback, NumberStyles.Float, CultureInfo.InvariantCulture, out var tbSec) ? tbSec : 0) + "/div";
            UpdatePrefix();
        });
        Log("时基设置为 " + FmtNum(readback) + " s/div");
    }

    private async void NudgeTimebaseMinus_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () => await NudgeTimebaseCoreAsync(-1));
    }

    private async void NudgeTimebasePlus_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () => await NudgeTimebaseCoreAsync(1));
    }

    private async Task NudgeTimebaseCoreAsync(int direction)
    {
        var scope = RequireScope();
        // [12-19] 微调开关（AcqVernierCheck）勾着时，微调步进结束不要把仪器的 :TIM:VERN 关掉。
        bool keepVernier = AcqVernierCheck.IsChecked == true;
        await Task.Run(() =>
        {
            scope.Write(":TIM:VERN ON");
            // Verified: INCRease reduces the timebase on this firmware.
            scope.Write(direction > 0 ? ":SYST:KEY:DECRease HSCale,1" : ":SYST:KEY:INCRease HSCale,1");
            if (!keepVernier) scope.Write(":TIM:VERN OFF");
        });
        var readback = await Task.Run(() => scope.Query(":TIM:SCAL?"));
        await OnUiAsync(() =>
        {
            TimebaseBox.SetBaseValue(TryNum(readback, out var tbVal) ? tbVal : 0);
            TimebaseStatusText.Text = readback + " s/div";
            UpdatePrefix();
        });
    }

    private async void ApplyAcquisition_Click(object sender, RoutedEventArgs e)
    {
        int avg = TryNum(AcqAvgBox.Text, out var a) ? (int)Math.Round(a) : 8;
        await RunUiAsync(async () =>
        {
            await ApplyAcquisitionCoreAsync(ComboText(AcqModeBox), ComboText(MemoryDepthBox), ClampAvg(avg),
                ComboText(AcqDispBox), AcqAaliasCheck.IsChecked == true, AcqVernierCheck.IsChecked == true);
            await ReadAcquisitionCoreAsync();
        }, "采样设置已下发");
    }

    // [12-19] 开关量回读（:ACQ:AAL? / :TIM:VERN? 返回 1|0，其它命令可能回 ON|OFF）。
    private static bool? ParseOnOffReadback(string raw)
    {
        var s = (raw ?? string.Empty).Trim();
        if (s.Length == 0) return null;
        if (s == "1" || s.StartsWith("ON", StringComparison.OrdinalIgnoreCase)) return true;
        if (s == "0" || s.StartsWith("OFF", StringComparison.OrdinalIgnoreCase)) return false;
        return null;
    }

    // 平均次数只取 2 的幂（:ACQuire:AVERages 范围 3~1048576，手册 2-4），越界时就近取合法值。
    private static int ClampAvg(int n)
    {
        int[] allowed = { 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384, 32768, 65536, 131072, 262144, 524288, 1048576 };
        int best = allowed[0];
        foreach (var v in allowed) if (Math.Abs(v - n) < Math.Abs(best - n)) best = v;
        return best;
    }

    private async void ReadAcquisition_Click(object sender, RoutedEventArgs e) => await RunUiAsync(ReadAcquisitionCoreAsync);

    private async Task ReadAcquisitionCoreAsync()
    {
        var scope = RequireScope();
        var r = await Task.Run(() => new[]
        {
            scope.Query(":ACQuire:SRATe?", 5000),
            scope.Query(":ACQuire:MDEPth?", 5000),
            scope.Query(":ACQuire:AVERages?", 5000),
            scope.Query(":TIM:MODE?", 5000),
            scope.Query(":ACQuire:AALias?", 5000),
            scope.Query(":TIMebase:VERNier?", 5000)
        });
        // 采样卡原本有一条常驻的「采样率 / 实际深度 / 平均次数」提示行，用户删掉了（省高度），
        // 读数改为只进运行日志；平均次数仍回填到输入框。
        Log($"采样读取：采样率 {SiNum(r[0], "Sa/s")} · 实际深度 {SiNum(r[1], "pts")} · 平均 {FmtNum(r[2])} · 显示方式 {TimebaseModeDisplay(r[3])}" +
            $" · 抗混叠 {(ParseOnOffReadback(r[4]) == true ? "开" : "关")} · 微调 {(ParseOnOffReadback(r[5]) == true ? "开" : "关")}");
        if (TryNum(r[2], out var avg)) AcqAvgBox.Text = ((int)Math.Round(avg)).ToString();
        // 显示方式回填（MAIN/XY/ROLL → YT/XY/滚动）
        SetComboText(AcqDispBox, TimebaseModeDisplay(r[3]));
        // 抗混叠 / 微调开关回填
        if (ParseOnOffReadback(r[4]) is bool aal) AcqAaliasCheck.IsChecked = aal;
        if (ParseOnOffReadback(r[5]) is bool vern) AcqVernierCheck.IsChecked = vern;
    }

    // 把 2E+09 这种读数换成 2 GSa/s 这类工程写法。
    private static string SiNum(string raw, string unit)
    {
        if (!TryNum(raw, out var v)) return raw;
        double a = Math.Abs(v);
        if (a >= 1e9) return (v / 1e9).ToString("0.###", CultureInfo.InvariantCulture) + " G" + unit;
        if (a >= 1e6) return (v / 1e6).ToString("0.###", CultureInfo.InvariantCulture) + " M" + unit;
        if (a >= 1e3) return (v / 1e3).ToString("0.###", CultureInfo.InvariantCulture) + " k" + unit;
        return FmtNum(raw) + " " + unit;
    }

    private async Task ApplyAcquisitionCoreAsync(string mode, string depth, int averages = 0, string? dispMode = null,
        bool? aalias = null, bool? vernier = null)
    {
        var scope = RequireScope();
        var before = await Task.Run(() => scope.Query(":TRIG:STAT?"));
        await Task.Run(() => scope.Write(":RUN"));
        await Task.Delay(100);
        // mode 既可能是界面中文（应用采样按钮），也可能是旧方案里的 SCPI 短令牌（应用方案），
        // AcqModeFull 两种都认。
        var fullMode = AcqModeFull(mode);
        await Task.Run(() => scope.Write(":ACQ:TYPE " + fullMode));
        await Task.Delay(100);
        if (averages > 0 && fullMode == "AVERages")
        {
            await Task.Run(() => scope.Write(":ACQ:AVER " + averages));
            await Task.Delay(100);
        }
        await Task.Run(() => scope.Write(":ACQ:MDEP " + depth));
        await Task.Delay(100);
        // 用户第 17 条：显示方式（MAIN=YT / XY / ROLL=滚动）。
        // null = 旧调用方（方案恢复等）不涉及显示方式，保持仪器现状不动。
        string? tmReadback = null;
        if (!string.IsNullOrWhiteSpace(dispMode))
        {
            await Task.Run(() => scope.Write(":TIM:MODE " + TimebaseModeFull(dispMode)));
            await Task.Delay(100);
            tmReadback = await Task.Run(() => scope.Query(":TIM:MODE?"));
        }
        // [12-19] 抗混叠（:ACQuire:AALias）/ 微调（水平时基 :TIMebase:VERNier）：null = 旧调用方不涉及，保持仪器现状。
        string? aalReadback = null;
        string? vernReadback = null;
        if (aalias.HasValue)
        {
            await Task.Run(() => scope.Write(":ACQuire:AALias " + (aalias.Value ? "ON" : "OFF")));
            await Task.Delay(80);
            aalReadback = await Task.Run(() => scope.Query(":ACQuire:AALias?"));
        }
        if (vernier.HasValue)
        {
            await Task.Run(() => scope.Write(":TIMebase:VERNier " + (vernier.Value ? "ON" : "OFF")));
            await Task.Delay(80);
            vernReadback = await Task.Run(() => scope.Query(":TIMebase:VERNier?"));
        }
        var type = await Task.Run(() => scope.Query(":ACQ:TYPE?"));
        var md = await Task.Run(() => scope.Query(":ACQ:MDEP?"));
        if (before.Equals("STOP", StringComparison.OrdinalIgnoreCase))
            await Task.Run(() => scope.Write(":STOP"));
        await OnUiAsync(() =>
        {
            AcqStatusText.Text = $"{type} / {md}";
            if (aalReadback != null && ParseOnOffReadback(aalReadback) is bool aal) AcqAaliasCheck.IsChecked = aal;
            if (vernReadback != null && ParseOnOffReadback(vernReadback) is bool vern) AcqVernierCheck.IsChecked = vern;
        });
        var extra = (aalReadback == null ? "" : $" · 抗混叠 {(ParseOnOffReadback(aalReadback) == true ? "开" : "关")}") +
                    (vernReadback == null ? "" : $" · 微调 {(ParseOnOffReadback(vernReadback) == true ? "开" : "关")}");
        Log(tmReadback == null
            ? $"采样设置: {type}, 深度 {md}{extra}"
            : $"采样设置: {type}, 深度 {md}, 显示方式 {TimebaseModeDisplay(tmReadback)}（回读 {tmReadback.Trim()}）{extra}");
    }

    // ---------------- Trigger / single ----------------

    private async void ApplyTrigger_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () => await ApplyTriggerCoreAsync(
            ComboText(TrigSourceBox), ComboText(TrigEdgeBox), D(TrigLevelBox, 0)));
    }

    // 「隐藏菜单」：模拟前面板 Menu off 键。MSO5000 无独立的 :MENU ON/OFF 命令，
    // 只有 :SYSTem:KEY:PRESs MOFF，且是 toggle（按一次隐藏右侧菜单，再按恢复）。
    private async void MenuOff_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            var scope = RequireScope();
            await Task.Run(() => scope.Write(":SYSTem:KEY:PRESs MOFF"));
            Log("已发送 Menu off（切换屏幕右侧菜单显示；MOFF 为切换动作，连发两次会还原）");
        });
    }

    private async Task ApplyTriggerCoreAsync(string source, string edge, double level)
    {
        var scope = RequireScope();
        var chan = ChanName(source);
        await Task.Run(() =>
        {
            // 示波器只接受 CHANn，CHn 会被 -100 拒绝；电平必须在触发源通道上才有效。
            scope.Write(":TRIG:EDGE:SOUR " + chan);
            scope.Write(":TRIG:EDGE:SLOPE " + (edge == "NEG" ? "NEGative" : "POSitive"));
            scope.Write(":TRIG:EDGE:LEV " + Inv(level));
        });
        var read = await Task.Run(() => $"{scope.Query(":TRIG:EDGE:SOUR?")}, {scope.Query(":TRIG:EDGE:SLOPE?")}, {scope.Query(":TRIG:EDGE:LEV?")} V");
        await OnUiAsync(() => SetTriggerPolled(read));
        Log("触发设置: " + read);
        if (!read.StartsWith(chan, StringComparison.OrdinalIgnoreCase))
            Log($"警告：触发源回读与设置不一致（设置 {chan}，回读 {read}）");
    }

    private async void Single_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            // [12-13 用户要求] SINGLE 用第二行（单次/复位专用）的通道/边沿/电平，
            // 不再取第一行常规触发，也不再有"默认回退"。
            SyncSingleTrigFollow();   // 跟随源：用当前 Vpp 再对齐一次电平（Vpp 经方案/实机同步改动是静默的）
            var status = await ArmSingleCoreAsync(
                ComboText(TrigSingleSourceBox), ComboText(TrigSingleEdgeBox), D(TrigSingleLevelBox, 0));
            SetTriggerNotice(status == "WAIT"
                ? "已布防 WAIT，等待触发"
                : $"单次已完成（{status}）；若信号持续存在会立刻触发并 STOP", TimeSpan.FromMinutes(1));
            StartSingleWatcher();
        });
    }

    // RUN/STOP 单键切换：按当前 :TRIG:STAT? 取反。STOP 状态下发 :RUN，其余（RUN/TD/WAIT/AUTO）下发 :STOP。
    private async void RunStop_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            var scope = RequireScope();
            var before = await Task.Run(() => scope.Query(":TRIG:STAT?"));
            bool isStopped = before.Equals("STOP", StringComparison.OrdinalIgnoreCase);
            await Task.Run(() => scope.Write(isStopped ? ":RUN" : ":STOP"));
            await Task.Delay(300);
            var after = await Task.Run(() => scope.Query(":TRIG:STAT?"));
            UpdateRunStopUi(after);
            SetTriggerPolled($"触发状态: {after}");
            TimebaseStatusText.Text = $"状态 {after} / {ComboText(AcqModeBox)}";
            Log($"采集状态: {before} → {after}");
        });
    }

    private void UpdateRunStopUi(string? status)
    {
        if (RunStopButton == null) return;
        bool stopped = string.Equals(status, "STOP", StringComparison.OrdinalIgnoreCase);
        RunStopButton.Content = stopped ? "RUN 采集" : "STOP 采集";
        RunStopButton.Style = (Style)FindResource(stopped ? "GoodOutlineButton" : "DangerOutlineButton");
        if (RunStopHint != null) RunStopHint.Text = "当前：" + (string.IsNullOrWhiteSpace(status) ? "—" : status);
    }

    /// <summary>
    /// 估算当前时基下一帧的扫屏时间（≈14 格 × s/div）。
    /// 12-13 用户指正：RUN→WAIT 不是一瞬间的事——慢时基/慢触发（如 0.1Hz + 2s/div，一帧 ≈28s）下
    /// 示波器要等当前帧扫完才重新布防，所有跟单次布防相关的等待都必须按时基伸缩，不能用固定秒数。
    /// </summary>
    private double TimebaseFrameSeconds()
    {
        double tb = 0;
        double.TryParse(TimebaseBox.Text.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out tb);
        if (tb <= 0) tb = 0.001;   // 读不到时按 1ms/div 兜底，退化为原来的短等待
        return tb * 14;
    }

    private async Task<string> ArmSingleCoreAsync(string source, string edge, double level)
    {
        var scope = RequireScope();
        await ApplyTriggerCoreAsync(source, edge, level);
        await Task.Run(() => scope.Write(":SINGle"));
        var status = "";
        // 布防超时 = 10s 基础 + 2 倍帧时间：0.1Hz/2s/div 下 ≈66s，覆盖"等当前帧扫完才进 WAIT"的情形；
        // 快时基下仍退化为 ~10s，行为与原来一致。
        var frame = await OnUiAsync(TimebaseFrameSeconds);
        var end = DateTime.UtcNow.AddSeconds(Math.Max(10, 10 + 2 * frame));
        DateTime? doneFirstSeen = null;
        while (DateTime.UtcNow < end)
        {
            status = await Task.Run(() => scope.Query(":TRIG:STAT?"));
            // WAIT=已布防等待触发：立刻返回。
            if (status == "WAIT") return status;
            // TD/STOP 可能是“布防后信号立刻过阈、单次瞬间完成”，也可能是刚下发 :SINGle 时还没轮到
            // 示波器切换状态、查询仍回上一条命令遗留的旧 STOP（12-17 实测快时基 :RUN→:SINGle 后
            // 第一查就回 STOP，误报“单次布防后立即完成”把复位捕获掐断）。只有该状态持续 ≥300 ms
            // 才认作真实完成；若中途变成 WAIT 则继续按已布防处理。
            if (status is "TD" or "STOP")
            {
                doneFirstSeen ??= DateTime.UtcNow;
                if ((DateTime.UtcNow - doneFirstSeen.Value).TotalMilliseconds >= 300)
                    return status;
            }
            else
            {
                doneFirstSeen = null;
            }
            await Task.Delay(150);
        }
        return status;
    }

    private void StartSingleWatcher()
    {
        if (_selfCalRunning)
        {
            Log("自校正运行中，暂不启动 SINGLE 监视");
            return;
        }
        // [12-13] 在 UI 线程先取好"常规触发"配置快照（watcher 后台线程不能碰控件），
        // 单次完成后恢复第一行常规触发用
        _normalTrigSrc = ComboText(TrigSourceBox);
        _normalTrigEdge = ComboText(TrigEdgeBox);
        _normalTrigLevel = D(TrigLevelBox, 0);
        // P1-7：CTS 由 watcher 任务自己 Dispose（先 Cancel 旧任务，不在别人还在用时释放）。
        var cts = new CancellationTokenSource();
        var oldCts = _singleWatchCts;
        _singleWatchCts = cts;
        try { oldCts?.Cancel(); } catch (ObjectDisposedException) { }
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                var end = DateTime.UtcNow.AddSeconds(60);
                while (!token.IsCancellationRequested && !_appLifetimeCts.IsCancellationRequested && DateTime.UtcNow < end)
                {
                    try
                    {
                        var status = _scope?.Query(":TRIG:STAT?") ?? "";
                        if (status == "STOP")
                        {
                            // [12-13 用户要求] 单次完成后恢复第一行"常规触发"配置，不再写死 CH3。
                            // normalXxx 在启动 watcher 前已于 UI 线程取好（后台线程不能碰控件）。
                            _scope?.Write(":TRIG:EDGE:SOUR " + ChanName(_normalTrigSrc));
                            _scope?.Write(":TRIG:EDGE:SLOPE " + (_normalTrigEdge == "NEG" ? "NEGative" : "POSitive"));
                            _scope?.Write(":TRIG:EDGE:LEV " + Inv(_normalTrigLevel));
                            await Dispatcher.InvokeAsync(() =>
                            {
                                SetTriggerNotice($"已 STOP，触发源恢复常规（{_normalTrigSrc}）", TimeSpan.FromSeconds(30));
                            });
                            Log("单次采集 STOP，触发源恢复常规: " + _normalTrigSrc);
                            return;
                        }
                    }
                    catch (Exception ex)
                    {
                        await Dispatcher.InvokeAsync(() => Log("单次监视失败: " + ex.Message));
                        return;
                    }
                    await Task.Delay(200, token);
                }
            }
            catch (OperationCanceledException)
            {
                // 取消/关窗：正常退出
            }
            finally
            {
                if (ReferenceEquals(_singleWatchCts, cts)) _singleWatchCts = null;
                cts.Dispose();
            }
        });
    }

    private async void ResetCapture_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            // ESP 端一次 P 命令就完成「翻转-保持-翻回」一个脉冲，不需要外部循环。
            var pulseCmd = BuildEspPulseCommand(out var pulseMs);
            // [12-13 用户要求] 触发参数取第二行（单次/复位专用），不再自动放置、不再取第一行
            SyncSingleTrigFollow();   // 跟随源：用当前 Vpp 再对齐一次电平
            var singleSrc = ComboText(TrigSingleSourceBox);
            var singleEdge = ComboText(TrigSingleEdgeBox);
            var singleLevel = D(TrigSingleLevelBox, 0);
            var phaseGate = ResetPhaseGateToggle.IsChecked == true;
            var freq = D(GenFreqBox, 0);
            // 12-17 用户要求：直接用「测量方案2」，打开测量项 + 统计显示（顺序不重排、不自定义项）
            await PrepareResetCaptureMeasureAsync();
            // 12-17 实测（跟随源 1 kHz → 0.5 ms/div 仍报“CH4 摆幅仅 13.75 mV”的根因）：
            // 示波器顶栏 D = 水平触发延迟 :TIM:OFFS 残留 500 ms，快时基下屏窗整体落在触发后 500 ms，
            // 复位瞬态被挪出屏外，NORM 读回 / 截图都是已回充的平线。复位捕获期间把 D 归零，
            // 让触发点回到屏中央（捕获后保持 0，便于实机看瞬态与放光标；不动 :CURSor）。
            try
            {
                var offsRaw = (await Task.Run(() => RequireScope().Query(":TIM:OFFS?", 3000))).Trim();
                if (TryNum(offsRaw, out var offsSec) && Math.Abs(offsSec) > 1e-6)
                {
                    await Task.Run(() => RequireScope().Write(":TIM:OFFS 0"));
                    var offsChk = (await Task.Run(() => RequireScope().Query(":TIM:OFFS?", 3000))).Trim();
                    Log($"[复位捕获] 触发延迟 D={offsSec * 1e3:G6} ms 非 0 → 归零（回读 {offsChk}）");
                }
            }
            catch (Exception ex)
            {
                Log("[复位捕获] 读取/归零触发延迟失败（不改水平位移）: " + ex.Message);
            }

            const int maxTry = 12;
            string reply = "";
            string final = "";
            double phaseDeg = double.NaN;
            bool phaseOk = false;
            int tries = phaseGate ? maxTry : 1;
            for (int attempt = 1; attempt <= tries; attempt++)
            {
                await EnsureRechargedAsync(singleSrc);
                var status = await ArmSingleCoreAsync(singleSrc, singleEdge, singleLevel);
                if (status != "WAIT")
                {
                    // 12-13 用户指正：超时后的提示要分状态说——
                    //   还在 RUN = 布防等待没结束（慢时基要等当前帧扫完，超时已按时基伸缩），不是 CH4 的锅；
                    //   TD/STOP = 布防后信号立刻过阈、单次瞬间完成，复位脉冲没被等住 —— 这才是过阈。
                    if (status is "TD" or "STOP")
                        throw new InvalidOperationException(
                            $"单次布防后立即完成（{status}）。触发源 {singleSrc} 上已有信号越过触发电平（{singleEdge} {singleLevel:G3} V），" +
                            "请把第二行电平调到保持线基线之外后重试。");
                    throw new InvalidOperationException(
                        $"单次未进入 WAIT（当前 {status}，已按时基等待约 {TimebaseFrameSeconds() * 2 + 10:G3} 秒）。" +
                        "慢时基下示波器要等当前帧扫完才重新布防；若远超一帧时间仍未 WAIT，" +
                        "请检查触发源设置或示波器状态。");
                }
                SetTriggerNotice(phaseGate
                    ? $"WAIT，发送复位脉冲（第 {attempt}/{tries} 次）"
                    : "WAIT，开始发送复位脉冲", TimeSpan.FromMinutes(2));
                reply = await EspCommandWithRediscoveryAsync(e => e.Command(pulseCmd, waitForPulse: true));
                _espHigh = reply.TrimEnd().EndsWith("HIGH", StringComparison.OrdinalIgnoreCase);
                UpdateEspLevelUi();
                EspInfoText.Text = OneLine(reply);
                Log($"复位脉冲 {pulseCmd}（{pulseMs:G6} ms）第 {attempt} 次: {reply}");
                // 触发点到帧尾还有半个屏要扫（触发点默认居中 → ≈0.5~1 帧），0.1Hz/2s/div 下 15 秒不够
                var stopEnd = DateTime.UtcNow.AddSeconds(Math.Max(15, TimebaseFrameSeconds() + 8));
                final = "";
                while (DateTime.UtcNow < stopEnd)
                {
                    final = await Task.Run(() => RequireScope().Query(":TRIG:STAT?"));
                    if (final == "STOP") break;
                    await Task.Delay(200);
                }
                if (!phaseGate)
                {
                    phaseOk = true;
                    break;
                }
                // 初相检查：ESP 实际保持时长定释放时刻；读 CH3 输入正弦、CH4 仅用于找复位下降沿
                var pulseActual = ParseEspPulseActualSeconds(reply) ?? pulseMs / 1000.0;
                var (ok, deg, info) = await AnalyzeResetPhaseAsync(RequireScope(), pulseActual, freq);
                phaseOk = ok;
                phaseDeg = deg;
                if (!ok)
                {
                    Log($"[初相] 无法判断，保留本次：{info}");
                    break;
                }
                if (deg > 0)
                {
                    if (attempt < tries)
                    {
                        Log($"[初相] {info} → 初相 > 0，自动重抓（第 {attempt}/{tries} 次弃用）");
                        SetTriggerNotice($"初相 {deg:+0.0}° > 0，自动重抓（第 {attempt + 1}/{tries} 次）", TimeSpan.FromMinutes(1));
                        continue;
                    }
                    Log($"[初相] {info} → 已达 {tries} 次上限，保留本次");
                    break;
                }
                Log($"[初相] {info} → 初相 ≤ 0，通过");
                break;
            }
            // [12-13 用户要求] 捕获结束恢复第一行"常规触发"配置，不再写死 CH3
            await ApplyTriggerCoreAsync(ComboText(TrigSourceBox), ComboText(TrigEdgeBox), D(TrigLevelBox, 0));
            var endNote = phaseGate && phaseOk
                ? (phaseDeg > 0 ? $"初相 {phaseDeg:+0.0;-0.0}°（超限保留）" : $"初相 {phaseDeg:+0.0;-0.0}°")
                : "未判断初相";
            SetTriggerNotice($"捕获结束: {final}，已恢复常规触发（{endNote}）", TimeSpan.FromMinutes(1));
            Log($"复位捕获完成: {final}，恢复常规触发（{endNote}）");
            if (AutoSaveResetCheck.IsChecked == true)
            {
                var prefix = BuildPrefix();
                SavePrefixBox.Text = prefix;
                await SaveToPrefixCoreAsync(prefix, true);
            }
        });
    }

    /// <summary>
    /// 12-17：复位捕获前套用「测量方案2」（含 CH3 峰值项 + CH4 均值/RMS/上升/下降时间）并打开统计显示。
    /// 方案内容与顺序不重排；找不到方案/下发失败只记日志，不阻止复位捕获。
    /// </summary>
    private async Task PrepareResetCaptureMeasureAsync()
    {
        try
        {
            var set = _measureSets.FirstOrDefault(s => (s.Name ?? "").Replace(" ", "").Contains("方案2"));
            if (set != null)
            {
                var items = (set.Items ?? new List<MeasurePreset>()).Take(10).ToList();
                LoadMeasureRows(items);
                RefreshMeasurePresetCombo(set.Name);
                await SyncMeasureOrderAsync();
                Log($"[复位捕获] 已套用测量方案「{set.Name}」（{items.Count} 项）");
            }
            else
            {
                Log("[复位捕获] 未找到名称含「方案2」的测量方案，沿用当前测量项");
            }
            var scope = RequireScope();
            await Task.Run(() => scope.Write(":MEASure:STATistic:DISPlay ON"));
            await Task.Delay(200);
            var chk = await Task.Run(() => scope.Query(":MEASure:STATistic:DISPlay?", 4000));
            var on = StatToBool(chk) ?? true;
            if (!on)
            {
                await Task.Run(() => scope.Write(":MEASure:STATistic:DISPlay ON"));
                await Task.Delay(200);
                chk = await Task.Run(() => scope.Query(":MEASure:STATistic:DISPlay?", 4000));
                on = StatToBool(chk) ?? true;
            }
            SyncStatUi(on);
            Log("[复位捕获] 统计显示已打开（仪器回读 " + (chk ?? "").Trim() + "）");
        }
        catch (Exception ex)
        {
            Log("[复位捕获] 测量方案准备失败（继续捕获）: " + ex.Message);
        }
    }

    /// <summary>解析 ESP 回复「GPIO0 PULSE DONE ... actual <us>us -> ...」里的实际保持时长（秒）。</summary>
    private static double? ParseEspPulseActualSeconds(string? reply)
    {
        if (string.IsNullOrEmpty(reply)) return null;
        int k = reply.LastIndexOf("actual ", StringComparison.OrdinalIgnoreCase);
        if (k < 0) return null;
        var tail = reply.Substring(k + 7).TrimStart();
        int u = tail.IndexOf('u');
        if (u <= 0) return null;
        return double.TryParse(tail[..u], NumberStyles.Float, CultureInfo.InvariantCulture, out var us) && us >= 0
            ? us * 1e-6 : (double?)null;
    }

    /// <summary>
    /// 12-17 初相判断：读 STOP 后 CH4（找复位下降沿/触发点）与 CH3（输入正弦，XI_SE）。
    /// 以 CH4 下降沿时刻 + ESP 实际保持时长 = 复位释放时刻 t_rel；
    /// 对释放后 0~20 个周期内的 CH3 采样做「已知频率正弦+直流」最小二乘拟合，
    /// y(t)=A·sin(ω(t−t_rel)+φ)；φ 归一化到 (−180°,180°]，返回 φ（>0 判不通过）。
    /// 时间用各自通道帧首做相对基准，不依赖 WAV:PRE 的绝对原点。
    /// </summary>
    private async Task<(bool Ok, double PhaseDeg, string Info)> AnalyzeResetPhaseAsync(
        ScopeClient scope, double pulseSeconds, double freqHz)
    {
        if (!(freqHz > 0)) return (false, 0, "信号源频率未知（GenFreqBox=0）");
        WaveformData w4, w3;
        try
        {
            w4 = await CaptureWaveformAsync(scope, 4);
            w3 = await CaptureWaveformAsync(scope, 3);
        }
        catch (Exception ex)
        {
            return (false, 0, "读取 CH3/CH4 波形失败: " + ex.Message);
        }
        int n4 = w4.Times.Length, n3 = w3.Times.Length;
        if (n4 < 20 || n3 < 20)
            return (false, 0, $"波形点数不足（CH4={n4}, CH3={n3}）");

        // CH4 高/低中值过半判定下降沿（复位使 UO 从保持高电平跌向残压）
        double hi = double.MinValue, lo = double.MaxValue;
        foreach (var v in w4.Volts) { if (v > hi) hi = v; if (v < lo) lo = v; }
        if (hi - lo < 0.05)
            return (false, 0, $"CH4 摆幅仅 {(hi - lo) * 1000:G4} mV，无法定位复位沿（信号源是否在输出？）");
        double mid = 0.5 * (hi + lo);
        int fi = -1;
        for (int i = 1; i < n4; i++)
            if (w4.Volts[i - 1] >= mid && w4.Volts[i] < mid) { fi = i; break; }
        if (fi < 0)
            return (false, 0, "未找到 CH4 下降沿（复位未发生或采集已错过下降沿）");
        double v0 = w4.Volts[fi - 1], v1 = w4.Volts[fi];
        double frac = Math.Abs(v0 - v1) > 1e-12 ? (v0 - mid) / (v0 - v1) : 0;
        frac = Math.Clamp(frac, 0, 1);
        // 各自通道帧首作 0：tFallRel 在 CH4 帧内；CH3 与 CH4 同一帧同长度
        double fallRel = (w4.Times[fi - 1] - w4.Times[0]) + frac * (w4.Times[fi] - w4.Times[fi - 1]);
        double tRel = fallRel + pulseSeconds;
        double tLast = w3.Times[n3 - 1] - w3.Times[0];
        double span = tLast;
        if (tRel >= tLast)
            return (false, 0,
                $"复位释放点超出采集窗（保持 {pulseSeconds * 1e3:G4} ms，窗长 {span * 1e3:G4} ms）：请调小 ESP 间隔（如 0.2–0.3 ms）或调大时基");
        double period = 1.0 / freqHz;
        if (tLast - tRel < 0.2 * period)
            return (false, 0,
                $"释放后仅剩 {(tLast - tRel) * 1e6:G4} µs（<0.2 周期），无法算初相：请调小时基或缩短保持时间");
        double tEnd = Math.Min(tLast, tRel + 20.0 * period);

        double w = 2 * Math.PI * freqHz;
        double S = 0, Ss = 0, Sc = 0, Sss = 0, Scc = 0, Ssc = 0, Sy = 0, Ssy = 0, Scy = 0;
        int m = 0;
        double prevT = double.NaN, maxDt = 0, firstT = double.NaN, lastT = double.NaN;
        for (int i = 0; i < n3; i++)
        {
            double tr = w3.Times[i] - w3.Times[0];
            if (tr < tRel || tr > tEnd) continue;
            if (double.IsNaN(prevT) && double.IsNaN(firstT)) firstT = tr;
            double yv = w3.Volts[i];
            double tau = tr - tRel;
            double sv = Math.Sin(w * tau), cv = Math.Cos(w * tau);
            S += 1; Ss += sv; Sc += cv; Sss += sv * sv; Scc += cv * cv; Ssc += sv * cv;
            Sy += yv; Ssy += sv * yv; Scy += cv * yv;
            if (!double.IsNaN(prevT) && tr - prevT > maxDt) maxDt = tr - prevT;
            prevT = tr; lastT = tr; m++;
        }
        if (m < 12)
            return (false, 0, $"释放后有效采样仅 {m} 点，无法算初相（调大时基或缩短保持）");
        if (maxDt > period / 6.0)
            return (false, 0,
                $"释放后采样过稀（约 {period / Math.Max(maxDt, 1e-12):F1} 点/周期 < 6）：请调小时基");
        double[] sol;
        if (!Solve3(new[,] { { S, Ss, Sc }, { Ss, Sss, Ssc }, { Sc, Ssc, Scc } },
                    new[] { Sy, Ssy, Scy }, out sol))
            return (false, 0, "初相拟合方程奇异（释放后采样不足一个完整周波？）");
        double p = sol[1], q = sol[2];
        double amp = Math.Sqrt(p * p + q * q);
        if (amp < 0.005)
            return (false, 0, $"CH3 拟合正弦幅度仅 {amp * 1000:F2} mV，输入信号过小，无法算初相");
        double deg = Math.Atan2(q, p) * 180.0 / Math.PI;
        double cycles = (lastT - firstT) * freqHz;
        return (true, deg,
            $"释放时刻输入初相 {deg:+0.0;-0.0}°（拟合 {m} 点/{cycles:F1} 周期，幅度 {amp * 1000:F1} mV，释放 t={tRel * 1e3:F3} ms）");
    }

    /// <summary>3×3 线性方程组（部分选主元消元），失败返回 false。</summary>
    private static bool Solve3(double[,] a, double[] b, out double[] x)
    {
        x = new double[3];
        var m = new double[3, 4];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++) m[i, j] = a[i, j];
            m[i, 3] = b[i];
        }
        for (int col = 0; col < 3; col++)
        {
            int piv = col;
            for (int r = col + 1; r < 3; r++)
                if (Math.Abs(m[r, col]) > Math.Abs(m[piv, col])) piv = r;
            if (Math.Abs(m[piv, col]) < 1e-12) return false;
            if (piv != col)
                for (int j = col; j < 4; j++) (m[col, j], m[piv, j]) = (m[piv, j], m[col, j]);
            double d = m[col, col];
            for (int j = col; j < 4; j++) m[col, j] /= d;
            for (int r = 0; r < 3; r++)
            {
                if (r == col) continue;
                double f = m[r, col];
                if (f == 0) continue;
                for (int j = col; j < 4; j++) m[r, j] -= f * m[col, j];
            }
        }
        for (int i = 0; i < 3; i++) x[i] = m[i, 3];
        return true;
    }

    // ---------------- Generator ----------------

    // 联动只改数值、保留目标框当前单位，避免两边单位来回跳导致读数和下发对不上。
    private static void LinkSet(NumberUnitBox box, double baseValue)
        // [12-19 用户要求] 高/低电平联动回填同走紧凑显示舍入（不撑宽输入框），真值不变。
        => box.SetBaseValueCompact(baseValue, silent: true, preferredUnit: box.Unit);

    /// <summary>
    /// ESP 回复压成单行并截断（用户 12-13 条：点「自动捕获复位」后布局塌单列）。
    /// EspInfoText 虽有 MaxWidth 兜底，但多行/超长回复在测量层面仍会抬高行高/试探全宽；
    /// 写入前先压平空白、截到 max 字符，从源头保证不撑卡。
    /// </summary>
    // ---------------- 复位捕获（连按修复 2026-12-13） ----------------

    /// <summary>
    /// 复位捕获布防前的准备：确保 RUN 态 + 等 CH4 保持线回充。
    /// [12-13 用户要求] 触发参数不再自动放置——直接用第二行（单次/复位专用）的显式通道/边沿/电平。
    /// 回充等待保留：复位后保持线跌到 0 V，没回充就没有可抓的下降沿，连按太快会在回充完成后再布防。
    /// </summary>
    private async Task EnsureRechargedAsync(string source)
    {
        var scope = RequireScope();
        var chan = ChanName(source);
        // 基线必须在 RUN 态量（STOP 时屏幕是旧帧，VAVG 是过期值）
        var st = await Task.Run(() => scope.Query(":TRIG:STAT?"));
        if (st == "STOP")
            await Task.Run(() => scope.Write(":RUN"));
        var end = DateTime.UtcNow.AddSeconds(12);
        double baseline = 0;
        while (DateTime.UtcNow < end)
        {
            var v = await Task.Run(() => scope.Query($":MEASure:ITEM? VAVG,{chan}"));
            if (double.TryParse(v, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out baseline) && baseline > 0.1)
                return;
            await Task.Delay(500);
        }
        throw new InvalidOperationException(
            $"{source} 保持线未回充（当前 {baseline:G3} V）：连按太快或信号源没在输出，等回充后再按复位捕获。");
    }

    /// <summary>
    /// 带 IP 漂移自愈的 ESP 命令执行：连接失败时自动重扫热点网段，更新 IP 后重试一次。
    /// </summary>
    /// <remarks>
    /// 12-13 用户报告"ESP 明明连着却总出错"：ESP 的 IP 由 Windows ICS 的 DHCP 分配，
    /// ESP 重启/掉线重连后会拿到新地址（实测 .129 → .13），而 App 没有在线心跳，
    /// 界面看不出来，连按只会在 5 秒连接超时后报错。这里把"重扫 → 更新 → 重试"做进默认路径。
    /// </remarks>
    private async Task<string> EspCommandWithRediscoveryAsync(Func<EspClient, string> send)
    {
        // P0-3：可能由远程后台线程调用，读/写 EspIpBox 与状态灯必须回 UI 线程。
        var host = await OnUiAsync(() => EspIpBox.Text.Trim());
        try
        {
            return await Task.Run(() => send(new EspClient(host)));
        }
        catch (Exception ex) when (ex is TimeoutException || ex is System.Net.Sockets.SocketException || ex is IOException)
        {
            Log($"ESP {host} 不可达（{OneLine(ex.Message, 60)}），自动重扫热点网段…");
            var list = await Task.Run(() => DeviceDiscovery.FindEspAsync(null));
            if (list.Count == 0)
            {
                await OnUiAsync(MarkEspOffline);
                throw new InvalidOperationException(
                    $"ESP 重扫失败：热点网段 192.168.137.x 里没有 8080 端口的设备，原地址 {host} 也连不上。请检查 ESP 供电和热点。");
            }
            _settings.EspHost = list[0];
            _settings.Save();
            await OnUiAsync(() =>
            {
                EspIpBox.Text = list[0];
                MarkEspOnline(list[0]);
            });
            Log($"ESP IP 已漂移 → 自动更新为 {list[0]}，重试…");
            return await Task.Run(() => send(new EspClient(list[0])));
        }
    }

    private static string OneLine(string? s, int max = 80)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var t = s.Replace("\r", " ").Replace("\n", " ").Replace('\t', ' ');
        while (t.Contains("  ")) t = t.Replace("  ", " ");
        t = t.Trim();
        return t.Length <= max ? t : t.Substring(0, max) + "…";
    }

    /// <summary>
    /// B2：偏置的允许范围 = ±(5 − Vpp/2)。Vpp 变大 → 偏置上限自动收窄（越界会被 NumberUnitBox 夹住并标红）。
    /// </summary>
    /// <param name="vpp">当前 Vpp（基准单位 V）。</param>
    private void ApplyDgOffsetRange(double vpp)
    {
        double v = double.IsNaN(vpp) ? 1.0 : Math.Clamp(vpp, 0.001, DgController.MaxVpp);
        double limit = Math.Max(0.001, 5.0 - v / 2.0);
        GenOffsetBox.Minimum = -limit;
        GenOffsetBox.Maximum = limit;
    }

    /// <summary>
    /// B2 双值约束：<c>高 &gt; 低</c> 且 <c>高 − 低 ≤ MaxVpp</c>。
    /// 只夹"被动"的那个框（改高就压低、压不动才夹高），避免两个框同时跳。
    /// </summary>
    /// <param name="high">高电平（基准单位 V），会被就地修正。</param>
    /// <param name="low">低电平（基准单位 V），会被就地修正。</param>
    /// <param name="edited">用户正在编辑的框，决定谁是"被动"。</param>
    private void EnforceHighLow(ref double high, ref double low, NumberUnitBox? edited)
    {
        const double MinGap = 0.01;      // 高必须比低至少高 10 mV
        high = Math.Clamp(high, -5, 5);
        low = Math.Clamp(low, -5, 5);

        if (ReferenceEquals(edited, GenLowBox))
        {
            // 编辑"低" → 先抬"高"；抬到 +5 还不够就把"低"往下压
            if (high - low < MinGap) high = low + MinGap;
            if (high - low > DgController.MaxVpp) high = low + DgController.MaxVpp;
            if (high > 5) high = 5;
            if (high - low > DgController.MaxVpp) low = high - DgController.MaxVpp;
            if (high - low < MinGap) low = high - MinGap;
        }
        else
        {
            // 编辑"高"（默认）→ 先压"低"
            if (high - low < MinGap) low = high - MinGap;
            if (high - low > DgController.MaxVpp) low = high - DgController.MaxVpp;
            if (low < -5) low = -5;
            if (high - low > DgController.MaxVpp) high = low + DgController.MaxVpp;
            if (high - low < MinGap) high = low + MinGap;
        }

        low = Math.Clamp(low, -5, 5);
        high = Math.Clamp(high, -5, 5);
    }

    // Vpp/偏置 → 高/低电平：high = off + vpp/2, low = off - vpp/2
    private void DgLinkFromVppOffset()
    {
        if (_dgLinking) return;
        _dgLinking = true;
        try
        {
            var vpp = Math.Clamp(D(GenVppBox, 1), 0.001, DgController.MaxVpp);
            ApplyDgOffsetRange(vpp);                       // 先收窄偏置范围（越界会自动夹 + 标红）
            var off = Math.Clamp(D(GenOffsetBox, 0), -5, 5);
            double high = off + vpp / 2.0;
            double low = off - vpp / 2.0;
            EnforceHighLow(ref high, ref low, null);       // 由 Vpp/偏置派生 → 默认夹"低"
            LinkSet(GenHighBox, high);
            LinkSet(GenLowBox, low);
        }
        finally { _dgLinking = false; }
    }

    // 高/低电平 → Vpp/偏置：vpp = high - low, off = (high + low)/2
    private void DgLinkFromHighLow(NumberUnitBox? edited = null)
    {
        if (_dgLinking) return;
        _dgLinking = true;
        try
        {
            double high = D(GenHighBox, 0.5);
            double low = D(GenLowBox, -0.5);
            EnforceHighLow(ref high, ref low, edited);
            // 夹取结果回写（静默，避免再次触发联动）
            if (Math.Abs(high - D(GenHighBox, high)) > 1e-12) LinkSet(GenHighBox, high);
            if (Math.Abs(low - D(GenLowBox, low)) > 1e-12) LinkSet(GenLowBox, low);

            var vpp = Math.Clamp(high - low, 0.001, DgController.MaxVpp);
            ApplyDgOffsetRange(vpp);
            LinkSet(GenVppBox, vpp);
            LinkSet(GenOffsetBox, (high + low) / 2.0);
        }
        finally { _dgLinking = false; }
    }

    // ---------------- 信号发生器：波形类型与波形参数 ----------------

    /// <summary>当前下拉选中的波形 SCPI 关键字（SIN/SQU/RAMP/PULS/NOIS/DC）。</summary>
    /// <remarks>
    /// 取 <see cref="ComboBoxItem.Tag"/> 而不是解析 Content：Content 是"正弦 SIN"这种给人看的
    /// 中英对照串，逐字解析会在改文案时静默错位。
    /// </remarks>
    private string GenShapeKey()
    {
        var tag = (GenWaveCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return string.IsNullOrWhiteSpace(tag) ? DgCommandBuilder.ShapeSin : tag.Trim();
    }

    /// <summary>把回读到的波形关键字选回下拉（不触发灰化之外的动作）。</summary>
    /// <param name="shapeKey">规范关键字。</param>
    private void SelectGenShape(string shapeKey)
    {
        foreach (var item in GenWaveCombo.Items)
        {
            if (item is ComboBoxItem cbi &&
                string.Equals(cbi.Tag?.ToString(), shapeKey, StringComparison.OrdinalIgnoreCase))
            {
                GenWaveCombo.SelectedItem = cbi;
                return;
            }
        }
    }

    /// <summary>
    /// 按当前波形刷新字段灰化（灰化矩阵）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 矩阵唯一真源是 <see cref="DgCommandBuilder.IsUsed"/> —— 和「应用」时决定发不发哪条命令
    /// 用的是同一张表，所以不可能出现"界面上能填、实际不发"或反之。
    /// </para>
    /// <para>
    /// 灰化用被禁用控件自己的 <c>IsEnabled</c>：<see cref="Controls.NumberUnitBox"/> 是整个
    /// UserControl 被禁用，内部的数字 TextBox 与单位 ComboBox 一起变灰（不是只灰外壳）。
    /// </para>
    /// <para>
    /// 切换波形**不发任何 SCPI**，只改 <c>IsEnabled</c> 与 <c>ToolTip</c>。
    /// </para>
    /// </remarks>
    private void UpdateGenFieldEnable()
    {
        var shape = GenShapeKey();

        SetGenField(GenFreqBox, DgCommandBuilder.IsUsed(shape, GenField.Freq), "噪声/直流波形没有频率参数");
        SetGenField(GenPhaseBox, DgCommandBuilder.IsUsed(shape, GenField.Phase), "噪声/直流波形没有相位参数");
        SetGenField(GenVppBox, DgCommandBuilder.IsUsed(shape, GenField.Vpp), "直流波形的电平由「偏置」决定，没有 Vpp");
        SetGenField(GenOffsetBox, DgCommandBuilder.IsUsed(shape, GenField.Offset), "噪声波形没有直流偏置");
        SetGenField(GenHighBox, DgCommandBuilder.IsUsed(shape, GenField.HighLow), "直流波形没有高低电平");
        SetGenField(GenLowBox, DgCommandBuilder.IsUsed(shape, GenField.HighLow), "直流波形没有高低电平");
        SetGenField(GenDutyBox, DgCommandBuilder.IsUsed(shape, GenField.Duty), "仅在方波下有效");
        SetGenField(GenPulseWidthBox, DgCommandBuilder.IsUsed(shape, GenField.PulseWidth), "仅在脉冲下有效");
        SetGenField(GenSymmetryBox, DgCommandBuilder.IsUsed(shape, GenField.Symmetry), "仅在锯齿下有效");
        SetGenField(GenLeadBox, DgCommandBuilder.IsUsed(shape, GenField.Lead), "仅在脉冲下有效");
        // [12-19] 耦合差值框：只有对应耦合开关勾上才可编辑（未勾选时与占空比/脉宽一样置灰）。
        SetGenField(GenCoupleFreqDevBox, GenCoupleFreqCheck.IsChecked == true, "勾选「频率耦合」后生效");
        SetGenField(GenCouplePhaseDevBox, GenCouplePhaseCheck.IsChecked == true, "勾选「相位耦合」后生效");
        SetGenField(GenCoupleAmplDevBox, GenCoupleAmplCheck.IsChecked == true, "勾选「幅度耦合」后生效");
    }

    // ---------------- 通道耦合（[12-19 复核] 真机命令已验证：差值先行、开关在后；随应用原子下发并回读校验） ----------------

    /// <summary>读卡片三耦合开关与差值框，得到按手册范围钳位后的目标耦合状态。</summary>
    private DgCouplingState ReadGenCouplingUi()
    {
        bool f = GenCoupleFreqCheck.IsChecked == true;
        bool p = GenCouplePhaseCheck.IsChecked == true;
        bool a = GenCoupleAmplCheck.IsChecked == true;
        double fd = GenCoupleFreqDevBox.BaseValue();
        double pd = GenCouplePhaseDevBox.BaseValue();
        double ad = GenCoupleAmplDevBox.BaseValue();
        return DgCommandBuilder.NormalizeCoupling(f, fd, p, pd, a, ad);
    }

    /// <summary>把设备回读的耦合状态写回卡片（静默；耦合是设备级状态，与当前编辑通道无关）。</summary>
    private void ApplyGenCouplingToUi(DgCouplingState s)
    {
        bool prev = _dgLinking;
        _dgLinking = true;
        try
        {
            GenCoupleFreqCheck.IsChecked = s.FreqOn;
            GenCouplePhaseCheck.IsChecked = s.PhasOn;
            GenCoupleAmplCheck.IsChecked = s.AmplOn;
            GenCoupleFreqDevBox.SetBaseValueCompact(s.FreqDev, silent: true, preferredUnit: GenCoupleFreqDevBox.Unit);
            GenCouplePhaseDevBox.SetBaseValueCompact(s.PhasDev, silent: true, preferredUnit: GenCouplePhaseDevBox.Unit);
            GenCoupleAmplDevBox.SetBaseValueCompact(s.AmplDev, silent: true, preferredUnit: GenCoupleAmplDevBox.Unit);
        }
        finally { _dgLinking = prev; }
        UpdateGenFieldEnable();
    }

    private static bool NearCoupleValue(double actual, double target)
        => Math.Abs(actual - target) <= Math.Max(1e-5, Math.Abs(target) * 1e-5);

    private static bool SameCoupling(DgCouplingState a, DgCouplingState b)
        => a.FreqOn == b.FreqOn && a.PhasOn == b.PhasOn && a.AmplOn == b.AmplOn
           && NearCoupleValue(a.FreqDev, b.FreqDev)
           && NearCoupleValue(a.PhasDev, b.PhasDev)
           && NearCoupleValue(a.AmplDev, b.AmplDev);

    private static string DescribeCoupling(DgCouplingState s)
        => string.Create(CultureInfo.InvariantCulture,
            $"频率={(s.FreqOn ? "ON" : "OFF")}(差 {s.FreqDev:G6} Hz) 幅度={(s.AmplOn ? "ON" : "OFF")}(差 {s.AmplDev:G6} Vpp) 相位={(s.PhasOn ? "ON" : "OFF")}(差 {s.PhasDev:G6}°)");

    /// <summary>置灰/启用单个字段，并在灰掉时挂上原因提示。</summary>
    /// <param name="box">目标控件。</param>
    /// <param name="enabled">是否有效。</param>
    /// <param name="reason">灰掉的原因（启用时会被清空）。</param>
    private static void SetGenField(FrameworkElement box, bool enabled, string reason)
    {
        box.IsEnabled = enabled;
        // 卡根上挂了 ToolTipService.ShowOnDisabled，否则禁用元素的 ToolTip 不会弹出。
        box.ToolTip = enabled ? null : reason;
    }

    /// <summary>
    /// 采集当前界面上的波形参数，灰掉的一律传 null（= 不下发，也不把旧值当"要写"的值）。
    /// </summary>
    /// <param name="shape">当前波形。</param>
    private (double freq, double phase, double vpp, double offset, double high, double low,
             double? duty, double? width, double? sym, double? lead) CollectGenInputs(string shape)
    {
        double? Used(GenField field, Controls.NumberUnitBox box, double fallback)
            => DgCommandBuilder.IsUsed(shape, field) ? D(box, fallback) : null;

        return (
            D(GenFreqBox, 10),
            D(GenPhaseBox, 0),
            D(GenVppBox, 1),
            D(GenOffsetBox, 0),
            D(GenHighBox, 0.5),
            D(GenLowBox, -0.5),
            Used(GenField.Duty, GenDutyBox, 50),
            Used(GenField.PulseWidth, GenPulseWidthBox, 0.0005),
            Used(GenField.Symmetry, GenSymmetryBox, 50),
            Used(GenField.Lead, GenLeadBox, 1e-9));
    }

    /// <summary>
    /// 信号源相关的界面操作统一走这里：异常只进日志 + 状态 chip，不弹模态框。
    /// </summary>
    /// <remarks>
    /// 仪器离线（DG 走 USB VISA）时点「应用」「读取」是很常见的误操作，
    /// 连点几下就是好几个模态框叠在一起；把它们降级成"日志一行 + chip 变红"更符合实际使用，
    /// 也让离线自动化验收（点按钮 → 看日志）不被对话框卡住。
    /// </remarks>
    /// <param name="action">动作。</param>
    /// <param name="what">动作名（写进日志/状态）。</param>
    private async Task RunGenUiAsync(Func<Task> action, string what)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Log($"信号源{what}失败: {ex.Message}");
            if (GenStatusText != null) GenStatusText.Text = "失败: " + ex.Message;
        }
    }

    /// <summary>
    /// 「应用」：按当前波形组装命令序列并逐条下发。
    /// </summary>
    /// <remarks>
    /// 命令序列由纯函数 <see cref="DgCommandBuilder.BuildApplyCommands"/> 决定（可离线断言），
    /// 这里只负责取界面值 + 逐条写仪器 + 回读刷新。灰掉的字段传 null，不会出现在命令列表里。
    /// </remarks>
    /// <summary>
    /// 信号源「应用」核心（「应用」按钮与「开启输出」共用；2026-12-14 用户要求：
    /// 没开输出时调好的参数，点「开启输出」要直接按新参数输出——开输出前先走一遍应用）。
    /// 组装失败/下发失败返回 false，错误只进日志 + 状态 chip，不弹模态框（既有口径）。
    /// </summary>
    private async Task<bool> ApplyGeneratorCoreAsync(bool useEsp = true)
    {
        // P1-9：设备操作统一闸门，防止「应用」/「开启输出」/方案应用等长操作互相穿插。
        if (!await _deviceOpGate.WaitAsync(0))
        {
            Log("设备操作进行中，请稍候再应用信号源");
            return false;
        }
        // P1-10：设备操作期间禁用通道切换，避免把 CH1 的操作/回读写到 CH2 的界面与快照上。
        SetGenChannelLocked(true);
        try
        {
            return await ApplyGeneratorCoreInnerAsync(useEsp);
        }
        finally
        {
            SetGenChannelLocked(false);
            _deviceOpGate.Release();
        }
    }

    private async Task<bool> ApplyGeneratorCoreInnerAsync(bool useEsp = true)
    {
        // P1-10：入口即捕获目标通道与快照；后续等待/回读只认这个通道。
        int genIndex = _genChActive;
        int ch = genIndex + 1;   // 双通道：应用到当前编辑通道
        var st = _genCh[genIndex];
        var shape = GenShapeKey();
        IReadOnlyList<string> cmds;
        double appliedFreq;
        double appliedVpp, appliedOffset;
        DgCouplingState coupling;
        try
        {
            var (freq, phase, vpp, offset, high, low, duty, width, sym, lead) = CollectGenInputs(shape);
            appliedFreq = freq;
            appliedVpp = vpp;
            appliedOffset = offset;
            // [12-19 复核] 耦合与波形参数并入同一 WriteSequence 事务：差值先就位、开关随后，写完统一回读校验。
            coupling = ReadGenCouplingUi();
            cmds = DgCommandBuilder.BuildApplyCommands(
                    shape, freq, phase, vpp, offset, high, low, duty, width, sym, lead, ch)
                .Concat(DgCommandBuilder.BuildCouplingCommands(
                    coupling.FreqOn, coupling.FreqDev, coupling.PhasOn, coupling.PhasDev, coupling.AmplOn, coupling.AmplDev))
                .ToList();
        }
        catch (Exception ex)
        {
            // 组装阶段就失败（波形未知 / 频率≤0 / 幅度缺失）：不碰仪器，直接报出来。
            Log($"信号源 CH{ch} 应用失败: {ex.Message}");
            SetGenFailText(genIndex, "失败: " + ex.Message);
            return false;
        }

        try
        {
            // 方案A（2026-12-16 用户确认，只做方案A）：ESP 跟随源顺序事务，替代原来的「并发 Fire 1ms 脉冲 + 不等回执」。
            // 顺序：S 握手（确认在线）→ 1（GPIO0 HIGH 保持复位，等回执）→ 写 DG 命令序列 → 回读 :SOUR1:FREQ?
            // 确认新频率已在复位窗口内就位 → 2（GPIO0 LOW 释放复位，等回执）。任何一步无回执/不一致：若已保持复位
            // 先在 finally 里释放，再报失败（不更新基线，下次重试仍走复位事务）；失败不弹框，只进日志 + chip。
            // 触发条件：CH1（复位捕获的物理连线 DG CH1 → 示波器触发源，跟随源只对 CH1 生效）、
            // 勾选「ESP 跟随源」、且频率/幅度/偏置相对上次成功应用有变化（首次无基线也算）。
            // 固件 ESP.ino 无专门 RESET 命令，但 '1'/'2' 带回执（"GPIO0 -> HIGH/LOW"）、'S' 回 "GPIO0 STATE HIGH/LOW"。
            double prevFreq = st.LastAppliedFreq;
            double prevVpp = st.LastAppliedVpp;
            double prevOffset = st.LastAppliedOffset;
            bool espOn = useEsp && ch == 1 && EspFollowFreqCheck?.IsChecked == true;
            bool needReset = espOn && (!NearlyEqual(appliedFreq, prevFreq, 1e-9) ||
                                       !NearlyEqual(appliedVpp, prevVpp, 1e-9) ||
                                       !NearlyEqual(appliedOffset, prevOffset, 1e-9));
            var dg = RequireDg();
            if (needReset)
            {
                // 12-17 用户要求：ESP 没回复时多给等待时间（S/1/2 均放宽到 EspAckTimeoutMs=1.5 s，原 400/500 ms）；
                // 仍无回执/连接超时 → 自动重扫热点网段、更新 IP 后再试一次（EspTxApplyTries），不再一次失败就中止整轮自动测试。
                string espIp = await OnUiAsync(() => EspIpBox.Text.Trim());
                (bool Ok, bool EspFault, string? Error) tx = (false, true, "未执行");
                int txTries = 0;
                for (int attempt = 1; attempt <= EspTxApplyTries; attempt++)
                {
                    txTries = attempt;
                    string host = espIp;
                    tx = await Task.Run(() => RunEspResetSequence(host, dg, cmds, ch, appliedFreq, EspAckTimeoutMs));
                    if (tx.Ok) break;
                    if (!tx.EspFault || attempt >= EspTxApplyTries) break;
                    Log($"[跟随源] 方案A 顺序事务 ESP 无回执（{tx.Error}）→ 自动重扫热点网段后重试（第 {attempt + 1}/{EspTxApplyTries} 次）");
                    string? found = await RescanEspHostsAsync(
                        $"[跟随源] ESP {host}:8080 无回执（{tx.Error}）→ 自动重扫热点网段（探测超时 {EspRescanProbeTimeoutMs} ms）",
                        EspRescanProbeTimeoutMs);
                    if (found == null)
                    {
                        Log("[跟随源] 重扫未找到 ESP，无法重试");
                        break;
                    }
                    if (!string.Equals(found, host, StringComparison.OrdinalIgnoreCase))
                        Log($"[跟随源] ESP IP 已自动更新：{host} → {found}");
                    await AdoptEspHostAsync(found);
                    espIp = found;
                    await Task.Delay(EspRescanRetryDelayMs);
                }
                if (!tx.Ok)
                {
                    if (tx.EspFault) await OnUiAsync(MarkEspOffline);
                    Log($"[跟随源] 方案A 顺序事务失败：{tx.Error}（目标 CH{ch} {appliedFreq:G6} Hz / {appliedVpp:G6} Vpp / 偏置 {appliedOffset:G6} V；已尝试 {txTries} 次，单次等待 {EspAckTimeoutMs} ms）");
                    SetGenFailText(genIndex, "失败: ESP " + (tx.Error ?? "无回执"));
                    return false;
                }
                await AdoptEspHostAsync(espIp);
                Log($"[跟随源] 顺序事务完成：S 握手 → 1 保持复位 → 写 DG CH{ch} → 回读 {appliedFreq:G6} Hz 一致 → 2 释放复位" +
                    $"（频率 {prevFreq:G6}→{appliedFreq:G6} Hz，幅度 {appliedVpp:G6} Vpp，偏置 {appliedOffset:G6} V）");
            }
            else
            {
                await Task.Run(() => dg.WriteSequence(cmds));
                if (espOn)
                    Log($"跟随源：参数相对上次未变化（{appliedFreq:G6} Hz / {appliedVpp:G6} Vpp / {appliedOffset:G6} V），本次不重复复位");
            }
            st.LastAppliedFreq = appliedFreq;
            st.LastAppliedVpp = appliedVpp;
            st.LastAppliedOffset = appliedOffset;
            await ReadDgWaveCoreAsync(genIndex);
            // [12-19 复核] 耦合回读校验：开关/差值以实机为准写回卡片；不一致只记日志（可能被固件钳位或面板改动）。
            try
            {
                var back = await Task.Run(() => dg.ReadCoupling());
                ApplyGenCouplingToUi(back);
                if (SameCoupling(back, coupling))
                    Log("通道耦合已下发并回读一致：" + DescribeCoupling(back));
                else
                    Log($"通道耦合回读不一致（目标 {DescribeCoupling(coupling)} / 实机 {DescribeCoupling(back)}）");
            }
            catch (Exception exCouple)
            {
                Log("通道耦合回读失败: " + exCouple.Message);
            }
            Log($"信号源 CH{ch} 已应用（{shape}）：{string.Join(" | ", cmds)}");
            await ApplyFollowAsync();
            return true;
        }
        catch (Exception ex)
        {
            Log($"信号源 CH{ch} 应用失败: " + ex.Message);
            SetGenFailText(genIndex, "失败: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 方案A 顺序事务本体（同步；调用方用 Task.Run 包）：S 握手 → 1 保持复位 → 写 DG 整组命令 → 回读 :SOUR{ch}:FREQ? →
    /// 2 释放复位。EspFault=true 表示失败在 ESP 连接/回执（可重扫热点网段后重试）；false 表示 DG 回读不一致等非 ESP 故障。
    /// 任何失败若已保持复位（asserted）都在 finally 里补发 2 释放。
    /// </summary>
    private (bool Ok, bool EspFault, string? Error) RunEspResetSequence(string espIp, DgController dg,
        IReadOnlyList<string> cmds, int ch, double appliedFreq, int ackTimeoutMs)
    {
        var esp = new EspClient(espIp);
        bool asserted = false;
        try
        {
            // 1) 握手：S → "GPIO0 STATE HIGH/LOW"
            string state = esp.Query("S", ackTimeoutMs);
            if (!state.Contains("GPIO0 STATE", StringComparison.OrdinalIgnoreCase))
                return (false, true, $"S 握手无有效回执（{state}；等 {ackTimeoutMs} ms）");
            // 2) 保持复位：1 → "GPIO0 -> HIGH"
            string ack1 = esp.Query("1", ackTimeoutMs);
            if (!ack1.Contains("GPIO0 -> HIGH", StringComparison.OrdinalIgnoreCase))
                return (false, true, $"保持复位无回执（{ack1}；等 {ackTimeoutMs} ms）");
            asserted = true;
            // 3) 复位保持期间写 DG 整组命令（会话级序列事务，P1-4）
            dg.WriteSequence(cmds);
            // 4) 回读频率确认新频率已就位
            string fq = dg.Query($":SOUR{ch}:FREQ?").Trim().Trim('"');
            if (!double.TryParse(fq, NumberStyles.Float, CultureInfo.InvariantCulture, out double rb) ||
                Math.Abs(rb - appliedFreq) > Math.Max(0.05, appliedFreq * 2e-3))
                return (false, false, $"DG 回读频率 {fq} 与目标 {appliedFreq:G9} Hz 不一致");
            // 5) 释放复位：2 → "GPIO0 -> LOW"
            string ack2 = esp.Query("2", ackTimeoutMs);
            if (!ack2.Contains("GPIO0 -> LOW", StringComparison.OrdinalIgnoreCase))
                return (false, true, $"释放复位无回执（{ack2}），ESP 可能仍保持复位");
            asserted = false;
            return (true, false, null);
        }
        catch (Exception ex)
        {
            return (false, true, ex.Message);
        }
        finally
        {
            if (asserted)
            {
                try { esp.Query("2", ackTimeoutMs); }
                catch (Exception ex2) { Log($"[跟随源] 补发释放复位失败：{ex2.Message}"); }
            }
        }
    }

    /// <summary>P1-10：失败文案只写进目标通道快照；只有它仍是当前编辑通道时才更新界面 chip。</summary>
    private void SetGenFailText(int genIndex, string text)
    {
        _genCh[genIndex].StatusText = text;
        if (_genChActive == genIndex && GenStatusText != null) GenStatusText.Text = text;
    }

    /// <summary>P1-10：设备操作进行期间锁定信号源通道切换下拉（离开设防路径时恢复）。</summary>
    private void SetGenChannelLocked(bool locked)
    {
        try { GenChannelCombo.IsEnabled = !locked; }
        catch { /* 卡片尚未加载时忽略 */ }
    }

    private async void ApplyGenerator_Click(object sender, RoutedEventArgs e)
    {
        // [12-19 复核] 通道耦合（三开关 + 三差值）已并入 ApplyGeneratorCoreInnerAsync 的同一 WriteSequence 事务，
        // 与波形参数一起下发、一起回读校验；此处不再单独补发，避免「参数失败但耦合残留」和两次事务之间被插队。
        await ApplyGeneratorCoreAsync();
    }

    /// <summary>「读取」：回读波形 + 该波形下有效的参数，并回填界面（离线只报错不崩）。</summary>
    private async void ReadDgWave_Click(object sender, RoutedEventArgs e)
    {
        if (!await _deviceOpGate.WaitAsync(0))
        {
            Log("设备操作进行中，请稍候再读取信号源");
            return;
        }
        SetGenChannelLocked(true);
        try { await RunGenUiAsync(() => ReadDgWaveCoreAsync(), "读取"); }
        finally { SetGenChannelLocked(false); _deviceOpGate.Release(); }
    }

    /// <summary>
    /// 回读当前波形与该波形下的参数。
    /// </summary>
    /// <remarks>
    /// 顺序很重要：先读 <c>:FUNC?</c> 定波形，再只查这个波形有效的参数 ——
    /// 对无效参数发查询（例如正弦下查 <c>:PULS:WIDT?</c>）会把错误压进仪器错误队列，
    /// 让后续真正的错误排查出现假阳性。
    /// </remarks>
    private async Task ReadDgWaveCoreAsync(int genIndex = -1)
    {
        // P1-10：捕获目标通道；完成时若用户已切走，只更新该通道快照，不把旧通道值写到新通道界面。
        if (genIndex < 0) genIndex = _genChActive;
        int ch = genIndex + 1;
        var dg = RequireDg();
        var raw = await Task.Run(() => dg.Query(DgCommandBuilder.QueryFunctionFor(ch)).Trim());
        var supported = DgCommandBuilder.TryNormalizeShape(raw, out var shape);

        // 基础六项（频率/相位/Vpp/偏置/输出状态/高低电平）沿用既有回读口径。
        await ReadDgStatusCoreAsync(genIndex);

        // 实机同步基线补齐波形令牌（本次回读已拿到 :FUNC?）：之后轮询不会把「应用/手动读取换的波形」误报成实机变化
        if (_dgLastHw[genIndex] is { } hwBase)
            _dgLastHw[genIndex] = hwBase with { Func = DgLiveFollow.NormalizeFunc(raw) };

        var st = _genCh[genIndex];
        if (!supported)
        {
            Log($"CH{ch} 当前波形 {raw} 不在本卡支持范围（SIN/SQU/RAMP/PULS/NOIS/DC），波形专属参数未回读");
            st.StatusText += $" · {raw}";
            if (_genChActive == genIndex) GenStatusText.Text += $" · {raw}";
            return;
        }
        st.Wave = shape;

        var extra = await Task.Run(() =>
        {
            var map = new Dictionary<GenField, double>();
            foreach (var field in new[]
                     { GenField.Duty, GenField.Symmetry, GenField.PulseWidth, GenField.Lead })
            {
                var query = DgCommandBuilder.QueryCommandFor(shape, field, ch);
                if (query == null) continue;
                var text = dg.Query(query).Trim().Trim('"');
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                    map[field] = v;
            }
            return map;
        });

        // 先更新目标通道快照（无论界面是否已切走）。
        if (extra.TryGetValue(GenField.Duty, out var duty)) st.Duty = duty;
        if (extra.TryGetValue(GenField.Symmetry, out var sym)) st.Symmetry = sym;
        if (extra.TryGetValue(GenField.PulseWidth, out var width)) st.PulseWidth = width;
        if (extra.TryGetValue(GenField.Lead, out var lead)) st.Lead = lead;

        if (_genChActive != genIndex)
        {
            Log($"信号源 CH{ch} 已回读（非当前编辑通道，仅更新快照）：{shape}" + (extra.Count == 0
                ? ""
                : " / " + string.Join(" ", extra.Select(kv => $"{kv.Key}={kv.Value:G6}"))));
            return;
        }

        SelectGenShape(shape);
        UpdateGenFieldEnable();

        // 波形专属参数回填（只在有效时写；数值与单位都按基准单位给）。
        if (extra.TryGetValue(GenField.Duty, out duty)) GenDutyBox.SetBaseValue(duty, silent: true, preferredUnit: "%");
        if (extra.TryGetValue(GenField.Symmetry, out sym)) GenSymmetryBox.SetBaseValue(sym, silent: true, preferredUnit: "%");
        if (extra.TryGetValue(GenField.PulseWidth, out width)) GenPulseWidthBox.SetBaseValue(width, silent: true, preferredUnit: "us");
        if (extra.TryGetValue(GenField.Lead, out lead)) GenLeadBox.SetBaseValue(lead, silent: true, preferredUnit: "ns");

        GenStatusText.Text += $" · {shape}";
        st.StatusText = GenStatusText.Text;
        Log($"信号源 CH{ch} 已回读：{shape}" + (extra.Count == 0
            ? ""
            : " / " + string.Join(" ", extra.Select(kv => $"{kv.Key}={kv.Value:G6}"))));
    }


    // 单一切换按钮：关闭时开启、开启时关闭；状态由回读统一刷新（按当前编辑通道操作）。
    private async void GenOutputButton_Click(object sender, RoutedEventArgs e)
    {
        // P1-9/P1-10：整个「开启输出（含先应用）→ 切输出 → 回读」占同一把设备闸门，
        // 入口即捕获目标通道并锁住通道切换，避免中途切到另一通道导致输出/回读写错对象。
        if (!await _deviceOpGate.WaitAsync(0))
        {
            Log("设备操作进行中，请稍候再切换信号源输出");
            return;
        }
        int genIndex = _genChActive;
        int ch = genIndex + 1;
        bool turnOn = !_dgOutputOn;
        SetGenChannelLocked(true);
        try
        {
            // 与「应用」「读取」同一套离线口径：失败只进日志 + chip，不弹模态框（连点不会叠一堆对话框）。
            await RunGenUiAsync(async () =>
            {
                if (turnOn)
                {
                    // 2026-12-14 用户要求：没开输出时调好的参数，点「开启输出」直接按新参数输出——
                    // 先走一遍与「应用」完全相同的下发流程（含 ESP 跟随源），失败则不打开输出。
                    bool applied = await ApplyGeneratorCoreInnerAsync();
                    if (!applied)
                    {
                        Log("信号源参数未生效，已取消本次开启输出");
                        return;
                    }
                }
                await Task.Run(() => RequireDg().SetOutput(turnOn, ch));
                _genCh[genIndex].OutputOn = turnOn;
                if (_genChActive == genIndex)
                    await ReadDgStatusCoreAsync(genIndex);
                Log($"信号源 CH{ch} 输出 " + (turnOn ? "ON（已先应用当前参数）" : "OFF"));
            }, "输出切换");
        }
        finally
        {
            SetGenChannelLocked(false);
            _deviceOpGate.Release();
        }
    }

    // ---------------- 信号发生器双通道切换（2026-12-15 用户要求） ----------------

    /// <summary>把当前界面上的波形/全部参数/输出状态存回当前编辑通道的快照。</summary>
    private void SaveGenSnapshotFromUi()
    {
        var st = _genCh[_genChActive];
        st.Wave = GenShapeKey();
        st.Freq = D(GenFreqBox, 10);
        st.Phase = D(GenPhaseBox, 0);
        st.Vpp = D(GenVppBox, 1);
        st.Offset = D(GenOffsetBox, 0);
        st.High = D(GenHighBox, 0.5);
        st.Low = D(GenLowBox, -0.5);
        st.Duty = D(GenDutyBox, 50);
        st.PulseWidth = D(GenPulseWidthBox, 0.0005);
        st.Symmetry = D(GenSymmetryBox, 50);
        st.Lead = D(GenLeadBox, 1e-9);
        st.OutputOn = _dgOutputOn;
        st.StatusText = GenStatusText.Text;
    }

    /// <summary>把目标通道的快照恢复到界面（不发任何 SCPI；灰化按该通道的波形重算）。</summary>
    private void LoadGenSnapshotToUi(GenChState st)
    {
        _dgLinking = true;   // 高低电平 ↔ Vpp/偏置 的联动钩子在回填期间全部静默
        try
        {
            SelectGenShape(st.Wave);
            SetGenDisplay(GenFreqBox, st.Freq);
            SetGenDisplay(GenPhaseBox, st.Phase);
            SetGenDisplay(GenVppBox, st.Vpp);
            SetGenDisplay(GenOffsetBox, st.Offset);
            SetGenDisplay(GenHighBox, st.High);
            SetGenDisplay(GenLowBox, st.Low);
            SetBase(GenDutyBox, st.Duty ?? 50);
            SetBase(GenPulseWidthBox, st.PulseWidth ?? 0.0005);
            SetBase(GenSymmetryBox, st.Symmetry ?? 50);
            SetBase(GenLeadBox, st.Lead ?? 1e-9);
        }
        finally { _dgLinking = false; }
        UpdateGenFieldEnable();
        ApplyDgOutputState(st.OutputOn);
        GenStatusText.Text = st.StatusText;
    }

    /// <summary>
    /// 通道选择框（行 A 第一列「通道 [CH1/CH2]」，2026-12-15 用户要求）：
    /// 把当前界面状态存回当前通道快照 → 切到所选通道并恢复其快照。
    /// 切换是纯界面动作，不发任何仪器命令；两个通道的参数/输出状态/应用基线（ESP 跟随）
    /// 分别记忆。「应用」「开启输出」「读取」都作用于切换后的通道。
    /// </summary>
    private bool _genChSwitching;
    private void GenChannelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_genChSwitching) return;
        int idx = GenChannelCombo.SelectedIndex;   // 0 = CH1, 1 = CH2
        if (idx < 0 || idx == _genChActive) return;
        int from = _genChActive + 1;
        SaveGenSnapshotFromUi();
        _genChActive = idx;
        _genChSwitching = true;
        try
        {
            LoadGenSnapshotToUi(_genCh[_genChActive]);
        }
        finally { _genChSwitching = false; }
        Log($"信号源编辑通道 CH{from} → CH{_genChActive + 1}（各通道参数与输出状态独立记忆，未发仪器命令）");
    }

    // ---------------- 自动校准（第二页）与联动（标称 ⇄ DG 实际） ----------------

    // 页签用 Checked/Unchecked（而不是 Click）：UIA TogglePattern 只改 IsChecked 不触发 Click，
    // 挂在 Checked 上后静默自动化也能翻页；程序回写勾选期间由 _pageSyncing 挡住递归。
    private void PageToggle_Checked(object sender, RoutedEventArgs e)
    {
        if (_pageSyncing) return;
        _currentPage = ReferenceEquals(sender, PageCalibToggle) ? 1
            : ReferenceEquals(sender, PageTestToggle) ? 2 : 0;
        SyncPageUi();
        if (_currentPage == 0) SyncPageWidth();
    }

    private void PageToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_pageSyncing) return;
        SyncPageUi();   // 再次点已选页签：保持当前页（重新勾上）
    }

    private void GenCalibButton_Click(object sender, RoutedEventArgs e)
    {
        SwitchPage(1);
        Log("[校准] 已从信号源卡「自动校准」切到自动校准页");
    }

    private void SwitchPage(int page)
    {
        _currentPage = page == 1 ? 1 : page == 2 ? 2 : 0;
        SyncPageUi();
        if (_currentPage == 0) SyncPageWidth();
    }

    private void SyncPageUi()
    {
        bool calib = _currentPage == 1;
        bool test = _currentPage == 2;
        _pageSyncing = true;
        try
        {
            if (PageWorkbenchToggle != null) PageWorkbenchToggle.IsChecked = !calib && !test;
            if (PageCalibToggle != null) PageCalibToggle.IsChecked = calib;
            if (PageTestToggle != null) PageTestToggle.IsChecked = test;
        }
        finally { _pageSyncing = false; }
        if (MainScroll != null) MainScroll.Visibility = calib || test ? Visibility.Collapsed : Visibility.Visible;
        if (CalibScroll != null) CalibScroll.Visibility = calib ? Visibility.Visible : Visibility.Collapsed;
        if (TestScroll != null) TestScroll.Visibility = test ? Visibility.Visible : Visibility.Collapsed;
        if (test) RefreshAutoTestCalibInfo();
        if (PageHintText != null)
            PageHintText.Text = test
                ? "当前页：自动测试（峰值检测板逐点扫频/扫幅；开始前查自校准覆盖，测完导出 xlsx + 误差曲线）"
                : calib
                    ? "当前页：自动校准（左侧设参数 → 开始校准；下方逐频点结果与校准表可编辑/删除/导入导出）"
                    : "当前页：主工作台（页签可切到自动校准/自动测试）";
    }

    /// <summary>提交钩子：LostFocus 离开控件 / Enter / 切单位后触发（编辑中间态不查表，避免逐键换值）。</summary>
    private void HookCalLinkCommit(NumberUnitBox box, Action onCommit)
    {
        box.LostFocus += (_, _) => { if (!box.IsKeyboardFocusWithin) onCommit(); };
        box.UnitChanged += (_, _) => onCommit();
        box.NumberBox.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Return) onCommit();
        }), handledEventsToo: true);
    }

    /// <summary>当前第二页选择的电路模式与单通道目标通道（每次查表前读取）。</summary>
    private (CalibrationMode Mode, int TargetScope, double ArmRatio) CurrentCalSelection()
    {
        var mode = CalibrationAdapter.NormalizeMode(AutoCalibPage.SelectedMode);
        int target = CalibrationAdapter.NormalizeTargetChannel(mode, AutoCalibPage.TargetScopeChannel);
        double armRatio = CalibrationAdapter.EffectiveArmRatio(mode, AutoCalibPage.PerArmRatio);
        return (mode, target, armRatio);
    }

    /// <summary>校准标称描述（日志/状态用）：差分 = 标称差分×每臂系数→每臂目标；单通道 = 被测示波器通道标称 Vpp（均值目标 0V）。</summary>
    private string CalNominalText(double nominalVpp)
    {
        var (mode, target, ratio) = CurrentCalSelection();
        return mode == CalibrationMode.Single
            ? string.Create(CultureInfo.InvariantCulture, $"单通道 CH{target} 标称 {nominalVpp:G6} Vpp（该路目标峰峰值，均值目标 0V）")
            : string.Create(CultureInfo.InvariantCulture, $"标称差分 {nominalVpp:G6} Vpp × {ratio:G6}（每臂目标 {CalibrationAdapter.PerArmTarget(nominalVpp, ratio):G6} Vpp）");
    }

    /// <summary>联动开关变化（第二页勾选/取消）：开启时把当前卡上数值按标称解析并套用校准表。</summary>
    private void CalLinkChanged(bool enabled)
    {
        int ch = _genChActive + 1;
        var st = _genCh[_genChActive];
        if (!enabled)
        {
            Log("[校准] 联动已关闭：输入框恢复为普通 DG 设定值（当前显示保持不变；重新开启时按记住的标称/当前值重新解析校准表）");
            return;
        }
        st.ManualOverride = false;
        double f = D(GenFreqBox, double.NaN);
        double shownVpp = D(GenVppBox, double.NaN);
        if (!(f > 0) || !(shownVpp > 0))
        {
            Log("[校准] 联动：当前频率/幅度无效，未套用校准表");
            return;
        }
        var (calMode, calScope, armRatio) = CurrentCalSelection();
        if (st.ShowingDgActual && double.IsFinite(st.NominalVpp) && st.NominalVpp > 0)
        {
            var hit = CalibrationStore.Find(_calTable, ch, st.NominalVpp, f, armRatio, calMode, calScope);
            if (hit != null) { ApplyCalLinked(ch, hit, st.NominalVpp, f, "开启联动"); return; }
            Log(string.Create(CultureInfo.InvariantCulture,
                $"[校准] 联动已开启：CH{ch} {CalNominalText(st.NominalVpp)}@ {CalibrationRunner.FreqLabel(f)}Hz 暂无校准记录，保持当前显示（DG 实际 {shownVpp:G6} Vpp）"));
            return;
        }
        // 显示的是普通设定值 → 联动开关下它就是“希望得到的标称幅度”（差分模式=差分输出峰峰值/单端输入；单通道=该路峰峰值）
        var hit2 = CalibrationStore.Find(_calTable, ch, shownVpp, f, armRatio, calMode, calScope);
        if (hit2 != null)
        {
            st.NominalVpp = shownVpp;
            ApplyCalLinked(ch, hit2, shownVpp, f, "开启联动");
            return;
        }
        st.NominalVpp = shownVpp;
        st.ShowingDgActual = false;
        Log(string.Create(CultureInfo.InvariantCulture,
            $"[校准] 联动已开启：CH{ch} {CalNominalText(shownVpp)}@ {CalibrationRunner.FreqLabel(f)}Hz 暂无校准记录，先按标称值显示（校准完成后自动切换为 DG 实际值）"));
    }

    /// <summary>把校准记录里的 DG 实际 Vpp/偏置写到当前编辑通道卡片（同步高/低电平），并记联动状态与日志。</summary>
    private void ApplyCalLinked(int ch, CalibrationEntry hit, double nominalVpp, double frequencyHz, string trigger)
    {
        int genIndex = _genChActive;
        if (ch != genIndex + 1) return;
        var st = _genCh[genIndex];
        double vpp = Math.Clamp(hit.DgVpp, GenVppBox.Minimum, GenVppBox.Maximum);
        _calApplying = true;
        try
        {
            SetGenDisplay(GenVppBox, vpp);
            ApplyDgOffsetRange(vpp);   // 先按新 Vpp 收窄/放宽偏置范围，避免偏置被旧范围夹掉
            SetGenDisplay(GenOffsetBox, Math.Clamp(hit.DgOffset, -5.0, 5.0));
        }
        finally { _calApplying = false; }
        DgLinkFromVppOffset();         // 由新 Vpp/偏置重算高/低电平
        st.NominalVpp = nominalVpp;
        st.ShowingDgActual = true;
        st.ManualOverride = false;
        st.LinkedVpp = D(GenVppBox, vpp);
        st.LinkedOffset = D(GenOffsetBox, hit.DgOffset);
        var hitMode = CalibrationAdapter.NormalizeMode(hit.Mode);
        if (hitMode == CalibrationMode.Single)
        {
            int tsc = CalibrationAdapter.NormalizeTargetChannel(hitMode, hit.TargetScopeChannel);
            double tv = tsc == 2 ? hit.Ch2Vpp : hit.Ch1Vpp;
            double tm = tsc == 2 ? hit.Ch2Mean : hit.Ch1Mean;
            string tvSigned = (tm >= 0 ? "+" : "") + tm.ToString("0.0000", CultureInfo.InvariantCulture);
            Log(string.Create(CultureInfo.InvariantCulture,
                $"[校准] 联动（{trigger}）：CH{ch} 单通道 CH{tsc} 标称 {nominalVpp:G6} Vpp（该路目标峰峰值，均值目标 0V）@ {CalibrationRunner.FreqLabel(frequencyHz)}Hz → " +
                $"DG 实际 {st.LinkedVpp:G6} Vpp / 偏置 {st.LinkedOffset:G6} V（实测 CH{tsc} {tv:G5} Vpp / 均 {tvSigned} V，{(hit.Pass ? "达标" : "未达标")}）"));
            return;
        }
        Log(string.Create(CultureInfo.InvariantCulture,
            $"[校准] 联动（{trigger}）：CH{ch} 标称差分 {nominalVpp:G6} Vpp × {CalibrationAdapter.NormalizeRatio(hit.ArmRatio):G6}（每臂目标 {CalibrationAdapter.PerArmTarget(nominalVpp, hit.ArmRatio):G6} Vpp）@ {CalibrationRunner.FreqLabel(frequencyHz)}Hz → " +
            $"DG 实际 {st.LinkedVpp:G6} Vpp / 偏置 {st.LinkedOffset:G6} V（实测 CH1 {hit.Ch1Vpp:G5} / CH2 {hit.Ch2Vpp:G5} Vpp，{(hit.Pass ? "达标" : "未达标")}）"));
    }

    /// <summary>Vpp 框提交（联动开关下输入 = 标称幅度；未命中校准表且大幅偏离最近 DG 实际值 → 视为手动接管）。</summary>
    private void CalOnVppCommitted()
    {
        if (_calApplying || _dgLinking) return;
        var st = _genCh[_genChActive];
        int ch = _genChActive + 1;
        double v = D(GenVppBox, double.NaN);
        if (!double.IsFinite(v) || v <= 0) return;
        if (!AutoCalibPage.LinkEnabled)
        {
            st.ShowingDgActual = false;
            st.NominalVpp = double.NaN;
            st.ManualOverride = false;
            st.LinkedVpp = double.NaN;
            st.LinkedOffset = double.NaN;
            return;
        }
        double f = D(GenFreqBox, double.NaN);
        var (calMode, calScope, armRatio) = CurrentCalSelection();
        var (vppPct, _) = AutoCalibPage.ManualThresholds();
        if (f > 0)
        {
            var hit = CalibrationStore.Find(_calTable, ch, v, f, armRatio, calMode, calScope);
            if (hit != null)
            {
                st.NominalVpp = v;
                ApplyCalLinked(ch, hit, v, f, "改标称");
                return;
            }
        }
        bool showing = st.ShowingDgActual && double.IsFinite(st.LinkedVpp) && st.LinkedVpp > 0;
        if (showing)
        {
            if (Math.Abs(v - st.LinkedVpp) <= 1e-9) return;
            double pct = Math.Abs(v - st.LinkedVpp) / st.LinkedVpp * 100.0;
            if (pct > vppPct)
            {
                st.ManualOverride = true;
                st.ShowingDgActual = false;
                Log(string.Create(CultureInfo.InvariantCulture,
                    $"[校准] 联动：CH{ch} 手动大幅修改 Vpp {st.LinkedVpp:G6} → {v:G6} V（偏离 {pct:0.#}% > 阈值 {vppPct:0.##}%），" +
                    $"本次跳过联动覆盖并保持 {v:G6} Vpp；之后改频率不再自动套用校准表（重新输入命中校准表的标称或重新校准后恢复）"));
                return;
            }
            st.ShowingDgActual = false;
            Log(string.Create(CultureInfo.InvariantCulture,
                $"[校准] 联动：CH{ch} Vpp 小幅手改 {st.LinkedVpp:G6} → {v:G6} V（{pct:0.#}% ≤ 阈值 {vppPct:0.##}%），保留手动值；改频率仍会按标称 {st.NominalVpp:G6} Vpp 套用校准表"));
            return;
        }
        // 原本是普通设定值：联动开关下它就是标称幅度（差分模式=差分输出峰峰值/单端输入；单通道=该路峰峰值）
        st.NominalVpp = v;
        if (f > 0)
            Log(string.Create(CultureInfo.InvariantCulture,
                $"[校准] 联动：CH{ch} {CalNominalText(v)}@ {CalibrationRunner.FreqLabel(f)}Hz 暂无校准记录（按原值，不自动换算）"));
    }

    /// <summary>偏置框提交：联动开关下大幅改动偏置 → 视为手动接管（偏置阈值 mV 可配）。</summary>
    private void CalOnOffsetCommitted()
    {
        if (_calApplying || _dgLinking) return;
        var st = _genCh[_genChActive];
        int ch = _genChActive + 1;
        double off = D(GenOffsetBox, double.NaN);
        if (!double.IsFinite(off)) return;
        if (!AutoCalibPage.LinkEnabled)
        {
            st.ShowingDgActual = false;
            st.NominalVpp = double.NaN;
            st.ManualOverride = false;
            st.LinkedVpp = double.NaN;
            st.LinkedOffset = double.NaN;
            return;
        }
        var (_, offMv) = AutoCalibPage.ManualThresholds();
        double baseline = st.ShowingDgActual && double.IsFinite(st.LinkedOffset) ? st.LinkedOffset : 0.0;
        double deltaMv = Math.Abs(off - baseline) * 1000.0;
        if (deltaMv <= 1e-6) return;
        if (deltaMv > offMv)
        {
            st.ManualOverride = true;
            st.ShowingDgActual = false;
            Log(string.Create(CultureInfo.InvariantCulture,
                $"[校准] 联动：CH{ch} 手动大幅修改偏置 {baseline * 1000:G6} → {off * 1000:G6} mV（偏离 {deltaMv:0.##} mV > 阈值 {offMv:0.##} mV），" +
                $"本次跳过联动覆盖并保持手动值；之后改频率不再自动套用校准表（重新输入命中校准表的标称或重新校准后恢复）"));
        }
    }

    /// <summary>频率框提交：联动开启且非手动接管时，按记住的标称幅度查（通道, 标称, 新频率）自动套用 DG 实际 Vpp/偏置。</summary>
    private void CalOnFreqCommitted()
    {
        if (_calApplying || _dgLinking) return;
        if (!AutoCalibPage.LinkEnabled) return;
        var st = _genCh[_genChActive];
        int ch = _genChActive + 1;
        double f = D(GenFreqBox, double.NaN);
        if (!(f > 0)) return;
        if (st.ManualOverride)
        {
            Log(string.Create(CultureInfo.InvariantCulture,
                $"[校准] 联动：CH{ch} 频率改为 {CalibrationRunner.FreqLabel(f)}Hz，当前为手动接管状态（Vpp {D(GenVppBox, 0):G6} / 偏置 {D(GenOffsetBox, 0):G6} V），未自动套用校准表"));
            return;
        }
        double nominal;
        if (double.IsFinite(st.NominalVpp) && st.NominalVpp > 0) nominal = st.NominalVpp;
        else if (!st.ShowingDgActual && D(GenVppBox, 0) > 0) nominal = D(GenVppBox, 0);
        else return;
        var (calMode, calScope, armRatio) = CurrentCalSelection();
        var hit = CalibrationStore.Find(_calTable, ch, nominal, f, armRatio, calMode, calScope);
        if (hit == null)
        {
            st.NominalVpp = nominal;
            Log(string.Create(CultureInfo.InvariantCulture,
                $"[校准] 联动：CH{ch} 频率 {CalibrationRunner.FreqLabel(f)}Hz —— {CalNominalText(nominal)} 暂无校准记录，保持当前 Vpp/偏置"));
            return;
        }
        ApplyCalLinked(ch, hit, nominal, f, "改频率");
    }

    /// <summary>开始自动校准（第二页「开始校准」）：设备闸门内跑 CalibrationRunner，逐点写回校准表，结束后同步卡片。</summary>
    private async Task RunAutoCalibrationAsync()
    {
        if (_calRunning)
        {
            AutoCalibPage.SetStatus("校准正在进行中，请等待结束或点「停止」");
            return;
        }
        int ch;
        double nominal;
        List<double> amps;
        double armRatio;
        CalibrationMode calMode;
        int calScope;
        List<double> freqs;
        CalibrationRunOptions options;
        try
        {
            ch = AutoCalibPage.SelectedChannel;
            nominal = AutoCalibPage.NominalVpp;
            if (!double.IsFinite(nominal) || nominal <= 0) throw new FormatException("标称幅度必须大于 0");
            (calMode, calScope, armRatio) = CurrentCalSelection();
            freqs = AutoCalibPage.ParseFrequencies();
            if (freqs.Count == 0) throw new FormatException("频率列表为空（示例：10, 100, 1k, 10k, 100k, 1M）");
            amps = AutoCalibPage.ParseAmplitudes();
            if (amps.Count == 0) throw new FormatException("幅度列表为空（示例：0.1:0.1:3.8）");
            if (amps.Count > 1) nominal = amps[^1];   // 多幅度：联动显示/日志用末档标称
            options = AutoCalibPage.ReadRunOptions();
            options.Mode = calMode;
            options.TargetScopeChannel = calScope;
            options.ArmRatio = armRatio;
            // 时基周期数沿用主界面时基卡「周期数」（自动匹配/跟随源同一公式；默认 5 → 5 周期铺满 10 格）
            options.Periods = D(PeriodsBox, ScopeRanging.DefaultPeriods);
        }
        catch (Exception ex)
        {
            AutoCalibPage.SetStatus("参数无效：" + ex.Message);
            Log("[校准] 参数无效：" + ex.Message);
            return;
        }
        if (_scope?.IsConnected != true)
        {
            AutoCalibPage.SetStatus("示波器未连接：请先点顶栏「自动连接」或在设备卡连接示波器");
            Log("[校准] 示波器未连接，无法开始自动校准");
            return;
        }
        if (_dg?.IsOpen != true)
        {
            AutoCalibPage.SetStatus("信号发生器未连接：请先点顶栏「自动连接」或在设备卡连接信号源");
            Log("[校准] 信号发生器未连接，无法开始自动校准");
            return;
        }
        if (!await _deviceOpGate.WaitAsync(0))
        {
            AutoCalibPage.SetStatus("设备操作进行中，请稍候再开始校准");
            Log("[校准] 设备操作进行中，无法开始自动校准");
            return;
        }

        // [12-19 用户要求] 双通道耦合校准走板子两臂链路，必须板子供电：
        // 先读 SYST:STAT?——两路没开就开，然后轮询寄存器直到确认开启（最多 20s）才继续；
        // 确认失败则不开始（绝不在电源未确认的情况下跑校准）。
        if (calMode == CalibrationMode.Couple)
        {
            // [12-19 审计修复] 前置段任何异常都必须释放 _deviceOpGate（原来只在 false 分支手动 Release，
            // EnsureOutputsOn/OnUiAsync 抛异常会把闸门永久占住，之后所有设备操作都提示“设备操作进行中”）。
            bool gateHeld = true;
            try
            {
                if (_spd?.IsConnected != true)
                {
                    AutoCalibPage.SetStatus("电源未连接：双通道耦合校准需要板子供电，请先自动连接电源");
                    Log("[校准] 电源未连接，无法开始双通道耦合校准");
                    return;
                }
                bool powerOk = await Task.Run(() => _spd.EnsureOutputsOn(20000));
                if (!powerOk)
                {
                    AutoCalibPage.SetStatus("电源输出未能确认开启（SYST:STAT? 轮询超时）：请手动检查电源后重试");
                    Log("[校准] 电源输出确认失败，双通道耦合校准未开始");
                    return;
                }
                Log("[校准] 电源两路输出已确认开启（SYST:STAT? 双 ON），开始双通道耦合校准");
                // [12-19] UI 与设备联动：卡片耦合开关/差值框随校准模式同步（频率/相位 ON、幅度 OFF、差值 180.6/0）。
                await OnUiAsync(() =>
                {
                    GenCoupleFreqCheck.IsChecked = true;
                    GenCouplePhaseCheck.IsChecked = true;
                    GenCoupleAmplCheck.IsChecked = false;
                    GenCoupleFreqDevBox.SetBaseValue(0.0, silent: true, preferredUnit: "Hz");
                    GenCouplePhaseDevBox.SetBaseValue(180.6, silent: true, preferredUnit: "deg");
                    GenCoupleAmplDevBox.SetBaseValue(0.0, silent: true, preferredUnit: "Vpp");
                });
                gateHeld = false; // 走到这里由主流程的 finally 统一释放
            }
            catch (Exception ex)
            {
                AutoCalibPage.SetStatus("双通道耦合校准前置失败：" + ex.Message);
                Log("[校准] 双通道耦合前置失败：" + ex.Message);
                return;
            }
            finally
            {
                if (gateHeld) _deviceOpGate.Release();
            }
        }

        _calRunning = true;
        int genIndex = _genChActive;
        _calCts = new CancellationTokenSource();
        var ct = _calCts.Token;
        SetGenChannelLocked(true);
        AutoCalibPage.ClearResults();
        string calStatusLabel = calMode == CalibrationMode.Single
            ? string.Create(CultureInfo.InvariantCulture, $"单通道 CH{calScope} 标称 {nominal:G6} Vpp（均值目标 0V）")
            : calMode == CalibrationMode.Couple
            ? string.Create(CultureInfo.InvariantCulture, $"双通道耦合 标称 {nominal:G6} Vpp（每臂目标 {CalibrationAdapter.PerArmTarget(nominal, armRatio):G6} Vpp，DG CH1/CH2 直通）")
            : string.Create(CultureInfo.InvariantCulture, $"标称差分 {nominal:G6} Vpp × {armRatio:G6}（每臂目标 {CalibrationAdapter.PerArmTarget(nominal, armRatio):G6} Vpp）");
        string calModeLabel = calMode == CalibrationMode.Single ? "单通道"
            : calMode == CalibrationMode.Couple ? "双通道耦合" : "差分双通道";
        AutoCalibPage.SetRunning(true, string.Create(CultureInfo.InvariantCulture,
            $"校准中（{calModeLabel}）：DG CH{ch} {(amps.Count > 1 ? $"{amps.Count} 档幅度（{amps[0]:G4}~{amps[^1]:G4} Vpp）× {freqs.Count} 个频点" : $"{calStatusLabel}，{freqs.Count} 个频点")}（每点最多 {options.MaxIterations} 次）…"));

        try
        {
            var scope = _scope!;
            var dg = _dg!;
            bool espFollowOn = EspFollowFreqCheck?.IsChecked == true;
            string espIpForCal = EspIpBox?.Text.Trim() ?? "";
            var results = await Task.Run(() =>
            {
                var all = new List<CalibrationPointResult>();
                var runner = new CalibrationRunner(scope, dg);
                // 方案A：自动校准每次改 DG 参数也走顺序事务（握手 S → 1 保持复位 → 写 DG+开输出 → 回读 → 2 释放复位）
                if (espFollowOn)
                    runner.DgApplyTransaction = (int c, double f, double v, double o, Action apply, out string? err) =>
                        EspResetTransaction(espIpForCal, c, f, v, o, apply, out err);
                for (int ai = 0; ai < amps.Count; ai++)
                {
                    if (ct.IsCancellationRequested) break;
                    double amp = amps[ai];
                    bool multi = amps.Count > 1;
                    if (multi)
                    {
                        int aiCopy = ai; double ampCopy = amp;
                        Log(string.Create(CultureInfo.InvariantCulture, $"[校准] 幅度 {ampCopy:G6} Vpp 开始（{aiCopy + 1}/{amps.Count} 档）× {freqs.Count} 个频点"));
                        OnUiAsync(() => AutoCalibPage.SetStatus(string.Create(CultureInfo.InvariantCulture,
                            $"校准中：第 {aiCopy + 1}/{amps.Count} 档幅度 {ampCopy:G6} Vpp × {freqs.Count} 个频点…"))).GetAwaiter().GetResult();
                    }
                    // 起始种子：校准表里已有的（通道, 模式, 单通道目标通道, 该档标称, 每臂系数, 频点）最佳 DG 值（快照到字典，后台线程只读）
                    var seeds = new Dictionary<double, (double DgVpp, double DgOffset)>();
                    foreach (var f in freqs)
                    {
                        var old = CalibrationStore.Find(_calTable, ch, amp, f, armRatio, calMode, calScope);
                        if (old != null && old.DgVpp > 0) seeds[f] = (old.DgVpp, old.DgOffset);
                    }
                    var sub = runner.Run(ch, amp, freqs, options,
                        seedLookup: f => seeds.TryGetValue(f, out var v) ? v : null,
                        ct: ct,
                        log: s => Log(multi ? string.Create(CultureInfo.InvariantCulture, $"[校准 {amp:G6}Vpp] ") + s : "[校准] " + s),
                        progress: info => OnUiAsync(() => AutoCalibPage.OnIteration(ch, amp, armRatio, info)).GetAwaiter().GetResult());
                    all.AddRange(sub);
                }
                return all;
            });

            // 逐点写回校准表 + 结果表；能测出波形的频点都保存（未达标也存，便于查看/编辑/后续用种子）
            int saved = 0;
            CalibrationPointResult? lastOk = null;
            foreach (var r in results)
            {
                if (r.Success && r.Entry != null)
                {
                    CalibrationStore.Upsert(_calTable, r.Entry);
                    // [12-19 couple] 双通道耦合校准每频点两条记录（DG CH1/CH2 各一条），一并落表。
                    foreach (var extra in r.ExtraEntries)
                        CalibrationStore.Upsert(_calTable, extra);
                    lastOk = r;
                    saved++;
                }
                AutoCalibPage.OnPointResult(r);
            }
            if (saved > 0 && !CalibrationStore.Save(_calTable, _calTablePath))
                Log("[校准] 校准表保存失败（见上方存储告警）");
            AutoCalibPage.RefreshTable();

            int passed = results.Count(r => r.Success && r.Entry?.Pass == true);
            bool canceled = ct.IsCancellationRequested;
            string summary = results.Count == 0
                ? string.Create(CultureInfo.InvariantCulture,
                    $"{(canceled ? "已停止" : "校准完成")}：尚无点完成（校准表共 {_calTable.Entries.Count} 条）")
                : string.Create(CultureInfo.InvariantCulture,
                    $"{(canceled ? "已停止" : "校准完成")}：{amps.Count} 档幅度 × {freqs.Count} 频点，{saved}/{results.Count} 个点已保存，{passed} 个达标（校准表共 {_calTable.Entries.Count} 条）");
            Log("[校准] " + summary);
            AutoCalibPage.SetStatus(summary);

            if (saved > 0)
            {
                // 校准期间 runner 直接改了 DG 频率/幅度/偏置并保持输出 ON：回读使卡片显示 = 仪器真实状态
                try { await ReadDgStatusCoreAsync(genIndex); }
                catch (Exception ex) { Log("[校准] 同步信号源回读失败：" + ex.Message); }

                var st = _genCh[genIndex];
                if (AutoCalibPage.LinkEnabled)
                {
                    // 打开联动开关：卡片显示 DG 实际值并记住本次标称幅度（之后改频率/改标称按校准表自动套用）
                    double shownVpp = D(GenVppBox, lastOk?.Entry?.DgVpp ?? double.NaN);
                    double shownOff = D(GenOffsetBox, lastOk?.Entry?.DgOffset ?? 0.0);
                    st.NominalVpp = nominal;
                    st.ShowingDgActual = true;
                    st.ManualOverride = false;
                    st.LinkedVpp = shownVpp;
                    st.LinkedOffset = shownOff;
                    if (_genChActive == genIndex)
                    {
                        if (calMode == CalibrationMode.Single)
                            Log(string.Create(CultureInfo.InvariantCulture,
                                $"[校准] 联动：卡片已切换为 DG 实际值 —— CH{ch} 单通道 CH{calScope} 标称 {nominal:G6} Vpp（该路目标峰峰值，均值目标 0V）@ {CalibrationRunner.FreqLabel(D(GenFreqBox, 0))}Hz → " +
                                $"DG {shownVpp:G6} Vpp / 偏置 {shownOff:G6} V（取末次成功频点；之后改频率或改标称按校准表自动套用）"));
                        else
                            Log(string.Create(CultureInfo.InvariantCulture,
                                $"[校准] 联动：卡片已切换为 DG 实际值 —— CH{ch} 标称差分 {nominal:G6} Vpp × {armRatio:G6}（每臂目标 {CalibrationAdapter.PerArmTarget(nominal, armRatio):G6} Vpp）@ {CalibrationRunner.FreqLabel(D(GenFreqBox, 0))}Hz → " +
                                $"DG {shownVpp:G6} Vpp / 偏置 {shownOff:G6} V（取末次成功频点；之后改频率或改标称按校准表自动套用）"));
                    }
                }
                else if (_genChActive == genIndex)
                {
                    // 联动关闭：卡片按仪器真实回读显示（DG 实际值），但不做后续自动套用
                    st.ShowingDgActual = false;
                    st.NominalVpp = double.NaN;
                    st.ManualOverride = false;
                }
            }
        }
        catch (Exception ex)
        {
            Log("[校准] 自动校准异常：" + ex.Message);
            AutoCalibPage.SetStatus("校准失败：" + ex.Message);
        }
        finally
        {
            _calRunning = false;
            try { _calCts?.Dispose(); } catch { }
            _calCts = null;
            AutoCalibPage.SetRunning(false);
            SetGenChannelLocked(false);
            // [12-19 couple] 校准收尾：耦合已恢复全关，卡片三个耦合开关同步回未勾选（UI 与设备一致）。
            if (calMode == CalibrationMode.Couple)
            {
                await OnUiAsync(() =>
                {
                    GenCoupleFreqCheck.IsChecked = false;
                    GenCouplePhaseCheck.IsChecked = false;
                    GenCoupleAmplCheck.IsChecked = false;
                    // 设备侧 runner 收尾下发 SetCoupling(false,false,180.0)：界面差值框同步回设备真实值（0/180.0/0）。
                    GenCoupleFreqDevBox.SetBaseValue(0.0, silent: true, preferredUnit: "Hz");
                    GenCouplePhaseDevBox.SetBaseValue(180.0, silent: true, preferredUnit: "deg");
                    GenCoupleAmplDevBox.SetBaseValue(0.0, silent: true, preferredUnit: "Vpp");
                });
            }
            // 校准结束：runner 已把示波器挡位等原设置恢复、CH1/CH2 偏置归 0 —— 回读一次通道表让界面跟上
            try { await ReadChannelsCoreAsync(); } catch (Exception ex) { Log("[校准] 校准后同步示波器通道界面失败：" + ex.Message); }
            _deviceOpGate.Release();
            // 校准表可能已更新：刷新自动测试页的自校准预检提示
            RefreshAutoTestCalibInfo();
        }
    }

    private void StopAutoCalibration()
    {
        if (!_calRunning)
        {
            AutoCalibPage.SetStatus("当前没有正在进行的校准");
            return;
        }
        try { _calCts?.Cancel(); } catch { }
        AutoCalibPage.SetStatus("正在停止校准（当前采集/等待结束后结束，已完成频点的结果会保存）…");
        Log("[校准] 用户请求停止校准…");
    }

    // ---------------- 方案组 Presets ----------------

    private void RefreshPresetCombo(string? select = null)
    {
        // 匹配键用 Tag（方案真名）而不是显示文本——默认方案在显示文本后追加 ★ 徽标，
        // 直接比 Content 会因为徽标变化丢选中状态。
        var keep = select ?? (PresetSelectBox.SelectedItem is ComboBoxItem prev ? prev.Tag?.ToString() : "");
        PresetSelectBox.Items.Clear();
        foreach (var p in _presets)
        {
            bool isDefault = string.Equals(_settings.DefaultPreset, p.Name, StringComparison.Ordinal);
            PresetSelectBox.Items.Add(new ComboBoxItem
            {
                Content = isDefault ? p.Name + "  ★默认" : p.Name,
                Tag = p.Name,
                ToolTip = isDefault ? "默认方案：开软件后自动应用" : null
            });
        }
        // 徽标只显示数字（单位「套」放在 ToolTip）：这张卡的宽度驱动者是卡头，
        // 详见 Controls/Cards/PresetCard.xaml 卡头注释。
        PresetCountText.Text = _presets.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        PresetCountText.ToolTip = $"{_presets.Count} 套方案";
        if (!string.IsNullOrEmpty(keep))
        {
            foreach (ComboBoxItem it in PresetSelectBox.Items)
            {
                if (string.Equals(it.Tag?.ToString(), keep, StringComparison.OrdinalIgnoreCase))
                {
                    PresetSelectBox.SelectedItem = it;
                    break;
                }
            }
        }
        if (PresetSelectBox.SelectedIndex < 0 && PresetSelectBox.Items.Count > 0)
            PresetSelectBox.SelectedIndex = 0;
    }

    private PresetProfile? SelectedPreset()
    {
        var idx = PresetSelectBox.SelectedIndex;
        return idx >= 0 && idx < _presets.Count ? _presets[idx] : null;
    }

    private static List<MeasurePreset> CloneMeasures(List<MeasurePreset> src)
    {
        var list = new List<MeasurePreset>();
        foreach (var m in src)
            list.Add(new MeasurePreset { Item = m.Item, Source = m.Source, SourceB = m.SourceB });
        return list;
    }

    private PresetProfile CaptureCurrentAsPreset(string name)
    {
        var p = new PresetProfile { Name = name };
        for (int ch = 1; ch <= 4; ch++)
        {
            var c = ChannelControls(ch);
            p.Channels.Add(new ChannelPreset
            {
                Enabled = c.en.IsChecked == true,
                Bandwidth = ComboText(c.bw),
                Scale = D(c.scale, 0.2),
                Offset = D(c.offset, 0),
                Coupling = ComboText(c.coup),
                Probe = ComboText(c.probe),
                Invert = c.inv.IsChecked == true
            });
        }
        p.Timebase = D(TimebaseBox, 0.05);
        p.AcqMode = ComboText(AcqModeBox);
        p.MemoryDepth = ComboText(MemoryDepthBox);
        p.TrigSource = ComboText(TrigSourceBox);
        p.TrigEdge = ComboText(TrigEdgeBox);
        p.TrigLevel = D(TrigLevelBox, 0);
        // 单次源行（SINGLE / 自动捕获复位专用）也存进方案，换方案不用再手动调
        p.TrigSingleSource = ComboText(TrigSingleSourceBox);
        p.TrigSingleEdge = ComboText(TrigSingleEdgeBox);
        p.TrigSingleLevel = D(TrigSingleLevelBox, 0);
        p.TrigSingleFollow = TrigSingleFollowCheck.IsChecked == true;
        // [12-19] 时基跟随源勾选也进方案组（应用时勾 FollowDgFreqCheck，时基按周期数/频率自动对齐）。
        p.TimebaseFollow = FollowDgFreqCheck.IsChecked == true;
        // 数学通道（MATH1–MATH4）也是方案的一部分：之前漏了，导致「存了方案却恢复不出 CH1−CH2」。
        foreach (var r in _chanRows)
        {
            if (!r.IsMath) continue;
            p.MathRows.Add(new MathPreset
            {
                Index = r.Index,
                Enabled = r.En.IsChecked == true,
                Oper = MathOp(ComboText(r.Oper)),
                SourceA = MathSourceChan(ComboText(r.SrcA)),
                SourceB = MathSourceChan(ComboText(r.SrcB)),
                Scale = D(r.Scale, 0.2),
                Offset = D(r.Offset, 0),
                Invert = r.Inv.IsChecked == true
            });
        }
        p.HasDg = true;
        p.DgFreq = D(GenFreqBox, 10);
        p.DgPhase = D(GenPhaseBox, 0);
        p.DgVpp = D(GenVppBox, 1);
        p.DgOffset = D(GenOffsetBox, 0);

        // 电源（2026-12-14 用户要求纳入方案组；输出开关不入方案）
        PowerCard.PowerV1Box.Commit();
        PowerCard.PowerI1Box.Commit();
        PowerCard.PowerV2Box.Commit();
        PowerCard.PowerI2Box.Commit();
        p.HasPower = true;
        p.PowerTrack = Math.Clamp(_powerTrack, 0, 2);
        p.PowerV1 = PowerCard.PowerV1Box.BaseValue();
        p.PowerI1 = PowerCard.PowerI1Box.BaseValue();
        p.PowerV2 = PowerCard.PowerV2Box.BaseValue();
        p.PowerI2 = PowerCard.PowerI2Box.BaseValue();

        // 界面只有单项测量，测量项沿用已选方案（如无则为空）。
        var sel = SelectedPreset();
        if (sel != null) p.Measures = CloneMeasures(sel.NormalizedMeasures());
        return p;
    }

    private string UniquePresetName(string baseName)
    {
        int i = _presets.Count + 1;
        string n;
        do
        {
            n = baseName + i;
            i++;
        }
        while (ContainsName(n));
        return n;
    }

    private bool ContainsName(string name)
    {
        foreach (var p in _presets)
            if (string.Equals(p.Name, name, StringComparison.Ordinal)) return true;
        return false;
    }

    private void NewPreset_Click(object sender, RoutedEventArgs e)
    {
        var p = CaptureCurrentAsPreset(UniquePresetName("方案"));
        var dlg = new PresetEditorWindow(p);
        if (ShowModalOwned(dlg) == true && dlg.Result != null)
        {
            _presets.Add(dlg.Result);
            PresetStore.Save(_presets);
            ApplyDefaultPresetFlag(dlg.Result.Name, dlg.IsDefaultSelected);
            RefreshPresetCombo(dlg.Result.Name);
            Log($"新建方案组「{dlg.Result.Name}」（测量项 {dlg.Result.Measures.Count} 个）");
        }
    }

    private void SavePresetCurrent_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedPreset();
        if (sel == null)
        {
            MessageBox.Show(this, "还没有方案，请先点「新建」创建一套。");
            return;
        }
        var tip = $"用当前界面参数覆盖方案「{sel.Name}」（测量项保留原有 {sel.NormalizedMeasures().Count} 项）？";
        if (MessageBox.Show(this, tip, "确认覆盖", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        var updated = CaptureCurrentAsPreset(sel.Name);
        _presets[_presets.IndexOf(sel)] = updated;
        PresetStore.Save(_presets);
        RefreshPresetCombo(updated.Name);
        Log($"已用当前界面覆盖方案「{updated.Name}」");
    }

    private void EditPreset_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedPreset();
        if (sel == null) { MessageBox.Show(this, "请先选择一套方案。"); return; }
        var dlg = new PresetEditorWindow(sel.Clone());
        if (ShowModalOwned(dlg) == true && dlg.Result != null)
        {
            _presets[_presets.IndexOf(sel)] = dlg.Result;
            PresetStore.Save(_presets);
            ApplyDefaultPresetFlag(dlg.Result.Name, dlg.IsDefaultSelected);
            RefreshPresetCombo(dlg.Result.Name);
            Log($"已编辑方案「{dlg.Result.Name}」");
        }
    }

    /// <summary>
    /// 默认方案标记落盘（2026-12-14 用户要求）：勾选 → 写入 AppSettings.DefaultPreset；
    /// 取消勾选且该方案正是当前默认 → 清空。名字变化时按新名对齐。
    /// </summary>
    private void ApplyDefaultPresetFlag(string presetName, bool isDefault)
    {
        if (isDefault)
        {
            _settings.DefaultPreset = presetName;
            _settings.Save();
            Log($"已设「{presetName}」为默认方案：开软件后自动应用");
        }
        else if (string.Equals(_settings.DefaultPreset, presetName, StringComparison.Ordinal))
        {
            _settings.DefaultPreset = "";
            _settings.Save();
        }
    }

    private void DeletePreset_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedPreset();
        if (sel == null) { MessageBox.Show(this, "请先选择一套方案。"); return; }
        if (MessageBox.Show(this, $"删除方案「{sel.Name}」？", "确认删除",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        _presets.Remove(sel);
        PresetStore.Save(_presets);
        RefreshPresetCombo();
        Log($"已删除方案「{sel.Name}」");
    }

    private async void ApplyPreset_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedPreset();
        if (sel == null) { MessageBox.Show(this, "请先选择一套方案。"); return; }
        await RunUiAsync(async () =>
        {
            try
            {
                await ApplyPresetCoreAsync(sel);
            }
            catch (Exception ex)
            {
                Log($"方案「{sel.Name}」应用中断：此前已下发的设备设置不会自动回滚，可重试应用。（{ex.Message}）");
                throw new InvalidOperationException(
                    $"方案「{sel.Name}」应用失败（可能已部分应用，可重试）：{ex.Message}", ex);
            }
        }, $"方案「{sel.Name}」已应用");
    }

    /// <summary>
    /// 自动应用默认方案（2026-12-14 用户要求："增加一个默认选项，可以设置某一个方案为
    /// 默认开软件后的测量方案"）。两个触发时机：① 启动时（仪器可能未连接，失败只提示）；
    /// ② 手动「自动连接」完成后（仪器刚就绪）。未设置默认方案时静默返回。
    /// </summary>
    private async Task ApplyDefaultPresetAfterStartupAsync()
    {
        var name = _settings.DefaultPreset;
        if (string.IsNullOrWhiteSpace(name)) return;
        PresetProfile? p = null;
        foreach (var x in _presets)
            if (string.Equals(x.Name, name, StringComparison.Ordinal)) { p = x; break; }
        if (p == null)
        {
            Log($"默认方案「{name}」已不存在，自动应用跳过");
            _defaultPresetAutoApplied = true;
            return;
        }
        // 2026-12-16：自动连接后若有设备没连上（如信号源已断线且重连失败），默认方案只自动应用
        // 还在线的部分，并明确提示缺了谁，避免「方案失败: Unable to write data…」这种误导性报错。
        if (p.HasDg && _dg?.IsOpen != true)
            Log($"默认方案「{name}」：信号发生器未连接，本次不自动应用（先确认信号源连接后再点「自动连接」或手动应用）");
        try
        {
            Log($"自动应用默认方案「{name}」…");
            await ApplyPresetCoreAsync(p);
            _defaultPresetAutoApplied = true;
            Log($"默认方案「{name}」应用完成");
        }
        catch (Exception ex)
        {
            Log($"默认方案「{name}」自动应用失败: {ex.Message}（可能已部分应用，不会自动回滚；仪器未就绪时可先点「自动连接」再手动应用）");
        }
    }

    private async Task ApplyPresetCoreAsync(PresetProfile p)
    {
        if (!await _deviceOpGate.WaitAsync(0))
            throw new InvalidOperationException("设备操作进行中（方案/信号源/电源），请稍候再应用方案");
        SetGenChannelLocked(true);
        try
        {
        var scope = RequireScope();
        // 通道：先设 UI，再下发。
        var chans = p.NormalizedChannels();
        for (int ch = 1; ch <= 4; ch++)
        {
            var cp = chans[ch - 1];
            var c = ChannelControls(ch);
            c.en.IsChecked = cp.Enabled;
            SetComboText(c.bw, cp.Bandwidth);
            c.scale.SetBaseValue(cp.Scale);
            c.offset.SetBaseValue(cp.Offset);
            SetComboText(c.coup, cp.Coupling);
            SetComboText(c.probe, cp.Probe);
            c.inv.IsChecked = cp.Invert;
            await ApplyChannelCoreAsync(ch, cp.Enabled, cp.Bandwidth, cp.Scale, cp.Offset,
                cp.Coupling, cp.Probe, cp.Invert);
        }
        // 数学通道：先保证界面有对应的 MATH 行，再按方案的运算/信源/挡位下发。
        foreach (var mp in p.MathRows ?? new List<MathPreset>())
        {
            var row = FindMathRow(mp.Index);
            if (row == null) { BuildMathRow(mp.Index); row = FindMathRow(mp.Index); }
            if (row == null) continue;
            row.En.IsChecked = mp.Enabled;
            SetComboText(row.Oper, MathSymbol(mp.Oper));
            SetComboText(row.SrcA, MathSourceCombo(mp.SourceA));
            SetComboText(row.SrcB, MathSourceCombo(mp.SourceB));
            row.Scale.SetBaseValue(mp.Scale);
            row.Offset.SetBaseValue(mp.Offset);
            row.Inv.IsChecked = mp.Invert;
            await ApplyMathRowAsync(row);
        }
        // 时基 / 采样 / 触发
        await SetTimebaseCoreAsync(p.Timebase);
        // 旧方案存的是 SCPI 短令牌（NORM 等），先映射成中文显示值再回填下拉
        SetComboText(AcqModeBox, AcqModeDisplay(p.AcqMode));
        SetComboText(MemoryDepthBox, p.MemoryDepth);
        await ApplyAcquisitionCoreAsync(p.AcqMode, p.MemoryDepth);
        SetComboText(TrigSourceBox, p.TrigSource);
        SetComboText(TrigEdgeBox, p.TrigEdge);
        TrigLevelBox.SetBaseValue(p.TrigLevel);
        await ApplyTriggerCoreAsync(p.TrigSource, p.TrigEdge, p.TrigLevel);
        // 单次源行随方案恢复（只回填界面；它在 SINGLE / 自动捕获复位时才下发，不动常规触发）。
        // 顺序：先源/边沿 → 再跟源开关（勾选事件会先按当前 Vpp 算一次）→ 不跟源才写方案里的电平；
        // 后面应用 DG 时 GenVppBox 变化会再次 SyncSingleTrigFollow，电平按新 Vpp/4 对齐。
        SetComboText(TrigSingleSourceBox, p.TrigSingleSource);
        SetComboText(TrigSingleEdgeBox, p.TrigSingleEdge);
        TrigSingleFollowCheck.IsChecked = p.TrigSingleFollow;
        if (!p.TrigSingleFollow) TrigSingleLevelBox.SetBaseValue(p.TrigSingleLevel);
        // [12-19] 时基跟随源：勾选事件会 SyncFollowFreq + 异步对齐时基（同单次源跟随源的模式）；
        // 不勾选则不动，时基用方案里的 Timebase 值（已由触发卡流程下发）。
        FollowDgFreqCheck.IsChecked = p.TimebaseFollow;
        // 信号发生器（仅设波形，不改输出开关，守住安全）
        if (p.HasDg && _dg?.IsOpen == true)
        {
            var vpp = Math.Min(DgController.MaxVpp, Math.Max(0.001, p.DgVpp));
            GenFreqBox.SetBaseValueCompact(p.DgFreq);
            GenPhaseBox.SetBaseValueCompact(p.DgPhase);
            GenVppBox.SetBaseValueCompact(vpp);
            GenOffsetBox.SetBaseValueCompact(p.DgOffset);
            DgLinkFromVppOffset();
            var freq = p.DgFreq;
            var phase = p.DgPhase;
            var offs = p.DgOffset;
            await Task.Run(() => _dg!.SetSine(freq, vpp, offs, phase));
            await ReadDgStatusCoreAsync();
            await ApplyFollowAsync();
            SyncSingleTrigFollow();   // 方案里的 Vpp 已生效：单次源跟随电平时再对齐到 新 Vpp/4
        }
        // 电源（2026-12-14 纳入方案组）：仅设模式与电压/电流。模式不变时不碰输出开关；
        // 模式变化时设备联动（串联/并联），带输出切换不安全——先关两路输出并提示用户手动开。
        if (p.HasPower && _spd?.IsConnected == true)
        {
            _powerLastHw = null;   // 方案正在改电源设定：实机同步轮询在完成后安静重建基线，不误报「实机变化」
            _powerHwEpoch++;
            int track = Math.Clamp(p.PowerTrack, 0, 2);
            bool trackChanged = track != _powerTrack;
            _powerTrack = track;   // 先同步字段，SelectionChanged 事件看到 want==_powerTrack 会直接返回（不走关输出路径）
            PowerCard.PowerTrackBox.SelectedIndex = track;
            ApplyPowerTrackLimits(track);
            PowerCard.PowerV1Box.SetBaseValue(p.PowerV1);
            PowerCard.PowerI1Box.SetBaseValue(p.PowerI1);
            PowerCard.PowerV2Box.SetBaseValue(p.PowerV2);
            PowerCard.PowerI2Box.SetBaseValue(p.PowerI2);
            var spd = _spd;
            try
            {
                await Task.Run(() =>
                {
                    if (trackChanged)
                    {
                        // 切模式前先关两路输出（与面板切换路径同一防线），结束后提示用户手动开
                        spd!.SetOutput(1, false);
                        spd!.SetOutput(2, false);
                        spd!.SetTrack(track);
                    }
                    spd!.ApplyVoltageCurrentVerified(1, p.PowerV1, p.PowerI1);
                    if (track == 0)
                    {
                        spd!.ApplyVoltageCurrentVerified(2, p.PowerV2, p.PowerI2);
                    }
                });
                SetPowerVerificationState(null);
                var trackName = track == 0 ? "分开" : track == 1 ? "串联" : "并联";
                Log($"电源已按方案设置并校验: {trackName}、CH1 {p.PowerV1:0.###}V/{p.PowerI1:0.###}A、CH2 {p.PowerV2:0.###}V/{p.PowerI2:0.###}A" +
                    (trackChanged ? "（模式已切换，两路输出已关闭，请手动开启）" : "（输出开关保持不变）"));
            }
            catch (Exception ex)
            {
                SetPowerVerificationState(ex.Message);
                throw;
            }
        }
        // 测量项（≤10）
        await ApplyPresetMeasuresAsync(p);
        UpdatePrefix();
        }
        finally
        {
            SetGenChannelLocked(false);
            _deviceOpGate.Release();
        }
    }

    private async Task ApplyPresetMeasuresAsync(PresetProfile p)
    {
        var scope = RequireScope();
        var measures = (p.Measures ?? new List<MeasurePreset>()).Take(10).ToList();
        try
        {
            // 与 SyncMeasureOrderAsync 共用倒序写入逻辑：槽位从右往左填，先写屏幕最右。
            await Task.Run(() => WriteMeasureOrder(scope, measures));
        }
        catch (Exception ex)
        {
            Log($"方案「{p.Name}」测量项应用中断：示波器可能已清空或已写入部分槽位，界面保持原状，可重试应用该方案。（{ex.Message}）");
            throw;
        }
        // 仪器已经完成写入，界面按同一顺序重建；成功后不会留下“设备已变、界面旧值”。
        LoadMeasureRows(measures);
        Log($"已按方案打开 {measures.Count} 个测量项，并同步测量界面");
    }

    private static string BuildMeasureCommand(MeasurePreset m)
    {
        var srcA = MeasSource(m.Source);
        return MeasureCatalog.IsDual(m.Item)
            ? $":MEASure:ITEM {m.Item},{srcA},{MeasSource(string.IsNullOrWhiteSpace(m.SourceB) ? "CH2" : m.SourceB)}"
            : $":MEASure:ITEM {m.Item},{srcA}";
    }

    /// <summary>测量槽位的统一写入逻辑（最多 10 项，倒序写入使屏幕左→右 = 界面左→右）。</summary>
    private static void WriteMeasureOrder(ScopeClient scope, IReadOnlyList<MeasurePreset> items)
    {
        scope.Write(":MEASure:CLEar ALL");
        // 12-13 实证：本机测量槽位从右往左填，先写的 ITEM1 落屏幕最右。
        // 因此必须倒序写，界面从左到右才会等于屏幕从左到右。
        int n = 0;
        for (int i = items.Count - 1; i >= 0 && n < 10; i--)
        {
            scope.Write(BuildMeasureCommand(items[i]));
            n++;
        }
    }

    private static string MeasSource(string? src)
    {
        var s = (src ?? "").Trim();
        if (s.StartsWith("MATH", StringComparison.OrdinalIgnoreCase)) return "MATH1";
        return ChanName(s);
    }

    // ---------------- Save ----------------

    private void BrowseSaveDir_Click(object sender, RoutedEventArgs e)
    {
        // 12-13：脚本/远程通道写入的目录是正斜杠（C:/Users/...），Path/File API 全都接受，
        // 但 OpenFolderDialog 走 shell 的 GetShellItemForPath 不认 → 弹
        // "Value does not fall within the expected range"。这里先规范化，再兜底：
        // 规范化失败就不设 InitialDirectory（对话框开在默认位置），绝不让浏览按钮崩。
        var initial = NormalizeDirPath(SaveDirBox.Text);
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择波形保存目录"
        };
        if (!string.IsNullOrEmpty(initial))
        {
            try { dialog.InitialDirectory = initial; }
            catch (Exception ex) { Log("初始目录无效（" + initial + "）: " + ex.Message); }
        }
        if (dialog.ShowDialog(this) == true)
        {
            SaveDirBox.Text = dialog.FolderName;
            _settings.SaveDirectory = dialog.FolderName;
            _settings.Save();
        }
    }

    /// <summary>目录路径规范化：正斜杠 → 反斜杠 + GetFullPath；无效/异常返回空串。</summary>
    private static string NormalizeDirPath(string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return "";
        try
        {
            var t = p.Trim().Replace('/', '\\');
            if (t.EndsWith('\\')) t = t[..^1];
            return System.IO.Path.GetFullPath(t);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// P0-1：远程保存只能在配置的根目录（settings.SaveDirectory）内选择子目录，
    /// 防止未授权的脚本把截图/CSV 写到任意位置。拒绝 ..、越界路径和重解析点。
    /// </summary>
    private static string ResolveRemoteSaveDirectory(string? requested, string configuredRoot)
    {
        var root = NormalizeDirPath(configuredRoot);
        if (string.IsNullOrEmpty(root))
            throw new InvalidOperationException("保存根目录无效，请先在桌面端设置保存目录");

        var raw = (requested ?? "").Trim();
        if (raw.Length == 0)
            return root;

        foreach (var segment in raw.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
        {
            // "." / ".." /  "... " 在 Windows 路径解析中可能被折叠或按父目录处理。
            if (segment.Trim('.', ' ').Length == 0)
                throw new InvalidOperationException("保存目录不能包含相对路径或仅由点组成的路径段");
        }

        var candidate = raw;
        if (!Path.IsPathRooted(candidate))
            candidate = Path.Combine(root, candidate);
        candidate = NormalizeDirPath(candidate);
        if (string.IsNullOrEmpty(candidate))
            throw new InvalidOperationException("保存目录无效");

        var rootWithSep = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!candidate.Equals(root, StringComparison.OrdinalIgnoreCase)
            && !candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("保存目录不在允许的根目录内");

        EnsureNoReparsePointBelowRoot(root, candidate);
        return candidate;
    }

    private static void EnsureNoReparsePointBelowRoot(string root, string candidate)
    {
        if (candidate.Equals(root, StringComparison.OrdinalIgnoreCase))
            return;
        var relative = Path.GetRelativePath(root, candidate);
        if (relative == ".")
            return;
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("保存目录不在允许的根目录内");

        var current = root;
        foreach (var part in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(current);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("保存目录不能经过符号链接或联接点");
            if ((attrs & FileAttributes.Directory) == 0)
                throw new InvalidOperationException("保存路径不是目录");
        }
    }

    private void RefreshPrefix_Click(object sender, RoutedEventArgs e)
    {
        UpdatePrefix();
    }

    private string BuildPrefix()
    {
        var freq = GenFreqBox.Text.Trim();
        var vpp = GenVppBox.Text.Trim();
        var off = GenOffsetBox.Text.Trim();
        var phase = GenPhaseBox.Text.Trim();
        var tb = string.IsNullOrWhiteSpace(TimebaseBox.Text) ? "NA" : TimebaseBox.Text.Trim();
        var ch1Row = FindChRow(1);
        var scale = ch1Row == null || string.IsNullOrWhiteSpace(ch1Row.Scale.Text) ? "NA" : ch1Row.Scale.Text.Trim();
        var bwRaw = ch1Row == null ? "" : ComboText(ch1Row.Bw);
        var bw = string.IsNullOrWhiteSpace(bwRaw) ? "NA" : bwRaw;
        var acq = string.IsNullOrWhiteSpace(ComboText(AcqModeBox)) ? "NORM" : ComboText(AcqModeBox);
        var raw = $"{DateTime.Now:yyyyMMdd_HHmmss}_F{freq}Hz_A{vpp}Vpp_O{off}V_P{phase}deg_TB{tb}s_CH1-4_{scale}Vdiv_BW{bw}_{acq}";
        return SanitizeFileName(raw);
    }

    private static string SanitizeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name.Length > 180 ? name[..180] : name;
    }

    /// <summary>
    /// [12-13 用户要求] 保存前自动刷新时间戳：前缀以自动生成的 "yyyyMMdd_HHmmss_" 开头时，
    /// 把开头的 15 位时间戳替换为当前时刻——连按保存不会互相撞名，也不用先点「刷新名」。
    /// 用户手工改过的自定义前缀（非自动时间戳开头）保持原样，绝不覆盖（脚本用的固定名如 "cal" 不受影响）。
    /// </summary>
    private static string RefreshPrefixTimestamp(string prefix)
    {
        if (prefix.Length >= 16 && prefix[8] == '_' && prefix[15] == '_'
            && DateTime.TryParseExact(prefix[..15], "yyyyMMdd_HHmmss",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _))
        {
            return DateTime.Now.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture) + prefix[15..];
        }
        return prefix;
    }

    private void UpdatePrefix()
    {
        if (_restoringSettings) return;
        SavePrefixBox.Text = BuildPrefix();
    }

    private async void SaveAll_Click(object sender, RoutedEventArgs e)
    {
        // [12-18] 保存 25M×4 通道要几十秒，期间再点保存不再排队第二次（否则同一帧保存两遍、日志像“前后保存两次”）
        if (_saveGate.CurrentCount == 0)
        {
            Log("保存正在进行中，请等待本次保存完成（重复点击已忽略）");
            return;
        }
        await RunUiAsync(async () =>
        {
            var prefix = PromptSavePrefix();
            if (prefix == null) return;
            if (_saveGate.CurrentCount == 0)
            {
                Log("保存正在进行中，请等待本次保存完成（重复点击已忽略）");
                return;
            }
            // [12-19] RAW/屏幕由保存卡「RAW 深度」开关决定（勾选=完整深度约 35s；不勾=屏幕 1000 点，几秒）。
            await SaveToPrefixCoreAsync(prefix, true, rawMemory: SaveRawModeCheck.IsChecked == true);
        });
    }

    private async void SaveScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (_saveGate.CurrentCount == 0)
        {
            Log("保存正在进行中，请等待本次保存完成（重复点击已忽略）");
            return;
        }
        await RunUiAsync(async () =>
        {
            var prefix = PromptSavePrefix();
            if (prefix == null) return;
            if (_saveGate.CurrentCount == 0)
            {
                Log("保存正在进行中，请等待本次保存完成（重复点击已忽略）");
                return;
            }
            await SaveToPrefixCoreAsync(prefix, false);
        });
    }

    private string? PromptSavePrefix()
    {
        var directory = string.IsNullOrWhiteSpace(SaveDirBox.Text) ? _settings.SaveDirectory : SaveDirBox.Text.Trim();
        Directory.CreateDirectory(directory);
        var suggested = string.IsNullOrWhiteSpace(SavePrefixBox.Text)
            ? BuildPrefix()
            : RefreshPrefixTimestamp(SavePrefixBox.Text.Trim());   // [12-13] 对话框里就显示刷新后的时间戳
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            InitialDirectory = directory,
            FileName = suggested + ".bmp",
            Filter = "BMP 图片|*.bmp|所有文件|*.*",
            Title = "保存波形截图"
        };
        if (dialog.ShowDialog(this) != true) return null;
        SaveDirBox.Text = Path.GetDirectoryName(dialog.FileName) ?? directory;
        SavePrefixBox.Text = Path.GetFileNameWithoutExtension(dialog.FileName);
        _settings.SaveDirectory = SaveDirBox.Text;
        _settings.Save();
        return Path.Combine(SaveDirBox.Text, SavePrefixBox.Text);
    }

    /// <summary>
    /// [12-16] 用单次采集得到「完整一帧 → 自动 STOP」的干净停止状态。
    /// 依据 MSO5000 编程手册：:SINGle ≡ :TRIG:SWEep SINGle，「符合触发条件时触发一次，然后停止」；
    /// 用户手册：Single 触发后运行状态为 STOP（此时帧完整，可平移缩放，波形不会被覆盖）。
    /// 实测（25M+HRes+0.5 s/div 慢扫描）：对运行中的采集直接 :STOP，若落在采集未完成时刻
    /// （RUN 预触发填充 / TD 后触发填充 / 慢扫描中途），:WAV:PRE? 正常但 :WAV:DATA? 一直不回；
    /// 而单次走完到 STOP 后保存稳定 ~1.1s。触发条件不满足（WAIT 持续）时发 :TFORce 强制触发一次。
    /// 结束时还原 :TRIG:SWEep 原值（:SINGle 会把它改成 SINGle），返回 STOP 或最后的原始状态。
    /// </summary>
    private async Task<string> TrySingleCompleteStopAsync(ScopeClient scope, double frameSec)
    {
        string sweepBefore = "";
        try { sweepBefore = (await Task.Run(() => scope.Query(":TRIG:SWEep?"))).Trim(); } catch { }
        try { await Task.Run(() => scope.Write(":SINGle")); }
        catch (Exception ex)
        {
            App.WriteDiagnostic("single send failed: " + ex.Message, "SaveCsv");
            return "";
        }
        var start = DateTime.UtcNow;
        // 单次总耗时 ≈ 预触发填充 + 等触发 + 后触发填充；深存储/慢时基按帧伸缩
        var budget = Math.Max(12.0, 2.0 * frameSec + 8.0);
        var deadline = start.AddSeconds(budget);
        bool sawActive = false;
        DateTime? waitSince = null;
        bool forced = false;
        string st = "";
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(150);
            try { st = (await Task.Run(() => scope.Query(":TRIG:STAT?"))).Trim(); }
            catch (Exception ex)
            {
                App.WriteDiagnostic("single wait query failed: " + ex.Message, "SaveCsv");
                continue;
            }
            if (st != "STOP") sawActive = true;
            if (st == "WAIT")
            {
                waitSince ??= DateTime.UtcNow;
                if (!forced && (DateTime.UtcNow - waitSince.Value).TotalSeconds >= 1.2)
                {
                    App.WriteDiagnostic("single WAIT too long -> TFORce", "SaveCsv");
                    try { await Task.Run(() => scope.Write(":TFORce")); } catch { }
                    forced = true;
                }
            }
            else
            {
                waitSince = null;
            }
            if (sawActive && st == "STOP")
            {
                App.WriteDiagnostic($"single STOP after {(DateTime.UtcNow - start).TotalSeconds:F1}s forced={forced}", "SaveCsv");
                await RestoreTriggerSweepAsync(scope, sweepBefore);
                return "STOP";
            }
        }
        App.WriteDiagnostic($"single wait timeout budget={budget:F1}s last={st}", "SaveCsv");
        await RestoreTriggerSweepAsync(scope, sweepBefore);
        try { await Task.Run(() => scope.Write(":STOP")); } catch { }
        return st;
    }

    private static async Task RestoreTriggerSweepAsync(ScopeClient scope, string sweepBefore)
    {
        if (string.IsNullOrEmpty(sweepBefore) || sweepBefore.StartsWith("SING", StringComparison.OrdinalIgnoreCase))
            return;
        try { await Task.Run(() => scope.Write(":TRIG:SWEep " + sweepBefore)); } catch { }
    }

    // 返回本次保存的 RAW 内存波形（CH1~CH4，未取波形时 null）：自动测试直接用内存里的完整深度数组分析，
    // 不再回读 CSV（CSV 是可能抽取过的记录副本）。
    /// <param name="rawMemory">true = 内存 RAW 完整深度（仔细）；false = 只读屏显 NORM 1000 点（快速）。</param>
    private async Task<List<WaveformData>?> SaveToPrefixCoreAsync(string prefix, bool withWaveform, string? directoryOverride = null, bool rawMemory = true)
    {
        var scope = RequireScope();
        await _saveGate.WaitAsync();
        try
        {
            // [12-18] 保存全程独占示波器：期间其它入口的仪器操作直接拒绝（见 ScopeClient.BeginExclusive），
            // 不会插进 4 通道 RAW 分段读取中间把帧/挡位改掉；按钮置灰 + 状态栏显示进度。
            // [12-19 M1] 回滚开关（v1.1 方案 5.4）：设环境变量 SWB_SAVE_EXCLUSIVE=0 旁路保存独占。
            // 正常绝不要设——旁路后后台轮询/用户操作会插进 RAW 分段读取，回到 12-18 的串包/覆盖问题。
            using var ioLease = Environment.GetEnvironmentVariable("SWB_SAVE_EXCLUSIVE") == "0"
                ? (IDisposable?)null
                : scope.BeginExclusive("保存数据");
            await OnUiAsync(() =>
            {
                SaveCard.SaveAllButton.IsEnabled = false;
                SaveCard.SaveShotButton.IsEnabled = false;
                SaveStatusText.Text = "保存中: 准备…";
                SaveStatusText.ToolTip = "保存进行中，请勿操作示波器";
            });
            // [12-13 用户要求] 保存前自动刷新时间戳：自动时间戳开头的前缀换成当前时刻并回写输入框；
            // 自定义前缀原样保存。统一放在入口处，UI 按钮 / 远端脚本 / 复位捕获自动保存全部覆盖。
            prefix = RefreshPrefixTimestamp(prefix);
            // P0-3：远程 save 在后台线程调用，控件读写一律经 OnUiAsync 回 UI 线程。
            await OnUiAsync(() => SavePrefixBox.Text = Path.GetFileName(prefix));
            // 目录统一规范化（12-13：脚本/远程传正斜杠路径，shell 对话框与部分 API 不认）
            var uiDirectory = await OnUiAsync(() =>
                string.IsNullOrWhiteSpace(SaveDirBox.Text) ? _settings.SaveDirectory : SaveDirBox.Text);
            var sourceDirectory = directoryOverride ?? uiDirectory;
            var directory = NormalizeDirPath(sourceDirectory);
            if (string.IsNullOrEmpty(directory))
                directory = NormalizeDirPath(_settings.SaveDirectory);
            if (string.IsNullOrEmpty(directory))
                throw new InvalidOperationException("保存目录无效，请先在「保存目录」里选择有效路径");
            Directory.CreateDirectory(directory);
            var basePath = Path.Combine(directory, SanitizeFileName(Path.GetFileName(prefix)));

            string? shotPath = null;
            string? csvPath = null;
            string? csvTmp = null;
            WaveCsvCapture? csvCap = null;
            string? beforeCursor = null;
            bool wasRunning = false;
            Exception? primaryFailure = null;
            Exception? restoreFailure = null;

            try
            {
                var before = await Task.Run(() => scope.Query(":TRIG:STAT?"));
                App.WriteDiagnostic($"save begin before={before}", "SaveCsv");
                // [12-19 M1] 入口状态机（SaveEntryPlanner，自检覆盖）：只有 STOP 直接读；
                // TD/WAIT/AUTO/未知一律先单次归一（12-18 09:54 事故中 TD 被放行进 RAW 是根因之一）。
                wasRunning = SaveEntryPlanner.Plan(before) != SaveEntryPlanner.ReadDirect;
                // 帧时间口径与单次布防一致（≈14 格 × s/div），单次等待预算按时基伸缩
                double frameSec = await OnUiAsync(TimebaseFrameSeconds);
                string stopState = before;
                bool stoppedBySingle = false;
                if (wasRunning)
                {
                    // [12-16 手册+实测] :SINGle ≡ :TRIG:SWEep SINGle：满足触发时采一次完整帧后自动 STOP，
                    // 此时 STOP 帧完整、:WAV:DATA? 正常（~0.1s/通道）。而对正在运行的采集直接 :STOP，
                    // 若落在采集未完成的时刻（RUN 预触发填充 / TD 后触发填充 / 慢扫描中途），
                    // :WAV:PRE? 正常但 :WAV:DATA? 会一直不回（实测等 8s、重试 4 次仍超时）。
                    // 所以先走单次采集完成路径；超时才退回 :STOP + 按深度等待停稳。
                    stopState = await TrySingleCompleteStopAsync(scope, frameSec);
                    stoppedBySingle = stopState == "STOP";
                    if (!stoppedBySingle)
                    {
                        App.WriteDiagnostic($"single path failed ({stopState}), fallback STOP", "SaveCsv");
                        await Task.Run(() => scope.Write(":STOP"));
                        var stopDeadline = DateTime.UtcNow.AddSeconds(6);
                        while (DateTime.UtcNow < stopDeadline)
                        {
                            await Task.Delay(300);
                            stopState = await Task.Run(() => scope.Query(":TRIG:STAT?"));
                            if (stopState == "STOP") break;
                        }
                    }
                }
                // 仅兜底路径（直接 :STOP）需要额外等停稳；单次路径到 STOP 时帧已完整，不用再等
                if (wasRunning && stopState == "STOP" && !stoppedBySingle)
                {
                    double settleSec = 0.8;
                    try
                    {
                        var mdep = await Task.Run(() => scope.Query(":ACQ:MDEP?"));
                        if (double.TryParse(mdep, NumberStyles.Float, CultureInfo.InvariantCulture, out var pts) && pts > 0)
                            settleSec = Math.Clamp(pts / 1e7, 0.8, 4.0);
                    }
                    catch { /* 回读深度失败用兜底等待 */ }
                    App.WriteDiagnostic($"save settle {settleSec:F1}s after STOP", "SaveCsv");
                    Log($"保存前已停止采集，等待示波器处理 {settleSec:F1} s 再读取波形");
                    await Task.Delay(TimeSpan.FromSeconds(settleSec));
                    try
                    {
                        var st2 = await Task.Run(() => scope.Query(":TRIG:STAT?"));
                        if (st2 != "STOP")
                        {
                            App.WriteDiagnostic($"save still not STOP ({st2}), STOP again", "SaveCsv");
                            await Task.Run(() => scope.Write(":STOP"));
                            await Task.Delay(TimeSpan.FromSeconds(settleSec));
                        }
                    }
                    catch (Exception ex)
                    {
                        App.WriteDiagnostic("save settle recheck failed: " + ex.Message, "SaveCsv");
                    }
                }

                // 光标模式也要恢复：保存截图需要临时关光标，但原来若是 MAN/TRAC 等必须还原。
                // 查询失败时不改变光标模式，避免在无法恢复时把它关掉；截图可能带光标但保存仍可完成。
                try
                {
                    beforeCursor = (await Task.Run(() => scope.Query(":CURSor:MODE?", 3000))).Trim();
                }
                catch (Exception ex)
                {
                    App.WriteDiagnostic("save cursor query failed: " + ex.Message, "SaveCsv");
                    Log("保存前未读取到光标模式，本次不改变光标（截图可能包含光标）: " + ex.Message);
                }
                if (!string.IsNullOrEmpty(beforeCursor)
                    && !beforeCursor.Equals("OFF", StringComparison.OrdinalIgnoreCase))
                    await Task.Run(() => scope.Write(":CURSor:MODE OFF"));

                var shot = await Task.Run(() => scope.QueryBinary(":DISP:DATA?"));
                App.WriteDiagnostic($"save bmp ok len={shot.Length}", "SaveCsv");
                // [12-18] 截图先留在内存，整次保存成功后再落盘：读取失败重试/重新单次期间只换内存里的 shot，
                // 不会用重试帧的截图覆盖磁盘上已存在的 BMP（旧实现先把 shot 写到正式名，rescue 时再覆盖一次）。
                string? csvFile = null;
                if (withWaveform)
                {
                    // 25Mpts 深度下偶发传输复位（12-13），失败重试并留余地（12-16：最多 4 次）。
                    // [12-16 实测] :WAV:DATA? 超时另一种原因是停止帧不完整（STOP 落在采集中途，
                    // 例如保存前示波器就已被人为停在 TD/自动扫屏中途）：此时单纯重读 WAV 连试多次都超时，
                    // 必须单次采集重取一帧完整的 STOP 画面，并重拍截图保证 BMP/CSV 同一帧。
                    csvFile = basePath + ".csv";
                    csvPath = csvFile;
                    Exception? csvError = null;
                    // [12-19 M1] 重试上限 4→2（v1.1 审计：rescue 风暴会把状态越救越乱——12-18 09:54 现场就是
                    // 4 次 attempt×单次重采×rescue 截图一路拖到断连）。2 次都失败即降级为「截图+错误说明」。
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        try
                        {
                            ReportSaveProgress(attempt == 0 ? "读取波形…" : $"读取波形（第 {attempt + 1}/2 次）…");
                            var (cap, tmp) = await SaveWaveformCsvAsync(scope, csvFile, rawMemory, ReportSaveProgress);
                            csvCap = cap;
                            csvTmp = tmp;
                            csvError = null;
                            break;
                        }
                        catch (Exception ex)
                        {
                            csvError = ex;
                            App.WriteDiagnostic($"csv attempt {attempt + 1} failed: {ex.Message}", "SaveCsv");
                        }
                        if (attempt == 1) break;
                        ReportSaveProgress($"波形读取失败，重新单次采集（第 {attempt + 2}/2 次）…");
                        await Task.Delay(500);
                        var rescueState = await TrySingleCompleteStopAsync(scope, frameSec);
                        App.WriteDiagnostic($"csv rescue single -> {rescueState}", "SaveCsv");
                        if (rescueState == "STOP")
                        {
                            try
                            {
                                // 只更新内存截图，磁盘文件等整次保存成功后统一写（绝不在此覆盖已保存图片）
                                shot = await Task.Run(() => scope.QueryBinary(":DISP:DATA?"));
                                App.WriteDiagnostic($"rescue shot ok len={shot.Length}", "SaveCsv");
                            }
                            catch (Exception ex2)
                            {
                                App.WriteDiagnostic("rescue shot failed: " + ex2.Message, "SaveCsv");
                            }
                        }
                    }
                    if (csvError != null)
                    {
                        // [12-19 M1] 两次都失败：按 v1.1 拍板降级为「BMP + 错误说明文件」，不让整次保存失败
                        //（磁盘上不会出现半截 CSV——临时文件已在 SaveWaveformCsvAsync 内删除并校验过行数）。
                        await WriteTextAtomicAsync(basePath + ".csv.error.txt",
                            SaveDiagnostics.BuildErrorText(DateTime.Now, csvError, shot.Length));
                        App.WriteDiagnostic("save degraded: csv failed, bmp-only with error file", "SaveCsv");
                        Log("警告: 波形读取失败，本次只保存截图并写入 " + Path.GetFileName(basePath)
                            + ".csv.error.txt（无 CSV）: " + csvError.Message);
                        csvError = null;
                        csvFile = null;
                        csvPath = null;
                    }
                }

                // [12-18] 整次采集全部成功后才提交文件：截图 → JSON → CSV 临时名换正式名。
                // 中途失败时磁盘上不留半套文件，也不会出现“已保存的截图被重试帧覆盖”。
                ReportSaveProgress("写入文件…");
                var ext = shot.Length > 1 && shot[0] == (byte)'B' && shot[1] == (byte)'M' ? ".bmp" : ".png";
                var shotFile = basePath + ext;
                shotPath = shotFile;
                await WriteBytesAtomicAsync(shotFile, shot);

                // P1-2：元数据与仪器字段先回 UI 线程取值，再整份原子落盘。
                var metaUi = await OnUiAsync(() =>
                {
                    var ch1Row = FindChRow(1);
                    return (
                        Scope: ScopeIpBox.Text.Trim(),
                        Socket: DgResourceBox.Text.Trim(),
                        Freq: D(GenFreqBox),
                        Vpp: D(GenVppBox),
                        Offset: D(GenOffsetBox),
                        Phase: D(GenPhaseBox),
                        Timebase: TimebaseBox.Text.Trim(),
                        Scale: ch1Row?.Scale.Text.Trim() ?? "",
                        Bw: ch1Row == null ? "" : ComboText(ch1Row.Bw),
                        Acq: ComboText(AcqModeBox));
                });
                var meta = new JsonObject
                {
                    ["timestamp"] = DateTime.Now.ToString("O"),
                    ["prefix"] = Path.GetFileName(basePath),
                    ["scope"] = metaUi.Scope,
                    ["socket"] = metaUi.Socket,
                    ["generator"] = new JsonObject
                    {
                        ["frequency_hz"] = metaUi.Freq,
                        ["vpp"] = metaUi.Vpp,
                        ["offset_v"] = metaUi.Offset,
                        ["phase_deg"] = metaUi.Phase,
                        ["output"] = _dgOutputOn
                    },
                    ["timebase_s_per_div"] = metaUi.Timebase,
                    ["scale_v_per_div"] = metaUi.Scale,
                    ["bandwidth"] = metaUi.Bw,
                    ["acquisition"] = metaUi.Acq,
                    ["files"] = csvFile == null ? new JsonArray(shotFile) : new JsonArray(shotFile, csvFile)
                };
                if (csvCap != null)
                {
                    // 波形来源 = RAW 内存波形（完整深度）或屏显 NORM 1000 点；CSV 行数超上限时等步长抽取（分析用内存原始数组）
                    meta["waveform_capture"] = new JsonObject
                    {
                        ["mode"] = csvCap.Mode,
                        ["raw_points"] = csvCap.RawPoints,
                        ["csv_rows"] = csvCap.CsvRows,
                        ["csv_stride"] = csvCap.Stride,
                    };
                }
                await WriteTextAtomicAsync(basePath + ".json",
                    meta.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                if (csvTmp != null && csvFile != null)
                {
                    File.Move(csvTmp, csvFile, overwrite: true);
                    csvTmp = null;
                }
            }
            catch (Exception ex)
            {
                primaryFailure = ex;
                if (csvTmp != null)
                {
                    try { if (File.Exists(csvTmp)) File.Delete(csvTmp); } catch { }
                    csvTmp = null;
                }
            }
            finally
            {
                try
                {
                    if (!string.IsNullOrEmpty(beforeCursor)
                        && !beforeCursor.Equals("OFF", StringComparison.OrdinalIgnoreCase))
                        await Task.Run(() => scope.Write(":CURSor:MODE " + beforeCursor));
                    if (wasRunning)
                        await Task.Run(() => scope.Write(":RUN"));
                }
                catch (Exception ex)
                {
                    restoreFailure = ex;
                    App.WriteDiagnostic("save restore failed: " + ex.Message, "SaveCsv");
                    Log("保存后恢复仪器状态失败: " + ex.Message);
                }
            }

            if (primaryFailure != null)
            {
                // [12-19 M1] 顶层兜底（v1.1 方案 1.2c）：保存链失败必须落 crash.log——UI 路径的 async void
                // 异常只会被全局处理器吞掉，这里不记就查不到；进程任何路径不退出。
                App.WriteCrashLog(primaryFailure, "SaveToPrefixCoreAsync");
                await OnUiAsync(() =>
                {
                    SaveStatusText.Text = "保存失败";
                    SaveStatusText.ToolTip = primaryFailure.Message;
                });
                if (restoreFailure != null)
                    throw new InvalidOperationException(
                        primaryFailure.Message + "；另外，保存后恢复仪器运行状态失败: " + restoreFailure.Message,
                        primaryFailure);
                throw primaryFailure;
            }
            if (restoreFailure != null)
                throw new InvalidOperationException("保存文件已生成，但恢复仪器运行状态失败: " + restoreFailure.Message, restoreFailure);

            var savedShot = shotPath ?? throw new InvalidOperationException("保存结果缺少截图路径");
            // [布局冻结 2026-12-14] 只写文件名：完整路径写进头部 chip 会在无限宽测量下把保存卡撑宽，
            // 左列跟着变宽、右列被 WrapPanel 挤到下面（"保存后布局乱"的现行；全路径看 Tooltip）。
            await OnUiAsync(() =>
            {
                SaveStatusText.Text = "已保存: " + Path.GetFileName(savedShot);
                SaveStatusText.ToolTip = savedShot;
            });
            // 只写文件名：长路径行会经无限宽测量撑宽日志卡（同 LogCard.xaml 顶部说明）
            Log("已保存: " + Path.GetFileName(savedShot) + (csvPath != null ? " + " + Path.GetFileName(csvPath) : ""));
            return csvCap?.Waves;
        }
        finally
        {
            try
            {
                await OnUiAsync(() =>
                {
                    SaveCard.SaveAllButton.IsEnabled = true;
                    SaveCard.SaveShotButton.IsEnabled = true;
                });
            }
            catch { /* 窗口关闭途中忽略 */ }
            _saveGate.Release();
        }
    }

    /// <summary>保存状态栏进度（可从任意线程调用；只更新保存卡状态文本，不阻塞采集）。</summary>
    private void ReportSaveProgress(string text)
    {
        try
        {
            void Apply() { try { SaveStatusText.Text = "保存中: " + text; } catch { } }
            if (Dispatcher.CheckAccess()) Apply();
            else _ = Dispatcher.InvokeAsync(Apply);
        }
        catch { /* 窗口关闭途中忽略 */ }
    }

    /// <summary>RAW 分段读取的每段点数：BYTE 格式 1 MB/段（旧值 250_000 点要 100 段/通道，切段与每段查询占了不少时间）。
    /// 某段若超时/传输失败，CaptureRawWaveform 自动回退到 <see cref="RawChunkFallbackPoints"/> 重点该段（不降深度、不丢点）。</summary>
    private const int RawChunkPoints = 1_000_000;
    private const int RawChunkFallbackPoints = 250_000;

    /// <summary>保存 CSV 的行数上限；RAW 点数超过时按等步长抽取（仅 CSV 记录，分析用内存完整 RAW）。</summary>
    private const int RawCsvMaxRows = 1_000_000;

    /// <summary>一次保存的波形抓取结果：内存波形（CH1~CH4）+ CSV 抽取信息。Mode = "RAW"（内存完整深度）或 "NORM"（屏显 1000 点）。</summary>
    private sealed record WaveCsvCapture(List<WaveformData> Waves, int RawPoints, int CsvRows, int Stride, string Mode);

    /// <summary>
    /// [12-18] 采 4 通道波形并写出 CSV 临时文件（不换正式名，由调用方在整次保存成功后才提交）。
    /// 返回 (抓取结果, CSV 临时路径)。任何一步失败会删掉临时文件再抛出；progress 用于状态栏进度（任意线程）。
    /// </summary>
    private async Task<(WaveCsvCapture Cap, string TmpPath)> SaveWaveformCsvAsync(
        ScopeClient scope, string path, bool rawMemory = true, Action<string>? progress = null)
    {
        var waves = new List<WaveformData>();
        double[]? sharedTimes = null;
        // 12-13 实测：关闭显示的通道 :WAV:DATA? 永不响应 → 整个 CSV 传输挂死并拖垮 socket。
        // 读之前先查一次 DISPlay（4 个通道只查 1 轮），关闭的通道填空数据（CSV 列结构不变）。
        var disp = new bool[5];
        for (int ch = 1; ch <= 4; ch++)
        {
            try { disp[ch] = scope.Query($":CHANnel{ch}:DISPlay?").Trim() == "1"; }
            catch { disp[ch] = true; }
        }
        int shownCount = Math.Max(1, Enumerable.Range(1, 4).Count(c => disp[c]));
        int shownDone = 0;
        for (int ch = 1; ch <= 4; ch++)
        {
            if (!disp[ch])
            {
                App.WriteDiagnostic($"csv ch{ch} skipped (display off)", "SaveCsv");
                waves.Add(new WaveformData(Array.Empty<double>(), Array.Empty<double>()));
                continue;
            }
            shownDone++;
            App.WriteDiagnostic($"csv ch{ch} begin ({(rawMemory ? "RAW" : "NORM")})", "SaveCsv");
            // 采波方式：RAW = 读内存完整深度波形（STOP 状态；保存链在调用前已用 :SINGle/:STOP 停稳）；
            // NORM = 只读屏显 1000 点（快速）。各通道同一帧、同一时间网格：RAW 时第 2~4 通道复用
            // 第 1 个通道的时间数组，省 3 份内存。
            int chNo = ch;
            int chDoneBase = shownDone - 1;
            Action<int>? onPct = progress == null || !rawMemory
                ? null
                : pct =>
                {
                    double overall = (chDoneBase + Math.Clamp(pct, 0, 100) / 100.0) / shownCount * 100.0;
                    progress($"读取波形 CH{chNo}/4 {overall:0}%（本通道 {Math.Clamp(pct, 0, 100)}%）");
                };
            var w = await CaptureWaveformAsync(scope, ch, rawMode: rawMemory,
                sharedTimes: rawMemory ? sharedTimes : null, onRawPercent: onPct);
            if (sharedTimes == null && w.Times.Length > 0) sharedTimes = w.Times;
            waves.Add(w);
            App.WriteDiagnostic($"csv ch{ch} ok pts={w.Times.Length}", "SaveCsv");
        }
        int n = waves.Where(w => w.Times.Length > 0).Select(w => w.Times.Length).DefaultIfEmpty(0).Max();
        if (n == 0)
            throw new InvalidOperationException("所有通道均未开启显示，没有可保存的波形数据");
        // 时间列取样本最长的通道，避免第一列样本数少于最长通道时出现空时间。
        var timeRef = waves.Where(w => w.Times.Length > 0).OrderByDescending(w => w.Times.Length).First();
        // 低频率点 RAW 深度可达 25M 点（CSV 文本 ~1.6 GB）：CSV 是给人看/存档的记录，
        // 超上限时等步长抽取到 ≤ RawCsvMaxRows 行（时间网格均匀，xinc 变为 stride 倍）；
        // 自动测试的误差分析直接用内存里的完整 RAW（SaveToPrefixCoreAsync 返回值），不读 CSV。
        int stride = n > RawCsvMaxRows ? (int)Math.Ceiling(n / (double)RawCsvMaxRows) : 1;
        int outRows = (n + stride - 1) / stride;
        // P1-2：先写临时文件并校验行数；正式名由调用方在整次保存成功后统一 File.Move（中断不会留下半截 CSV）。
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        progress?.Invoke($"写出 CSV（{outRows} 行）…");
        try
        {
            // 行格式化与写盘放后台线程：25M 抽 1M 行的 ToString 循环若留在 UI 线程会让界面卡 ~1.5 s
            int rows = await Task.Run(() =>
            {
                int written = 0;
                using (var writer = new StreamWriter(tmp, false, new UTF8Encoding(false)))
                {
                    writer.WriteLine("time_s,ch1_v,ch2_v,ch3_v,ch4_v");
                    for (int i = 0; i < n; i += stride)
                    {
                        string Cell(WaveformData w, int idx) =>
                            idx < w.Volts.Length && idx < w.Times.Length
                                ? w.Volts[idx].ToString("G9", CultureInfo.InvariantCulture)
                                : "";
                        var t = i < timeRef.Times.Length
                            ? timeRef.Times[i].ToString("G9", CultureInfo.InvariantCulture)
                            : "";
                        writer.WriteLine(string.Join(",",
                            t, Cell(waves[0], i), Cell(waves[1], i), Cell(waves[2], i), Cell(waves[3], i)));
                        written++;
                    }
                }
                return written;
            });
            if (rows != outRows)
                throw new IOException($"CSV 行数校验失败：期望 {outRows} 行，实际写入 {rows} 行");
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
        App.WriteDiagnostic($"csv staged mode={(rawMemory ? "RAW" : "NORM")} rows={outRows} raw={n} stride={stride}", "SaveCsv");
        return (new WaveCsvCapture(waves, n, outRows, stride, rawMemory ? "RAW" : "NORM"), tmp);
    }

    /// <summary>P1-2：产物（截图/元数据）先写同目录临时文件，成功后再原子换入正式名。</summary>
    private static async Task WriteBytesAtomicAsync(string path, byte[] data)
    {
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(tmp, data);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static async Task WriteTextAtomicAsync(string path, string text)
    {
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(tmp, text);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    // SCPI 控制台：任意命令直通。以 ? 结尾读响应，否则下发后回读错误队列。
    // 信号发生器完整功能页：独立窗口，共用当前连接，不改变本页任何控件。
    private void OpenSignalGenerator_Click(object sender, RoutedEventArgs e)
    {
        if (_dg == null || !_dg.IsOpen)
        {
            MessageBox.Show(this, "信号发生器尚未连接。请先点「自动连接」或设备卡片里的「连接信号源」。",
                "信号发生器", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var win = new SignalGeneratorWindow(_dg);
        // 手动定位：用 Win32 实际窗口矩形，而不是 WPF 的 Left/Top
        // （窗口被外部 SetWindowPos 移动后，WPF 属性可能不同步，会让子窗口跑到屏幕正中）。
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var rect))
        {
            win.Left = rect.Left + 40;
            win.Top = rect.Top + 60;
        }
        _genFullWindowOpen = true;
        try { ShowModalOwned(win); }
        finally { _genFullWindowOpen = false; }
        // 页面里可能改了设备状态，回来后刷新顶部 chip 与状态文本。
        UpdateHeader();
        Fire(() => ReadDgStatusCoreAsync(), "刷新信号源状态");
    }

    private async void SendScpi_Click(object sender, RoutedEventArgs e) => await SendScpiAsync();

    private async void ScpiCommandBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        await SendScpiAsync();
    }

    private async Task SendScpiAsync()
    {
        var cmd = (ScpiCommandBox?.Text ?? "").Trim();
        if (cmd.Length == 0) return;
        await RunUiAsync(async () =>
        {
            var scope = RequireScope();
            if (cmd.EndsWith("?", StringComparison.Ordinal))
            {
                var resp = await Task.Run(() => scope.Query(cmd, 8000));
                ScpiResultText.Text = resp.Trim();
                Log($"SCPI {cmd} → {resp.Trim()}");
            }
            else
            {
                await Task.Run(() => scope.Write(cmd));
                var err = await Task.Run(() => scope.Query(":SYST:ERR?"));
                ScpiResultText.Text = "已下发；" + err.Trim();
                Log($"SCPI {cmd}（{err.Trim()}）");
            }
        });
    }

    // 波形预览：在线时读取已启用通道的采样点并绘图（只读操作，不改示波器设置）；
    // 离线时不再抛错，改为弹出 CSV 选择对话框，让用户查看已保存的波形文件。
    // UI 入口只负责取路径；解析 → 建窗 → 布局复位全链在 OpenWaveCsvAsync(path)。
    // 自动化纪律（用户要求）：探针一律用传路径重载，禁止弹交互对话框（真人不在时
    // OpenFileDialog 会阻塞探针，且会打扰桌面上的真实用户）。
    private async void ShowWaveform_Click(object sender, RoutedEventArgs e)
    {
        // 离线（或自动重连间隙）：不报错，改走 CSV 查看路径
        if (_scope?.IsConnected != true)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "CSV 波形|*.csv",
                InitialDirectory = @"C:\Users\hp\Documents\ScopeWorkbench"
            };
            if (dlg.ShowDialog(this) != true) return;
            await OpenWaveCsvAsync(dlg.FileName);
            return;
        }

        await RunUiAsync(async () =>
        {
            var scope = RequireScope();

            // 读取当前时基，预览窗按「每格 = 时基」的真实标尺画时间轴（失败回退自适应）。
            double? secPerDiv = null;
            try
            {
                secPerDiv = await Task.Run(() =>
                    TryNum(scope.Query(":TIMebase:MAIN?"), out var tb) ? tb : (double?)null);
            }
            catch { /* 离线或回读失败：时间轴退回数据自适应 */ }

            var traces = new List<WaveformWindow.Trace>();
            for (int ch = 1; ch <= 4; ch++)
            {
                var c = ChannelControls(ch);
                if (c.en.IsChecked != true) continue;
                var wave = await CaptureWaveformAsync(scope, ch);
                if (wave.Volts.Length > 1)
                {
                    var (scale, offset) = await QueryChScaleAsync(scope, ch);
                    traces.Add(new WaveformWindow.Trace($"CH{ch}", wave.Times, wave.Volts,
                        WaveformWindow.ChannelPalette[ch - 1], scale, offset));
                }
            }

            if (traces.Count == 0)
                throw new InvalidOperationException("没有启用的通道；请先勾选要显示的通道（读取 1000 点/通道）。");

            // 实时刷新回调：每次重新读已启用通道的波形 + 时基（预览窗里打开"实时"即生效）。
            async Task<(IReadOnlyList<WaveformWindow.Trace> Traces, double? SecPerDiv)> RefreshAsync()
            {
                var list = new List<WaveformWindow.Trace>();
                for (int ch = 1; ch <= 4; ch++)
                {
                    var c = ChannelControls(ch);
                    if (c.en.IsChecked != true) continue;
                    var wave = await CaptureWaveformAsync(scope, ch);
                    if (wave.Volts.Length > 1)
                    {
                        var (scale, offset) = await QueryChScaleAsync(scope, ch);
                        list.Add(new WaveformWindow.Trace($"CH{ch}", wave.Times, wave.Volts,
                            WaveformWindow.ChannelPalette[ch - 1], scale, offset));
                    }
                }
                return (list, secPerDiv);
            }

            ShowModalOwned(new WaveformWindow(traces, secPerDiv, RefreshAsync));
            Log("波形预览: " + string.Join(" / ", traces.Select(t => t.Name + " " + t.Volts.Length + "点")));
        });
    }

    // 打开 CSV 波形预览：解析 → 构建曲线 → 进预览窗（无实时回调，实时开关在窗里禁用）。
    // **可传路径重载**（自动化探针直接调用，全程不弹交互对话框）：
    // 解析失败返回 null 时静默跳过（UI 入口的取消/坏文件不提示，与取消同口径）。
    private async Task OpenWaveCsvAsync(string path)
    {
        var data = await Task.Run(() => Analysis.WaveCsv.Parse(path));
        if (data == null) return;

        var traces = WaveformWindow.FromWaveCsv(data);
        if (traces.Count == 0)
        {
            MessageBox.Show(this, "该文件没有可显示的通道数据。", "波形预览（CSV）",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var win = new WaveformWindow(traces, data.SecPerDiv);
        win.Title = $"波形预览（CSV: {System.IO.Path.GetFileName(path)}）";
        ShowModalOwned(win);

        // 日志只写文件名（全路径进预览窗标题即可）：LogBox 行宽会被 CardFrame 的无限宽
        // 测量放大成卡片宽度需求，长路径会把右列撑爆（见 LogCard.xaml 顶部说明）。
        Log($"波形预览（CSV）: {Path.GetFileName(path)}（{traces.Count} 通道 × {data.Times.Length} 点"
            + (data.SecPerDiv is > 0 ? $"，时基 {FmtSeconds(data.SecPerDiv.Value)}/div" : "")
            + (data.ScaleVPerDiv is > 0
                ? $"，挡位 {data.ScaleVPerDiv.Value.ToString("0.###", CultureInfo.InvariantCulture)}V/div"
                : "")
            + "）");
    }

    // 查询通道垂直挡位与垂直偏移，供预览窗按示波器真实标尺绘制（每格 = 挡位，屏幕中心 = 偏移）。
    // 任一查询失败返回 null，预览窗对该帧回退到数据自适应缩放。
    private async Task<(double? Scale, double? Offset)> QueryChScaleAsync(ScopeClient scope, int channel)
    {
        try
        {
            return await Task.Run(() =>
            {
                double? s = TryNum(scope.Query($":CH{channel}:SCALe?"), out var sv) ? sv : null;
                double? o = TryNum(scope.Query($":CH{channel}:OFFSet?"), out var ov) ? ov : null;
                return (s, o);
            });
        }
        catch { return (null, null); }
    }

    private async Task<WaveformData> CaptureWaveformAsync(ScopeClient scope, int channel, bool rawMode = false, double[]? sharedTimes = null, Action<int>? onRawPercent = null)
    {
        return await Task.Run(() =>
        {
            if (rawMode)
                return CaptureRawWaveform(scope, channel, sharedTimes, onRawPercent);
            // 预览/实时刷新用 NORM（屏显 1000 点，可在运行中读；RAW 要求 STOP）。
            scope.Write($":WAV:SOUR CHAN{channel}");
            scope.Write(":WAV:MODE NORM");
            scope.Write(":WAV:FORM BYTE");
            scope.Write(":WAV:POIN 1000");
            App.WriteDiagnostic($"wav ch{channel} cfg done, query pre", "SaveCsv");
            var pre = scope.Query(":WAV:PRE?");
            var vals = pre.Split(',').Select(x => TryNum(x, out var v) ? v : 0).ToArray();
            if (vals.Length < 10)
                throw new InvalidOperationException("波形前导信息解析失败: " + pre);
            int points = (int)vals[2];
            double xinc = vals[4], xorig = vals[5], yinc = vals[7], yorig = vals[8], yref = vals[9];
            App.WriteDiagnostic($"wav ch{channel} pre ok pts={points}, query data", "SaveCsv");
            var raw = scope.QueryBinary(":WAV:DATA?");
            App.WriteDiagnostic($"wav ch{channel} data ok len={raw.Length}", "SaveCsv");
            int n = Math.Min(points, raw.Length);
            var times = new double[n];
            var volts = new double[n];
            for (int i = 0; i < n; i++)
            {
                times[i] = xorig + i * xinc;
                volts[i] = (raw[i] - yorig - yref) * yinc;
            }
            return new WaveformData(times, volts);
        });
    }

    /// <summary>
    /// 读取示波器采集内存的原始采样（<c>:WAV:MODE RAW</c>，BYTE 格式，必须 STOP 状态）：
    /// 用 <c>:WAV:STARt/:WAV:STOPt</c> 分段（每段 ≤ <see cref="RawChunkPoints"/> 点）逐段 <c>:WAV:DATA?</c>，
    /// 某段读回点数 &lt; 请求段长即视为到达实际内存末尾（不再逐段查 :WAV:STOP?）。
    /// <para>RAW 下 XINCrement = 1/SampleRate（与 NORM 的 TimeScale/100 不同），时间 = xorig + 全局序号·xinc；
    /// 电压仍按 (raw − YORigin − YREFerence)·YINCrement。手册未给 YREFerence 时按 128（固定值）。</para>
    /// <para>:WAV:POIN 在 RAW 下同样设为当前段长（手册范围 1~最大存储深度）：有的固件按 POIN 决定
    /// 单次返回点数、有的按 STAR/STOP 区间，两个都设才能同时兼容。</para>
    /// <para>[12-18] 慢/覆盖修复：① 段长 1M 点（旧 250k 要 100 段/通道），段内不再查 :WAV:STOP?；
    /// ② 每段前查 :TRIG:STAT? 必须仍是 STOP、并比对 :WAV:PRE? 的 xinc/yinc/xorig/yorig/yref，若用户中途动过示波器
    /// （运行/停止/改时基/改挡位）立刻抛“状态已变化”，由上层重新单次采集，绝不把两帧数据拼进同一 CSV；
    /// ③ 单段 IO 失败先在本段重试（最多 2 次，必要时把段长回退到 250k），不必整次保存从头再来。</para>
    /// </summary>
    private static WaveformData CaptureRawWaveform(ScopeClient scope, int channel, double[]? sharedTimes, Action<int>? onPercent = null)
    {
        var state = scope.Query(":TRIG:STAT?", 3000).Trim();
        if (!string.Equals(state, "STOP", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"RAW 读取内存波形要求示波器处于 STOP 状态（当前触发状态 {state}）");

        scope.Write($":WAV:SOUR CHAN{channel}");
        scope.Write(":WAV:MODE RAW");
        scope.Write(":WAV:FORM BYTE");

        long cap = 25_000_000; // 深度上限：优先用 :ACQ:MDEP? 回读，失败用 25M（当前实机设置）
        try
        {
            var md = scope.Query(":ACQ:MDEP?", 3000).Trim();
            if (TryNum(md, out var mdv) && mdv >= 1_000)
                cap = (long)Math.Ceiling(mdv);
        }
        catch { /* 回读失败用默认 25M */ }
        if (cap > 64_000_000) cap = 64_000_000; // 防呆：单通道原始字节 ≤ 64 MB

        using var ms = new MemoryStream();
        bool haveParams = false;
        double xinc = 0, xorig = 0, yinc = 0, yorig = 0, yref = 0;
        int chunk = RawChunkPoints;
        int start = 1, blocks = 0, blockRetries = 0;
        while (start <= cap)
        {
            int reqStop = (int)Math.Min(cap, (long)start + chunk - 1);
            int rangeLen = reqStop - start + 1;
            try
            {
                // 每段前确认示波器仍在 STOP：保存期间被切到 RUN/TD/WAIT（软件按钮已被独占拒绝，这里防前面板操作）
                var st = scope.Query(":TRIG:STAT?", 3000).Trim();
                if (!string.Equals(st, "STOP", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"保存期间示波器状态已变化（当前 {st}），需重新单次采集");

                scope.Write($":WAV:STAR {start}");
                scope.Write($":WAV:STOP {reqStop}");
                scope.Write($":WAV:POIN {rangeLen}");

                var pre = scope.Query(":WAV:PRE?", 3000);
                var vals = pre.Split(',').Select(x => TryNum(x, out var v) ? v : 0).ToArray();
                if (vals.Length < 10)
                    throw new InvalidOperationException("RAW 波形前导信息解析失败: " + pre);
                int prePts = (int)Math.Max(0, vals[2]);
                if (!haveParams)
                {
                    xinc = vals[4]; xorig = vals[5]; yinc = vals[7]; yorig = vals[8]; yref = vals[9];
                    haveParams = true;
                }
                else if (!SameRawParams(xinc, xorig, yinc, yorig, yref, vals[4], vals[5], vals[7], vals[8], vals[9]))
                    throw new InvalidOperationException("保存期间示波器时基/挡位被改动（波形前导参数变化），需重新单次采集");

                var raw = scope.QueryBinary(":WAV:DATA?");
                int n = Math.Min(raw.Length, rangeLen);
                if (prePts > 0) n = Math.Min(n, prePts);
                App.WriteDiagnostic(
                    $"raw ch{channel} blk{blocks + 1} [{start},{reqStop}] chunk={chunk} pre={prePts} data={raw.Length} take={n}", "SaveCsv");
                if (n <= 0) break;
                ms.Write(raw, 0, n);
                blocks++;
                blockRetries = 0;
                long got = start + (long)n - 1;
                onPercent?.Invoke((int)Math.Min(100, got * 100 / cap));
                // 读回点数不足请求段长 = 已经读到实际内存末尾（或回读的 STOP 被夹紧）
                bool reachedEnd = n < rangeLen || (prePts > 0 && prePts < rangeLen);
                start += n;
                if (reachedEnd) break;
            }
            catch (Exception ex) when ((ex is IOException or TimeoutException or System.Net.Sockets.SocketException) && blockRetries < 2)
            {
                blockRetries++;
                App.WriteDiagnostic(
                    $"raw ch{channel} 段@{start} 失败（第 {blockRetries} 次重试，chunk={chunk}）: {ex.Message}", "SaveCsv");
                Thread.Sleep(300);
                var st2 = scope.Query(":TRIG:STAT?", 3000).Trim();
                if (!string.Equals(st2, "STOP", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"保存期间示波器状态已变化（当前 {st2}），需重新单次采集");
                if (chunk > RawChunkFallbackPoints)
                {
                    chunk = RawChunkFallbackPoints;
                    App.WriteDiagnostic($"raw ch{channel} 段长回退到 {chunk} 点", "SaveCsv");
                }
            }
        }

        int total = (int)ms.Length;
        App.WriteDiagnostic(
            $"raw ch{channel} done blocks={blocks} pts={total} xinc={xinc:G6} yinc={yinc:G6} yorig={yorig:G6} yref={yref:G6}",
            "SaveCsv");
        if (total == 0)
            return new WaveformData(Array.Empty<double>(), Array.Empty<double>());
        if (!double.IsFinite(xinc) || xinc <= 0 || !double.IsFinite(yinc) || yinc == 0)
            throw new InvalidOperationException($"RAW 波形参数无效（xinc={xinc}, yinc={yinc}）");

        var buf = ms.GetBuffer();
        var volts = new double[total];
        for (int i = 0; i < total; i++)
            volts[i] = (buf[i] - yorig - yref) * yinc;

        double[] times;
        if (sharedTimes != null && sharedTimes.Length == total && SameTimeGrid(sharedTimes, xorig, xinc, total))
        {
            times = sharedTimes;
        }
        else
        {
            times = new double[total];
            for (int i = 0; i < total; i++) times[i] = xorig + i * xinc;
        }
        return new WaveformData(times, volts);
    }

    /// <summary>RAW 波形前导参数是否一致（xinc/xorig/yinc/yorig/yref；相对误差 1e-9）。</summary>
    private static bool SameRawParams(
        double xinc0, double xorig0, double yinc0, double yorig0, double yref0,
        double xinc, double xorig, double yinc, double yorig, double yref)
    {
        static bool Eq(double a, double b) =>
            Math.Abs(a - b) <= 1e-9 * Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b)));
        return Eq(xinc0, xinc) && Eq(xorig0, xorig) && Eq(yinc0, yinc) && Eq(yorig0, yorig) && Eq(yref0, yref);
    }

    /// <summary>判断已有时间数组是否与 (xorig, xinc, n) 生成的网格一致（首尾点比对，容忍浮点累加误差）。</summary>
    private static bool SameTimeGrid(double[] t, double xorig, double xinc, int n)
    {
        double last = xorig + (n - 1) * xinc;
        return Math.Abs(t[0] - xorig) <= Math.Abs(xinc) * 0.25 + 1e-15
            && Math.Abs(t[n - 1] - last) <= Math.Abs(xinc) * 0.25 + Math.Abs(last) * 1e-12 + 1e-15;
    }

    private sealed record WaveformData(double[] Times, double[] Volts);

    // ---------------- Tools ----------------

    // ---------------- 光标（:CURSor 子系统，MSO5354 实测命令见 hardware_command_map.md） ----------------

    private static int Px(TextBox tb, int def) => TryNum(tb.Text, out var v) ? (int)Math.Round(v) : def;

    private async void ApplyCursor_Click(object sender, RoutedEventArgs e)
    {
        var mode = ComboText(CursorModeBox);
        var type = ComboText(CursorTypeBox) == "AMPL" ? "AMPLitude" : "TIME";
        var srcLabel = ComboText(CursorSourceBox);
        var src = srcLabel.StartsWith("MATH", StringComparison.OrdinalIgnoreCase) ? "MATH1" : ChanName(srcLabel);
        int ax = Math.Clamp(Px(CurAXBox, 300), 0, 999);
        int ay = Math.Clamp(Px(CurAYBox, 240), 0, 479);
        int bx = Math.Clamp(Px(CurBXBox, 700), 0, 999);
        int by = Math.Clamp(Px(CurBYBox, 240), 0, 479);

        await RunUiAsync(async () =>
        {
            var scope = RequireScope();
            await Task.Run(() =>
            {
                scope.Write(":CURSor:MODE " + mode);
                if (!mode.Equals("OFF", StringComparison.OrdinalIgnoreCase))
                {
                    scope.Write(":CURSor:MANual:TYPE " + type);
                    scope.Write(":CURSor:MANual:SOURce " + src);
                    scope.Write($":CURSor:MANual:CAX {ax}");
                    scope.Write($":CURSor:MANual:CAY {ay}");
                    scope.Write($":CURSor:MANual:CBX {bx}");
                    scope.Write($":CURSor:MANual:CBY {by}");
                }
            });
            CursorStatusText.Text = mode.Equals("OFF", StringComparison.OrdinalIgnoreCase) ? "已关闭" : "已应用 " + mode;
            UpdatePrefix();
            await ReadCursorCoreAsync();
        }, "光标已下发");
    }

    private async void ReadCursor_Click(object sender, RoutedEventArgs e) => await RunUiAsync(ReadCursorCoreAsync);

    private async Task ReadCursorCoreAsync()
    {
        var scope = RequireScope();
        // 一次取回模式/类型/源/坐标，回填界面——否则「应用」会拿界面上的旧值（默认 OFF）把仪器改掉。
        var st = await Task.Run(() => new[]
        {
            scope.Query(":CURSor:MODE?", 3000),
            scope.Query(":CURSor:MANual:TYPE?", 3000),
            scope.Query(":CURSor:MANual:SOURce?", 3000),
            scope.Query(":CURSor:MANual:CAX?", 3000),
            scope.Query(":CURSor:MANual:CAY?", 3000),
            scope.Query(":CURSor:MANual:CBX?", 3000),
            scope.Query(":CURSor:MANual:CBY?", 3000)
        });

        var mode = (st[0] ?? "").Trim();
        SetComboText(CursorModeBox, CursorModeLabel(mode));
        SetComboText(CursorTypeBox, st[1].Trim().StartsWith("AMPL", StringComparison.OrdinalIgnoreCase) ? "AMPL" : "TIME");
        SetComboText(CursorSourceBox, SourceDisplay(st[2]));
        if (TryNum(st[3], out var ax)) CurAXBox.Text = ((int)Math.Round(ax)).ToString();
        if (TryNum(st[4], out var ay)) CurAYBox.Text = ((int)Math.Round(ay)).ToString();
        if (TryNum(st[5], out var bx)) CurBXBox.Text = ((int)Math.Round(bx)).ToString();
        if (TryNum(st[6], out var by)) CurBYBox.Text = ((int)Math.Round(by)).ToString();

        CursorStatusText.Text = string.IsNullOrWhiteSpace(mode) ? "未读取" : mode;
        if (mode.Equals("OFF", StringComparison.OrdinalIgnoreCase))
        {
            CursorResultText.Text = "光标已关闭";
            return;
        }
        var vals = await Task.Run(() => new[]
        {
            scope.Query(":CURSor:MANual:AXValue?", 3000),
            scope.Query(":CURSor:MANual:AYValue?", 3000),
            scope.Query(":CURSor:MANual:BXValue?", 3000),
            scope.Query(":CURSor:MANual:BYValue?", 3000),
            scope.Query(":CURSor:MANual:XDELta?", 3000),
            scope.Query(":CURSor:MANual:YDELta?", 3000)
        });
        CursorResultText.Text =
            $"A=({FmtNum(vals[0])}, {FmtNum(vals[1])})  B=({FmtNum(vals[2])}, {FmtNum(vals[3])})  " +
            $"ΔX={FmtNum(vals[4])}  ΔY={FmtNum(vals[5])}";
    }

    // 仪器回读的是短名（MAN/TRAC/MEAS/AMPL），界面下拉用长名。
    private static string CursorModeLabel(string mode)
    {
        var m = (mode ?? "").Trim().ToUpperInvariant();
        if (m.StartsWith("OFF")) return "OFF";
        if (m.StartsWith("MAN")) return "MANual";
        if (m.StartsWith("TRAC")) return "TRACk";
        if (m.StartsWith("XY")) return "XY";
        if (m.StartsWith("MEAS")) return "MEASure";
        return "OFF";
    }

    // ---------------- 统计（:MEASure:STATistic，编程手册 2-109） ----------------
    // :MEASure:STATistic:ITEM <item>[,<src>]      打开该参数的统计（统计最后打开的最多 10 项）
    // :MEASure:STATistic:DISPlay {ON|OFF}         显示/隐藏统计结果
    // :MEASure:STATistic:RESet                    清空历史数据重新统计
    // :MEASure:STATistic:ITEM? <type>,<item>[,<src>]   type = CURRent|MAXimum|MINimum|AVERages|DEViation|CNT

    // 统计开关：按界面状态取反（不是只做「打开」），下发后再回读校验一次。
    // 不用「现查仪器状态再取反」——1.5 s 状态轮询共用 socket，偶发拿到空响应会把 ON/OFF 判断弄反（12-11 实测踩到）。
    private async void ApplyStatistics_Click(object sender, RoutedEventArgs e)
    {
        bool on = !_statOn;
        await RunUiAsync(async () =>
        {
            var scope = RequireScope();
            // 统计自动覆盖所有已打开的测量项，这里只切 DISPlay。
            // 不要写 :MEASure:STATistic:ITEM——那条命令会额外「打开」一项测量，反而干扰已有测量（12-11 实机确认）。
            await Task.Run(() => scope.Write(":MEASure:STATistic:DISPlay " + (on ? "ON" : "OFF")));
            await Task.Delay(350);
            await Task.Run(() => scope.Query("*OPC?", 3000));
            var chk = await Task.Run(() => scope.Query(":MEASure:STATistic:DISPlay?", 4000));
            if (StatToBool(chk) != on)
            {
                await Task.Run(() => scope.Write(":MEASure:STATistic:DISPlay " + (on ? "ON" : "OFF")));
                await Task.Delay(400);
                chk = await Task.Run(() => scope.Query(":MEASure:STATistic:DISPlay?", 4000));
            }
            SyncStatUi(StatToBool(chk) ?? on);
            Log($"统计显示已{(on ? "打开" : "关闭")}（仪器回读 {(chk ?? "").Trim()}）");
            // P1-9：后续状态回读放进同一 try 内（第一步失败时不会拿半更新状态再去查）。
            if (on) await ReadStatisticsCoreAsync();
        }, null);
    }

    // 复位：只清历史统计数据，统计状态保持开启。
    private async void ResetStatistics_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            var scope = RequireScope();
            await Task.Run(() => scope.Write(":MEASure:STATistic:RESet"));
            Log("统计数据已复位（覆盖全部已开测量项）");
            await Task.Delay(300);
            await ReadStatisticsCoreAsync();
        }, null);
    }

    private static bool? StatToBool(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s == "1" || s.Equals("ON", StringComparison.OrdinalIgnoreCase)) return true;
        if (s == "0" || s.Equals("OFF", StringComparison.OrdinalIgnoreCase)) return false;
        return null;
    }

    /// <summary>统计显示当前状态（唯一真值来源，界面只靠按钮文案表达，不再放重复的勾选框）。</summary>
    private bool _statOn;

    private void SyncStatUi(bool on)
    {
        _statOn = on;
        StatToggleButton.Content = on ? "关闭统计" : "打开统计";
    }

    // 用户第 13 条：独立的「读取统计」按钮删除（ApplyStatistics/ResetStatistics 完成后都会走一次回读）。

    // 统计覆盖「测量项」里所有已打开的项目。用户 12-13 条：统计数值不在软件里显示（看示波器屏幕），
    // 这里只回读统计开关状态同步到按钮文案。
    private async Task ReadStatisticsCoreAsync()
    {
        var scope = RequireScope();
        await Task.Run(() => scope.Query("*OPC?", 4000));
        var disp = await Task.Run(() => scope.Query(":MEASure:STATistic:DISPlay?", 4000));
        var state = StatToBool(disp);
        if (state is bool isOn)
            await OnUiAsync(() => SyncStatUi(isOn));
    }

    // ---------------- 测量项列表（可增删，≤10） ----------------

    // 测量项"格子"（用户第 10 条起是竖直两行）：拖动把手 + 上=源下拉 + 下=令牌下拉 + ✕。
    // 用户第 9 条明确"控制面板不需要读值，只控制测量开关"，所以没有值列
    // （原来的 Value 文本块、ReadAll 读值链路、「读取全部」按钮都删了）；
    // 也没有 ↑/↓ 两个按钮（横排里别扭，而且每格多占 60 DIP），排序只靠拖动把手
    // —— 见下面 root.PreviewMouseMove 的说明。
    private sealed class MeasureRowUi
    {
        public FrameworkElement Root = null!;
        public ComboBox Item = null!;
        public ComboBox Source = null!;
    }

    // 用户第 14 条：「+ 添加测量项」按钮删除，AddMeasureItem_Click 一并移除；
    // 行的来源只剩构造函数的默认种子与应用测量方案。

    private MeasureRowUi? AddMeasureItemRow(MeasurePreset? seed)
    {
        if (_measureRows.Count >= 10)
        {
            MessageBox.Show(this, "最多 10 个测量项（示波器 ITEM1–ITEM10 上限，见手册 2-106）");
            return null;
        }

        // 测量项格子（用户第 10 条）：**竖直两行** —— 上面一行是通道（源）+ ✕，下面一行是测量参数（令牌）。
        // 一格结构（Grid 2 行 × 3 列）：
        //   列 0 = 拖动把手 ⋮⋮（竖跨两行）  列 1 = 源▾（Star 拉伸）/ 令牌▾（跨列 1+2）  列 2 = ✕（上行右缘）
        // 为什么竖排：横排一格要 187 DIP，10 项只能 4/4/2 三排；竖排一格 ~127 DIP，
        //   10 项正好落 **两排**（实测 5+5），卡也因此变矮（对比：上一版 10 项时外框 824×440）。
        //
        // ⚠ 宽度口径（用户第 12 条改版）：✕ 与通道同行，"通道 + ✕" 与令牌下拉左右缘对齐 ——
        //   令牌下拉 ColumnSpan=2 横跨「通道列 + ✕ 列」，宽度恰好相等。
        //   两个下拉都改 AutoWidthMode.Off（Row 会按文本写死 Width，拉伸失效），
        //   宽度完全由格子决定，文本过长的情形由格子 MinWidth 兜底。
        //   "每排正好 5 格"仍由**格子边框**钉：root.MinWidth=160（见下），5×164=820 ≤ 面板 822 < 6×164。
        //   令牌显示中文后最长的是"上升-上升延迟"（7 个汉字 ~98），160 格内装得下；
        //   字号调大导致文本超过列宽时会截字 —— 宁可那时调 MinWidth 掉排也不截字。
        var item = new ComboBox
        {
            Style = (Style)FindResource("RowFieldCombo"),
            Height = 28,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        UiHelpers.SetAutoWidth(item, UiHelpers.AutoWidthMode.Off);
        // 用户第 16 条：第 0 项 = 「—」（不测量）—— 初始态。选了真实参数即视为该格激活。
        // 用户第 11 条：显示中文（MeasureCatalog.Label），下发用 Token —— 存方案/发命令
        // 全部走 SelectedIndex → Token（见 CaptureMeasureRows），改显示文案不影响任何已存方案。
        // ToolTip 留 SCPI 令牌，方便对仪器手册。
        item.Items.Add(new ComboBoxItem { Content = "—", ToolTip = "不测量" });
        foreach (var e in MeasureCatalog.All)
            item.Items.Add(new ComboBoxItem { Content = e.Label, ToolTip = $"SCPI：{e.Token}" });
        int idx = 0;
        if (seed != null)
        {
            for (int i = 0; i < MeasureCatalog.All.Count; i++)
                if (string.Equals(MeasureCatalog.All[i].Token, seed.Item, StringComparison.OrdinalIgnoreCase)) { idx = i + 1; break; }
        }
        item.SelectedIndex = idx;
        item.SelectionChanged += (_, _) => UpdateMeasureCount();

        var src = new ComboBox
        {
            Style = (Style)FindResource("RowFieldCombo"),
            Height = 28,
            // 与下面的令牌之间留 2 DIP，两行才不糊在一起；拉伸占满 Star 列，右缘经 ✕ 列与令牌对齐
            Margin = new Thickness(0, 0, 0, 2),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        UiHelpers.SetAutoWidth(src, UiHelpers.AutoWidthMode.Off);
        // 用户第 16 条：第 0 项 = 「无」（不测量）—— 初始态；选了真实通道即参与激活
        src.Items.Add(new ComboBoxItem { Content = "无", ToolTip = "不测量" });
        foreach (var s in new[] { "CH1", "CH2", "CH3", "CH4", "MATH1" })
            src.Items.Add(new ComboBoxItem { Content = s });
        SetComboText(src, seed == null ? "无" : SourceDisplay(seed.Source));
        src.SelectionChanged += (_, _) => UpdateMeasureCount();

        // 先按统一口径算一遍宽度，避免第一帧按初始宽度布局后闪一下
        UiHelpers.AutoSizeCombo(item);
        UiHelpers.AutoSizeCombo(src);

        var del = new Button
        {
            Content = "✕",
            Width = 20,
            MinWidth = 20,
            Padding = new Thickness(0),
            Margin = new Thickness(2, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "重置该格：通道回到「无」、参数回到「—」（不测量）",
        };
        // 格首拖动把手：竖跨两行，格子大部分面积是下拉框，用把手拖动最稳。
        var grip = new TextBlock
        {
            Text = "⋮⋮",
            Width = 10,
            Cursor = Cursors.SizeAll,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x99, 0xAE)),
            ToolTip = "按住拖动可调整顺序（左→右 = 示波器 ITEM 从左到右）"
        };

        // 一个"格子"：Border 包一个 2×3 的 Grid（把手竖跨两行 / 上=通道+✕ 同行、下=令牌跨两列），
        // 排进 MeasureItemsPanel。中列用 Star、✕ 列 Auto：
        // 令牌下拉 ColumnSpan=2 → 宽度 = 通道列 + ✕ 列，两行左右缘逐像素对齐（用户第 12 条改版）。
        var cell = new Grid();
        cell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });               // 把手
        cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 两个下拉
        cell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });               // ✕
        cell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = 32 });  // 源
        cell.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = 32 });  // 令牌
        Grid.SetColumn(grip, 0); Grid.SetRow(grip, 0); Grid.SetRowSpan(grip, 2);
        Grid.SetColumn(src, 1); Grid.SetRow(src, 0);
        Grid.SetColumnSpan(item, 2); Grid.SetColumn(item, 1); Grid.SetRow(item, 1);
        Grid.SetColumn(del, 2); Grid.SetRow(del, 0);
        cell.Children.Add(grip);
        cell.Children.Add(src);
        cell.Children.Add(item);
        cell.Children.Add(del);
        var root = new Border
        {
            Child = cell,
            // 160 = "每排正好 5 格"的钉子：面板内容宽 822（测量卡可见 848 − 25.6 内边距），
            // 5×(160+右距4)=820 ≤ 822 < 6×164=984。不要小于 822/6≈137，否则一排会挤进 6 格变 6+4。
            MinWidth = 160,
            Padding = new Thickness(2, 2, 2, 2),
            Margin = new Thickness(0, 0, 4, 8),
            CornerRadius = new CornerRadius(6),
            Background = (Brush)FindResource("SurfaceField"),
            BorderBrush = (Brush)FindResource("BorderSubtle"),
            BorderThickness = new Thickness(1),
        };

        var row = new MeasureRowUi { Root = root, Item = item, Source = src };
        // 用户第 16 条：✕ = 把该格重置回「无 / —」（不测量）；激活方式 = 直接在下拉里选通道/参数
        del.Click += (_, _) =>
        {
            item.SelectedIndex = 0;
            SetComboText(src, "无");
            UpdateMeasureCount();
        };

        // 拖动排序：格子折成两排后，界面**从左到右、先上排后下排** = 示波器屏幕测量框从左到右
        // （下发时倒序写，见 ApplyPresetMeasuresAsync 的实证注释）。
        // 拖动是二维的（同行左右、跨排上下），所以两个轴都留判据，但主判据是 X（横向为主）。
        // 松手后如果示波器在线，顺手按新顺序把测量项重新写进槽位，保证两边顺序一致。
        root.AllowDrop = true;
        Point? dragStart = null;
        grip.PreviewMouseLeftButtonDown += (_, ev) => dragStart = ev.GetPosition(root);
        root.PreviewMouseLeftButtonDown += (_, ev) =>
        {
            if (ev.OriginalSource is TextBoxBase or ComboBox or Button) { dragStart = null; return; }
            dragStart = ev.GetPosition(root);
        };
        root.PreviewMouseMove += (_, ev) =>
        {
            if (dragStart == null || ev.LeftButton != MouseButtonState.Pressed) return;
            var p = ev.GetPosition(root);
            if (Math.Abs(p.Y - dragStart.Value.Y) < 6 && Math.Abs(p.X - dragStart.Value.X) < 6) return;
            dragStart = null;
            DragDrop.DoDragDrop(root, row, DragDropEffects.Move);
        };
        root.DragOver += (_, ev) =>
        {
            if (ev.Data.GetDataPresent(typeof(MeasureRowUi))) { ev.Effects = DragDropEffects.Move; }
                root.Opacity = 0.55;
        };
        root.DragLeave += (_, _) => root.Opacity = 1.0;
        root.Drop += async (_, ev) =>
        {
            root.Opacity = 1.0;
            if (ev.Data.GetData(typeof(MeasureRowUi)) is not MeasureRowUi src2 || ReferenceEquals(src2, row)) return;
            MoveMeasureRow(src2, row);
            await SyncMeasureOrderAsync();
        };

        MeasureItemsPanel.Children.Add(root);
        _measureRows.Add(row);
        UpdateMeasureCount();
        return row;
    }

    private void UpdateMeasureCount()
    {
        // 用户第 16 条：计数 = 处于「无 / —」之外的格数。
        // 10 格永远显示（每格自身就是 无 / — 的初始态，用户直接在下拉里改），不再隐藏面板。
        int active = _measureRows.Count(RowActive);
        MeasureCountText.Text = $"{active} / 10";
    }

    /// <summary>一格是否在测量：通道 ≠ 「无」且 参数 ≠ 「—」（用户第 16 条）。</summary>
    private static bool RowActive(MeasureRowUi row)
        => row.Item.SelectedIndex > 0
           && !string.Equals(ComboText(row.Source), "无", StringComparison.Ordinal);

    // 把 src 行移动到 target 行的位置（拖动排序后列表与面板同步）。
    private void MoveMeasureRow(MeasureRowUi src, MeasureRowUi target)
    {
        int from = _measureRows.IndexOf(src);
        int to = _measureRows.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return;
        MoveMeasureRowAt(src, to);
    }

    private void MoveMeasureRowAt(MeasureRowUi row, int to)
    {
        int from = _measureRows.IndexOf(row);
        if (from < 0) return;
        to = Math.Clamp(to, 0, _measureRows.Count - 1);
        if (from == to) return;
        _measureRows.RemoveAt(from);
        _measureRows.Insert(to, row);
        MeasureItemsPanel.Children.Remove(row.Root);
        MeasureItemsPanel.Children.Insert(to, row.Root);
        UpdateMeasureCount();
    }

    // 顺序变化后按新顺序重写示波器测量槽位（倒序写——本机槽位从右往左填，见 ApplyPresetMeasuresAsync）：
    // 界面第 1 格（最左）最后写 → 落屏幕最左，屏幕左→右 = 界面左→右。
    private async Task SyncMeasureOrderAsync()
    {
        // P0-3：CaptureMeasureRows 读控件，远程 measure_set 在后台线程调用时必须回 UI 线程取。
        var items = await OnUiAsync(CaptureMeasureRows);
        if (_scope?.IsConnected != true)
        {
            Log($"测量项顺序已调整（{items.Count} 项）：界面从左到右 = 示波器从左到右；连接后点「应用」按新顺序下发");
            return;
        }
        await RunUiAsync(async () =>
        {
            var scope = RequireScope();
            await Task.Run(() =>
            {
                WriteMeasureOrder(scope, items);
            });
            Log($"测量项顺序已下发 {items.Count} 项（屏幕从左到右 = 界面从左到右）");
        }, "测量项顺序已同步到示波器");
    }

    private static string SourceDisplay(string? src)
    {
        var s = (src ?? "").Trim();
        if (s.StartsWith("MATH", StringComparison.OrdinalIgnoreCase)) return "MATH1";
        foreach (var c in s) if (c >= '1' && c <= '4') return "CH" + c;
        return "CH1";
    }

    private static string SourceScpi(string disp)
    {
        var s = (disp ?? "").Trim();
        if (s.StartsWith("MATH", StringComparison.OrdinalIgnoreCase)) return "MATH1";
        return ChanName(s);
    }

    // 用户第 9 条：测量卡是**控制面板**，"不需要实际去读值，只单纯控制测量开关"。
    // 所以原来的 ReadAllMeasures_Click（逐项 :MEAS:ITEM? 查询 + 把值写进行内 Value 文本）
    // 连同 Value 列、「读取全部」按钮一起删掉了；"应用"= 把当前测量项按顺序写进示波器槽位，
    // 复用 SyncMeasureOrderAsync（它本来就是 :MEAS:CLEar ALL + 逐项 :MEAS:ITEM 下发）。

    // ---------------- 测量方案（测量项集合） ----------------

    private void RefreshMeasurePresetCombo(string? select = null)
    {
        var keep = select ?? ComboText(MeasurePresetSelectBox);
        MeasurePresetSelectBox.Items.Clear();
        foreach (var s in _measureSets)
            MeasurePresetSelectBox.Items.Add(new ComboBoxItem { Content = s.Name });
        if (!string.IsNullOrEmpty(keep))
        {
            foreach (ComboBoxItem it in MeasurePresetSelectBox.Items)
            {
                if (string.Equals(it.Content?.ToString(), keep, StringComparison.OrdinalIgnoreCase))
                {
                    MeasurePresetSelectBox.SelectedItem = it;
                    break;
                }
            }
        }
        if (MeasurePresetSelectBox.SelectedIndex < 0 && MeasurePresetSelectBox.Items.Count > 0)
            MeasurePresetSelectBox.SelectedIndex = 0;
    }

    private MeasureSet? SelectedMeasureSet()
    {
        var idx = MeasurePresetSelectBox.SelectedIndex;
        return idx >= 0 && idx < _measureSets.Count ? _measureSets[idx] : null;
    }

    private List<MeasurePreset> CaptureMeasureRows()
    {
        var list = new List<MeasurePreset>();
        foreach (var row in _measureRows)
        {
            // 「无 / —」格不占仪器测量槽：下发/统计/存方案都跳过（用户第 16 条）
            if (!RowActive(row)) continue;
            var token = MeasureCatalog.All[row.Item.SelectedIndex - 1].Token;
            list.Add(new MeasurePreset { Item = token, Source = SourceScpi(ComboText(row.Source)), SourceB = "" });
        }
        return list;
    }

    private void LoadMeasureRows(List<MeasurePreset> items)
    {
        foreach (var row in _measureRows.ToArray())
            MeasureItemsPanel.Children.Remove(row.Root);
        _measureRows.Clear();
        // 格子常驻 10 个：方案里的项依次落到格子里，不足 10 的补「无 / —」格（用户第 16 条）
        foreach (var m in (items ?? new List<MeasurePreset>()).Take(10)) AddMeasureItemRow(m);
        while (_measureRows.Count < 10) AddMeasureItemRow(null);
        UpdateMeasureCount();
    }

    private async void ApplyMeasureSet_Click(object sender, RoutedEventArgs e)
    {
        var set = SelectedMeasureSet();
        if (set == null) { MessageBox.Show(this, "请先选择一套测量方案（或先「存为方案」）。"); return; }
        var setItems = set.Items ?? new List<MeasurePreset>();
        LoadMeasureRows(setItems);
        Log($"已加载测量方案「{set.Name}」（{Math.Min(setItems.Count, 10)} 项）");
        // 先按新测量项顺序同步到示波器槽位（离线时 SyncMeasureOrderAsync 只写日志，不弹错）。
        await SyncMeasureOrderAsync();
        // 统计开着且在线时顺手刷新一次统计读数（统计覆盖全部已开测量项，不是逐项读值）。
        if (_statOn && _scope?.IsConnected == true) await RunUiAsync(ReadStatisticsCoreAsync);
    }

    private void SaveMeasureSetCurrent_Click(object sender, RoutedEventArgs e)
    {
        var set = SelectedMeasureSet();
        if (set == null) { NewMeasureSet_Click(sender, e); return; }
        if (MessageBox.Show(this, $"用当前测量项覆盖方案「{set.Name}」？", "确认覆盖",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        set.Items = CaptureMeasureRows();
        MeasurePresetStore.Save(_measureSets);
        RefreshMeasurePresetCombo(set.Name);
        Log($"已保存测量方案「{set.Name}」（{set.Items.Count} 项）");
    }

    private void NewMeasureSet_Click(object sender, RoutedEventArgs e)
    {
        if (_measureRows.Count == 0) { MessageBox.Show(this, "请先在上方添加至少一个测量项。"); return; }
        int i = _measureSets.Count + 1;
        string name;
        do { name = "测量方案" + i; i++; } while (_measureSets.Exists(s => s.Name == name));
        _measureSets.Add(new MeasureSet { Name = name, Items = CaptureMeasureRows() });
        MeasurePresetStore.Save(_measureSets);
        RefreshMeasurePresetCombo(name);
        Log($"新建测量方案「{name}」（{_measureRows.Count} 项）");
    }

    private void DeleteMeasureSet_Click(object sender, RoutedEventArgs e)
    {
        var set = SelectedMeasureSet();
        if (set == null) return;
        if (MessageBox.Show(this, $"删除测量方案「{set.Name}」？", "确认删除",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        _measureSets.Remove(set);
        MeasurePresetStore.Save(_measureSets);
        RefreshMeasurePresetCombo();
        Log($"已删除测量方案「{set.Name}」");
    }

    // ---------------- DVM / 计数器：用户第 13 条改为**开关**，不再放单独的"读取"按钮 ----------------
    // 开 = 使能 + 回读一次当前值（给即时反馈）；关 = 关闭使能。状态由界面自己记（_dvmOn/_counterOn），
    // 与「打开统计」的开关口径一致；仪器侧真值不回读校验（这两条 ENAB 写入无失败分支）。
    private bool _dvmOn, _counterOn;

    private async void ReadDvm_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            var scope = RequireScope();
            var src = ComboText(DvmSourceBox);
            var mode = ComboText(DvmModeBox);
            if (_dvmOn)
            {
                await Task.Run(() => scope.Write(":DVM:ENAB OFF"));
                _dvmOn = false;
                DvmCounterText.Text = "DVM 已关闭";
                Log("DVM 已关闭（:DVM:ENAB OFF）");
            }
            else
            {
                var val = await Task.Run(() =>
                {
                    scope.Write(":DVM:ENAB ON");
                    scope.Write(":DVM:SOUR " + src);
                    scope.Write(":DVM:MODE " + mode);
                    return scope.Query(":DVM:CURR?", 8000);
                });
                _dvmOn = true;
                DvmCounterText.Text = $"DVM {src} {mode} = {FmtNum(val)} V";
                Log(DvmCounterText.Text);
            }
            MeasureCard.MeasReadDvmButton.Content = _dvmOn ? "关闭 DVM" : "开启 DVM";
        });
    }

    private async void ReadCounter_Click(object sender, RoutedEventArgs e)
    {
        await RunUiAsync(async () =>
        {
            var scope = RequireScope();
            var src = ComboText(CounterSourceBox);
            if (_counterOn)
            {
                await Task.Run(() => scope.Write(":COUNTER:ENAB OFF"));
                _counterOn = false;
                DvmCounterText.Text = "计数器 已关闭";
                Log("计数器 已关闭（:COUNTER:ENAB OFF）");
            }
            else
            {
                var val = await Task.Run(() =>
                {
                    scope.Write(":COUNTER:ENAB ON");
                    scope.Write(":COUNTER:SOUR " + src);
                    scope.Write(":COUNTER:MODE FREQ");
                    scope.Write(":COUNTER:NDIG 6");
                    return scope.Query(":COUNTER:CURR?", 8000);
                });
                _counterOn = true;
                DvmCounterText.Text = $"COUNTER {src} = {FmtNum(val)} Hz";
                Log(DvmCounterText.Text);
            }
            MeasureCard.MeasReadCounterButton.Content = _counterOn ? "关闭计数器" : "开启计数器";
        });
    }

    // 回读所有 MATH 行的设置（连接示波器 / 写入后统一刷新）。
    private async Task ReadMathCoreAsync()
    {
        foreach (var r in _chanRows)
        {
            if (!r.IsMath) continue;
            try { await ReadMathRowAsync(r); } catch { }
        }
    }

    private static double ComputeWaveVpp(ScopeClient scope, string source)
    {
        scope.Write($":WAV:SOUR {source}");
        scope.Write(":WAV:MODE NORM");
        scope.Write(":WAV:FORM BYTE");
        scope.Write(":WAV:POIN 1000");
        var pre = scope.Query(":WAV:PRE?");
        var vals = pre.Split(',').Select(s => TryNum(s, out var v) ? v : 0).ToArray();
        if (vals.Length < 9)
            return 0;
        int points = Math.Min((int)vals[2], 1000);
        double xinc = vals[4], yinc = vals[7], yorig = vals[8], yref = vals[9];
        _ = xinc;
        var raw = scope.QueryBinary(":WAV:DATA?");
        double max = double.MinValue, min = double.MaxValue;
        for (int i = 0; i < points && i < raw.Length; i++)
        {
            double v = (raw[i] - yorig - yref) * yinc;
            if (v > max) max = v;
            if (v < min) min = v;
        }
        return max - min;
    }

    // P1-1：UI 与远程共用同一把自校正闸门（防并发触发、统一超时钳位），远程在 HTTP 后台线程
    // 调用时所有控件更新都经 OnUiAsync 回到 UI 线程。
    private const int SelfCalMinMinutes = 1;
    private const int SelfCalMaxMinutes = 600;
    private readonly object _selfCalSync = new();
    private volatile bool _selfCalRunning;

    private bool TryBeginSelfCal(out string? error)
    {
        lock (_selfCalSync)
        {
            if (_selfCalRunning)
            {
                error = "自校正正在执行，请等待完成";
                return false;
            }
            _selfCalRunning = true;
            error = null;
            return true;
        }
    }

    private async void SelfCal_Click(object sender, RoutedEventArgs e)
    {
        if (_selfCalRunning)
        {
            MessageBox.Show(this, "自校正正在执行，请等待完成");
            return;
        }
        if (SelfCalAllowCheck.IsChecked != true)
        {
            MessageBox.Show(this, "请先勾选“允许执行自校正”");
            return;
        }
        if (MessageBox.Show(this, "请先断开所有通道！实测约 17 分钟，期间请勿操作仪器。是否继续？", "自校正",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        // SW-14: 控件里是分钟（Units="min"），按分钟取值再显式换算成秒；
        // P2-F5: 用 BaseValue()（基准单位=分钟）而非 int.TryParse(Text)。
        // 规则按定稿：ceil 后夹到 1..600；不再有 Math.Max(5,…) 硬下限（写 1 就是 1）。
        var maxMinutes = (int)Math.Clamp(Math.Ceiling(SelfCalWaitBox.BaseValue()), SelfCalMinMinutes, SelfCalMaxMinutes);
        // SW-14: 把用户改过的分钟数回写并落盘，否则"改 45 分钟 → 执行一次 → 重开又是 30"。
        if (_settings.SelfCalTimeoutMinutes != maxMinutes)
        {
            _settings.SelfCalTimeoutMinutes = maxMinutes;
            _settings.Save();
        }
        await RunUiAsync(async () => await SelfCalCoreAsync(maxMinutes * 60));
    }

    private async Task<Dictionary<string, string>> SnapshotAsync()
    {
        var scope = RequireScope();
        return await Task.Run(() =>
        {
            var d = new Dictionary<string, string>();
            for (int ch = 1; ch <= 4; ch++)
            {
                d[$"CH{ch}:DISP"] = scope.Query($":CHAN{ch}:DISP?");
                d[$"CH{ch}:SCAL"] = scope.Query($":CHAN{ch}:SCAL?");
                d[$"CH{ch}:OFFS"] = scope.Query($":CHAN{ch}:OFFS?");
                d[$"CH{ch}:BWL"] = scope.Query($":CHAN{ch}:BWL?");
                d[$"CH{ch}:COUP"] = scope.Query($":CHAN{ch}:COUP?");
                d[$"CH{ch}:PROB"] = scope.Query($":CHAN{ch}:PROB?");
                d[$"CH{ch}:INV"] = scope.Query($":CHAN{ch}:INV?");
            }
            d["TIM:SCAL"] = scope.Query(":TIM:SCAL?");
            d["TIM:OFFS"] = scope.Query(":TIM:OFFS?");
            d["TRIG:SOUR"] = scope.Query(":TRIG:EDGE:SOUR?");
            d["TRIG:SLOPE"] = scope.Query(":TRIG:EDGE:SLOPE?");
            d["TRIG:LEV"] = scope.Query(":TRIG:EDGE:LEV?");
            d["ACQ:TYPE"] = scope.Query(":ACQ:TYPE?");
            d["ACQ:MDEP"] = scope.Query(":ACQ:MDEP?");
            // SW-13: MATH1..MATH4 全部入快照。原来只存 MATH1，自校正后 MATH2–MATH4 的
            // 运算/信源/挡位/偏移无处恢复，界面却仍宣称"设置已恢复"。
            for (int n = 1; n <= 4; n++)
            {
                d[$"MATH{n}:DISP"] = scope.Query($":MATH{n}:DISP?");
                d[$"MATH{n}:OPER"] = scope.Query($":MATH{n}:OPER?");
                d[$"MATH{n}:SOUR1"] = scope.Query($":MATH{n}:SOUR1?");
                d[$"MATH{n}:SOUR2"] = scope.Query($":MATH{n}:SOUR2?");
                d[$"MATH{n}:SCAL"] = scope.Query($":MATH{n}:SCAL?");
                d[$"MATH{n}:OFFS"] = scope.Query($":MATH{n}:OFFS?");
                d[$"MATH{n}:INV"] = scope.Query($":MATH{n}:INVert?");
            }
            if (_dg?.IsOpen == true)
            {
                var g = _dg.ReadAll();
                d["DG:FREQ"] = Inv(g.freq);
                d["DG:VPP"] = Inv(g.vpp);
                d["DG:OFFS"] = Inv(g.offset);
                d["DG:PHAS"] = Inv(g.phase);
                d["DG:OUT"] = g.output ? "ON" : "OFF";
            }
            return d;
        });
    }

    private async Task RestoreAsync(Dictionary<string, string> d)
    {
        var scope = RequireScope();
        _restoringSettings = true;
        // SW-15: 下面有多个 await（通道批量写 → MATH 收敛循环 → DG → 三次回读），
        // 任何一步抛异常都不能让 _restoringSettings 永久为 true（否则文件名前缀再也不刷新）。
        try
        {
            await Task.Run(() =>
            {
                for (int ch = 1; ch <= 4; ch++)
                {
                    scope.Write($":CHAN{ch}:DISP {d[$"CH{ch}:DISP"]}");
                    scope.Write($":CHAN{ch}:SCAL {d[$"CH{ch}:SCAL"]}");
                    scope.Write($":CHAN{ch}:OFFS {d[$"CH{ch}:OFFS"]}");
                    scope.Write($":CHAN{ch}:BWL {d[$"CH{ch}:BWL"]}");
                    scope.Write($":CHAN{ch}:COUP {d[$"CH{ch}:COUP"]}");
                    scope.Write($":CHAN{ch}:PROB {d[$"CH{ch}:PROB"]}");
                    scope.Write($":CHAN{ch}:INV {d[$"CH{ch}:INV"]}");
                }
                scope.Write(":TIM:SCAL " + d["TIM:SCAL"]);
                scope.Write(":TIM:OFFS " + d["TIM:OFFS"]);
                scope.Write(":TRIG:EDGE:SOUR " + d["TRIG:SOUR"]);
                scope.Write(":TRIG:EDGE:SLOPE " + d["TRIG:SLOPE"]);
                scope.Write(":TRIG:EDGE:LEV " + d["TRIG:LEV"]);
                scope.Write(":RUN");
                scope.Write(":ACQ:TYPE " + (d["ACQ:TYPE"] == "NORM" ? "NORMal" : d["ACQ:TYPE"] == "HRES" ? "HRESolution" : d["ACQ:TYPE"] == "AVER" ? "AVERages" : "PEAK"));
                scope.Write(":ACQ:MDEP " + d["ACQ:MDEP"]);
            });

            // MATH 恢复走统一的收敛循环（OPER 后示波器会异步重设挡位/偏移，只 Sleep 不够可靠）。
            // SW-13: 逐 n = 1..4 恢复；绝不用裸写 :MATHn:SCAL 的方式（会被异步重设冲掉）。
            for (int n = 1; n <= 4; n++)
            {
                if (!d.TryGetValue($"MATH{n}:OPER", out var mOper) || string.IsNullOrWhiteSpace(mOper))
                    continue;
                bool mEn = d.TryGetValue($"MATH{n}:DISP", out var mDisp) &&
                           (mDisp.Trim() == "1" || mDisp.Trim().Equals("ON", StringComparison.OrdinalIgnoreCase));
                string mA = d.TryGetValue($"MATH{n}:SOUR1", out var s1) ? s1 : "CHAN1";
                string mB = d.TryGetValue($"MATH{n}:SOUR2", out var s2) ? s2 : "CHAN2";
                double mScale = d.TryGetValue($"MATH{n}:SCAL", out var sc) && TryNum(sc, out var gs) ? gs : 0;
                double mOffs = d.TryGetValue($"MATH{n}:OFFS", out var of) && TryNum(of, out var go) ? go : 0;
                bool mInv = d.TryGetValue($"MATH{n}:INV", out var miv) &&
                            (miv.Trim() == "1" || miv.Trim().Equals("ON", StringComparison.OrdinalIgnoreCase));
                // scale 解析不出来（设备 9.9E37 哨兵）时传 0：收敛循环会跳过 SCAL 只恢复偏移，
                // 至少不会把 Math 行留在"运算/信源都没回来"的状态。
                await ApplyMathCoreAsync(n, mEn, mOper, mA, mB, mScale, mOffs, mInv);
            }

            if (_dg?.IsOpen == true && d.ContainsKey("DG:FREQ"))
            {
                await Task.Run(() =>
                {
                    var freq = TryNum(d["DG:FREQ"], out var f) ? f : 10;
                    var vpp = TryNum(d["DG:VPP"], out var v) ? v : 1;
                    var offs = TryNum(d["DG:OFFS"], out var o) ? o : 0;
                    var phas = TryNum(d["DG:PHAS"], out var p) ? p : 0;
                    _dg.SetSine(freq, vpp, offs, phas);
                    _dg.SetOutput(d["DG:OUT"] == "ON");
                });
            }

            await ReadChannelsCoreAsync();
            await ReadScopeStatusCoreAsync();
            await ReadMathCoreAsync();
        }
        finally
        {
            // SW-15: 无论成功还是异常，都必须复位；否则后续所有"文件名前缀刷新"都被静默抑制。
            _restoringSettings = false;
        }
    }

    // ---------------- Remote ----------------

    private void InitializeRemoteUi()
    {
        var loopback = string.Equals(_settings.RemoteBindMode, "loopback", StringComparison.OrdinalIgnoreCase);
        SetComboText(RemoteBindBox, loopback ? "仅本机" : "热点接口");
        RemoteStatusText.Text = "默认关闭";
        RemoteUrlText.Text = "远程服务未启动";
        RemoteTokenText.Text = "令牌: —";
        UpdateHeader();
    }

    private async Task StartRemoteServerAsync()
    {
        await _remoteLifecycle.WaitAsync();
        try
        {
            var bindMode = ComboText(RemoteBindBox) == "仅本机" ? "loopback" : "hotspot";
            IPAddress bindAddress;
            if (bindMode == "loopback")
            {
                bindAddress = IPAddress.Loopback;
            }
            else
            {
                var hotspot = DeviceDiscovery.GetHotspotAddress()
                    ?? throw new InvalidOperationException("未检测到热点接口（192.168.137.x）；请先开启 Windows 热点，或选择“仅本机”");
                if (!IPAddress.TryParse(hotspot, out var parsedHotspot))
                    throw new InvalidOperationException("热点接口地址无效: " + hotspot);
                bindAddress = parsedHotspot;
            }

            if (_settings.RemotePort < 1 || _settings.RemotePort > 65535)
                throw new InvalidOperationException("远程端口无效（需在 1-65535 之间）");

            await StopRemoteServerCoreAsync();
            var html = Path.Combine(AppContext.BaseDirectory, "Remote", "mobile.html");
            var server = new RemoteServer(
                bindAddress,
                _settings.RemotePort,
                html,
                HandleRemoteAsync,
                Log,
                App.WriteDiagnostic);
            try
            {
                server.Start();
            }
            catch
            {
                server.Dispose();
                throw;
            }

            _remote = server;
            _settings.RemoteBindMode = bindMode;
            _settings.Save();
            RemoteUrlText.Text = _remote.Url + "/mobile";
            RemoteTokenText.Text = "令牌: " + _remote.Token;
            RemoteStatusText.Text = "服务已启动";
            UpdateHeader();
            StartRemoteStatusSampler();
            Log("手机服务已启动: " + RemoteUrlText.Text);
        }
        catch (Exception ex)
        {
            RemoteStatusText.Text = "启动失败: " + ex.Message;
            RemoteUrlText.Text = "远程服务未启动";
            RemoteTokenText.Text = "令牌: —";
            UpdateHeader();
            Log("手机服务启动失败: " + ex.Message);
        }
        finally
        {
            _remoteLifecycle.Release();
        }
    }

    private async Task StopRemoteServerCoreAsync()
    {
        StopRemoteStatusSampler();
        var server = _remote;
        _remote = null;
        if (server == null) return;
        try
        {
            await server.StopAsync();
        }
        finally
        {
            server.Dispose();
        }
    }

    private async Task StopRemoteServerAsync()
    {
        await _remoteLifecycle.WaitAsync();
        try
        {
            await StopRemoteServerCoreAsync();
            RemoteStatusText.Text = "服务已停止";
            RemoteUrlText.Text = "远程服务未启动";
            RemoteTokenText.Text = "令牌: —";
            UpdateHeader();
            Log("手机服务已停止");
        }
        catch (Exception ex)
        {
            RemoteStatusText.Text = "停止异常: " + ex.Message;
            UpdateHeader();
            Log("手机服务停止异常: " + ex.Message);
        }
        finally
        {
            _remoteLifecycle.Release();
        }
    }

    private async void StartRemote_Click(object sender, RoutedEventArgs e) => await StartRemoteServerAsync();

    private async void StopRemote_Click(object sender, RoutedEventArgs e) => await StopRemoteServerAsync();

    private void CopyRemoteUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_remote?.IsRunning != true)
        {
            Log("远程服务未启动，没有可复制的地址");
            return;
        }
        try { Clipboard.SetText(RemoteUrlText.Text); } catch { }
    }

    private void CopyRemoteToken_Click(object sender, RoutedEventArgs e)
    {
        if (_remote?.IsRunning != true)
        {
            Log("远程服务未启动，没有可复制的令牌");
            return;
        }
        try { Clipboard.SetText(_remote.Token); } catch { }
    }

    private void StartRemoteStatusSampler()
    {
        var oldCts = _remoteStatusCts;
        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch { }
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_appLifetimeCts.Token);
        _remoteStatusCts = cts;
        _ = Task.Run(() => RunRemoteStatusSamplerAsync(cts));
    }

    private void StopRemoteStatusSampler()
    {
        var cts = _remoteStatusCts;
        _remoteStatusCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
        lock (_remoteStatusSync)
        {
            _remoteStatusSnapshot = null;
            _remoteStatusCapturedAtUtc = default;
            _remoteStatusError = null;
        }
    }

    private async Task RunRemoteStatusSamplerAsync(CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var snapshot = await SampleRemoteStatusAsync(ct).ConfigureAwait(false);
                    if (!ct.IsCancellationRequested && ReferenceEquals(_remoteStatusCts, cts))
                    {
                        lock (_remoteStatusSync)
                        {
                            _remoteStatusSnapshot = snapshot;
                            _remoteStatusCapturedAtUtc = DateTimeOffset.UtcNow;
                            _remoteStatusError = null;
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    lock (_remoteStatusSync)
                    {
                        _remoteStatusError = ex.Message;
                    }
                }

                try
                {
                    await Task.Delay(RemoteStatusInterval, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            cts.Dispose();
        }
    }

    private async Task<JsonObject> SampleRemoteStatusAsync(CancellationToken ct)
    {
        string remoteUrl;
        string savePrefix;
        if (Dispatcher.CheckAccess())
        {
            remoteUrl = RemoteUrlText.Text;
            savePrefix = SavePrefixBox.Text;
        }
        else
        {
            var values = await Dispatcher.InvokeAsync(() => (RemoteUrl: RemoteUrlText.Text, SavePrefix: SavePrefixBox.Text));
            remoteUrl = values.RemoteUrl;
            savePrefix = values.SavePrefix;
        }

        ct.ThrowIfCancellationRequested();
        var scope = _scope;
        var dg = _dg;
        var obj = new JsonObject
        {
            ["scope_connected"] = scope?.IsConnected == true,
            ["dg_connected"] = dg?.IsOpen == true,
            ["device_text"] = $"示波器: {(scope?.IsConnected == true ? scope.Host : "未连接")}   信号源: {(dg?.IsOpen == true ? "在线" : "未连接")}",
            ["remote_url"] = remoteUrl,
            ["save_prefix"] = savePrefix,
        };

        if (scope?.IsConnected == true)
        {
            try
            {
                if (scope.TryQuery(":TIM:SCAL?", 1000, out var timebase))
                    obj["scope_status"] = $"时基 {timebase} s/div";
                ct.ThrowIfCancellationRequested();
                if (scope.TryQuery(":TRIG:STAT?", 1000, out var trigger))
                    obj["trigger_status"] = trigger;
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
        if (dg?.IsOpen == true)
        {
            try
            {
                var g = dg.ReadAll();
                obj["generator_status"] = $"F={g.freq:G6} Hz, Vpp={g.vpp:G6}, Off={g.offset:G6}, Ph={g.phase:G6}, Out={(g.output ? "ON" : "OFF")}";
            }
            catch { }
        }
        ct.ThrowIfCancellationRequested();
        return obj;
    }

    // 远程命令串行化（2026-12-13）：save 是"STOP→截图→CSV→RUN"多秒级操作，来自手机/脚本的
    // 命令若重叠执行会在示波器会话与 UI 状态上竞态（当天连发 5 个 save 后进程无声消失）。
    // 信号量保证同一时刻只处理一条远程命令；诊断行记录每条到达的命令，供无声退出后定位。
    private readonly SemaphoreSlim _remoteGate = new(1, 1);

    private async Task<JsonObject> HandleRemoteAsync(JsonObject cmd, CancellationToken ct)
    {
        var actionName = cmd["action"]?.GetValue<string>() ?? "status";
        App.WriteDiagnostic("remote <- " + actionName, "RemoteRx");
        if (actionName == "status")
            return GetRemoteStatusSnapshot();
        await _remoteGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            return await HandleRemoteCoreAsync(cmd);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 任何命令异常都不能把异常冒到 HTTP 服务线程。
            Log("远程命令失败: " + ex.Message);
            App.WriteDiagnostic(ex.Message, "HandleRemoteAsync");
            return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
        finally
        {
            _remoteGate.Release();
        }
    }

    /// <summary>统计截屏 BMP 右侧 80%~86% 竖条里的"蓝色主导"像素数（菜单面板特征，校准阈值 4000）。</summary>
    private static long CountMenuBluePixels(byte[] bmp)
    {
        try
        {
            if (bmp.Length < 2 || bmp[0] != (byte)'B' || bmp[1] != (byte)'M') return -1;
            var bi = new BitmapImage();
            using var ms = new MemoryStream(bmp);
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.EndInit();
            var conv = new FormatConvertedBitmap(bi, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            var stride = w * 4;
            var pix = new byte[stride * h];
            conv.CopyPixels(pix, stride, 0);
            long cnt = 0;
            int x0 = (int)(w * 0.80), x1 = (int)(w * 0.86), y0 = (int)(h * 0.10), y1 = (int)(h * 0.90);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int o = y * stride + x * 4; // Bgra32: B,G,R,A
                    byte b = pix[o], g = pix[o + 1], r = pix[o + 2];
                    if (b > r + 30 && b > g + 30 && b > 80) cnt++;
                }
            return cnt;
        }
        catch { return -1; }
    }

    private async Task<JsonObject> HandleRemoteCoreAsync(JsonObject cmd)
    {
        var action = cmd["action"]?.GetValue<string>() ?? "status";
        switch (action)
        {
            case "status":
                break;
            case "channel":
            {
                int ch = cmd["channel"]?.GetValue<int>() ?? 1;
                var bw = cmd["bw"]?.GetValue<string>();
                double? scale = cmd["scale"]?.GetValue<double>();
                double? offset = cmd["offset"]?.GetValue<double>();
                bool? en = cmd["enabled"]?.GetValue<bool>();
                await ApplyChannelCoreAsync(ch, en, bw, scale, offset);
                await ReadChannelsCoreAsync();
                break;
            }
            case "channels":
            {
                var bw = cmd["bw"]?.GetValue<string>();
                double? scale = cmd["scale"]?.GetValue<double>();
                double? offset = cmd["offset"]?.GetValue<double>();
                for (int ch = 1; ch <= 4; ch++)
                    await ApplyChannelCoreAsync(ch, null, bw, scale, offset);
                await ReadChannelsCoreAsync();
                break;
            }
            case "timebase":
            {
                var seconds = cmd["seconds"]?.GetValue<double>() ?? 0.05;
                await SetTimebaseCoreAsync(seconds);
                break;
            }
            case "timebase_nudge":
            {
                var steps = cmd["steps"]?.GetValue<int>() ?? 1;
                await NudgeTimebaseCoreAsync(steps);
                break;
            }
            case "acquisition":
            {
                await ApplyAcquisitionCoreAsync(cmd["mode"]?.GetValue<string>() ?? "NORM", cmd["depth"]?.GetValue<string>() ?? "AUTO");
                break;
            }
            case "trigger":
            {
                await ApplyTriggerCoreAsync(cmd["source"]?.GetValue<string>() ?? "CH4", cmd["edge"]?.GetValue<string>() ?? "POS", cmd["level"]?.GetValue<double>() ?? 0);
                break;
            }
            case "single":
            {
                // [12-13 用户要求] 默认取第二行（单次/复位专用）配置；脚本显式传参时仍按传参执行。
                // P0-3：远程命令在 HTTP 后台线程执行，读控件必须经 OnUiAsync 回 UI 线程。
                var singleSource = cmd["source"]?.GetValue<string>()
                                   ?? await OnUiAsync(() => ComboText(TrigSingleSourceBox));
                var singleEdge = cmd["edge"]?.GetValue<string>()
                                 ?? await OnUiAsync(() => ComboText(TrigSingleEdgeBox));
                var singleLevel = cmd["level"]?.GetValue<double>()
                                  ?? await OnUiAsync(() => D(TrigSingleLevelBox, 0));
                var st = await ArmSingleCoreAsync(singleSource, singleEdge, singleLevel);
                await OnUiAsync(StartSingleWatcher);
                return BuildStatus(new JsonObject { ["trigger_status"] = st });
            }
            case "reset_capture":
            {
                // 12-13：source 可参数化；[用户要求] 不传时默认取第二行（单次/复位专用），
                // 扫频流程改用 CH3 正弦过零触发（single=false 只发脉冲不布防）。
                var src = cmd["source"]?.GetValue<string>()
                          ?? await OnUiAsync(() => ComboText(TrigSingleSourceBox));
                // 12-13：single=false = 只发 ESP 复位脉冲，不做单次布防（扫频流程只要复位；
                // 单次布防在稳态正弦上会立即触发变成 STOP，反而抛错跳过脉冲）。
                bool arm = cmd["single"]?.GetValue<bool>() ?? true;
                // [用户要求] arm=true 时触发参数默认取第二行（单次/复位专用），显式传参仍生效
                var edge = cmd["edge"]?.GetValue<string>()
                           ?? await OnUiAsync(() => ComboText(TrigSingleEdgeBox));
                var level = cmd["level"]?.GetValue<double>()
                            ?? await OnUiAsync(() => D(TrigSingleLevelBox, 0));
                string status;
                if (arm)
                {
                    await EnsureRechargedAsync(src);
                    status = await ArmSingleCoreAsync(src, edge, level);
                }
                else
                {
                    status = "SKIP";
                }
                if (arm && status != "WAIT") throw new InvalidOperationException("单次未进入 WAIT: " + status);
                var count = Math.Max(1, cmd["count"]?.GetValue<int>() ?? 1);
                var interval = Math.Max(20, cmd["interval_ms"]?.GetValue<int>() ?? 200);
                var pulse = cmd["pulse"]?.GetValue<string>() ?? "P 10 1";
                // [ESP IP 漂移自愈] 连接失败自动重扫网段更新 IP 再重试
                await EspCommandWithRediscoveryAsync(e =>
                {
                    e.Command("2");
                    for (int i = 0; i < count; i++)
                    {
                        e.Command(pulse, waitForPulse: true);
                        if (i < count - 1) Thread.Sleep(interval);
                    }
                    return "ok";
                });
                // 12-13：等待 STOP 也按时基伸缩（0.1Hz/2s/div 触发点居中，还要扫半帧，15s 不够）
                var stopEnd = DateTime.UtcNow.AddSeconds(Math.Max(15, TimebaseFrameSeconds() + 8));
                var final = "";
                while (DateTime.UtcNow < stopEnd)
                {
                    final = await Task.Run(() => RequireScope().Query(":TRIG:STAT?"));
                    if (final == "STOP") break;
                    await Task.Delay(200);
                }
                // [12-13 用户要求] 结束后恢复第一行"常规触发"，不再写死 CH3
                var normalSrc = await OnUiAsync(() => ComboText(TrigSourceBox));
                var normalEdge = await OnUiAsync(() => ComboText(TrigEdgeBox));
                var normalLevel = await OnUiAsync(() => D(TrigLevelBox, 0));
                await ApplyTriggerCoreAsync(normalSrc, normalEdge, normalLevel);
                return BuildStatus(new JsonObject { ["trigger_status"] = final + " / 恢复常规触发" });
            }
            case "generator":
            {
                var dg = RequireDg();
                var mode = cmd["mode"]?.GetValue<string>() ?? "amp";
                if (mode == "hl")
                    await Task.Run(() => dg.SetHighLow(cmd["high"]?.GetValue<double>() ?? 0.75, cmd["low"]?.GetValue<double>() ?? 0.25, cmd["phase"]?.GetValue<double>() ?? 0));
                else
                    await Task.Run(() => dg.SetSine(cmd["frequency"]?.GetValue<double>() ?? 10, cmd["vpp"]?.GetValue<double>() ?? 1, cmd["offset"]?.GetValue<double>() ?? 0, cmd["phase"]?.GetValue<double>() ?? 0));
                await Task.Run(() => dg.SetOutput(cmd["output"]?.GetValue<bool>() ?? false));
                await ReadDgStatusCoreAsync();
                break;
            }
            case "measure_set":
            {
                // 用户 12-13 条：测量项下发直接走软件的测量方案路径（LoadMeasureRows +
                // SyncMeasureOrderAsync，含今天实证的"倒序写"槽位顺序），不再从脚本裸发 SCPI。
                var name = cmd["name"]?.GetValue<string>() ?? "";
                var set = _measureSets.FirstOrDefault(s => s.Name == name)
                          ?? throw new InvalidOperationException("测量方案不存在: " + name);
                await OnUiAsync(() => LoadMeasureRows(set.Items));
                Log($"远程加载测量方案「{set.Name}」（{set.Items.Count} 项）");
                await SyncMeasureOrderAsync();
                return BuildStatus(new JsonObject { ["items"] = set.Items.Count });
            }
            case "scpi":
                // P0-1：手机端不使用 SCPI 直通，也不能通过局域网执行任意命令。
                throw new InvalidOperationException("远程 SCPI 直通已禁用，请使用具体的控制命令");
            case "math12":
            {
                // 把 MATH1 固定为 CH1−CH2 并显示 —— 差分分析的"软件差分"与屏幕一致
                var scope = RequireScope();
                await Task.Run(() =>
                {
                    scope.Write(":MATH1:DISPlay ON");
                    // 12-13 实测（-104 Data type err）：本固件 OPERator 只认手册全拼 SUBTract，
                    // 裸写 "SUB" 会被静默拒绝，MATH 停留在 ADD → 差分变 0。
                    scope.Write(":MATH1:OPERator SUBTract");
                    scope.Write(":MATH1:SOURce1 CHANnel1");
                    scope.Write(":MATH1:SOURce2 CHANnel2");
                });
                return BuildStatus(new JsonObject());
            }
            case "capture_prep":
            {
                // 抓取前置（用户 12-13 条）：统计开→复位→等计数≥目标→确认菜单关闭。
                var scope = RequireScope();
                int target = cmd["target_n"]?.GetValue<int>()
                             ?? await OnUiAsync(() =>
                             {
                                 return int.TryParse(StatCountBox.Text.Trim(), out var tb) ? Math.Max(1, tb) : 10;
                             });
                bool menuFixed = false;
                // 12-13 实测：深色测量菜单（白字黑底）蓝色像素检测抓不到 → 先无条件 MOFF
                // 一遍（无菜单时是空操作），再用像素检测兜底。
                await Task.Run(() => scope.Write(":SYSTem:KEY:PRESs MOFF"));
                await Task.Delay(400);
                long n = -1;
                double prepTimeout = cmd["timeout_s"]?.GetValue<double>() ?? 120; // 0.1Hz 时计数 ~10s/次，需要更长
                await Task.Run(async () =>
                {
                    scope.Write(":MEASure:STATistic:DISPlay ON");
                    scope.Write(":MEASure:STATistic:RESet");
                    var deadline = DateTime.UtcNow.AddSeconds(prepTimeout);
                    while (DateTime.UtcNow < deadline)
                    {
                        Thread.Sleep(400);
                        try
                        {
                            var v = scope.Query(":MEASure:STATistic:ITEM? CNT,VPP,CHANnel2", 4000);
                            if (double.TryParse(v.Trim(), System.Globalization.NumberStyles.Float,
                                    System.Globalization.CultureInfo.InvariantCulture, out var d))
                            {
                                n = (long)Math.Round(d);
                                if (n >= target) break;
                            }
                        }
                        catch { /* 单次查询失败继续轮询 */ }
                    }
                });
                // 菜单像素检测：右侧 80%-86% 竖条内蓝色像素 > 4000 = 菜单面板在屏上（校准：
                // 菜单开≈14000，菜单关≤940）→ 发 MOFF 关掉再复查。
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var bmp = await Task.Run(() => scope.QueryBinary(":DISP:DATA?"));
                    var blue = CountMenuBluePixels(bmp);
                    if (blue < 4000) break;
                    await Task.Run(() => scope.Write(":SYSTem:KEY:PRESs MOFF"));
                    menuFixed = true;
                    await Task.Delay(500);
                }
                // P1-1：capture_prep 把统计显示打开了，远程路径也要把 UI 的统计按钮状态同步过来。
                try { await ReadStatisticsCoreAsync(); } catch (Exception ex) { Log("统计状态同步失败: " + ex.Message); }
                return BuildStatus(new JsonObject
                {
                    ["stat_count"] = n,
                    ["target_n"] = target,
                    ["menu_fixed"] = menuFixed,
                    ["stat_ok"] = n >= target
                });
            }
            case "connect":
                // 远程触发自动连接（示波器+信号源+ESP 并行扫描）——重启后不必手动点【自动连接】
                await AutoConnectAllAsync();
                return BuildStatus(new JsonObject { ["connected"] = _scope?.IsConnected == true && _dg?.IsOpen == true });

            case "save":
            {
                var prefix = cmd["prefix"]?.GetValue<string>() ?? "";
                var dir = cmd["directory"]?.GetValue<string>() ?? "";
                var directory = ResolveRemoteSaveDirectory(dir, _settings.SaveDirectory);
                if (string.IsNullOrWhiteSpace(prefix))
                {
                    prefix = await OnUiAsync(BuildPrefix);
                    await OnUiAsync(() => SavePrefixBox.Text = prefix);
                }
                await SaveToPrefixCoreAsync(prefix, cmd["waveform"]?.GetValue<bool>() ?? true, directory);
                break;
            }
            case "self_cal":
            {
                if (!await OnUiAsync(() => SelfCalAllowCheck.IsChecked == true))
                    throw new InvalidOperationException("自校正未允许");
                // SW-14: 远程协议仍按"秒"传（mobile.html 不动），默认值取分钟字段并显式换算成秒。
                await SelfCalCoreAsync(cmd["wait_seconds"]?.GetValue<int>() ?? (_settings.SelfCalTimeoutMinutes * 60));
                break;
            }
            default:
                throw new InvalidOperationException("未知命令: " + action);
        }
        return BuildStatus(new JsonObject());
    }

    private JsonObject BuildStatus(JsonObject? extra)
    {
        return GetRemoteStatusSnapshot(extra);
    }

    private JsonObject GetRemoteStatusSnapshot(JsonObject? extra = null)
    {
        JsonObject obj;
        DateTimeOffset capturedAtUtc;
        string? error;
        lock (_remoteStatusSync)
        {
            obj = _remoteStatusSnapshot?.DeepClone().AsObject() ?? new JsonObject();
            capturedAtUtc = _remoteStatusCapturedAtUtc;
            error = _remoteStatusError;
        }

        if (!obj.ContainsKey("scope_connected"))
        {
            var scope = _scope;
            var dg = _dg;
            obj["scope_connected"] = scope?.IsConnected == true;
            obj["dg_connected"] = dg?.IsOpen == true;
            obj["device_text"] = $"示波器: {(scope?.IsConnected == true ? scope.Host : "未连接")}   信号源: {(dg?.IsOpen == true ? "在线" : "未连接")}";
            obj["remote_url"] = _remote?.IsRunning == true ? _remote.Url + "/mobile" : "远程服务未启动";
        }

        var now = DateTimeOffset.UtcNow;
        var hasSnapshot = capturedAtUtc != default;
        var age = hasSnapshot ? now - capturedAtUtc : TimeSpan.Zero;
        obj["snapshot_time"] = hasSnapshot ? capturedAtUtc.ToString("O", CultureInfo.InvariantCulture) : null;
        obj["snapshot_age_ms"] = hasSnapshot ? (long)Math.Max(0, age.TotalMilliseconds) : null;
        obj["snapshot_stale"] = !hasSnapshot || age > RemoteStatusStaleAfter;
        if (error != null)
            obj["snapshot_error"] = error;

        if (extra != null)
            foreach (var kv in extra)
                obj[kv.Key] = kv.Value?.DeepClone();
        return obj;
    }

    private async Task SelfCalCoreAsync(int waitSeconds)
    {
        // P1-1：远程 self_cal 与 UI 共用同一策略：防重入 + 分钟/秒钳位 + OnUiAsync 刷新状态。
        if (!TryBeginSelfCal(out var busyError))
            throw new InvalidOperationException(busyError);
        try
        {
            var scope = RequireScope();
            // SW-14: 这里形参是"秒"（远程命令的口径），界面/持久化用"分钟"；统一钳到 1~600 分钟后换算。
            var waitMinutes = (int)Math.Clamp(Math.Ceiling(waitSeconds / 60.0), SelfCalMinMinutes, SelfCalMaxMinutes);
            var wait = TimeSpan.FromMinutes(waitMinutes);
            var snapshot = await SnapshotAsync();
            await OnUiAsync(() => SelfCalStatusText.Text = "自校正中…");
            Log("自校正: 发送面板按键 UTILITY → 系统 → 自校正 → 开始");
            await Task.Run(() =>
            {
                for (int i = 0; i < 3; i++)
                {
                    scope.Write(":SYST:KEY:PRESs BACK");
                    Thread.Sleep(200);
                }
                scope.Write(":SYST:KEY:PRESs UTILity");
                Thread.Sleep(1200);
                scope.Write(":SYST:KEY:PRESs F6");
                Thread.Sleep(1200);
                scope.Write(":SYST:KEY:PRESs F7");
                Thread.Sleep(1500);
                scope.Write(":SYST:KEY:PRESs F1");
            });
            Log($"自校正运行中，静默轮询等待（最长 {waitMinutes} 分钟）。期间请勿操作仪器。");
            // 校准期间 TRIG:STAT? 超时、*IDN? 正常；TRIG:STAT 恢复响应 = 完成
            var deadline = DateTime.UtcNow + wait;
            bool done = false;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(20000);
                try
                {
                    var r = await Task.Run(() => scope.Query(":TRIG:STAT?", 6000));
                    if (!string.IsNullOrWhiteSpace(r))
                    {
                        done = true;
                        Log("自校正: TRIG:STAT 恢复响应（" + r.Trim() + "），校准结束");
                        break;
                    }
                }
                catch
                {
                    // 校准期间超时是预期行为，继续等待
                }
            }
            if (!done)
            {
                await OnUiAsync(() => SelfCalStatusText.Text = "自校正超时");
                Log("自校正超时，请检查示波器屏幕上的进度");
                throw new TimeoutException("自校正超过 " + waitMinutes + " 分钟未完成");
            }
            await Task.Run(() =>
            {
                scope.Write(":SYST:KEY:PRESs F2");
                Thread.Sleep(600);
                scope.Write(":SYST:KEY:PRESs BACK");
            });
            await RestoreAsync(snapshot);
            await OnUiAsync(() => SelfCalStatusText.Text = "自校正完成，设置已恢复");
            Log("自校正完成，设置已恢复");
            try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
            try { Console.Beep(1200, 300); } catch { }
        }
        catch
        {
            await OnUiAsync(() => SelfCalStatusText.Text = "自校正失败");
            throw;
        }
        finally
        {
            lock (_selfCalSync) _selfCalRunning = false;
        }
    }
}

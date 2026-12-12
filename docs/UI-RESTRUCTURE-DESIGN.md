# 界面结构重构设计（卡片拆分 · 洞洞板栅格 · 自动换算 · 按字数定宽）

- 基线：`D:\Libraries\Projects\ScopeWorkbench` @ `3e3c2ae`（.NET 8 / WPF / SDK 风格 csproj，无显式 Page 列表，新增 `Views/**` 会自动编译进项目）
- 性质：只读分析 + 设计契约，**本文不含方法体实现**，工程师按契约落地
- 作者：架构师（高见远）｜ 交付物：本文件 + `docs/class-diagram.mermaid` + `docs/sequence-diagram.mermaid`
- **状态（2026-12-12 回填）：本计划已全部落地**，最终 HEAD 见 `docs/HANDOVER.md`。文中 §6/§7 写作时用的是未来时，**保留原文作为契约依据不做改写**，实际交付与决议结果分别回填在 §6 开头和 §7 末尾；目录也用了设计时命名的 `Views/Cards`，落地时改为 `Controls/Cards`。

---

## 0. 结论与建议（先看这段）

| 问题 | 结论 |
|---|---|
| 13 张卡一次拆完？ | **不现实。** 需搬 ~950 行 XAML（12k 字）+ ~900 行动态行代码，单次 diff 会超 3000 行，无法 review、无法按卡回滚。 |
| 最小可行第一步 | **① 样式上移（0.5 人日，零行为变化）→ ② 日志卡 + 自校正卡两个样板（0.4 人日）**。这两步就能证明整套契约（DP + 事件 + 方法 + 栅格）可跑通。 |
| 拆分顺序原则 | 按 **"外部引用方法数"** 升序（=耦合度），不按视觉位置。运行日志/自校正/手机控制 → 采样/光标/保存/方案组 → 时基/信号源 → 触发 → 通道表/测量。**设备连接不拆**（见 A.4）。 |
| 最大的坑（必须先解决） | 13 张卡全部在用 `{StaticResource CardHeaderTitle / Label / Chip / PrimaryButton …}`，这些样式现在定义在 **`MainWindow.xaml` 的 `<Window.Resources>`（L17–L559，543 行）**。`UserControl` 的 XAML 在解析期看不到 Window 级资源 → **直接剪切会 XAML 加载异常**。必须先做 Batch 0。 |
| 栅格基准 | **U = 8 px**，卡片外框宽/高一律 `ceil(x/U)*U`，间距 = 2U(16)，卡片内边距 12（=3U/2，两侧合计 3U）。 |
| 换算方向 | **只做"向上 + 极小值向下"，且必须过三道守门**（无损 / 不多字 / |值|∈[1,1000)）。用户口述的"个位数是 0 且无小数"单独用会产出 `110 mV → 0.11 V` 这种反效果，必须补守门。 |
| 换算与 `Text` 的关系（铁律） | **`Text` 永远不变**（基准单位值），只改 `Unit` + 显示字符串。任何"换算时改 Text"的实现都会导致方案/SCPI 静默错值。 |
| 定宽 | 一律 **Measure 实测**（`FormattedText`），不算字符数；算出的宽度是**派生值，不进令牌**；令牌只放字体/内边距/箭头槽位。 |
| 总工作量 | **15–18 工程师人日**（单人约 3.5 周；含上机回归 2 天）。今天可交付：Batch 0 + 2 张样板卡 ≈ 0.9 人日。 |

---

## 1. 现场事实核查（设计依据，全部带行号）

### 1.1 13 张卡档案（实测）

> **行号基准说明（重要）**：下表行号取自**当前工作区**的 `MainWindow.xaml`（1527 行）。工作区在 `3e3c2ae` 之上还有未提交改动（`MainWindow.xaml` 95 行、`DesignTokens.xaml` 22 行 diff），`git show HEAD:MainWindow.xaml` 是 1534 行 → **行号与 HEAD 最多差 ~9 行**。
> 因此**搬代码时一律按"卡头文字 / `x:Name`"定位，不要按行号**；行号只用于估算体量与切分顺序。


`x:Name` 数 / 事件接线数 / 引用本卡控件的外部方法数（外部方法 = 不属于本卡职责、需要跨卡读写的方法；该列为**估算，±3**，用于排序而非精确统计）。

| # | 卡片 | XAML 行区间 | 行数 | x:Name | 事件接线 | 外部方法引用 | 内部代码量 | 拆分级 |
|---|---|---|---|---|---|---|---|---|
| 1 | 通道 / 数学通道 | 640–695 | 56 | 9 | 4 | 9（含 `_chanRows` 遍历） | **~780 行** | ★★★★ |
| 2 | 时基 | 705–760 | 56 | 6 | 4 | **11** | ~120 | ★★★ |
| 3 | 采样 | 762–818 | 57 | 5 | 2 | 7 | ~80 | ★★ |
| 4 | 光标（默认 Collapsed） | 821–890 | 70 | 9 | 2 | 2 | ~70 | ★（低风险、零收益） |
| 5 | 触发与复位捕获 | 894–1034 | 141 | **16** | 8 | **≈22** | ~330 | ★★★★ |
| 6 | 设备连接（Border，非 GroupBox） | 1036–1116 | 81 | 11 | 6 | **20+** | ~450 | **不拆** |
| 6b | 设备详情 Popup | 1119–1145 | 27 | 3 | 2 | 2 | — | 随 #6 |
| 7 | 运行日志 | 1146–1163 | 18 | 1 | 0 | 1（`Log()` 96 个调用点） | 0 | ★（最佳样板） |
| 8 | 方案组 | 1169–1204 | 36 | 2 | 5 | ≈6 | ~300 | ★★ |
| 9 | 信号发生器 | 1206–1276 | 71 | 8 | 3 | **10** + 构造函数 8 处 `+=` | ~260 | ★★★ |
| 10 | 测量 / DVM / MATH1 | 1278–1405 | **128** | 12 | **13** | 12 | **~560** | ★★★★ |
| 11 | 保存 | 1407–1452 | 46 | 3 | 5 | ≈12 | ~230 | ★★★ |
| 12 | 自校正 | 1454–1491 | 38 | 3 | 1 | 3 | ~95 | ★（样板 A） |
| 13 | 手机控制 | 1493–1520 | 28 | 2 | 3 | 6 | ~40 | ★（样板 B） |
| — | 顶栏（4 个状态 chip + 自动连接） | 560–624 | 65 | 9 | 1 | — | — | 不动 |

合计：XAML 卡片区 ~825 行（MainWindow.xaml 共 1527 行），**59 处 XAML 事件接线 / 55 个唯一处理器**，另加构造函数里 **17 处 `+=` 跨卡联动**。

### 1.2 三个必须先处理的硬约束

**约束 1（阻断级）：样式作用域。**
`MainWindow.xaml` L17–L559 是 `<Window.Resources>`，内含 Palette（约 20 个 Brush）、Typography、`GroupBox` 模板、`TextBox`/`ComboBox`/`CheckBox`/`Button` 模板、`Chip`/`ChipDot`/`ChipText`/`HeaderChip`/`RowStatusChip`/`CardHeaderTitle`/`CardTitle`/`Label`/`Meta`/`Mono`/`StatusLine`/`TinyBox`/`PrimaryButton`/`GhostButton`/`GoodButton`/`WarnButton`/`DangerOutlineButton`/`RowDetailButton` 等。
`Views/Cards/XxxCard.xaml` 里的 `{StaticResource …}` 在解析期**沿解析栈向上找，找不到 Window.Resources**（UserControl 是独立解析的树），会抛 `XamlParseException`。**Batch 0 必须先把这批样式搬到 `Themes/` 并在 `App.xaml` Merge。**

**约束 2：`UiHelpers.ApplyTo(this, …)` 全树扫描（SW-32）。**
`ApplyUiSettings`（`MainWindow.xaml.cs:995`）对整棵视觉树里的每个 `ComboBox` 调 `AutoSizeCombo`，它会：①`HorizontalAlignment==Stretch` 直接 return（现有 Stretch 用法被静默跳过，宽度回到 XAML 硬编码值）；②无条件 `cb.Width = w`（**覆盖显式 `Width`**，如 `BatchBw Width="50"`）。
新定宽方案必须接管这个入口，否则"改了不生效"会再次发生。

**约束 3：`NumberUnitBox.SyncTotalWidth` 自锁（SW-24）。**
`NumberUnitBox.xaml.cs:73-79` 首次写 `Width`（本地值），此后 `ReadLocalValue(WidthProperty) != UnsetValue` 恒真 → 第二次起永远 `return`。且 `NumberBox.MinWidth` 绑的是 `NumberWidth` 而非 `Width`。新的"5 字符定宽"必须重写这条链路（第 5 节 D.2）。

---

## 2. Part A — 卡片拆分设计

### 2.1 目录与命名

```
Views/
  Cards/
    ChannelTableCard.xaml(.cs)      ← #1
    TimebaseCard.xaml(.cs)          ← #2
    AcquisitionCard.xaml(.cs)       ← #3
    CursorCard.xaml(.cs)            ← #4
    TriggerCaptureCard.xaml(.cs)    ← #5（内含 EspPulsePanel.xaml 子控件）
    EspPulsePanel.xaml(.cs)         ← #5 内部子块（触发卡 L960–1030，约 70 行）
    LogCard.xaml(.cs)               ← #7
    PresetCard.xaml(.cs)            ← #8
    GeneratorCard.xaml(.cs)         ← #9
    MeasureCard.xaml(.cs)           ← #10（建议再拆 3 张，见 A.6）
    SaveCard.xaml(.cs)              ← #11
    SelfCalCard.xaml(.cs)           ← #12
    RemoteCard.xaml(.cs)            ← #13
  Rows/
    ChanRowModel.cs + ChannelRowFactory.cs   ← 通道表动态行（先抽代码，后搬 XAML）
    MeasureRowModel.cs + MeasureRowFactory.cs
  Board/
    PegboardPanel.cs                ← 栅格容器（阶段 2）
Controls/
  CardFrame.cs                      ← 统一卡片外框（宽/高按 U 量化）
  Grid/web/TextMetrics.cs           ← 定宽度量（共用）
  UnitChain.cs                      ← 单位链与换算决策（纯逻辑，可单测）
Themes/
  Palette.xaml  Controls.xaml       ← 从 MainWindow.xaml L17–559 搬出（Batch 0）
```

命名空间：`ScopeWorkbench.Views.Cards`。csproj 用 SDK 默认通配，无需登记。

### 2.2 卡片对外契约（所有卡统一实现，这是拆分能成立的关键）

```csharp
public enum CardStatus { Idle, Pending, Writing, Ok, Fail }

public interface ICardSurface
{
    string CardTitle { get; }                                  // 卡头标题（栅格摆放/无障碍用）
    CardStatus Status { get; }                                  // 只读
    void SetStatus(string text, CardStatus status);             // 卡头 chip 的唯一写入口
    event EventHandler? ApplyRequested;                         // 用户点"下发"
    Task RefreshFromDeviceAsync(CancellationToken ct);          // 用户点"读回"
    JsonObject SnapshotForPreset();                             // 供方案保存（替代 CaptureCurrentAsPreset 的散装读取）
    void RestoreFromPreset(JsonObject src);                      // 供方案应用
}
```

> **这四条解决了 3 个历史问题**：`CaptureCurrentAsPreset`（L2265–2310）与 `ApplyPresetCoreAsync`（L2390–2490）现在直接读 8 个卡内控件；改成"遍历卡的 Snapshot/Restore"后，**以后新增一张卡不必再改方案代码**（也顺带修掉 SW-16 的"三套状态不同步"根因）。

### 2.3 提取顺序（按外部引用方法数升序）+ 每卡执行清单

| 顺序 | 卡 | 新文件 | 搬走的 XAML | 卡内 `x:Name` | MainWindow 需改的调用点（方法名） | 预计 diff |
|---|---|---|---|---|---|---|
| 1 | 运行日志 | `LogCard` | 1146–1163 | `LogBox` | `Log()`（内部转发 `LogCard.Append`），构造函数 `LogBox.AddHandler(...)` 1 处 | ~40 行 |
| 2 | 自校正 | `SelfCalCard` | 1454–1491 | `SelfCalStatusText`, `SelfCalAllowCheck`, `SelfCalWaitBox` | `SelfCal_Click`(3 处)、`MainWindow_Loaded`(1)、`HandleRemoteCoreAsync`(1) | ~120 行 |
| 3 | 手机控制 | `RemoteCard` | 1493–1520 | `RemoteStatusText`, `RemoteUrlText` | `StartRemoteServer`(3)、`StopRemote_Click`、`CopyRemoteUrl_Click`、`UpdateHeader`(1)、`BuildStatus`(1) | ~110 行 |
| 4 | 采样 | `AcquisitionCard` | 762–818 | `AcqStatusText`, `AcqModeBox`, `MemoryDepthBox`, `AcqAvgBox`, `AcqInfoText` | `ApplyAcquisition_Click`、`ReadAcquisition_Click`、`PollScopeStatusAsync`、`RunStop_Click`、`CaptureCurrentAsPreset`、`ApplyPresetCoreAsync` | ~180 行 |
| 5 | 光标 | `CursorCard` | 821–890 | `CursorStatusText`, `CursorModeBox`, `CursorTypeBox`, `CursorSourceBox`, `CurAXBox…CurBYBox`, `CursorResultText` | `ApplyCursor_Click`、`ReadCursor_Click`（保持 Collapsed） | ~150 行 |
| 6 | 保存 | `SaveCard` | 1407–1452 | `SaveStatusText`, `SaveDirBox`, `SavePrefixBox` | `MainWindow_Loaded`、`BrowseSaveDir_Click`、`UpdatePrefix`、`PromptSavePrefix`、`SaveAll_Click`、`SaveScreenshot_Click`、`ShowWaveform_Click`、`HandleRemoteCoreAsync`、`BuildStatus` | ~230 行 |
| 7 | 方案组 | `PresetCard` | 1169–1204 | `PresetCountText`, `PresetSelectBox` | `RefreshPresetCombo`(7)、`SelectedPreset`、`MainWindow_Loaded` | ~200 行 |
| 8 | 信号发生器 | `GeneratorCard` | 1206–1276 | `GenStatusText`, `GenFreqBox…GenLowBox`, `GenOutputButton` | `ApplyGenerator_Click`、`GenOutputButton_Click`、`ReadDgStatusCoreAsync`、`DgLinkFromVppOffset`、`DgLinkFromHighLow`、`SyncFollowFreq`、`SyncEspFollowFreq`、`ApplyFollowAsync`、构造函数 8 处 `+=`、`CaptureCurrentAsPreset`、`ApplyPresetCoreAsync`、`BuildPrefix`、`SaveToPrefixCoreAsync` | ~380 行 |
| 9 | 时基 | `TimebaseCard` | 705–760 | `TimebaseStatusText`, `FreqBox`, `PeriodsBox`, `TimebaseBox`, `FollowDgFreqCheck`, `TimebaseResultText` | `AutoTimebase_Click`、`SetTimebase_Click`、`NudgeTimebase±_Click`、`SetTimebaseCoreAsync`、`NudgeTimebaseCoreAsync`、`ApplyFollowAsync`、`SyncFollowFreq`、`PollScopeStatusAsync`、`ReadScopeStatusCoreAsync`、`RunStop_Click`、`CaptureCurrentAsPreset`、`BuildPrefix`、`SaveToPrefixCoreAsync` | ~420 行 |
| 10 | 触发与复位捕获 | `TriggerCaptureCard` + `EspPulsePanel` | 894–1034 | 16 个（见 1.1） | `ApplyTrigger_Click`、`Single_Click`、`RunStop_Click`、`ResetCapture_Click`、`EspOutputToggled`、`EspBurst_Click`、`TestEsp_Click`、`UpdateRunStopUi`、`UpdateEspLevelUi`、`UpdateEspIntervalPreview`、`BuildEspPulseCommand`、`ParseEspIntervalOverrideMs`、`StartSingleWatcher`、`SyncEspFollowFreq`、`PollScopeStatusAsync`、`TryReconnectScopeAsync`、`ReadScopeStatusCoreAsync`、`ApplyTriggerCoreAsync`、`ApplyPresetCoreAsync`、`HandleRemoteCoreAsync` | ~600 行 |
| 11 | 通道表 | `ChannelTableCard` + `Rows/*` | 640–695 | 9 个 | 见 A.3（~780 行，需两步） | ~900 行 |
| 12 | 测量 | `MeasureCard`（建议拆 3） | 1278–1405 | 12 个 | 见 A.3（~560 行，需两步） | ~700 行 |
| — | 设备连接 | **不动** | — | — | — | 0 |

**加载直读顺序建议**：同一批内，先做"零动态行 + 零跨卡联动"的，后做"有跨卡联动"的。上表已按此排序。

### 2.4 提取模式（完整样板：`SelfCalCard`）

#### 2.4.1 XAML 骨架（`Views/Cards/SelfCalCard.xaml`）

```xml
<UserControl x:Class="ScopeWorkbench.Views.Cards.SelfCalCard"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:ctrl="clr-namespace:ScopeWorkbench.Controls"
             x:Name="Root">
  <!-- 统一外框：宽/高按 U 量化（Band 3 提供） -->
  <ctrl:CardFrame Title="自校正" MinGridRows="4">
    <ctrl:CardFrame.HeaderStatus>
      <Border Style="{StaticResource Chip}"><StackPanel Orientation="Horizontal">
        <Ellipse x:Name="StatusDot" Style="{StaticResource ChipDot}"/>
        <TextBlock x:Name="StatusText" Text="未执行" Style="{StaticResource ChipText}"/>
      </StackPanel></Border>
    </ctrl:CardFrame.HeaderStatus>

    <Grid>
      <Grid.ColumnDefinitions>
        <ColumnDefinition Width="Auto"/><ColumnDefinition Width="Auto"/>
        <ColumnDefinition Width="Auto"/><ColumnDefinition Width="*"/>
      </Grid.ColumnDefinitions>
      <CheckBox x:Name="AllowCheck" Content="允许" IsChecked="True"
                Checked="AllowCheck_Changed" Unchecked="AllowCheck_Changed"/>
      <TextBlock Grid.Column="1" Text="超时" Style="{StaticResource Label}" Margin="10,0,6,0"
                 ToolTip="校准实测约 17 分钟；期间仪器不响应状态查询"/>
      <ctrl:NumberUnitBox Grid.Column="2" x:Name="WaitBox"
                          Units="min,s" BaseUnit="min" Unit="min" Text="30"
                          ValueCommitted="WaitBox_ValueCommitted"/>
      <Button Grid.Column="3" x:Name="RunButton" Content="执行自校正"
              Style="{StaticResource WarnButton}" Click="RunButton_Click"
              MinWidth="{StaticResource W_ButtonMd}" HorizontalAlignment="Right"/>
    </Grid>
    <TextBlock Text="须先关闭全部通道 · 实测约 17 分钟 · 期间勿操作仪器"
               Style="{StaticResource Meta}" Margin="0,10,0,0"/>
  </ctrl:CardFrame>
</UserControl>
```

#### 2.4.2 对外 API（`SelfCalCard.xaml.cs`，只给签名与契约）

```csharp
public partial class SelfCalCard : UserControl, ICardSurface
{
    // ── ① 依赖属性（DP，双向）──
    public double TimeoutMinutes { get; set; }     // = WaitBox.Value()，基准单位 min；默认 30
    public bool   AllowExecute   { get; set; }     // = AllowCheck.IsChecked，默认 true
    public bool   IsRunning      { get; set; }     // 只读计算：IsRunning=true → RunButton.IsEnabled=false

    // ── ② 事件（卡只发意图，不碰设备）──
    public event EventHandler<double>? ExecuteRequested;   // 参数 = 超时分钟（已 ceil 并夹到 1..600）
    public event EventHandler<double>? TimeoutChanged;

    // ── ③ 方法（由父级驱动 UI 状态）──
    public void SetStatus(string text, CardStatus status);          // 卡头 chip
    public void SetProgress(TimeSpan elapsed, TimeSpan total);      // 进度区（FB1：04:12 / 17:00 · 剩余 12:48）
    public void SetRunning(bool running, Action? onCancel = null);  // 执行期把卡换成进度区 + 【中止】

    // ── ④ 契约（ICardSurface）──
    public string CardTitle => "自校正";
    public CardStatus Status { get; }
    public event EventHandler? ApplyRequested;                      // 本卡无"下发"，恒不触发
    public Task RefreshFromDeviceAsync(CancellationToken ct);        // 恒完成（自校正无回读）
    public JsonObject SnapshotForPreset();                           // {"timeoutMinutes":n}
    public void RestoreFromPreset(JsonObject src);
}
```

**卡内禁止出现**：`_scope`、`_dg`、`_settings`、`Log()`、`MessageBox`。确认对话框由父级做（保持 `SelfCal_Click` 现有文案不变）。

#### 2.4.3 MainWindow 侧接线（3 行）

```csharp
// ① XAML：<cards:SelfCalCard x:Name="SelfCal" ExecuteRequested="SelfCal_ExecuteRequested"/>
// ② 构造函数：
SelfCal.ExecuteRequested += (_, minutes) => Fire(() => RunSelfCalAsync(minutes), "自校正");
// ③ 原 SelfCal_Click 里的 UI 反馈全部改为：
//    SelfCal.SetRunning(true); SelfCal.SetStatus("进行中", CardStatus.Writing);  → 完成后 SetRunning(false)
```

原来的 `_selfCalRunning` 标志、`SnapshotAsync()`、17 分钟等待循环 **留在 MainWindow**（它们要 `RequireScope()`），只把 UI 部分交还卡片。这是"卡发意图、窗口做编排"的分界线。

### 2.5 难点卡（通道表 / 测量项）：两步走，且必须"先代码后 XAML"

**结论：不能一次搬走，分两步；动态行构建代码最终进卡，但第一步先把它从 MainWindow 里"抽成独立文件"，第二步再随卡走。**

理由（数字）：通道表的相关代码 ≈ **780 行**（`ChanRow` 1001–1024、`MakeNum/MakeCombo/StretchCtl/MakeField/MakeName/MakeChip` 1119–1212、`BuildChRow` 1213–1281、`BuildMathRow` 1282–1352、`ApplyMathRowAsync` 1433–1477、`ApplyAllChannels_Click` 1478–1498、`OverwriteChannels_Click` 1506–1624、`MarkChannelPending/UpdatePendingCount/UpdateChannelSummaries` 1625–1682、`ApplyChannelCoreAsync` 1683–1828、`ApplyFollowAsync` 的一部分）。测量卡 ≈ **560 行**（`MeasureRowUi` 2995、`AddMeasureItemRow` 3005–3094、`MoveMeasureRowAt` 3161、`LoadMeasureRows` 3287、`RefreshMeasurePresetCombo` 3249、统计 2890–2994、DVM/计数器 3343–3390）。这些代码**同时**牵动 SCPI 下发与 UI，一次搬动等于同时改布局和时序。

**第一步（可独立发布，纯代码移动，不改布局）**
1. 把 `ChanRow` + 6 个 `MakeXxx` helper 移到 `Views/Rows/ChannelRowFactory.cs`（`internal sealed class`），MainWindow 只留调用。
2. 把 `MeasureRowUi` + `AddMeasureItemRow/MoveMeasureRowAt` 移到 `Views/Rows/MeasureRowFactory.cs`。
3. **保留 `ChannelRowsPanel` / `MeasureItemsPanel` 仍在 MainWindow.xaml 里**（此时还没拆卡），工厂通过 `Panel host` 参数注入。
4. 验收：功能零变化，diff 只有 `git mv` 语义的移动 + `using`。

**第二步（拆卡）**
5. `ChannelTableCard.xaml` 拿走 640–695 的 **外壳**（卡头 + 批量条 + 4 个按钮 + 一个 `<StackPanel x:Name="RowsHost"/>` 占位）。
6. `ChannelRowFactory` 整体搬进卡（`internal`，卡外不可见）；卡把"行集合"以只读视图暴露：`IReadOnlyList<ChanRowModel> Rows`。
7. `ApplyChannelCoreAsync` / `ApplyMathRowAsync` **留在 MainWindow 或迁到 `ScopeOperations`（M1）**——卡只发 `ApplyRequested`（带 `Rows` 快照）。
8. `ApplyFollowAsync`（跨卡联动）改由 **`FollowSourceCoordinator`**（见 A.7）驱动，卡只暴露 `Task ApplyScalesAsync(double vPerDiv)`。

**测量卡同理** + 一个额外建议：它现在 128 行 XAML 塞了 5 个功能（IA4 审计已提），拆卡正好顺手拆成 `MeasureCard`（测量方案+测量项+统计）/ `DvmCounterCard` / `ScpiConsoleCard` 三张。**这是产品可见的分组变化，需产品经理签字后执行**；不签就保持一张卡。

### 2.6 明确"不搬"的东西 + 理由

| 不搬 | 理由（技术，不是偏好） |
|---|---|
| **设备连接卡（L1036–1116）+ 设备详情 Popup（1119–1145）** | ① 它拥有**设备会话生命周期**：`_scope`/`_dg` 的创建替换（`MainWindow:432,561,592,625`）、自动重连节流 `_lastReconnectTry`/`_reconnectFailCount`、`_scopeOfflineNotified`、`_espHost`/`_espOnline`；② `UpdateHeader()`（L458–490）**同时写**顶栏 4 个 chip 和本卡 4 个控件，是双向的；③ `AutoConnect` 与 `MainWindow_Loaded` 的启动顺序耦合。强行拆出等于提前做 M1 的设备分层——建议**与 M1 `IScopeIo`/`DeviceSessionService` 一起抽**，不要在这轮里单干。 |
| **顶栏（L560–624）** | 只有 65 行，承载 4 个全局状态 + 主连接按钮，是 `UpdateHeader` 的写入端，拆它纯增加跳转。 |
| **`Log()` 方法本身** | 96 个调用点。日志**卡**搬走，`Log()` 留在 MainWindow 当门面（1 行转发）。这是"搬 UI、不搬调用点"的标准做法。 |
| **`Fire/FireCoreAsync`（L443–456）、`RunUiAsync`** | 跨卡基础设施，属于将来的 `BusyState`（审计 §4 结论 2），本轮不动。 |
| **`_chanRows` / `_measureRows` 集合字段** | 第一步先留在 MainWindow（工厂注入），第二步随卡走。 |

### 2.7 跨卡联动怎么处理（这是拆分真正的技术难点）

现状有 4 条隐式跨卡链路，全部集中在 `MainWindow` 构造函数与 3 个方法里：

| 链路 | 代码位置 | 涉及卡 |
|---|---|---|
| `GenFreqBox.TextChanged → SyncFollowFreq() + SyncEspFollowFreq()` | 构造函数 L89 | 信号源 → 时基 + 触发(ESP) |
| `GenVpp/Offset/High/Low .TextChanged/.UnitChanged → DgLinkFrom*` | 构造函数 L78–85（8 处） | 信号源内部（可进卡） |
| `BatchFollow.Checked → Fire(ApplyFollowAsync)`；`FollowDgFreqCheck.Checked → Fire(ApplyFollowAsync)` | 构造函数 L90–91 | 通道表 + 时基 + 信号源 |
| `ApplyFollowAsync`（L1030–1101）**同时读** `GenVppBox`、`GenFreqBox`、`BatchFollow`、`FollowDgFreqCheck`、`PeriodsBox`，**同时写** `TimebaseResultText`，**同时遍历** `_chanRows` | L1030 | 4 张卡 |

**方案：新增 `FollowSourceCoordinator`（放在 MainWindow 层，不进任何卡）**

```
输入事件：GeneratorCard.LevelChanged(vpp) / FrequencyChanged(hz)
          TimebaseCard.FollowToggled(on) / PeriodsChanged(n)
          ChannelTableCard.FollowToggled(on)
协调器：读三卡的"跟随开关"→ 若 on 且已连接 → 计算 NiceScaleForVpp / 周期时基
        → 调 ChannelTableCard.ApplyScalesAsync(scale)  （卡内只做 UI + 行值设置）
        → 调 TimebaseCard.SetSecondsAsync(seconds) + SetNote(text)
```
好处：`ApplyFollowAsync` 从"读 5 个控件"变成"读 3 个 DP"，卡与卡之间**没有直接引用**。这条协调器要在 **Batch 5（信号源+时基）之前** 建好，否则拆分顺序会被它卡死。

---

## 3. Part B — 洞洞板栅格规范（数字）

### 3.1 基准与量化

| 量 | 值 | 说明 |
|---|---|---|
| **栅格单位 `U`** | **8 px** | 令牌 `G_Unit = 8`。所有"洞"间距、卡片外框宽高都是 U 的整数倍。 |
| 半单位 `h` | 4 px | **只允许**用于内边距/图标间距，不允许用于卡片外框宽度。 |
| 卡片外框 | `W = ceil((content + 2*Padding + 2*Border) / U) * U` | `Padding=12`、`Border=1` → 加 26 后向上取 8 的倍数。外框必须是整数倍，**内部内容不必**。 |
| 卡片间距 `Gutter` | **16 (2U)** | 令牌 `G_Gutter`。取代现有 `CardMargin 0,0,0,12` / `CardMarginRight 0,0,8,12`（12 与 8 都不对齐 8）。 |
| 区块外边距 | 24 (3U) | 取代 `PageGrid Margin="20,8,20,12"`（20/12 不对齐）。 |
| 卡片内边距 | **12 保持** | 2×12=24=3U ✓ 已对齐，无需改（改令牌不动 XAML）。 |
| 卡片最小高度 | 声明式 `MinGridRows`（整数 U） | 例：日志 8(=64)/校验自动 15(=120)；自校正 4(=32)；手机 4。 |
| 禁止值 | 6 / 10 / 12.5 / 20 / 26 / 30 / 34 / 50 / 54 / 60 / 110 | 现有 `Space2=6`、`H_FieldSm=30`、`H_Button=34`、`W_ComboXs=63`、`BatchBw Width=50`、`MinWidth=76/88/104/112/120`、`Cur?XBox Width=54` 全部不在 8 的网格上 → 逐批替换为 8/16/24/32/40/48/56/64/72/80/88/96/104/112/120 中最近的 U 倍数。 |

**实现载体**：`Controls/CardFrame.cs`（`ContentControl`）在 `MeasureOverride` 里把 `DesiredSize` 向上取整到 U；`Padding`/`BorderThickness` 走样式。这样 **所有卡片自动对齐，XAML 里不必手抄数字**（也满足 D.4 的"禁止硬编码宽度"）。

### 3.2 容器选型（推荐：阶段 1 `WrapPanel` → 阶段 2 自写 `PegboardPanel`）

| 方案 | 对齐性 | 跨列 | 空间浪费 | 代码量 | 结论 |
|---|---|---|---|---|---|
| `WrapPanel` | 只要每卡宽/高都是 U 倍数、Gutter 是 U 倍数，则 x 与行起点**必然对齐 U** | ✗ 宽卡只能独占一行 | 中：宽卡（通道表 105U）会留下一行空档 | **0** | **阶段 1 用它**，先拿到 80% 效果 |
| `UniformGrid` | ✓ | ✗ 且强制等宽 | **大**：时基(34U) 与通道表(105U) 同宽 → 浪费 ≥40% | 0 | ✗ 不用 |
| 自写 `PegboardPanel` | ✓ | ✓ `ColumnSpan`/`RowSpan` | 小 | ~180 行（含 DP 变化重排、跨列、行带高度） | **阶段 2 再上**，用于"通道表跨 2 列 + 右侧竖排" |

**取舍建议**：先 `WrapPanel`（Batch 3），因为用户核心诉求是"卡片尺寸由内容决定 + 对齐"，`WrapPanel` 已满足；`ColumnSpan` 只有在确认"通道表必须和方案组并排"时才值得写。写 `PegboardPanel` 的触发条件：栅格实测出现连续 2 行以上单卡占行（浪费 >120px 宽）。

**建议的卡片跨列预算（估，落地时按实测 ±2U 校准）**：

| 卡 | 建议格数 k（×8px） | 像素 |
|---|---|---|
| 通道表 | 105U（跨 3 列） | 840 |
| 触发与复位 | 105U 或 60U | 840 / 480 |
| 测量 | 60U（跨 2 列） | 480 |
| 信号源 | 44U | 352 |
| 保存 | 40U | 320 |
| 自校正 | 40U | 320 |
| 时基 / 采样 / 手机 / 方案 | 34U | 272 |
| 日志 | 105U | 840 |

### 3.3 防"整页跳动"（内容变化 → 布局不动）

| 场景 | 现状 | 策略 |
|---|---|---|
| 卡头 chip 文字变长（`未连接`→`读取失败·超时`） | chip 在 `Width="*"` 列内靠右 → 已不影响布局 | 保持。**新增规则**：chip 文字 ≤ 6 字，长原因进 `ToolTip`（RD2 已要求） |
| 行内状态 chip 消失（5 个「未读取」灰 pill，RD2） | 在 `Auto` 列 → 消失会让行变短 | 给固定槽：`W_RowStatusSlot = 72`（9U），`Visibility="Hidden"`（**不要 Collapsed**），正常时 `Opacity=0`。视觉上"消失"，布局不动 |
| `AcqInfoText`/`TimebaseResultText`/`EspInfoText`/`DvmCounterText`/`StatResultText` 内容变长换行 | `TextWrapping="Wrap"` → 高度 1 行→2 行→3 行，整页下推 | ① `TextWrapping="NoWrap"` + `TextTrimming="CharacterEllipsis"` + `ToolTip` 全文；② 需要两行的给 `MinHeight = 32`（4U）并 `MaxHeight=32`；③ 绝不因为错误码新增一行 |
| 错误码出现（`Fail` + `-100`） | 现有实现往状态文字里拼字符串 → 长度溢出 | 状态词固定 4 字集合（`已同步/待下发/下发中/失败/超时`）；错误码只进 `ToolTip` |
| 动态行增删（CH/MATH ≤4+4、测量项 ≤10） | 卡片高度变化 | 卡片 `MinGridRows` 保底（通道表 26U=208，测量 30U=240）；行高固定 4U=32（含 3px 行间距）；行容器 `MaxHeight` + 内部 `ScrollViewer`（只在 >8 行时出现） |
| 批量条「跟随源」等勾选导致的重排 | `WrapPanel` 内元素增减 | 批量条改成**固定 2 行、每行固定列**的 `Grid`（不再 WrapPanel），消灭二级换行 |

原则写死一句话：**卡片外框尺寸只由"声明的 MinGridRows + 一次 ceil"决定，永远不由内容瞬时值决定。**

### 3.4 窗口变窄：换行与滚动

现状：`ScrollViewer HorizontalScrollBarVisibility="Disabled"`（L628）+ 左栏需 810px + 右栏 420 + 边距 40 → **低于 1280 必裁切**（AC1）。

改法（两条一起做才安全）：
1. `HorizontalScrollBarVisibility="Auto"`（兜底，宁可出现滚动条也不裁内容）。
2. 卡片 `MinWidth = 24U = 192`（不允许被压到无法阅读），`MaxWidth` 不设（由 `WrapPanel` 换行）。
3. **窗口宽度契约**：
   - ≥ 1600：通道表 105U + 侧栏 34U×2 同排；
   - 1280–1600：通道表独占一行，其余 2–3 列；
   - 1024–1280：全部单列（`MinWidth` 保持 1280 不变，此区间只用于极端 DPI 缩放）；
   - < 1024：不承诺（`MinWidth=1280` 已挡住）。
4. 纵向：`ScrollViewer` 保持 `VerticalScrollBarVisibility="Auto"`；**不要**做两栏各自滚动（审计 Q4 未定，暂按单页滚动）。

---

## 4. Part C — 自动换算的形式化规则

### 4.1 触发时机

| 时机 | 做不做 | 说明 |
|---|---|---|
| `NumberBox.LostFocus` | **做** | 主路径 |
| `NumberBox` 按 `Enter` | **做** | 提交 |
| `NumberBox.TextChanged` | **坚决不做** | 现有代码在 TextChanged 里就 `Format()` 回写（SW-26 根因：`1.2345678` 被截断、单位来回切漂移）。改为"编辑期原始字符串不动，提交时才算" |
| 用户手动切 `UnitBox` | **做**（保持现有语义） | 但必须从 **基准值** 重算（见 4.4），不能从显示串乘 factor |
| `SetBaseValue(preferredUnit)` 设备回读 | **不做** | 设备给的单位是权威口径，显示就按它。加 DP `AutoConvert="False"` 的临时抑制 |
| 程序赋值 `Text`（方案恢复） | **不做** | 同上，走 `preferredUnit` |

**新增 DP**：`CommitTrigger { LostFocus | Enter | Both }`（默认 `Both`）、`AutoConvert`（默认 `true`）、`Decimals`（默认 6）。

### 4.2 判据（可执行伪代码）

```
// 输入：baseValue（基准单位值，double，权威真值）、curUnit、units[]（单位表，已按 factor 升序）
// 输出：newUnit（= curUnit 表示不换算）

function PickUnit(baseValue, curUnit, units):
    if not isFinite(baseValue):                 return curUnit
    if baseValue == 0:                          return curUnit      // 0 不换算：0 mV↔0 V 无意义且会抖动
    if not IsDecadeChain(units, curUnit):        return curUnit      // 单位表不是 10^k 链（如 min,s）→ 不换算

    a   = abs(baseValue)
    cur = Factor(curUnit)
    // ① 目标档位：唯一单位 u，使 |baseValue/Factor(u)| ∈ [1, 1000)（IEEE 工程档）
    //    —— 这一步同时替掉了用户口述"个位数是 0"里想表达的"整齐"，并自动挡掉 999mV→0.999V
    cands = units where 1 <= |baseValue/Factor(u)| < 1000
    if cands is empty:                          return curUnit      // 超范围（<1e-9 或 >1e12 量级）
    // 若有多个（单位表不规则时），取 |log10(d)| 最接近 0 的
    best = argmin over cands of abs(log10(|baseValue/Factor(u)|))

    // ② 守门 1：无损。转成显示值后必须在 Decimals 位内精确
    d = baseValue / Factor(best)
    if not IsExact(d, Decimals):                return curUnit      // 例：1.2345678 mV 在任何单位下都不精确 → 不换

    // ③ 守门 2：不多字。换算后字符数必须 严格少 或 相等且方向向上
    lenNew = Len(Format(d)); lenCur = Len(Format(baseValue/Factor(curUnit)))
    if lenNew > lenCur:                         return curUnit
    if lenNew == lenCur and Rank(best) <= Rank(curUnit): return curUnit   // 等长时只允许"变大单位"

    // ④ 守门 3：不回退到更难读的量级（|d|<0.1 已被 ① 的 [1,1000) 挡掉，这里兜底）
    if abs(d) < 0.1 and Rank(best) < Rank(curUnit):  return curUnit

    return best
```

辅助定义：
- `Format(x)`：去掉尾零的最短表示；`abs(x) ∈ [1e-4, 1e7)` 用 `0.######`，否则 `G6`（沿用现有 `NumberUnitBox.Format`）。
- `IsExact(x, n)`：`|x*10^n − round(x*10^n)| < 1e-9`。
- `IsDecadeChain(units)`：任意两相邻单位的 factor 比值 ∈ {10^±3}（V/mV/uV、Hz/kHz/MHz 满足；min/s、deg/rad **不满足**）。
- `Rank`：单位在 factor 升序表中的索引。

**提交时的完整流程**

```
OnCommit():
    raw = NumberBox.Text
    shown = Parse(raw)                       // 失败 → 回滚到上次有效值 + 红边 + ToolTip（禁止静默写 0，SW-27）
    baseValue = shown * Factor(Unit)         // 只在这里做一次换算
    Text = Format(baseValue)                 // ← Text 从此是"基准值"（4.4 铁律）
    if AutoConvert:
        newUnit = PickUnit(baseValue, Unit, units)
        if newUnit != Unit:
            Unit = newUnit                   // 只改显示单位，不改 Text
            NumberBox.Text = Format(baseValue / Factor(newUnit))
    else:
        NumberBox.Text = Format(baseValue / Factor(Unit))
    raise ValueCommitted(baseValue, Unit)    // 卡内据此 MarkPending；不再有 TextChanged 风暴
```

### 4.3 用例表（判据必须逐条通过）

| 输入（当前单位） | baseValue | `[1,1000)` 目标 | 结果 | 结论 |
|---|---|---|---|---|
| `1110` mV | 1.11 | V → 1.11 | `1.11 V`（4 字 = 4 字，向上） | ✅ 换 |
| `1000` mV | 1.0 | V → 1 | `1 V`（1 < 4） | ✅ 换 |
| `999` mV | 0.999 | 无（0.999<1）→ 保持 mV | `999 mV` | ✅ 不换（守门①天然生效） |
| `1234` mV | 1.234 | V → 1.234 | 5 字 > 4 字 | ❌ 不换 |
| `1111` mV | 1.111 | V → 1.111 | 5 字 > 4 字 | ❌ 不换 |
| `1111.1111` mV | 1.1111111 | V → 不精确（>6 位） | 守门② | ❌ 不换 |
| `0.5` V | 0.5 | 无（0.5<1） | `0.5 V` | ✅ 不换（不做向下） |
| `0.0005` V | 5e-4 | mV→0.5（<1）；uV→500 ✓ | `500 uV`（3 < 6） | ✅ 向下换（极小值例外） |
| `0.000001` V | 1e-6 | uV → 1 | `1 uV` | ✅ 换 |
| `0.000000001` V | 1e-9 | 无（uV 下 0.001 <1） | `0.001 uV` | ✅ 不换 |
| `0` | 0 | — | `0`（单位不变） | ✅ 不换 |
| `-1110` mV | -1.11 | V → -1.11 | `-1.11 V` | ✅ 换（符号不计入长度比较） |
| `110` mV | 0.11 | 无（0.11<1） | `110 mV` | ✅ 不换 ← **这一条是用户原始判据会做错的地方** |
| `90` s（BaseUnit=min 表 `min,s`） | 1.5 min | 非 10^k 链 | `90 s` | ✅ 不换（保守） |
| `3540` s | 59 min | 非 10^k 链 | `3540 s` | ✅ 不换；设备回读时用 `preferredUnit` 显示 `59 min` |

### 4.4 与 `Text` / `Unit` / `Display` 的关系（**铁律，写进代码注释**）

| 概念 | 语义 | 换算时是否改变 |
|---|---|---|
| `Text` | **基准单位**下的值，权威真值，`Value()`/方案/SCPI 的唯一来源 | **绝不改变** |
| `Unit` | 当前**显示**单位 | **只有它变** |
| `NumberBox.Text` | 显示串 = `Text / Factor(Unit)` | 变 |
| `Display` | `NumberBox.Text + " " + Unit`，用于日志/文件名 | 变（这是它存在的意义） |

**为什么必须如此（不这样会静默出错）**：`CaptureCurrentAsPreset`（L2278…）用 `D(TimebaseBox, 0.05)` 读基准值、`TrigLevelBox.Value()` 读基准值、`SelfCalWaitBox.Value()` 返回分钟；SCPI 也用 `Value()`。一旦换算时改写 `Text`，会出现"界面显示 1.11 V，下发却是 1.11 mV"或"方案存了 1.11 但恢复成 1110"这种**无异常、无日志**的错值——比崩溃更难查。

**配套要求**：`NumberUnitBox` 增加真正的数值 DP `Value(double)`（审计 §7 已建议），让"基准值"成为第一等公民，`Text` 退化为显示用的字符串镜像。这条建议与 Batch 2 一起做，之后 `Value()` 变成 `Value` 属性读取，不再有解析失败静默为 0 的问题（SW-27）。

### 4.5 精度与"退回原单位"

- 显示小数位上限 **6**（`Decimals=6`），且**只在显示层截断**：`Text`（基准）保留完整 double，`ToolTip` 显示基准全值 `1.2345678`。
- **退回规则**（避免"换算后更难读"）：`lenNew > lenCur` 或 `lenNew == lenCur` 但单位没变大 → 退回原单位。这条在 4.2 里是守门②③，等价于"只有变短或等长且向上才换"。
- **不做"边打边换"**：编辑期文本框内容原样保留（含用户输入的 `1110.` 这种中间态），提交时才格式化。这是 SW-26 的修复点。
- 单位表里没有合适单位（如极大/极小量级）→ 保持原单位 + 用 `G6` 科学计数（`1e-9` 不变成 `0.000000001`）。

---

## 5. Part D — 按字数定宽的算法

### 5.1 ComboBox：用 `FormattedText`（不要数"字数"）

"字数"在中文/英文混排下没有意义（`上升沿 POS` = 3 个 CJK + 空格 + 3 个拉丁）。**直接度量**，`FormattedText` 与 `TextBlock.Measure` 等价，选 `FormattedText`（不需造控件、不需入视觉树、可复用；现有 `UiHelpers` 已用它）。

**公式**

```
W_combo = ceilToU( max_i FT(item_i, typeface, FontSize, dpi).WidthIncludingTrailingWhitespace
                   + PadL + PadR + ArrowSlot + Border*2 + SafetyMin )
约束：W_combo >= W_comboMin(=4U=32)，<= W_comboMax(=0 表示不限)
```

**常量（必须进令牌，不进派生值）**

| 常量 | 值 | 来源/说明 |
|---|---|---|
| `FontSize` | 13（`F_Combo`） | 现有 ComboBox 样式 `FontSize=13`；`ComboBoxItem` 也是 13 |
| `PadL+PadR` | **9 + 0 = 9** | 样式 `Padding="9,0"`（左,上,右,下） |
| `ArrowSlot` | **20** | 模板里 `toggle` 宽度预算（无箭头 ComboBox 时按 0 计，用 DP `ShowArrow` 区分） |
| `Border` | 2 | `BorderThickness=1` ×2 |
| `SafetyMin` | 2 | 抗 ClearType/DPI 舍入 |
| **合计 overhead** | **33** | 实测 `POS` 类 3 字项 ≈ 33+21 = 54 → 向上取 56(7U)；`上升沿 POS` ≈ 33+62=95 → 96(12U) |
| `dpi` | `VisualTreeHelper.GetDpi(cb).PixelsPerDip` | 100%/125%/150% 必须正确 |
| `typeface` | `new Typeface(cb.FontFamily, FontStyle, FontWeight, FontStretch)` | 用控件实际字体，不用 `SystemFonts` |
| `culture` | `CultureInfo.CurrentUICulture` | 与 `FormattedText` 构造一致 |

**执行时机**（修正现有 bug）
1. `Loaded` 之后（有 DPI，有模板）。
2. `Items` 变化（`Items.CurrentChanged` / 自定义 `SetItems` API 后）。
3. `FontFamily`/`FontSize` 变化。
4. `HorizontalAlignment == Stretch` → **不再直接 return**，而是：设 `MaxWidth = W_combo`（"最多长到文字那么宽"，不无限拉伸）。这修掉 SW-32 的"Stretch 短路导致宽度退回硬编码"。
5. 是否需要覆盖显式 `Width`：**默认覆盖**（新规范禁止硬编码宽度），例外用附加属性 `uix:AutoWidth.WidthMode="Off"` 关掉（仅限 `BatchBw` 这类历史遗留，Batch 1 内一并删除）。

**统一入口**：把 `UiHelpers.ApplyTo(全树扫描)` **废弃**，改为 `ui:AutoWidthBehavior` 附加属性挂在控件上（或样式 Setter 里挂），单控件自解析。理由：全树扫描有两个已知致命副作用（覆盖显式 Width、SetValue 盖掉 DP 绑定），且拆分后每张卡各自 `Loaded` 更清晰。`UiSettings` 里的 `ComboWidthMode/ComboExtraPadding/ComboMinWidth/ComboFixedWidth` 相应退役（保留 `FontSize/TextAlign/Height`）。

### 5.2 输入框 5 字符

**5 个什么字符**（最坏用例集，取最大值）：
```
M = { "88888",   // 5 位纯数字（最常见：10000 / 25000）
      "-8888",   // 负号 + 4 位
      "0.8888",  // 小数点 + 4 位（时基 0.0005 这类的前缀）
      "0.000" }  // 全零 + 小数点
W_text = max( FT(m).WidthIncludingTrailingWhitespace for m in M )
```
> 为什么不信"5 个字"：`Typography.NumeralAlignment="Tabular"` 下数字等宽，但 `.`、`,`、`-` 比数字窄，`88888` 仍是最坏情况；列出集合是为了**可执行验证**而不是猜。

**总宽**
```
W_input = ceilToU( W_text + TextBoxChrome )
TextBoxChrome = PaddingL + PaddingR + Border*2 + CaretPad
              = 10 + 10 + 2 + 2 = 24        // 样式 Padding="10,0"；聚焦态改 9,0 + Border 2 → 18+4=22，取 24 保守
实测（Segoe UI 13.5, 100% DPI）：FT("88888") ≈ 37.6 → 37.6+24 = 61.6 → ceil8 = 64
```
**结论：`W_Input5 = 64`（= 8U）**，恰好与现有令牌 `N_NumberW=64` 一致 → NumberUnitBox 的数字区直接复用，不需要新令牌。

**NumberUnitBox 侧改造（修 SW-24）**
1. 删掉 `SyncTotalWidth()` 的"写 `Width`"逻辑与 `Loaded += SyncTotalWidth`。
2. 改为 `MeasureOverride`：`desired.Width = NumberTextWidth(5 字符) + gap(5) + UnitWidth(实测最长单位)`，不再碰 `Width` DP。
3. `NumberBox.MinWidth` 绑定改掉（绑 `MinWidth` 会与 `MeasureOverride` 打架）→ 数字区用 `Width = NumberTextWidth`，单位区用 `MeasuredUnitWidth`。
4. `UnitWidth` 归一：`max(FT("V/div"), FT("kHz"), FT("min")) + 单位框 Padding(4+2) + Arrow(20) + Border(2)` → 约 **40（5U）**。现有令牌 `N_UnitW=26` 偏小（`kHz` 会被截断），改为 40。

### 5.3 与 `DesignTokens` 的边界（明确划线）

| 类别 | 进令牌？ | 例子 |
|---|---|---|
| **常量**（与内容无关、不随语言/字体变） | ✅ 进 | `G_Unit=8`、`G_Gutter=16`、`CardPadding=12`、`H_Field=32`、`F_Combo=13`、`PadL=9`、`ArrowSlot=20`、`Border=1`、`TextChrome=24`、`W_Input5=64`(可算但稳定，作校验基准) |
| **派生值**（随选项文字/字体/DPI 变） | ❌ **不进** | 任何 `W = f(items)` 的 ComboBox 宽度；`NumberUnitBox` 的总宽；卡片外框宽 |
| **运行时计算结果** | ❌ 不进 | `CardFrame` 的 `ceil` 结果；`PegboardPanel` 的行带高度 |

**一句话规则**：令牌里出现的数字必须满足"删掉所有 XAML 文字后仍然成立"。`"上升沿 POS"` 的宽度显然不满足 → 不进令牌。

**新增/修改令牌清单**（Batch 1+3）：
```
新增： G_Unit=8  G_Gutter=16  G_PageMargin=24  G_CardMinW=192  G_RowStatusSlot=72
       H_Input5U / W_Input5=64   N_UnitW: 26→40   W_ComboArrowSlot=20  TextBoxChrome=24
修改： Space2: 6→8（并入 Space3）；H_FieldSm: 30→32；H_Button: 34→32；W_ComboXs: 63→56
删除： W_ComboSm/W_ComboMd/W_ComboLg/W_InputSm/W_InputMd/W_InputLg/W_RowNumber/W_RowCombo
       （这些正是"硬编码宽度"的令牌化版本，与"按字数定宽"直接冲突，必须死）
```

### 5.4 系统性禁止硬编码宽度（可执行检查）

**规则 R-A（XAML）**：`Views/**/*.xaml` 与 `MainWindow.xaml` 中不允许出现数字字面量的
`Width|MinWidth|MaxWidth|Height|MinHeight|MaxHeight`，也不允许多段数字 `Margin|Padding`。
基线实测：`MainWindow.xaml` 现有 **79 个 `Width="数字"`、46 个 `MinWidth=`、5 个 `MaxWidth=`、17 个 `Height=`、148 个 `Margin="数字"`** → 全部要清。

**规则 R-B（C#）**：不允许 `\.Width\s*=\s*\d`、`new Thickness(\d`、`Width = \d+`。
基线：`BuildChRow` 里 `del.Width = 30`、`grid` 里 `new Thickness(0,3,0,3)` 等，随行工厂迁移一并清除，改 `UiTokens.D(...)`。

**规则 R-C（白名单）**：`tools/width-allowlist.txt`，每行 `文件:匹配串 #理由`，且**必须带理由**（例如 `Themes/DesignTokens.xaml:W_Input5=64 #实测基准`）。任何新增白名单行需在 PR 里说明。

**落地方式（三选一，建议全上，成本极低）**
```powershell
# tools/check-widths.ps1 核心（CI / pre-commit 都能跑）
$hit = Select-String -Path (Get-ChildItem -Recurse -Include *.xaml,*.cs) `
        -Pattern '(Width|MinWidth|MaxWidth|Height|MinHeight|MaxHeight)="\d',
                  '\.Width\s*=\s*\d', 'new Thickness\(\s*\d' |
       Where-Object { (Get-Content tools/width-allowlist.txt) -notcontains "$($_.Filename):$($_.Line.Trim())" }
if ($hit) { $hit | ForEach-Object { Write-Error "$($_.Path):$($_.LineNumber)" }; exit 1 }
```
1. **pre-commit / CI 步骤**：上面这条，零依赖，退出码非 0 即失败。
2. **运行时断言（Debug only）**：`CardFrame` 在 `ArrangeOverride` 里 `Debug.Assert(ActualWidth % 8 == 0)`；`App` 里挂一个调试钩子，枚举所有 `Tag="Card"` 的元素做同样断言 → 一旦有人写死宽度，跑一次就暴露。
3. **评审清单**：PR 模板加一条"未新增数字宽度（或已加白名单理由）"。

---

## 6. Part E — 分批落地计划

> **状态回填（2026-12-12）：下表计划已全部执行完毕，但实际执行路径与计划不同，以这里为准。**
>
> | 批次 | 计划 | 实际 |
> |---|---|---|
> | B0 样式上移 | 拆 `Themes/Palette.xaml` + `Themes/Controls.xaml` | ✅ `21a9732` |
> | B1 按内容定宽 | `TextMetrics` + `AutoWidth` + 清硬编码宽度 | ✅ `26c21b5`（`UiSettings.ComboWidthMode` 已彻底退役，代码中已无该字段） |
> | B2 自动换算 | `UnitChain` + 单位不变式 | ✅ `5794cfa`（批量条按用户要求关闭自动换算，见 §4.5） |
> | B3 卡片外框 + 栅格 | `CardFrame` ceil8 + 顶栏栅格开关 | ✅ `ffab9d4` 定稿；`2774901` 采样卡用户手改；`b463e61` 栅格开关 |
> | B4 拆分样板 | 先拆 3–4 张低耦合卡试模式 | ✅ 改为「首适装箱先行」`f2cdec6`，再六批拆完 13 卡 `0ad000d`–`9236ec8`，行 XAML 追加 `78decac` |
> | B5 中耦合 6 卡 | 需先建 `FollowSourceCoordinator` 协调层 | ⚠️ **未建协调层**。改用「卡片纯视图 + MainWindow 同名转发属性（约 60 个）+ 事件统一在构造函数挂接」的迁移法，跨卡逻辑原地不动，`ApplyFollowAsync` 零改动即完成拆分 |
> | B6 难卡 | 先抽 `Rows/*` 代码再拆卡 | ✅ 动态行抽成 `Controls/Cards/ChannelRow.xaml` / `MathRow.xaml`（`78decac`），通道/测量卡同批拆完 |
> | 缓冲 | 上机回归、DPI 复核 | ⚠️ 未做全量真机回归（本轮纯 UI 改动，见 `HANDOVER.md` §7） |
>
> **拆分后还有 6 轮对齐修补**（用户逐轮截图验收）：`bf54633` 名称列共用部件 → `e6f0034` 字段列/状态 chip 对齐 → `c475f00` MATH 四控件平衡 → `4a73606` 批量栏改同构 Grid → `62f13b7` MATH 四控件收进带宽-探头区间 → `9e9a575` 下拉项居中 + 通道卡右侧空白。**教训：卡拆完后"列宽对齐"才是真正的工程量，计划里低估了这一块。**

| 批次 | 内容 | 文件 | diff 规模 | 工期 | 用户可见 | 验收标准（含手工步骤） | 风险 |
|---|---|---|---|---|---|---|---|
| **B0 样式上移** | 把 `MainWindow.xaml` L17–559 拆成 `Themes/Palette.xaml` + `Themes/Controls.xaml`，`App.xaml` 合并；`MainWindow.xaml` 只留页面结构 | MainWindow.xaml, App.xaml, Themes/*.xaml | −543 / +560 | **0.5 d** | 无（像素级不变） | ① `dotnet build` 0 error；② 启动后**逐屏与基线截图对比无差异**（重点：GroupBox 头、ComboBox 无箭头、按钮 4 态、chip）；③ `git diff --stat` 中 MainWindow.xaml 只减不增逻辑 | 中：模板里有 `x:Name`（`bd/PART_ContentHost/toggle/PART_Popup/root/veil/tick`），搬家时改名会静默丢主题；**逐字剪切，不改名** |
| **B1 定宽系统 + 5 字符** | `TextMetrics` 度量服务；`AutoWidthBehavior` 附加属性；清 79+46+17 个 XAML 宽度；`NumberUnitBox` 去掉自锁、改 `MeasureOverride`；退役 `UiSettings.ComboWidthMode` | Controls/TextMetrics.cs, AutoWidth.cs, NumberUnitBox.xaml(.cs), UiHelpers.cs, Themes/DesignTokens.xaml, Views/**.xaml, tools/check-widths.ps1 | ~±400 | **1.5 d** | ✅ 高（下拉不再截断/不再白占宽） | ① 所有下拉在正常情况下**不出现 `…` 截断**（逐卡点开约 15 处：通道行带宽/耦合/探头 ×4 行、批量条 3 个、采样模式/深度、触发源/边沿、方案、测量方案、DVM 源/模式、计数器源）；② 切换界面参数窗口字号 → 宽度跟着变；③ 125% DPI 下无截断；④ CI 检查脚本返回 0 | 中：`Stretch` 改 `MaxWidth` 后时基卡可能变窄 → 需同步看 B3；`BatchBw=50` 之类被覆盖 |
| **B2 自动换算** | `UnitChain`（纯逻辑）+ `NumberUnitBox` 提交时机/守门/`Value` DP；修 SW-25/26/27 | Controls/UnitChain.cs, NumberUnitBox.xaml(.cs) | ~±300 | **1.5 d** | ✅ 很高（用户直接提的需求） | 用例表（4.3）**逐条手测 15 项**；关键回归：① `TrigLevelBox` 输 1110 mV → 显示 `1.11 V`，但 `D(TrigLevelBox)` 仍是 `1.11`；② 存方案→重开→恢复，值不变；③ 自校正超时框 30 min 不被换算成 1800 s；④ 编辑中输 `1.2345678` 不被截断；⑤ 非法输入回滚不写 0 | 中高：**这条直接决定"下发值是否静默错"**，必须配"Text 前后逐字比对"的断言 |
| **B3 卡片外框 + 栅格** | `CardFrame`（`ceil` 到 U）+ `G_*` 令牌 + `Margin/Padding` 归 8 + `WrapPanel` 换掉双 `StackPanel` 列 + 横向滚动条 | Controls/CardFrame.cs, Themes/DesignTokens.xaml, MainWindow.xaml | ~±250 | **2 d** | ✅ 高（"卡片按内容定尺寸、对齐"） | ① 拖动窗口 1280↔1920，所有卡片**左右边缘仍在 8px 网格上**（用调试断言/截图画竖线比对）；② 卡片不再随窗口变宽而拉长（时基/采样卡宽度恒定）；③ 内容变化（未读取胶囊出现/消失、错误码出现）时**其他卡片位置不动**；④ 窗口 1280 时不出现内容裁切（横向滚动兜底） | 中：布局重排会暴露一批"靠拉伸凑出来"的排版（时基卡 3 列 Grid 1.25*/ * /Auto），需逐卡微调 |
| **B4 拆分样板（今天可交付）** | `LogCard` + `SelfCalCard` + `RemoteCard` + `Views/Cards` 目录 + `ICardSurface` | Views/Cards/*.xaml(.cs), MainWindow.xaml(.cs) | ±350 | **1.5 d** | 无（但**模式已验证**） | ① `dotnet build` 通过；② 日志照常滚动且不抢占页面滚动位置（原 `RequestBringIntoView` 抑制逻辑要搬进卡）；③ 自校正：勾选"允许"→ 输超时 → 执行 → chip 依次 未执行→自校正中→已完成；④ 手机：启动/停止/复制 URL 正常，顶栏"手机服务在线"同步 | 低 |
| **B5 中耦合 6 卡** | 采样/光标/保存/方案组/时基/信号源 + `FollowSourceCoordinator` | Views/Cards/*.xaml(.cs), Views/FollowSourceCoordinator.cs, MainWindow.xaml(.cs) | ±1200 | **4 d** | 部分（方案卡可用 Snapshot 聚合简化） | ① 「跟随源」全套：勾上 → 改信号源 Vpp → 通道挡位自动变；改频率 + 周期数 → 时基自动算；② 方案：存→改→恢复，8 个通道 + 时基 + 触发 + 信号源 + 测量项全回来；③ 保存：自动文件名、刷新名、截图/CSV 正常 | 中高：`ApplyFollowAsync` 拆解是这批量大风险点；先建协调器再动卡 |
| **B6 难卡** | 通道表 + 测量（先 `Rows/*` 抽代码，再拆卡） | Views/Rows/*.cs, Views/Cards/ChannelTableCard.*, MeasureCard.*, MainWindow.xaml(.cs) | ±1500 | **4 d** | 部分（测量卡可能按 IA4 拆 3 张） | ① 4 通道 + MATH1-4 增删、批量覆盖、应用改动、读取全部全绿；② MATH 下发后 3–6s 收敛状态正确；③ 10 个测量项增删/排序/下发/读回/统计全绿；④ DVM/计数器/SCPI 正常 | 高：动态行 + 异步时序 + 远程入口（`HandleRemoteCoreAsync` 也读这些控件），必须分两个小步提 |
| **缓冲** | 上机回归、DPI 复核、截图比对 | — | — | **2 d** | — | 全量手工 smoke（审计 §6 的 6 条链路） | — |

**合计：13.5 人日（+2 缓冲 = 15.5，保守取 15–18）。**

**"今天内可交付"的精确定义**
- 若还剩 **≥6 小时**：B0（0.5d）+ `LogCard`（0.15d）+ `SelfCalCard`（0.25d）≈ **0.9 人日**，可交付且可回滚（每卡独立 commit）。
- 若只剩 **≤3 小时**：只做 **B0**。理由：B0 是后续 12 张卡的**前置阻断项**，且它本身零行为变化、可机械验证（截图比对），是最划算的第一刀。

**为什么不在单次改动里拆完 13 张卡（直说）**
1. 单次 diff 会到 3000+ 行（~825 行 XAML + ~1800 行 code-behind 增删），超出人工 review 能力，等于"合并即上线"。
2. 13 张卡里有 4 条隐式跨卡链路（§2.7），必须先有 `FollowSourceCoordinator` 才能安全拆信号源/时基/通道表 —— 这不是搬文件，是新写协调层。
3. 通道表/测量的动态行代码与 SCPI 时序混在一起（SW-05 的 `foreach` 跨 `await` 坑就在 `OverwriteChannels_Click` L1360 区域），搬动时**极易把已修的时序坑重新踩掉**；分两小步能把"布局变化"和"代码位移"分离，出问题能定位到是哪一类。
4. 设备连接卡（26 个外部引用）本质上需要先做 M1 的设备分层，硬拆等于把两件事绑死。

---

## 7. 需要拍板的事项（阻塞后续批次）

| # | 事项 | 建议 | 阻塞 |
|---|---|---|---|
| 1 | 通道表右栏 `Visibility="Collapsed"` 的光标卡：拆还是删？ | **拆但保持 Collapsed**（零风险，顺手清代码） | B5 |
| 2 | 测量卡是否按 IA4 拆成 3 张（测量 / DVM·计数器 / SCPI） | 建议拆，但**需产品签字**（用户可见分组变化） | B6 |
| 3 | `min`/`s` 是否允许自动换算（本文取"不换算"） | 建议不换算（SW-14 三口径事故刚修完） | B2 |
| 4 | 卡片是否强制 `MinGridRows`（部分卡会有底部空白） | 建议强制，这是"不跳动"的前提 | B3 |
| 5 | 是否允许 `PegboardPanel`（跨列） | 建议**先不做**，`WrapPanel` 够用；出现 >120px 空档再上 | B3 之后 |
| 6 | 窗口 `MinWidth` 1280 是否维持（窄屏/分屏用户） | 维持（与 AC1 修复一致） | B3 |
| 7 | 是否同时退役 `UiSettings.ComboWidthMode` 等 4 个字段 | 建议退役（与"按字数定宽"冲突，双系统必复发 SW-32） | B1 |

### 7.1 决议结果（2026-12-12 回填）

| # | 最终决定 | 落地情况 |
|---|---|---|
| 1 | 拆，且**保持 Collapsed** | ✅ 已拆成 `Controls/Cards/CursorCard.xaml`，根 `GroupBox` 仍 `Visibility="Collapsed"`；设备连接卡那个「光标」入口因此仍是隐藏卡，未删 |
| 2 | **不拆**（维持单卡） | ✅ 测量 / DVM·计数器 / SCPI 三块仍在 `MeasureCard` 内，界面上是同一张「测量项」卡 |
| 3 | 不换算 | ✅ `min`/`s` 不参与自动换算；批量条（垂直/偏移等）整条关闭 `AutoConvert`，手调单位不会被悄悄改 |
| 4 | **不强制 `MinGridRows`** | ✅ 改为「卡由内容决定尺寸」，`CardFrame` 只做宽高 ceil8；「不跳动」靠内容定尺寸 + `WrapPanel` 首适装箱达成，未引入底部空白 |
| 5 | 不做 `PegboardPanel` | ✅ 仍是 `WrapPanel`；`Pegboard*` 命名留给顶栏栅格开关（8px 小线 + 64px 主线画刷） |
| 6 | 维持 `MinWidth=1280` | ✅ 维持 |
| 7 | 退役宽模式字段 | ✅ `ComboWidthMode` 已从 `UiSettings` 删除，全仓 grep 无残留 |

---

## 8. 类图与时序图

见 `docs/class-diagram.mermaid` 与 `docs/sequence-diagram.mermaid`（本文件同期产出）。

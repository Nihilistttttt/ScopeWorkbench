# ScopeWorkbench 项目交接文档

- 更新日期：2026-12-16（§1–§8 为 12-15 口径；**12-15 晚–12-16 增量见文末 §9**）
- 项目：`D:\Libraries\Projects\ScopeWorkbench`（.NET 8 / WPF / WinExe x64 / SDK 风格 csproj）
- 当前基线：12-13 → 12-14 功能批次已整体提交（`e618178`）；12-15 信号发生器卡双通道（`971815c` → `cae5ffc` → `d9bef5c`）已收尾；同日审计修复批次在分支 `fix/audit-2026-12-15`，最新提交 **`d21b9be`**（未合并、未推送）；`git log --oneline -30` 可看全貌
- 配套文档：`docs/DEVLOG-2026-12-16.md`（**12-16 单通道校准 / 信号源与电源实机同步 / 测试后门 / 自动连接心跳，最新**）、`docs/DEVLOG-2026-12-15.md`（12-15 双通道 / 对齐 / 静默验证教训）、`docs/DEVLOG-2026-12-13_14.md`（**12-13/14 开发经历与经验教训 T1–T12**）、`docs/AUDIT-2026-12-11.md`（审计）、`docs/UI-RESTRUCTURE-DESIGN.md`（重构设计契约）、`docs/UI-TOKENS.md`（令牌说明）
- 配套 Obsidian 知识库：`D:\Libraries\Projects\Obsidian\Obsidian\ScopeWorkbench\`（10 篇 `.md`，00–09；**位置、接入方式、维护约定见本文 §8**）

---

## 0. 先看这段（硬规则 + 现状一句话）

**铁律（用户明确要求，违反必返工）：任何仪器相关功能，先用旁路 SCPI 脚本在真机上按编程手册验证命令语义，验证通过后再改软件。** 不要凭文档推测就写进代码——`:MEASure:STATistic:ITEM?` 查询会自动打开统计显示这种坑就是实机才发现的。

现状一句话：UI 重构基线之上，12-13/14 交付了电源控制卡（SPD3303X-E）、触发双行制与单次捕获恢复、周期峰值分析、波形 CSV 离线预览、DG 网线接入+回退发现、「开启输出=先应用」、MATH 菜单自动 MOFF、方案组（电源入方案+默认方案+美化编辑窗）；12-15 在信号发生器卡落地**双通道（CH1/CH2 各自独立快照，行 A 第一列「通道 [CH1/CH2]」下拉切换，切换纯界面不发 SCPI）**，三行参数逐列对齐（11 列）。编译 0 错 0 警告，功能均真机验证通过。**注意：WPF 当前跑在软件渲染模式**（系统级硬件加速故障，见 DEVLOG-12-13_14 §1.9），硬件加速恢复后需删除 `DisableHWAcceleration` 注册表键并回归窗口渲染。

**验证纪律（用户 12-15 明确要求）**：所有验证/自动化必须**静默**——不得 `set_focus()`、不得点鼠标、不得把窗口弹到前台抢焦点；用 UIA `invoke()`/`select()` + 读取控件 `rectangle()` 做坐标断言 + 读日志控件文本。窗口被遮挡时 `PrintWindow`/`ImageGrab` 会抓到屏幕前台其它窗口内容，不要为了截图去置前。

---

## 1. 软件是干什么的

WPF 桌面程序，通过 LAN（示波器，默认 `169.254.10.201:5555`）和 USB VISA（信号发生器 DG4102）控制示波器/信号源，含：

- 通道/数学通道配置（CH1-4 + MATH1-4，SCPI `:CHANnel` / `:MATH`）
- 时基（频率/周期数/自动匹配/跟随源）、采样（模式/深度/平均/读取）、触发与 ESP8266 复位捕获
- 测量项 + 统计（`:MEASure:ITEM` / `:MEASure:STATistic`）、方案保存/读取、截图+CSV
- 信号发生器完整功能窗、波形窗、远程手机页（`Remote/mobile.html`）、日志与自校正

---

## 2. 架构地图（改哪里先查这里）

| 目录/文件 | 职责 | 注意 |
|---|---|---|
| `MainWindow.xaml` | **顶栏 + 40px 页签栏（主工作台/自动校准）+ ScrollViewer + 13 张卡的 `<cards:XxxCard/>` 组合 + 第二页 `CalibScroll`（内嵌 `AutoCalibrationPage`）** | 卡片内容不要往这里加了；翻页走 `SwitchPage/SyncPageUi` |
| `MainWindow.xaml.cs` | 全部事件处理器（含 42+ async void）、仪器操作核心、`ChanRow` 记录、约 60 个**同名私有转发属性**、信号源双通道快照 `GenChState`（含校准联动字段 `NominalVpp/ShowingDgActual/ManualOverride/LinkedVpp/LinkedOffset`）、自动校准执行 `RunAutoCalibrationAsync` 与联动状态机（`CalLinkChanged`/`ApplyCalLinked`/`CalOn*Committed`/`HookCalLinkCommit`） | 转发属性形如 `private TextBox LogBox => LogCard.LogBox;`，让老代码按原名访问卡片内控件；**访问卡内控件前必须先在 MainWindow 加同名转发属性，否则 CS0103**；卡片纯视图，业务逻辑全在这里 |
| `Controls/Cards/*.xaml(.cs)` | 13 张卡 + `ChannelRow` / `MathRow`，一文件一卡/一行，根节点 = `<ctrl:CardFrame>`（卡）或 `<Grid>`（行） | 卡/行 XAML 里**没有事件特性**，事件统一在 MainWindow 构造函数挂接；卡内控件 x:Name 保持原名 |
| `Controls/CardFrame.cs` | 卡片外框：内容按**无限宽**测量 → 宽高 ceil8 → 自带 16px 间距 + Debug 断言 | 已改 partial 以承载 XAML 根；不要让它传递父级宽度约束（会导致宽度随视口漂移，已踩过坑） |
| `Controls/TextMetrics.cs` | `FormattedText` 按文字实测算输入框/下拉框宽度（ceil8） | "按字数定宽"的唯一实现 |
| `Controls/UiHelpers.cs` | `AutoWidth` 附加属性、`AutoSizeCombo`/`AutoSizeInput`、可视树遍历批量应用界面参数 | UserControl 拆分后按可视树遍历依然有效 |
| `Controls/NumberUnitBox.xaml(.cs)` | 数值+单位控件（V/mV/uV 等），`AutoConvert`、`ClampOnCommit`、工程单位换算 | 通道垂直/偏移、触发电平、批量条关掉了自动换算（手调时单位被悄悄改会误判刻度） |
| `Themes/DesignTokens.xaml` | 间距/尺寸/字号/圆角的唯一数值来源（U=8） | `Services/UiTokens.cs` 是 C# 侧读取入口 |
| `Themes/Palette.xaml` | 纯颜色画刷（含栅格线 GridLineMinor/Major） | |
| `Themes/Controls.xaml` | 所有样式/模板 | App.xaml 合并顺序 DesignTokens→Palette→Controls 不可调，否则启动即崩 |
| `Services/ScopeClient.cs` | 示波器 TCP 客户端：`LockExclusive` 排他锁、`TryQuery` 不排队、Ping 心跳、失败计数判离线 | `LockExclusive` 用 Monitor，**using 块内绝不能 await** |
| `Services/DgController.cs` | 信号源控制，电压钳位（Vpp≤4、高低电平±5、高−低≤4），InvariantCulture 格式化；**支持双通道**：`SetOutput(on, ch)` / `ReadAll(ch)` 走 `:SOUR{n}` / `:OUTP{n}`（默认 `ch=1` 兼容旧调用） | **LAN 模式 Query 前必须排空接收缓冲**（DG4102 应答残留坑，DEVLOG T3）；同一时间只允许一个客户端连 DG；**连续快查必须每条查询间 sleep ≈0.35s**，否则应答"滞后一条"（DEVLOG-12-15 T1） |
| `Services/DgCommandBuilder.cs` | 纯函数命令组装器（灰化矩阵 + 下发序列 + 回读查询）；方法均带 `int ch = 1` 默认参数：`BuildApplyCommands(..., ch)` / `BuildFunctionCommand(..., ch)` / `QueryFunctionFor(ch)` / `QueryCommandFor(..., ch)`；`QueryFunction` 常量保留为 CH1 | 改命令必须同步跑 `tools/GenCommandSelfTest`（160 项）；新增 `:SOUR2` 前缀断言在 `RunReadbackCommands` 末尾；通道耦合命令/回读解析在 `RunCouplingCommands`（12-19 真机复核：差值先行开关在后、`COUPling:CHANnel:BASE` 不能缩写 `CHAN`、不含总开关 `:COUP ON/OFF`） |
| `Controls/Cards/GeneratorCard.xaml(.cs)` | 信号发生器卡：卡头（标题+chip 两列无按钮），字段 Grid **11 列**（0 标签/1 字段/2 空隙，重复四组）三行逐列对齐：行 A 通道·波形·频率·相位；行 B Vpp·偏置·高·低；行 C 占空比·脉宽·对称度·上升沿；按钮行「应用 / 开启输出 … 读取 / 自动校准 / 完整功能…」 | **不新增行**（高度不变）；列定义 0..10 共 11 列，行 B/C 必须从列 0 起（曾插通道组导致多一列，见 d9bef5c）；`GenChannelCombo` 必须 `HorizontalAlignment="Left"`（否则在 126 宽字段列里居中偏右 23px）；`GenCalibButton` 点击只切到第二页（不直接开跑） |
| `Controls/AutoCalibrationPage.xaml(.cs)` | 第二页自动校准视图（纯视图，不碰仪器）：参数卡（`CalChanBox`（标签 **DG 通道**）/`CalNominalBox`（**标称幅度（差分 Vpp）**）/`CalArmModeBox`+`CalArmRatioBox`（**电路适配/每臂系数**：本电路 ×0.5 / 通用 ×1.0 / 自定义）/`CalFreqsBox`/`CalMaxIterBox`/`CalPointsBox`/5 个容差框/2 个手动阈值框）、联动卡（`CalLinkCheck` + `CalLinkStatusText` + 规则说明）、逐频点结果表 `CalResultsList`（含「每臂目标」列）、校准表 `CalTableList`（含「每臂系数」列）+ 编辑栏（DG 通道/标称差分/每臂系数/频率/DG Vpp/偏置 + 保存修改 + 删除选中 + 刷新 + 导入/导出 CSV）；事件 `RunRequested/StopRequested/LinkChanged`；参数持久化到 `calibration-ui.json`（含 `PerArmRatio`） | 标称口径 = 差分输出峰峰值（= 单端输入幅度），每臂目标 = 标称 × 每臂系数（本电路 0.5）；`PerArmRatio` 属性由模式/系数框得出；参数框改动走 `PersistUiQuietly`（LostFocus）；`Return`/`ApplyUiSettings` 有 `_loading` 守卫 |
| `Analysis/CalibrationAnalysis.cs` | 校准误差口径与评分：`CalibrationTolerances`、`CalibrationMetrics`、`CalibrationAnalyzer`（RMS 口径 Vpp / RobustVpp、不平衡、差模偏置 `|mean1−mean2|/2`、共模诊断、相位差、频率估计、加权评分与 Pass） | 纯函数，不抛异常；容差 `Normalize()` 夹合法范围 |
| `Analysis/CalibrationPlanner.cs` | `CalibrationPlanner.NextStep` / `InitialGuess`：闭环迭代规划（增益/偏置增益估计、阻尼 0.9、Done 条件） | 纯函数 |
| `Analysis/WaveCsvWriter.cs` | 写 `time_s,ch1_v,ch2_v` CSV（再由 `WaveCsv.Parse` 回读，同一条解析链） | |
| `Services/CalibrationRunner.cs` | 逐频点闭环：保存示波器快照 15 项 → 种子/初猜 → 写 DG（SIN/freq/phase 0/Vpp/偏置/输出 ON）→ 设示波器挡位/时基/触发（用 `ScopeRanging` 公式）→ 采 CH1/CH2 二进制波形 → 写 CSV → `WaveCsv.Parse` → 分析 → 规划；**每个测量点至少两份一致 CSV 融合**（每帧独立 `...-it{轮}-s{序号}.csv`，`CalibrationAnalyzer.Fuse` 平均后重算），单帧不采信；`Consistent`/削顶放大挡位 1.8× 重测；结束 finally 恢复示波器原设置 | 与 GUI/CLI 共用；`CalibrationRunOptions.ArmRatio`（默认 0.5），内部以**每臂目标 = 标称×ArmRatio** 驱动 `InitialGuess/MeasureOnce/Analyze/Fuse/Consistent/expected`；`CalibrationEntry.NominalVpp=用户标称(差分 Vpp)`、`ArmRatio=系数`、`Ch1Vpp/Ch2Vpp=每臂实测`；CSV 名 `...-nominal{标称}Vpp-arm{系数}-it{轮}-s{序号}.csv`；`CalibrationIterationInfo/CalibrationPointResult` 暴露 `CsvPaths`（≥2）与 `ArmRatio/PerArmTargetVpp` |
| `Services/CalibrationAdapter.cs` | 校准口径/电路适配纯函数：`CircuitPerArmRatio=0.5`（本电路单端转差分）、`DirectPerArmRatio=1.0`（通用每臂=标称）、`NormalizeRatio`（非有限/≤0 回退 0.5，夹 [0.01,100]）、`PerArmTarget(nominal, ratio)`、`IsCircuitHalf/IsDirect` | 标称口径唯一换算入口；与 GUI/CLI/自检共用 |
| `Services/ScopeRanging.cs` | 示波器时基/垂直挡位“最佳便于测量”唯一来源：`ScaleForVpp`（主界面 `NiceScaleForVpp` 同公式：每臂 Vpp/6 取整数 mV 挡位约占 6 格）、`TimebaseForFrequency(freq, periods=5)`（时基卡自动匹配/跟随源同公式 `周期数/频率/10`，默认 5 周期铺满 10 格，夹 [100ns,50s]） | 主界面 `NiceScaleForVpp`/`AutoTimebase_Click`/`ApplyFollowAsync` 与 `CalibrationRunner` 共用；改公式只改这里 |
| `Services/CalibrationStore.cs` | 校准表 `calibration.json`（`CalibrationEntry`/`CalibrationTable`，Version=2；键 = channel + **标称差分 Vpp** + **ArmRatio** + freq_hz，容差 1e-3，`Find` 最近匹配、`Upsert`、`Remove`（可带 armRatio）、`RemoveEntry`、`Sorted`、CSV `ToCsv/ParseCsv/Merge`，CSV 末列 `arm_ratio`）；`Load` 将 Version 1 旧表按本电路 0.5 系数迁移（旧 Nominal 为每臂目标 → `NominalVpp = 旧/0.5`, `ArmRatio=0.5`）；第二页参数 `CalibrationUiSettings` → `calibration-ui.json`（含 `PerArmRatio=0.5`，`Load` 规范化夹取） | 用 `JsonFileStore` 原子写；CSV 支持 MHz/kHz/Hz/M/k 后缀；旧 CSV 无 `arm_ratio` 列按 1.0 |
| `tools/CalibrationCli/` | 无界面 CLI（`analyze/plan/calibrate/list/lookup/delete/export/import`，`--store/--json/--csv`，`calibrate/lookup/delete --arm-ratio` 默认 0.5，`analyze/plan` 可选 `--arm-ratio` 换算每臂目标） | 与 GUI 共用同一核心；真机批量扫频/离线回归 |
| `Services/SpdController.cs` | SPD3303X-E 电源（VXI-11 单连接长持有）；CH3 防呆抛异常；串/并联 CH2 输出联动禁用 | 本机固件无 CH3 远程开关（1.01.01.02.03 起）；改前跑 `tools/Spd3303SelfTest` |
| `Controls/Cards/PowerCard.xaml(.cs)` | 电源控制卡（模式/电压/电流/输出） | 输出开关不入方案组；「开启输出」先走 `ApplyPowerCoreAsync` |
| `Analysis/` | 周期峰值分析（CyclePeakAnalyzer）与 CSV 波形解析（WaveCsv），纯函数 + record 结果，不抛异常 | 供 WaveformWindow 使用，与 UI 解耦 |
| `Assets/app.ico` | 应用图标（主窗/各独立窗口共用，ApplyAppIcon 缺失静默降级） | |
| `tools/Spd3303SelfTest/` | 电源 SCPI 旁路自检（Python） | 独立脚本，不进主工程编译 |
| `Services/JsonFileStore.cs` | 原子持久化（tmp→File.Replace→.bak），损坏文件隔离 `.bad-时间戳` | 方案丢失路径已止血 |
| `Services/AppSettings.cs` / `UiSettings.cs` | 业务设置 / 界面参数（字号、对齐等） | 旧字段迁移会落盘 |
| `tools/ScopeClientSelfTest/` | 硬件无关的 `ScopeClient` 自检（本地假 SCPI 服务器） | 独立 csproj，主工程用 `Compile Remove tools/**/*.cs` 排除；**改 `ScopeClient` 后必须跑一次** |

---

## 3. UI 契约（改界面必须遵守）

1. **洞洞板栅格**：U=8px，卡片宽高必须是 8 的整数倍，间距 16（2U），页边距 24（3U）。顶栏「栅格」开关按下后显示 8px 小线 + 64px 主线，用来验收对齐。
2. **内容定宽**：输入框/下拉框宽度由 `TextMetrics` 按文字实测（输入框≥5 字、下拉按最长选项），禁止硬编码文字派生宽度令牌。
3. **卡片由内容决定尺寸**：不拉伸不压缩；`WrapPanel` 贪心首适"放得下就放"。时基卡 288 窄列、采样卡窄视口（<1265）字段折行（`SyncPageWidth` 设 MaxWidth=262，正常宽度保持单行），就是为了 1280–1920 全宽度段装箱紧凑。
4. **一卡/一行一 XAML**：卡片是纯视图；事件挂 MainWindow；卡内控件 x:Name 保持不变，通过同名转发属性访问。
5. **单位不变式**：`Text ≡ 显示值 × Factor(Unit)`；手动切单位只换标签数字不动（1mV→uV 显示 1uV）；提交换算才改显示。信号源电压框有钳位。
6. **测量顺序**：仪器 ITEM1..10 在屏幕上从右往左排，`SyncMeasureOrderAsync` 倒序写入，界面从上到下 = 屏幕从左到右。
7. **统计语义**：统计自然覆盖所有已开测量项，**没有"统计项/源"选择器**；`:MEASure:STATistic:ITEM?` 会打开统计显示，关闭时只发 `DISPlay OFF` 且关完不读值；`RESet` 与"重新统计"重复，已去掉独立按钮。
8. **信号源双通道**（12-15）：DG4102 CH1/CH2 完全同构，卡上一次只编辑一个通道（`_genChActive`）。切换通道 = 把当前控件值存入 `_genCh[from]` 快照 → 回填 `_genCh[to]`（回填期间 `_dgLinking`/`_genChSwitching` 守卫静默，联动钩子不触发写命令），**切换是纯界面动作不发任何 SCPI**；「读取」/「应用」/「开启输出」按当前编辑通道下发，日志带 `CH{n}` 前缀。`GenChState` 记录：波形/频率/相位/Vpp/偏置/高/低/占空比/脉宽/对称度/上升沿/输出状态/ESP 应用频率基线/状态 chip 文本。**ESP 复位脉冲跟随源频率仅 CH1 生效**（物理连线 DG CH1 → 示波器触发源，CH2 改频会语义错位）。
9. **第二页：自动校准**（12-15）：首页 `GeneratorCard.GenCalibButton`「自动校准」（位于「读取」与「完整功能…」之间）点击只切页；顶栏第二行 40px 页签栏 `PageWorkbenchToggle`/`PageCalibToggle`（挂 `Checked/Unchecked` 而非 `Click`，`_pageSyncing` 防递归）+ `PageHintText`；`MainScroll` 与 `CalibScroll` 切换显示。第二页 `AutoCalibrationPage` 为纯视图，闭环在 `MainWindow.RunAutoCalibrationAsync`（走 `_deviceOpGate` + `SetGenChannelLocked(true)`，`Task.Run` 内跑 `CalibrationRunner`，进度经 `OnUiAsync` 回 UI）。**标称口径**：参数卡「DG 通道」= 信号发生器输出通道 CH1/CH2（不是示波器通道；示波器固定 CH1=XI_P / CH2=XI_N 采两臂）；「标称幅度（差分 Vpp）」= 用户希望差分输出得到的峰峰值（= 单端输入信号幅度）；**每臂目标 = 标称 × 每臂系数**（「电路适配」默认本电路单端转差分 ×0.5：输入 1 Vpp → 两臂各 0.5 Vpp；通用 ×1.0；自定义系数）。校准表键 = DG 通道 × 标称差分幅度 × 每臂系数 × 频点 → DG 实际 Vpp/偏置 + 实测/时间戳；**卡片「应用」下发的是校准后的 DG 实际值**；**每个测量点至少采两份一致 CSV 融合（同一测量点前后至少测两次）**，时基/垂直挡位沿用既有 `ScopeRanging` 公式（5 周期铺 10 格、每臂约 6 格整数 mV 挡位；周期数取时基卡 `PeriodsBox`，CLI `--periods`）。
10. **联动（标称 ⇄ DG 实际）**：第二页 `CalLinkCheck` 开启后，校准完成回读会把卡片切换为 DG 实际值（`GenChState.ShowingDgActual=true, NominalVpp=标称差分`）；改频率或输入命中校准表的标称幅度 → `Find(表, ch, nominal, f, AutoCalibPage.PerArmRatio)` → `ApplyCalLinked` 写 Vpp/偏置并重算高/低电平；手动大幅修改（Vpp 偏离 > `ManualVppThresholdPct` 默认 5%，或偏置偏离 > `ManualOffsetThresholdMv` 默认 20 mV）→ 仅本次跳过并进入手动接管（`ManualOverride=true`，改频率不再自动套用，重新输入命中标称或重开关联解除）；小幅手改保留手动值但按标称关联。**联动判定只能挂提交钩子**（`HookCalLinkCommit`：LostFocus 离开 / UnitChanged / Enter；`_calApplying`/`_dgLinking` 守卫），不能挂 `TextChanged`（UIA 写入/`SetBaseValue(silent:true)` 会误判手动修改）。

---

## 4. 真机验证记录（踩过的坑，别重踩）

| 坑 | 现象 | 处理 |
|---|---|---|
| `:MEASure:STATistic:ITEM?` | 查询会自动打开统计显示，导致"关不掉" | 关闭只发 `DISPlay OFF` + `*OPC?` 屏障，关完不读值 |
| `:MEASure:ITEM` 槽位 | ITEM1 在屏幕最右，顺序反了 | 倒序写入 |
| MATH 异步重设 | 写 SCAL/OFFS 后约 1s 示波器异步改回，导致挡位"过一会儿自己变" | `ApplyMathCoreAsync` 收敛循环：写→静置→回读，连续两次一致才算完成（最多约 6s） |
| Monitor 锁内 await | `SynchronizationLockException` | `LockExclusive` 的 using 块内禁止 await |
| 空 ComboBox | 未填充时宽度塌缩 | `TextMetrics.ComboWidth` 按 5 字兜底，`ItemsChanged` 自动重算 |
| `MaxWidth = NaN` | 抛 ArgumentException 打断 `MainWindow_Loaded`，预设/测量项全没初始化 | 用 `PositiveInfinity` 表示不设上限 |
| CardFrame 传宽度约束 | 卡宽随视口漂移（测量/保存/设备卡变形） | 内容固定按无限宽测量；折行需求改在卡内字段 WrapPanel 上设 MaxWidth |
| 持久化损坏 | 方案全丢 | tmp→Replace→.bak 原子写；损坏文件隔离 `.bad-时间戳` 并提示 |
| 写后不校验 | 谎报"已同步" | 应用通道后读回校验 |
| 心跳自愈 | 掉线后一直显示在线 | `Ping()` 300ms 查 `:TRIG:STAT?`，连续 5 次失败判离线并自动重连 |
| **DG LAN 应答残留** | FUNC? 读到 OUTP? 的 ON/OFF、空应答解析成 0 → "频率必须为正"假拒绝 | `Query()` 读前 `Socket.Poll` 排空接收缓冲 + 空应答抛错；多客户端并发查询会串台（DEVLOG T3） |
| **SCPI 错误队列残留** | 测新命令报 -100 假阴性（如 `:SYST:KEY:PRES MOFF` 第一次测报错） | 测试前循环清空 SYST:ERR? 队列再测（DEVLOG T2） |
| **Loaded 里挂 Loaded** | 启动自动应用默认方案哑火、无日志 | Loaded 只触发一次，在处理器内直接 await（DEVLOG T5） |
| **WPF 窗口白屏** | 独立窗口客户区纯白、主窗停更、无异常记录 | 系统级硬件加速故障：`HKCU\...\Avalon.Graphics\DisableHWAcceleration=1` 软件渲染（DEVLOG T6/§1.9） |
| **ESP/DG IP 漂移** | ICS DHCP 重新分配后写死的 IP 失联 | 在线发现 + 心跳，不写死 IP |
| **DG LAN 快查滞后一条**（12-15） | 旁路脚本连发查询（间隔 <~0.3s）时 `FUNC?` 读到空、`FREQ?` 读到上一条的值 | 每条查询前后 `sleep(0.35)`（写入前 `sleep(0.15)`）即全部正确；应用内锁内写读同临界区不受影响。真机验证 DG 双通道时踩到 |
| **UIA 设 NumberUnitBox 差 1000 倍**（12-15） | `set_edit_text("1")` 设频率时因显示单位为 kHz 变成 1 MHz | UIA 不碰带单位控件；设备状态恢复用旁路 socket 直发 SCPI（`SIN/1000 Hz/0.3 Vpp/OFF` + `ERR?=0`）→ 重启应用 |
| **卡内控件 CS0103**（12-15） | MainWindow 直接写 `GenChannelCombo` 编译报不存在 | MainWindow 访问卡内控件一律先加同名私有转发属性（`=> GeneratorCard.GenChannelCombo`） |
| **ComboBox 在列内默居中**（12-15） | 80 宽通道下拉在 126 宽字段列里偏右 23px（`L=896` vs 其它框 `L=873`） | 下拉加 `HorizontalAlignment="Left"` → 三行左缘齐平（873/1057/1261/1468） |
| **重名控件 UIA 定位歧义**（12-15） | `child_window(title="应用"/"通道"/"频率")` 报 ElementAmbiguous（2–3 个重名） | 按钮/字段框改用 `auto_id`（如 `GenApplyButton`/`GenChannelCombo`/`GenFreqBox`）定位；标签对齐改读字段框 `rectangle()` |
| **验证把窗口弹到前台**（12-15，用户批评） | 脚本 `set_focus()`/点击抢焦点；被遮挡截图抓到前台其它窗口内容 | **静默纪律**：只用 UIA `invoke()`/`select()` + 读 `rectangle()` + 读日志 Edit 文本，不置前不点击；被遮挡时不抓图（`PrintWindow`/`ImageGrab` 不可靠），改坐标断言 |
| **25M/HRES 保存 `:WAV:DATA?` 超时**（12-16） | 高分辨率+25M+0.5 s/div，保存时 `:STOP` 后 `:WAV:PRE?` 正常但 `:WAV:DATA?` 永不返回（~8 s/通道超时，重试无效） | 根因：运行/触发中直接 STOP 帧不完整。保存改走 `:SINGle`（必要时 `:TFORce`）拿完整帧自然 STOP；超时才回退 STOP+按深度等待；脏 STOP 失败自动 rescue single 重取一帧并重拍截图。详见 §9.5 / `DEVLOG-2026-12-16.md` §8。**不得降深度** |
| **后门 `/set` 不触发校准联动**（12-16） | `/set GenFreqBox 1 Hz` 后 `GenVppBox` 仍是上一次频点的 DG 实际值 | `SetBaseValue(silent:true)` 不触发 LostFocus/Enter/UnitChanged；`TestSet` 的 NumberUnitBox 分支补发 KeyDown Enter 触发提交钩子 |
| **LTspice 输入幅度口径**（12-16） | 旧仿真 B 源单端 A/2、A=1.9 → 差模峰值 1.9 V，实际板测差模峰值 0.5 V（每臂 0.25 V 峰值），C10 结论偏大 | 仿真按实际 A=0.5 重跑；C10 在 `XI_SE` 与 `$1N101`（U1B IN−，经 R4=1 kΩ 接 UO）之间，τ=R4·C10；峰值检测板=12-13 网表，转接板=12-15 网表（THS4531A + DG413 + ESP8266，峰值检测板插在转接板上） |
| **Rigol :OFFS 符号反的**（12-16 晚，用户纠正） | CH4 细读 UO 时设 +500 mV 偏置 → CSV 读数 −0.388 V 假值 | `:CHANn:OFFS` 的屏幕中心电压 = **−OFFS**：要把 +0.5 V 拉到中心必须写 **−500 mV**；写 +500 mV 会把轨迹推出 8 格屏外 → BYTE 削顶（raw=255 单码）→ 公式 (raw−yorig−yref)×yinc 得假值。换算公式本身正确无需改。Rigol 偏置一律反号记 |
| **CH4 粗挡位读 UO 分辨率不够**（12-16 晚） | 0.18 V/div（跟随源给的）UO 只有 3 个码 485.66/494.33/503.01 mV（LSB 8.67 mV），把 2.6 mV 纹波量化成 8.7–17.3 mV 的「跳动」 | 每个频点 `GenApplyButton` 后重新下发 CH4：`/set CH4.ScaleBox 0.02 mV` + `/set CH4.OffsetBox -0.5 V` + `POST /applych {"ch":4}`（后门新增：`CHn.ScaleBox/OffsetBox` 行定位 + `/applych` 只下发单行，不碰 MATH）。LSB → 0.87 mV；UO 实测 0.489–0.497 V 落在 ±80 mV 窗内 |

---

## 5. 本轮改动索引（2026-12-11 → 12）

> 12-13 → 12-14 批次的开发经历与教训见 `docs/DEVLOG-2026-12-13_14.md`（含主题化的功能清单与 T1–T12）；12-15 双通道/对齐/静默验证见 `docs/DEVLOG-2026-12-15.md`。

| 提交 | 内容 |
|---|---|
| `3e3c2ae` | M0 止血：原子持久化 / 写后校验 / 快照补 MATH1-4 / 心跳自愈 / 单位归一 |
| `21a9732` | B0：样式上移 App 级（卡片拆分前置） |
| `26c21b5` / `5794cfa` | B1 按内容定宽 + B2 工程单位换算/钳位；批量条关闭自动换算 |
| `ffab9d4` | B3 洞洞板定稿：CardFrame 栅格、时基/采样竖排胶囊、按钮统一 |
| `2774901` | 用户手改基线：采样卡模式/深度/平均合并单行 |
| `b463e61` | B4-1 顶部栅格开关 |
| `f2cdec6` | B4-2 首适装箱：拆胶囊、时基压成 288、采样窄视口折行 |
| `0ad000d` … `9236ec8` | B4-3 六批卡片拆分（13 卡） |
| `78decac` | B4-3 追加：ChannelRow / MathRow XAML 化 |
| `0f67afb` | 新建本交接文档 |
| `ff90fd2` / `c05d0be` / `af5551d` | 用户手改基线（MATH 行去标签、Combo 直挂列、批量条字段顺序） |
| `bf54633` | 名称列抽共用部件 `ChannelNameTag`，CH/MATH 名称起点齐平 |
| `e6f0034` | 字段列宽统一 + 状态 chip 右对齐（`W_RowCol*` 令牌） |
| `c475f00` | MATH 行四控件等宽槽平衡 |
| `4a73606` | 底部批量栏改与通道行同构的 10 列 Grid |
| `62f13b7` | MATH 四控件收进带宽-探头区间 |
| `9e9a575` | 下拉项居中 + 选择框按文字收紧 + 通道卡右侧空白消除（UI 收尾） |
| `fa1b9f6` | **P2 收口**：`Write` 判空进锁 / 连接失败回滚 / `Dispose` 与 IO 串行化 / `_failCount` volatile |
| `f778d96` | 新增 `tools/ScopeClientSelfTest` 硬件无关自检 + 主工程排除 `tools/**` |
| `e618178` | **12-13/14 功能批次整体提交**：电源卡、方案组默认方案、DG 网线修复、触发双行制等（33 文件 +6676/-396） |
| `971815c` | 信号发生器卡双通道：DgCommandBuilder/DgController 通道化（默认 `ch=1`）、`GenChState` 快照、CH2 SCPI 真机验证、自检 +6 条（共 142 项；12-19 耦合复核后 160 项） |
| `cae5ffc` | 通道切换从卡头按钮改为行 A 第一列下拉 `GenChannelCombo`（不新增行，高度不变） |
| `d9bef5c` | 行 B/C 回到列 0 起逐列对齐（11 列，不多出一列）；`GenChannelCombo` 左对齐（左缘 873 齐平） |
| （未提交，12-15 晚） | **自动校准**：`Analysis/CalibrationAnalysis|CalibrationPlanner|WaveCsvWriter`、`Services/CalibrationRunner|CalibrationStore`、`Controls/AutoCalibrationPage`、首页 `GenCalibButton`、顶栏页签与 `CalibScroll`、联动状态机、`tools/CalibrationCli`、`AuditFixSelfTest` +6 项（241 项）；详见 `docs/DEVLOG-2026-12-15.md` §5 |

---

## 6. 验证与开发流程

```bash
# 编译前先关掉运行实例（exe 有文件锁）
taskkill //IM ScopeWorkbench.exe //F
dotnet build ScopeWorkbench.csproj -v q -nologo     # 目标：0 错 0 警告

# 实例正在使用时（别杀用户的窗口）：输出到独立目录验证编译
dotnet build ScopeWorkbench.csproj -v q -nologo -p:OutputPath=objverify-build/bin/

# ScopeClient 自检（不需要真机、不起 WPF，10 项应全绿）
dotnet run -c Release --project tools/ScopeClientSelfTest

# 信号发生器命令组装自检（不需要真机，160 项应全绿；改 DgCommandBuilder/DgController 后必须跑）
dotnet run -c Release --project tools/GenCommandSelfTest

# 启动 + 截图验收（PowerShell Add-Type 截图会被安全拦截，用 Python）
start "" bin/Debug/net8.0-windows/ScopeWorkbench.exe
python -c "from PIL import ImageGrab; ImageGrab.grab().save(r'C:/Users/hp/AppData/Local/Temp/check.png')"
```

- **自动化验证必须静默**（用户 12-15 硬要求）：禁止 `set_focus()` / 鼠标点击 / 把窗口置前；用 UIA `invoke()`/`select()` 操作控件 + 读 `rectangle()` 做对齐/位置断言 + 读日志控件文本确认命令日志；窗口被遮挡时不抓图（会抓到前台别的窗口），只用文本/坐标断言。
- UIA 定位：重名按钮和字段框用 `auto_id`（`GenApplyButton`/`GenChannelCombo`/`GenFreqBox` 等）；带单位的 `NumberUnitBox` 不要用 UIA `set_edit_text`（单位换算会差 1000 倍），恢复设备状态走旁路 socket 直发 SCPI 再重启应用。


- 真机旁路验证：python `socket` 直连 `169.254.10.201:5555`，逐条发 SCPI + `SYST:ERR?` 确认，再改软件。
- 布局验收：打开顶栏「栅格」开关，确认卡片外框压在 8px 网格线上；在 1280/1440/1536/1920 四档宽度检查无大空洞。
- 改卡片流程：编辑 `Controls/Cards/XxxCard.xaml` → 如需访问新控件，在 MainWindow 加同名转发属性 + 构造函数挂事件 → 编译 → 截图。

---

## 7. 遗留事项（未做，交接后按需推进）

- ~~**P2 遗留**：`ScopeClient.Write()` 的 `Ensure()` 在锁外；`Connect` 失败瞬间短暂显示在线。~~ **已修（`fa1b9f6`）**：判空进锁、失败统一 `Dispose` 回滚、`Dispose` 用 `Monitor.TryEnter(800ms)` 与 IO 串行化、`_failCount` 改 `volatile`；超时残留的 `ConnectAsync` 任务挂观察者，不再产生 UnobservedTaskException。离线自检 10 项覆盖这四个边界。
- ~~**文档同步**：`docs/UI-RESTRUCTURE-DESIGN.md` 中的 B4–B6 计划写于拆分前，行文仍是未来时。~~ **已同步**：§6 开头回填实际交付路径（B5 实际未建 `FollowSourceCoordinator`，改用 MainWindow 转发属性迁移法；B6 未拆 3 张测量卡），§7 末尾回填 7 项决议结果。
- **真机回归**：12-14 批次的功能（电源应用/开输出先应用/DG LAN 修复/方案默认自动应用）与 12-15 信号源双通道（CH1↔CH2 切换隔离、CH2 3000 Hz 应用日志 `:SOUR2:FUNC SIN | :SOUR2:FREQ 3000 | ...`、输出隔离、往返切换与三行坐标对齐）均已真机验证通过；更早的 SCPI 功能（统计开关、MATH 收敛、跟随源）按第 4 节坑位表逐项实机回归。
- **双通道待扩展口径**：完整功能页（`SignalGeneratorWindow`）与方案组里的 DG 段暂仍按 CH1 单通道口径，未接入双通道快照；如需扩展按 `GenChState` 模式补齐。CH2 改频率不会触发 ESP 复位脉冲跟随源（有意限制，见 §3 第 8 条）。
- **MOFF 菜单收起效果**需用户在示波器屏幕上肉眼确认一次。
- **六频点差分链路补偿**：`10 Hz` 读数不刷新问题仍待修（2026-12-11 起挂账）；手机端暂缓。
- **测试**：`ScopeClient` 有硬件无关自检（`tools/ScopeClientSelfTest`，15 项）；信号源命令组装有离线自检（`tools/GenCommandSelfTest`，160 项）；审计修复离线自检 `tools/AuditFixSelfTest`（**385 项**（12-19；12-16 为 351 项；12-15 为 251 项），含自动校准分析/融合/规划/存储/每臂系数适配/v1→v2 迁移/CSV `arm_ratio`/UI 参数/`ScopeRanging`、HookGuard 分号/换行注入拦截）；自动校准另有真机 CLI `tools/CalibrationCli` 与第二页静默 UIA 实测（见 `docs/DEVLOG-2026-12-15.md` §5）。
- **自动校准遗留（12-15 晚；12-16 已补单通道，见 §9）**：已实测 CH1 1 Vpp 标称（差分）×0.5 → 每臂 0.5 Vpp @ 1k（新版 1 轮达标）/10k 闭环、联动全部语义、校准表编辑/导入导出/删除（含每臂系数）、取消恢复、v1 旧表迁移（7 条 0.5 每臂 → 1.0 差分 ×0.5，1k 已用新版重测更新）；未实机跑 CH2 标称校准、其他标称幅度（如 0.5 Vpp 差分 → 每臂 0.25）GUI 实跑、通用 ×1.0/自定义系数实机、`GenChannelCombo` 切通道后的联动快照恢复、1280 最小窗口下 `CalibScroll` 横向滚动体验；`calibration.json` 现存 7 条 CH1 实机记录（Version 2，Nominal 1.0 / ArmRatio 0.5，频点 1/10/100/1k/10k/100k/1M），`calibration-ui.json` 已恢复用户测试前参数（Nominal 0.1 等，PerArmRatio 0.5）；新版应用已重新启动并自动连接在运行。

---

## 8. 配套 Obsidian 知识库（位置 / 接入 / 维护约定）

> 仓库里的 `docs/` 是给开发者的线性交接文档；Obsidian 知识库是与源码**分离**的结构化笔记库（架构地图、仪器协议、审计证据、源码行号索引、行动清单），二者口径需同步维护。

### 8.1 位置与边界

- **Vault 根目录**：`D:\Libraries\Projects\Obsidian\Obsidian`（`.obsidian/` 配置在此；vault 内还有其它项目笔记）。
- **本项目知识库文件夹**：`D:\Libraries\Projects\Obsidian\Obsidian\ScopeWorkbench\`，10 篇 `.md`，文件名以 `ScopeWorkbench NN ` 开头，避免与 vault 中其它笔记重名：

| 前缀 | 笔记 | 内容 |
|---|---|---|
| 00 | 总览 | 入口与导航（Mermaid 图谱）、当前基线、自检数字、修复批次口径 |
| 01 | 架构地图 | 分层、卡片、启动链、线程/锁模型 |
| 02 | 仪器与硬件 | 四类设备地址/协议、命令坑位、真机验证纪律 |
| 03 | UI 与交互契约 | 布局/卡片/单位/统计/双通道约定 |
| 04 | 数据与配置 | 设置/方案/UI 参数文件 schema、JsonFileStore 语义 |
| 05 | 测试与构建 | 构建与自检命令、覆盖项、验证禁区、真机规程 |
| 06 | 审计报告 2026-12-15 | 服务/UI 两份只读审计的合并证据与修复建议 |
| 07 | 历史与决策 | 时间线、关键决策理由、旧审计对照 |
| 08 | 源码索引 | 按任务查入口/文件/类/方法/关键行号 |
| 09 | 行动清单 | P0/P1/P2 修复项、验收条件、建议批次 |

- **重要**：知识库是 Obsidian vault 内的独立文件夹，**不是**源码仓库 `D:\Libraries\Projects\ScopeWorkbench` 的子目录，也没有随 `d21b9be` 提交（源码仓库与 vault 是两个独立目录）。源码改动后要手动回填知识库，两边不会自动同步。

### 8.2 怎么接入 Obsidian

1. **桌面 App 打开**：Obsidian → “打开文件夹作为库 / Open folder as vault” → 选 `D:\Libraries\Projects\Obsidian\Obsidian`（vault 根，不是 `ScopeWorkbench` 子文件夹）→ 左侧文件树进入 `ScopeWorkbench/`，从 `ScopeWorkbench 00 总览.md` 开始；00 里有 Mermaid 知识库地图和“从哪里开始看”导航表，笔记之间用 `[[ScopeWorkbench NN ...|显示名]]` wikilink 跳转。
2. **CLI 接入（可选）**：本机已把 7 个 Obsidian 相关 skill 装在**用户级**目录 `C:\Users\hp\.workbuddy\skills\`（电脑级，不随账号变化）：`obsidian-markdown`、`obsidian-cli`、`obsidian-bases`、`obsidian-headless`、`json-canvas`、`defuddle`、`knap`。其中 `obsidian-cli` 需要 **Obsidian App 正在运行**，命令示例：
   ```bash
   obsidian help
   obsidian read file="ScopeWorkbench 00 总览"
   obsidian search query="SYST:ERR" limit=10
   ```
   注意 CLI 即使失败也返回退出码 0，必须读输出；错误以 `Error:` 开头。`file=` 按 wikilink 方式解析（不需路径），`path=` 是相对 vault 根的路径（如 `ScopeWorkbench/ScopeWorkbench 05 测试与构建.md`）。`content=` 中反斜杠会被 `\n`/`\t` 替换规则破坏，长文本或含 Windows 路径的内容直接写 `.md` 文件。
3. **直接文件编辑**：本轮就是直接改 vault 里的 `.md`（保留 YAML frontmatter + wikilink + `> [!info]` callout 语法）。需要 Obsidian 的 Markdown 扩展语法时参考 `obsidian-markdown` skill。

### 8.3 维护约定（改动源码后回填知识库）

- **证据优先**：知识库的审计结论基于只读静态证据（基线 master `0911b09`）；真机时序、固件差异、可利用性标注为“未能验证的假设”，不要把静态推断写成实测。
- **真机纪律**：任何仪器功能先旁路 SCPI 真机验证再改代码；验证静默（不置前、不点击、被遮挡不截图）——与本文 §0 / §4 / §6 一致。
- **更新顺序**：先改对应主题笔记（02 仪器 / 04 数据 / 05 测试 / 08 索引的行号），再更新 06 审计报告的日期/结论、09 行动清单的状态，最后回填 00 总览的基线与自检数字；不要把知识库里的 fix 描述当成已改源码。
- **当前口径（2026-12-16）**：master/分支同前；工作区另有 12-15 晚–12-16 未提交改动（单通道校准 Version 3、`Services/DgLiveFollow.cs`、`Services/PowerLiveFollow.cs`、`MainWindow.TestHook.cs`、实机同步/心跳/测试后门、第二页与卡片改动、`AuditFixSelfTest` 351 项全过）。详见下面 §9 与 `docs/DEVLOG-2026-12-16.md`。（**2026-12-18 更新**：上述 12-15 晚–12-16 改动已随 `3cb1864` 提交并推送；当前 HEAD `3cb1864`，工作区另有 12-18 未提交 4 文件，见 §9.7。）
- **旧口径（2026-12-15，留档）**：master `0911b09`；修复分支 `fix/audit-2026-12-15` @ `d21b9be`（未合并、未推送）；其上工作区另有**自动校准**一整批未提交改动（新文件 `Analysis/Calibration*.cs`、`Services/CalibrationRunner|CalibrationStore|ScopeRanging.cs`、`Controls/AutoCalibrationPage.*`、`tools/CalibrationCli/`，改 `MainWindow.xaml(.cs)`、`GeneratorCard.xaml`、`AuditFixSelfTest`、`HANDOVER.md`）。离线自检 `ScopeClientSelfTest` 15/15、`GenCommandSelfTest` 142/142、`AuditFixSelfTest` 241/241；自动校准 CH1 1k/10k 闭环与联动已真机验证（两份 CSV 融合与时基/挡位公式修订已编译+自检，待在重启后的新版上真机复测一次）；CH2/第二档标称幅度/通道切换联动待实机补测。
- **版本管理**：vault 根目录本身有 git，但 `ScopeWorkbench/` 文件夹目前未被跟踪；知识库更新不进入源码仓库的提交，按用户指示单独处理。
---

## 9. 2026-12-15 晚 – 12-16 增量（单通道校准 / 实机同步 / 测试后门 / 自动连接心跳）

> 详细记录见 `docs/DEVLOG-2026-12-16.md`。以下为接手要点。

### 9.1 新功能与改动

| 主题 | 改动位置 | 要点 |
|---|---|---|
| **单通道校准** | `Analysis/CalibrationAnalysis.cs`（`CalibrationMode`、`AnalyzeSingle`、`BuildSingleMetrics`、`Fuse` 模式校验）、`Services/CalibrationAdapter.cs`（`NormalizeMode/NormalizeTargetChannel/EffectiveArmRatio/ModeToken/ModeLabel/ParseMode`）、`Services/CalibrationRunner.cs`（`CalibrationRunOptions.Mode/TargetScopeChannel`、单通道只采所选示波器通道）、`Services/CalibrationStore.cs`（**CurrentVersion=3**：`CalibrationEntry.Mode/TargetScopeChannel`、v2→v3 迁移补 `Differential/0`、键含模式与目标通道、单通道 `ArmRatio` 恒 1.0、CSV 19 列追加 `mode,target_ch`、`CalibrationUiSettings.Mode/TargetScopeChannel`）、`Controls/AutoCalibrationPage.xaml(.cs)`（`CalArmModeBox` 第 4 项「单通道」、`CalScopeChBox` 单通道示波器通道）、`tools/CalibrationCli`（`--mode diff\|single`、`--scope-ch 1\|2`）、`MainWindow.xaml.cs` 联动按模式+通道查表 | 单通道口径：标称 = 所选示波器通道目标 Vpp；只评 Vpp 误差 / 直流均值偏离 0 V / 频率误差；不平衡与相位恒 0 不计权重与达标；系数恒 1.0 |
| **信号源实机同步** | 新增 `Services/DgLiveFollow.cs`；`MainWindow.xaml.cs` `PollDgStatusAsync/ApplyDgHardwareReading/OnDgHardwareVppOffsetEdited/ReadDgChannelSnapshot/GenLiveSync_Toggled/ResetDgPollBaseline`；`GeneratorCard.xaml` 新增 `GenLiveSyncCheck`「实机同步」；`AppSettings.DgLiveSync`（默认 true） | 1.5 s 轮询回读 DG CH1/CH2（`:FUNC?` + `ReadAll`），面板手动改频率/Vpp/偏置/相位/输出/波形时软件卡片读数跟上；`FollowDgFreqCheck`/`BatchFollow` 开启时触发 `ApplyFollowAsync` 更新时基/挡位/ESP；波形令牌变化重读波形专属参数；联动开启且 `ShowingDgActual` 时实机大幅改 Vpp/偏置 → `ManualOverride` |
| **电源实机同步** | 新增 `Services/PowerLiveFollow.cs`；`MainWindow.xaml.cs` `PollPowerStatusAsync/ApplyPowerHardwareReading/ReadPowerSnapshot/PowerLiveSync_Toggled/BeginPowerOp/EndPowerOp/ResetPowerPollBaseline`；`PowerCard.xaml` 新增 `PowerLiveSyncCheck`「实机同步」；`AppSettings.PowerLiveSync`（默认 true） | 1.5 s 回读四设定 + `SYST:STAT?` + 六项实测；状态变化刷新输出按键/跟踪模式；设定框只回填“本次实机确实变了”的项；用户电源操作期间（`_powerOpDepth`/`_powerGate`）轮询让路并作废在途结果；实测行有变化才刷新 |
| **测试后门（AI 测试接口）** | 新增 `MainWindow.TestHook.cs`；`MainWindow.xaml.cs` `Log()` 同步写 4000 行环形缓冲、`MainWindow_Loaded` 末尾 `StartTestHook()`；`AppSettings.TestHookEnabled`（默认 true）/`TestHookPort`（18765） | 仅 `127.0.0.1:18765` 极简 HTTP JSON：`GET /health /state /logs?since=N`，`POST /click {"target":"按钮Name或AutomationId"}`、`POST /set {"target":"控件","value":…,"unit":"V"}`；`/state` 返回设备状态 + gen/power 摘要 + 可视化树全部命名控件值（约 180+ 个）。优先用它替代 UIA 做自动化 |
| **自动连接心跳** | `MainWindow.xaml.cs` `AutoConnectPowerAsync/AutoConnectScopeAsync/AutoConnectDgAsync`、`ApplyDefaultPresetAfterStartupAsync`、`DescribeProbeError`；DG 网线回退分支补 `ResetDgPollBaseline()` | 已连接设备不再直接跳过，先发 `*IDN?` 心跳（示波器 1.5 s 查询/2.5 s 总等待；电源 3 s；信号源 4.5 s）；失败则 Dispose→置空→作废基线→记「心跳无应答…连接已失效，重新连接…」→ 完整重连；默认方案在 DG 未连时先记「信号发生器未连接，本次不自动应用」 |

### 9.2 12-16 真机验证结论

- 编译 `dotnet build ScopeWorkbench.csproj -c Debug` = 0 error / 0 warning；`tools/AuditFixSelfTest` = **351/351 PASS**（+单通道 44 项、+`DgLiveFollow`/`PowerLiveFollow` 56 项；12-15 为 251 项）。
- 信号源实机同步：用户手转 DG CH1 频率旋钮，软件读数逐次跟随；打开 `FollowDgFreqCheck`+`EspFollowFreqCheck` 后外部改 DG 1→5000 Hz → `FreqBox=5000`、时基自动下发 `0.0001 s/div`、`EspFreqBox=5 kHz`；改回 1 Hz 自动回 0.5 s/div。
- 电源实机同步：外部 VXI-11 改 `CH1:VOLT 12.50`、`CH1:CURR 0.25` → 软件 ≤1.5 s 跟上（`PowerV1Box=12.5`、`PowerV2Box=12.5`、`PowerI2Box=250 mA`，`PowerI1Box` 需多一轮的原因是与外部写入并发读到跨通道半新半旧快照，下一轮自动补齐，非设备延迟/代码 bug）；改回 `15.00 V / 0.20 A` 软件同样自动恢复。当前现场：串联、15 V/0.2 A、输出 OFF。
- 自动连接：第二次点「重新自动连接」日志三行「…已连接（心跳正常），跳过」，随后默认方案正常应用完成。
- 已知限制：DG LAN 偶发整体失联（ping 通但 TCP `*IDN?` 超时，裸 socket 亦连不上），属设备/网络侧，软件此时靠心跳判失效并重连。

### 9.3 更新后的待办（替代 §7 中对应旧项）

- 单通道校准剩余：CLI 真机单通道 `calibrate` 全频点扫描（GUI CH1/CH2 闭环与 UIA 已验证）；`calibration.json` 当前落盘仍为 Version 2（8 条差分 CH1），下次保存自动升 Version 3。
- 实机同步剩余：`PowerLiveSyncCheck` 取消/恢复、电源输出开启时实测行刷新与 `RefreshPowerMeasCoreAsync` 并发、波形变化触发 `ReadDgWaveCoreAsync` 的实机用例；DG 联动开关 + 实机大幅改 Vpp/偏置触发 `ManualOverride` 的实机用例。
- 测试后门：默认开启仅回环；如发布给非测试场景可在 `settings.json` 设 `TestHookEnabled=false`。

### 9.4 12-16 下午补充修订（偏置归零 / 默认方案只应用一次 / ESP 跟随源单位 / 0.5 V 不往下换算）

| 主题 | 改动位置 | 要点 |
|---|---|---|
| **0.5 V 不往下换算** | `Controls/NumberUnitBox.xaml.cs`（`SetBaseValue`、`AutoConvertToEngineeringUnit`、`CopyValueFrom`） | V 量纲 `|值| >= 0.5` 优先用 `V`（0.5 V 显示 `0.5 V` 而非 `500 mV`；`0.55 V` 等允许变长 1 字符）；`CopyValueFrom` 保留来源当前单位 |
| **跟随源偏置默认归 0** | `MainWindow.xaml.cs` `ApplyFollowAsync` | 触发条件 `scaleChanged || offsetNonZero`；下发时通道/MATH 偏置全部置 0、`ApplyChannelCoreAsync(..., offsetV: 0, ...)`、`BatchOffset=0`；日志「跟随源：源 … Vpp → 挡位 …；直流偏置默认归 0」 |
| **自动校准结束偏置归 0** | `Services/CalibrationRunner.cs` `RestoreScopeSnapshot`；`MainWindow.xaml.cs` `RunAutoCalibrationAsync` finally | 快照恢复时 `:CHAN1/2:OFFS` 一律写 0（不再恢复旧偏置），日志「…CH1/CH2 偏置已归 0」；校准后 `ReadChannelsCoreAsync()` 回读通道表刷新界面 |
| **默认方案只自动应用一次** | `MainWindow.xaml.cs` `_defaultPresetAutoApplied`、`AutoConnect_Click`、`ApplyDefaultPresetAfterStartupAsync` | 首次「自动连接」完成后应用默认方案并置位；之后重点日志「默认方案已自动应用过，本次重新连接不再重复应用…」；应用失败不置位以便下次重试 |
| **ESP 跟随源单位** | `Controls/Cards/TriggerCard.xaml`（`EspFreqBox`） | `Units="Hz,kHz"` → `Units="Hz,kHz,MHz"`；DG 改 1 MHz 后 `EspFreqBox` 显示 `1 MHz` |

实测（新二进制）：批量覆盖 0.5 V → 通道行显示 `0.5 V`；开启跟随源 DG 2.04082 Vpp → `ScaleBox=350 mV`、`OffsetBox/BatchOffset=0 V`，实机 `:CHAN1:OFFS?=0`；校准点启动后立即停止 → 日志「示波器原设置已恢复（15 项，RUN；CH1/CH2 偏置已归 0）」且 `OffsetBox=0 V`；第二次点自动连接不再重复应用默认方案；DG 改 1 MHz 后 `EspFreqBox=1 MHz`。`build` 0/0，`AuditFixSelfTest` 351/351 PASS。现场已恢复（DG 1 Hz/2.04082 Vpp/OFF，电源串联 15V/0.2A 输出 OFF，`BatchFollow`/`FollowDgFreqCheck` 开、`EspFollowFreqCheck` 关、`EspFreqBox=10 Hz`、挡位 350 mV/偏置 0 V）。

### 9.5 12-16 晚：25M 保存修复 / 后门扩展 / 校准联动 / 实测与 C10 仿真

| 主题 | 改动位置 | 要点 |
|---|---|---|
| **25M/HRES 保存失败修复** | `MainWindow.xaml.cs` `SaveToPrefixCoreAsync`、新增 `TrySingleCompleteStopAsync`/`RestoreTriggerSweepAsync` | 根因：运行/触发中直接 `:STOP` 得到不完整帧，`:WAV:DATA?` 永不返回（25M/HRES/慢时基）。修复：保存前未 STOP → 发 `:SINGle` 等「离开 STOP→回到 STOP」（`WAIT` ≥1.2 s 自动 `:TFORce`，超时预算 `max(12,2*frameSec+8)` s，超时才回退 `:STOP`+按深度等停稳 `clamp(pts/1e7,0.8,4)s`，结束恢复 `:TRIG:SWEep?`）；CSV 失败自动单次重取一帧+重拍截图最多 4 次。诊断日志 `crash.log` tag `SaveCsv`。**禁止降深度** |
| **测试后门 `/save`** | `MainWindow.TestHook.cs` `TestSaveAsync` | `POST /save {"prefix","directory","waveform"}` → `ResolveRemoteSaveDirectory` → 与界面同一条 `SaveToPrefixCoreAsync`；不弹对话框。AI 自动化统一用 127.0.0.1:18765（`scratch\appctl.py`），**不用手机服务远程 API** |
| **后门 `/set` 提交钩子** | `MainWindow.TestHook.cs` `TestSet`（NumberUnitBox 分支） | `SetBaseValue(silent:true)` 不触发 LostFocus/Enter/UnitChanged → 补发 `NumberBox` KeyDown Enter；`/set GenFreqBox` 后 `GenVppBox/GenOffsetBox` 按校准表自动换成 DG 实际值（验证：100 Hz→1.024688 V/−5.823 mV；1 Hz→1.023884 V/−4.710 mV）。脚本设频后等 `[校准] 联动（改频率）` 日志再点 `GenApplyButton`（有竞态） |
| **1 Hz–100 kHz 实测（C10=100 pF）** | `scratch\pd_sweep_hook25m.py`、`pdtest\sweep_c100p_25m.log/.json`、`sweep\c100p_sweep_25m\` | 16 频点、25M/HRES、校准表匹配幅度+联动、跟随源挡位/时基、ESP 1 ms 复位、CH3 0 V 触发、每点 A/B/C 保存；结果见 `docs/DEVLOG-2026-12-16.md` §9（err_fit 全程 −0.8…+3.2 mV，单帧最坏 +4.3/−3.7 mV，**全频段 ≤5 mV 达标**）。UO 逐帧 ±3 mV 跳动已定位为 CH4 0.18 V/div 码格（8.67 mV）对 UO 8.7–17.3 mV 纹波的占空比平均差异，非电路漂移（§9.2） |
| **仿真补正 / C10 推荐** | `scratch\c10sim\c10_matrix.py`、`c10_matrix2.json`、`k_<f>_<cx>.net/.log`、`docs/DEVLOG-2026-12-16.md` §9.3/§10 | 原仿真输入幅度错（差模 1.9 V 峰值，实际 0.5 V）；按实际 A=0.5 重跑（1/10/100 kHz × none/10p…330p）。100 kHz 误差：none +1.2、68p +2.1、100p +1.6、150p +0.7、180p −0.8、220p −2.3、330p −8.1 mV；10 kHz 随 C 单调升（100p +1.4、150p +2.0、220p +2.3）；1 kHz 无关（~+0.7…+1.6）。**推荐 C10=100 pF C0G 0402 50 V（GRM1555C1H101JA01D；注意 100=10 pF 的料号陷阱），现板无需改** |
| **细挡位复测 + 误差重算**（12-16 17:00） | `scratch\pd_sweep_fine.py`、`pdtest\sweep_fine.log/.json/_summary.json`、`sweep\c100p_fine\`（48 帧）、`summarize_fine.py` | 每频点 3 帧（S1/S2/S3），相邻帧保存起点间隔 ≥10 周期（1 Hz 10.00 s=10.0 周期，2 Hz 14.6 周期，≥50 Hz 由保存耗时自动满足）；CH4 20 mV/div + −500 mV；**48 帧 err_dc = −2.26…+3.38 mV（均值 +0.74，|max| 3.38，预算 5 mV）**；各频点均值 −0.42…+2.02 mV。UO 纹波实测 1.8–6.2 mV p-p（旧粗挡位看似 8.7–17.3 是量化假象）；UO 均值帧散 0.04–3.5 mV 为真实慢变化（≤±1.5 mV）。详见 DEVLOG §11 |

**自动化入口**：项目根 `AGENTS.md`（知识地图+硬规则+回填协议，交接/换 AI 先读它）；本机用户记忆 `C:/Users/hp/.workbuddy/USER.md`。


### 9.6 12-16 晚间续：换线对照 / 方案A / 自动测试页 / 热点 / 存储口径

| 主题 | 改动位置 | 要点 |
|---|---|---|
| **换线对照实验** | `tools\swap_check.py`、`tools\swap_check.bat` | 用户换线（CH1↔CH2、CH3↔CH4）后双击 .bat（`--wiring swapped` 默认；换回标准加 `--wiring standard`）；后门驱动：步1 跟随源截图、步2 细挡位截图、步3 每频点 3 帧保存+拟合；产物 `sweep\swap_check_<ts>\`（summary.json/csv/md、run.log）。结论：~11 mV 跨通道误差随示波器通道走，非电路固有；截顶窗 1k/10k 偏低不可信 → 自动测试改用 XI_SE 全波挡位 |
| **方案A：ESP 顺序事务** | `MainWindow.xaml.cs` `ApplyGeneratorCoreInnerAsync`（`EspResetTransaction` 同逻辑）；`Services\CalibrationRunner.cs` `DgApplyTransactionHandler`/`DgApplyTransaction`/`ApplyDg`；`GenChState.LastAppliedVpp/LastAppliedOffset` | `S` 握手(400ms) → `1` 保持复位(回执 GPIO0 -> HIGH) → 写 DG → `:SOUR1:FREQ?` 回读校验 → `2` 释放(回执 GPIO0 -> LOW)；已保持复位时 finally 补发 `2`；失败不更新基线并返回 false；自动校准也经该委托。旧并发 `Fire("P 1000 1")` 删除 |
| **热点自动拉起** | `Services/HotspotLauncher.cs`；`MainWindow.xaml.cs` `EnsureHotspotAsync`（`AutoConnectAllAsync` 内） | 只隐藏启动用户脚本 `D:\Libraries\Misc\热点启动\startCheckMobileHotspot.vbs`（ps1 先等联网再开热点）；已有 192.168.137.x 跳过；轮询 ≤20 s，超时仅日志 |
| **自动测试页（第三页）** | `Controls/AutoTestPage.xaml(.cs)`、`MainWindow.AutoTest.cs`、`Analysis/PeakDetAnalysis.cs`、`Services/TestReportWriter.cs`、`Services/EspClient.cs`（`Query/TryHandshake`）、`MainWindow.xaml(.cs)`（第 3 页切换、`InitAutoTest`、`EnsureHotspotAsync`）、`MainWindow.TestHook.cs`（`/autotest`、`/state.autotest`） | 幅度×频率（可联合）扫测；预检 设备/电源输出/ESP 握手/自校准覆盖（缺则弹窗询问去校准页准备）；逐点 校准值→方案A 应用→时基→UO 细挡位+全波→逐帧保存→`AnalyzeFrame`→汇总；导出 `AT_summary.xlsx`（27 列+说明）与 `AT_error_curve.png`；跑完恢复现场并逐个点按钮关信号源/电源输出（回读确认）。后门 `GET /autotest`、`POST /autotest {"action":"start|stop|export|calibrate","missingCalib":"stop|continue"}` |
| **误差口径** | `PeakDetAnalysis`/`TestReportWriter`/`AutoTestPage`/`MainWindow.AutoTest.cs` | 系统 `Sys = UO 均值 − 差分拟合正峰`（+vsMax）；S1 = 差分峰 − DG 单端峰（增益 差分幅度/(Vpp/2)）；S2 = XI 峰 − 差分峰（拆 dc/amp，增益 XI 幅度/差分幅度）；S3 = UO − XI 峰（+vsMax）；S1/S2/S3 不计入系统 |
| **示波器存储口径** | `MainWindow.xaml.cs` `SaveToPrefixCoreAsync`/`CaptureWaveformAsync` | 保存 = 采集内存当前帧数值波形（`:SINGle` 后 `:WAV:DATA?` NORM/BYTE/1000 点），BMP 截图另取 `:DISP:DATA?`；非屏幕像素 |
| **12-16 晚实测（对调接线）** | `sweep\autotest\AT_20261216_183737\` | 1k/10k/100k ×2 帧：系统 +7.71/+9.42/+11.10 mV；S1 −21.10/−22.30/−27.40；S2 +5.85/+6.66/+10.63；S3 +1.87/+2.75/+0.47；xlsx/PNG 正常；结束时信号源与电源均 OFF 确认；编译 0/0；`scratch\pdanalysis_test` 201/201 |

**自动化入口**：项目根 `AGENTS.md`（§6 本轮结论）、`docs/DEVLOG-2026-12-16.md` §12、本文件 §9.6。

### 9.7 12-18 增量（未提交）：复位测试增强 / 单次源跟随源 / 方案组单次源字段 / 后门 `/scpi` / 门限 99-1

> 详细记录见 `docs/DEVLOG-2026-12-16.md` 末尾 12-18 节；用户 09:52 要求暂缓并交接。工作区 `git status`：4 文件 modified（`Controls/Cards/TriggerCard.xaml`、`MainWindow.TestHook.cs`、`MainWindow.xaml.cs`、`Services/PresetStore.cs`，`+75/−1` 行），HEAD 仍 `3cb1864`；Release 编译 0/0，离线自检未重跑。

| 主题 | 改动位置 | 要点 |
|---|---|---|
| **单次源「跟随源」** | `Controls\Cards\TriggerCard.xaml`（`TrigSingleFollowCheck`）、`MainWindow.xaml.cs`（转发属性、`SyncSingleTrigFollow`、`GenVppBox.TextChanged`/`TrigSingleFollowCheck.Checked`/`Single_Click`/`ResetCapture_Click`/`ApplyPresetCoreAsync`） | 勾选后单次触发电平 = `GenVppBox / 4`（UO 高电平≈Vpp/2，取高电平一半落在 CH4 下降沿中段；1 Vpp→0.25 V 与旧默认一致）；`/set GenVppBox` 静默设值不触发 TextChanged，靠三处入口 Sync 兜底；**用户手动键入实时跟随未实测** |
| **方案组单次源字段** | `Services\PresetStore.cs`（`TrigSingleSource="CH4"`/`TrigSingleEdge="NEG"`/`TrigSingleLevel=0.25`/`TrigSingleFollow=false`）；`MainWindow.xaml.cs` `CaptureCurrentAsPreset`/`ApplyPresetCoreAsync` | 旧 `presets.json` 无字段读默认；应用时 `ApplyTriggerCoreAsync` 后回填，不跟随时才写电平；应用 DG 后 `ApplyFollowAsync(); SyncSingleTrigFollow();`。`PresetEditorWindow` 未收录这 4 项（待办）；往返未验 |
| **后门 `/scpi`** | `MainWindow.TestHook.cs` `DispatchTestHookAsync`；客户端 `scratch\bd.py` | `POST /scpi {"cmd":"…","query":bool}` → `RequireScope()` → `scope.Query(cmd,4000)`/`scope.Write(cmd)`；日志 `[后门 SCPI] cmd → resp`；返回 `{ok,cmd,resp}`。**信号源专用** `POST /dgscpi {"cmd":"…"}` → `_dg.Query/Write`（同样过 HookGuard 黑名单与保存 busy 闸门，日志 `[后门 DG SCPI]`）；12-19 用它真机复核通道耦合命令。**查询与后台 1.5 s 轮询并发会串包/回空/`Unable to read data…`**，只宜写命令或少量回读确认；测量读数从 BMP 截屏目读 |
| **测量门限 99/1** | 仅仪器会话态（无代码改动） | 手册 2-106~107 `:MEASure:SETup:MAX/MID/MIN`；默认 90/50/10 → 写 MAX 99 / MIN 1 → 回读 99/1（MID 50、MODE NORM）。仪器重启/`:MEASure:THReshold:DEFault` 即失。**软件内可调门限 + `NORMal/PRECision` 模式入口是待办（用户明确本次不做）** |
| **复位捕获实测** | `sweep\20261218_094440_…`（1 Hz）、`20261218_094633_…`（1 kHz） | 门限 99/1、初相门开、自动保存开、CH1–4 0.17 V/div、HRES 25M、D=0：1 Hz×1.000000 Vpp（0.5 s/div、`P 10 1` actual 100112 µs）第 1 次通过 φ=−20.7°（480 点/2.4 周期/492.4 mV，释放 2595.112 ms）；1 kHz×1.007799 Vpp（0.5 ms/div、`P 1000 1` actual 1005 µs、跟随源电平 0.25195 V）第 1 次通过 φ=−81.3°（298 点/1.5 周期/497.6 mV，释放 3.506 ms）；1 kHz 截屏：最大值1 556.38 mV、平均值1 178.73 mV、有效值4 424.12 mV、平均值4 368.78 mV、下降时间4 251.23 µs、上升时间4 221.34 µs、峰峰值1 `*****`、顶端值1 863.60 mV、Cnt 1 |
| **疑点（未结）** | 1 kHz CSV / 截屏 | ① RTIMe4 221.34 µs vs 12-17（10/90%）788.9 µs：1% 下限 5 mV，残压平台≈7 mV 已高于下限，疑从平台早期起算，待 CSV 复算 1%–99% 跨越时刻；② CSV 保持段 ch3 恒 0.9407144 V 与截屏连续正弦矛盾；③ `t=0` CH4=0.257 V 与 NEG 0.25 V 触发点相符 |
| **未完成（暂缓）** | — | 100 kHz×1.0 Vpp 复位捕获（手动 100 µs/div、`EspIntervalBox=0.2`）；光标自动定位（`:CURSOR:MODE MANual` + `:CURSor:MANual:TYPE TIME` + `SOURce CHANnel4` + `CAX/CBX`/`CXDELta?`，手册 2-52~57，保存前会关光标）；方案组往返；手动输入跟随；`/scpi` 并发；门限/模式 UI |
| **09:54–10:00 100 kHz 保存异常** | `crash.log` tag `SaveCsv`；`sweep\20261218_095454/095627/095820_…bmp` | 三次自动保存只有 BMP；RAW 读取反复 `Unable to read data…` / `RAW 读取内存波形要求示波器处于 STOP 状态（当前触发状态 WAIT）` 与多次 rescue；09:58:20 那次（before=TD）跑到 ch1/ch2/ch3 RAW ok（09:59:29/09:59:44/10:00:00）后 10:00:01 `示波器未连接`（ch4/restore 失败）→ 进程退出（tasklist 无 ScopeWorkbench）。09:58:20 BMP：100 µs/div、25 Mpts、2 GSa/s、D 0.00 s、WAIT、四通道 510 mV/div、测量栏 Cnt 16/17 疑旧统计（未据其出结论） |
| **现场未收尾（接手先做）** | — | 应用已退出；关窗只关 DG CH1+CH2 输出、**不关电源**（P1-7）；示波器停在 WAIT/100 µs/div/510 mV/div/D=0；电源与 DG 输出状态未知 → 启动软件后 `/state` 查 `gen`/`power`，用按钮关闭并回读确认（间隔 ≥1.5 s，勿频繁开关）。`sweep\~$复位响应测试点表_20261218.xlsx`（165 B）为 Excel 锁文件残留 |

**自动化入口**：`AGENTS.md` §4.6、`docs/DEVLOG-2026-12-16.md` 12-18 节、Obsidian `09 行动清单` 顶部待办与 12-18 callout、`04/05/08/10` 的 12-18 节、`scratch\bd.py`。

### 9.8 12-18 测试报告整理（完善版已交付）

> 详细记录见 `docs/DEVLOG-2026-12-16.md` 12-18 报告整理节、Obsidian `10 实验日志` 对应节。

- **交付物**（`D:\Libraries\Documents\`；原报告 `峰值检测测试报告_20261217.docx` 未改动）：`峰值检测测试报告_20261217_完善版.docx`（**45 页、47 图、33 表**，7,674,662 B）、`峰值检测测试报告_20261217_完善版_预览.pdf`（6,154,275 B）。
- **数据与口径**：报告待测板1/2/3 = `autotest6/autotest8/autotest7` = 此前板①/③/②；通俗命名（差分转单端误差 = 单端正峰 − 差分正峰，原 S2；单端峰值检测误差 = UO 均值 − 单端正峰，原 S3；系统误差 = UO 均值 − 差分正峰，原 Sys，等于前两者之和；系统误差/% = 系统误差 / 差分正峰 × 100%）；正常区 86 公共点（0.1–2.9 Vpp × 3 频去 1.0 Vpp@500 Hz）；结构：一 配置与环境 / 二三四 各板（x.1–x.4 指标、x.5 复位测试占位、x.6 小结）/ 五 对比与结论（表 30 + 8 幅对比图）/ 六 整理说明 / 附录 A–C（表 31–33）。
- **结论**：可用上限 待测板1 **3.7 Vpp**（仅 3.8 Vpp@100 kHz 下垂）、待测板2 **3.7 Vpp**（3.8 Vpp@500 Hz/100 kHz 塌陷，与保持复位比较器阈值≈1.92 V 相符）、待测板3 **2.9 Vpp**（3.0 Vpp 三频同时塌陷、1 Hz 下垂明显）；**不再统一按 3.7 Vpp**；推荐 100 kHz、0.8–1.8 Vpp（三板 |系统误差| ≤ 2.9 mV）。
- **脚本/流程**（`C:\Users\hp\WorkBuddy\2026-12-15-16-06-10\scratch\report_build\`）：`charts.py`（38 张曲线 PNG：17.0×8.2 cm、300 dpi、图名在上、图例在下、频率轴至 100 kHz、幅度轴 0.2 V 主刻度/0.1 V 次网格）→ `build.py`（BLOCKS → docx，模板 `scratch\report_inspect\src_copy.docx`，直写完善版路径）→ 复制 `out_check.docx` → `topdf.ps1`（Word COM 导出 PDF、统计页数）→ pymupdf 渲染 `pages\pNN.png` 抽查 → 复制预览 PDF。只改文字/题注时只需重跑 `build.py`。
- **版式要点**：图题在图下、表题在表下（图片段/表格末行 keepNext 与题注同页，表题段无 keepNext，小表整体不跨页）；负号统一 U+2212（`docx_kit.esc()` 正则，保护日期/型号中的 ASCII 连字符）；校验：47 个图题紧随图片段、33 个表题紧随表格、无 ASCII 负号残留。
- **待交接**：① 三块板复位测试未做（报告 2.5/3.5/4.5 为占位）；② 报告 1.2 节「±2.5 V 经 100 Ω 电阻分压得 ±1 V 复位信号」「ESP8266 由示波器单独供电」待用户核对；③ 原报告 10:40 Word 保存是否并入待确认；④ `D:\Libraries\Documents\~$检测测试报告_20261217.docx` 为残留锁文件；⑤ p41 一处 U+2212 负号在行末断行，未处理。

**自动化入口**：`AGENTS.md` §4.6、`docs/DEVLOG-2026-12-16.md` 12-18 报告整理节、Obsidian `00/02/05/07/08/09/10`。

### 9.9 12-18 下午：复位响应测试分析并入报告（报告 58 页 / 58 图 / 38 表）

> 详细记录见 `docs/DEVLOG-2026-12-16.md` 末尾「12-18 15:20~16:10」节、Obsidian `10 实验日志` 对应节。只做离线分析与文档更新，未碰仪器、未改源码。

- **输入**：`C:/Users/hp/Documents/ScopeWorkbench/sweep/复位响应测试点表_20261218.xlsx`（26 测点：板① 9、板② 8、板③ 9；**板归属以测点表 B 列为准**，编号前缀/文件名时间戳/JSON 不可信）；`sweep\` 下 12-18 13:40–15:30 的 BMP/CSV/JSON 帧。报告板号：待测板1=板①（场效应管复位，autotest6）、待测板2=板③（TMUX7219RQXR，autotest8）、待测板3=板②（上一版三极管，autotest7）。
- **分析脚本/数据**（本工作区 `C:\Users\hp\WorkBuddy\2026-12-18-15-31-28\analysis\`）：`analyze5.py`（`reset_points.json`，27 项：24 OK / 3 BAD_CSV / 1 NO_CSV_SCREEN）→ `mk_reset_data.py`（`reset_data.json`，已拷到 `report_build\`）。
- **口径**（报告新增 1.6 节）：`t_rel` = CH3 钳位（>0.62 V 或 >1.88 V）最长连续游程终点；`tf` = CH4 下降沿 50% 穿越；`V_res` = 钳位区间 CH4 末 20% 均值（报告只用绝对残压 mV；16:2x 起不用残压比）；`V_hi` = 前 8% 中值；`t_dis` = 90%→10%；`t_chg(99%)` = 释放到 UO 升到 V_res+0.99(V_hi−V_res)；φ = 释放后 CH3 拟合 `A·sin(ω(t−t_rel)+φ)+DC`（skip 0.5T @≥10 kHz / max(30 µs, 0.02T) @≤1 kHz，φ≤0 过初相门）。1 Hz 组只看放电/残压；充电考核点 100 kHz（B/C/E），t_chg(99%) < 1 ms 通过。CSV 时间轴可信（实测频率/幅度与设定一致）；**JSON 的 generator/timebase/scale 与文件名前缀取自界面输入框，不可用**。
- **异常帧**：`142003`（板① E 100 kHz 2.9 Vpp）CSV 坏块 → 截图读数（V_hi 1.426 V、V_res 33.33 mV、t_dis 2.208 µs、10–90% 1311.3 µs）；`140819`（板③ D 10 kHz 1.0 Vpp）无 CSV → 截图（0.496 V、5.0 mV、t_dis 209.29 µs、10–90% 322.20 µs、hold 2.45 ms 估读）；`135655`（板③ B 3.7 Vpp）、`141202`（板③ D 1 Hz 1.0 Vpp）CSV 错帧（实为 10 kHz 稳态 / 1 Hz 2.9 Vpp 稳态）且截图无复位段 → 缺测待重测；备用帧 `133222`（疑板③ B 早期、100 kHz 3.715 Vpp）仅作 3.5 节参考注未计统计（残压 18.4 mV、t_dis 114.5 µs、t_chg 1571.1 µs、φ +170.2°）。
- **结果**：待测板1 t_dis 0.827–1.261 µs（1 Hz 7.95 µs 仅上限）、残压 14.5–21.9 mV（3.7 Vpp 组 21.1–21.9 mV，1.0 Vpp 组 14.5–17.5 mV；E 点截图 33.33 mV）、100 kHz t_chg：1.0 Vpp 399.2 µs 过 / 3.7 Vpp 1782.3 µs 不过 / 2.9 Vpp 截图 10–90% 1311.3 µs 不过；待测板2 残压最低 0.02–9.35 mV（高幅）、4.23–5.61 mV（1.0 Vpp 组 4.23–5.00 mV，D 10 kHz 截图 5.0 mV；E 点 5.61 mV）、t_dis 106–120 µs、t_chg：1.0 Vpp 440.9 µs 过 / 2.9 Vpp 1225.7 µs 不过（B、D 1 Hz 缺测）；待测板3 残压最高 18.5–25.0 mV（2.9 Vpp 组 18.5–22.0 mV；1.0 Vpp 组 20.4–25.0 mV，C 100 kHz 24.98 mV 最高）、t_dis 30.9–50.4 µs、t_chg 6318.9 µs（1.0 Vpp）/ 22984.6 µs（2.9 Vpp）全部不过（约另两板 13–16 倍）。22 个 CSV 测点 13 个过初相门（59%）。
- **交付物**（`D:\Libraries\Documents\`；原报告未改；上一版备份在 `report_build\backup_1211\`）：`峰值检测测试报告_20261217_完善版.docx` **58 页、58 图、38 表**（9,627,191 B）+ `…_预览.pdf`（7,996,862 B）。`build.py` 新增 `RESET/RP/rp/rv`、`tab_reset`/`tab_shot`/`reset_section`、1.6 节、5.3 复位响应对比；`charts_reset.py` 新增 `wave_fig/metric_fig/cmp_fig/to_png`（r1/r2/r3_wave、r1/r2/r3_metric、cmp_reset、shot_*.png）。新图号 16/17/18、31–35、48/49、58；新表号 12/13、23/24、34。
- **待办**：① 重测待测板2（板③）B 点 100 kHz 3.7 Vpp、D 点 1 Hz 1.0 Vpp；② 是否用 `133222` 补板③ B 待用户确认；③ 测点表 K–T 列未回填；④ 报告 1.2 节两处（100 Ω 分压 ±1 V、ESP8266 由示波器单独供电）仍待用户核对。

### 9.10 12-18 16:2x：报告残压口径改为绝对残压（mV），不用残压比

- **用户指正**：“不要用残压比，而是用实际的残压（mV）”。
- **改动**（`report_build\charts_reset.py`、`build.py`）：`metric_fig(b)` 左图由残压比 % 改为 V_res/mV（纵轴上限 板1 40 / 板2 12 / 板3 30 mV，刻度 10/2/5）；`cmp_fig()` 左图改 100 kHz 残压 mV（0–40 mV），柱标数值；“残压比”列从表 12/23/34 删除（11 列 → 10 列），表 35 对比行改为“复位残压 V_res（100 kHz）/mV”；1.6 定义、各板 x.5 正文/图题、x.6 小结（5）、5.3（1）、5.4（7）、六（8）全部改为 mV 表述（如 待测板1 3.7 Vpp 组 21.1–21.9 mV、1.0 Vpp 组 14.5–17.5 mV、E 33.33 mV；板2 0.02–9.35 / 4.23–5.00 / 5.61 mV；板3 18.5–22.0 / 20.4–25.0 mV，C 24.98 mV 最高）。
- **产物**：仍 **58 页 / 58 图 / 38 表**；本地 `out_check.docx` 9,636,708 B、`out_check.pdf` 7,992,462 B（PDF 文本“残压比/ratio”=0）；PDF 已覆盖 `D:\Libraries\Documents\峰值检测测试报告_20261217_完善版_预览.pdf`；**D 盘 docx 16:2x 仍被 Word/WPS 占用，覆盖未完成**（新版在 `report_build\out_check.docx`，关闭后复制）。残压比版（58 页，9,627,191 B / 7,996,862 B）备份在 `report_build\backup_1218_58p\`。
- **未决（软件保存问题）**：用户同日报告“每次保存很久（貌似前后保存两次）、保存期间动示波器会覆盖已保存图片”；诊断见下一节/DEVLOG，修复待定。

---

## 10. 2026-12-19 增量（审计修复收口 / 双通道耦合实测 / 紧凑显示 / 通道耦合复核）

> 分支 `fix/audit-2026-12-15`，HEAD **`27bf66f`**（在 `17a219b` 布局定稿之上 18 文件 +773/−235，已推 GitHub）；Release 编译 0 error；离线自检 `AuditFixSelfTest` **385/385**、`GenCommandSelfTest` **160/160**、`ScopeClientSelfTest` 15/15 全绿；配套 Obsidian 知识库 00/02/05/06/07/08/09/10 已同步。

### 10.1 审计修复收口（12-19）

- **单实例互斥**：`App.xaml.cs` 静态 `_singleInstanceMutex` 保活；第二实例 `OpenExisting` 重试 6×100ms 后退出；`_showMainEvent` 对所有模式唤醒主窗。
- **后门黑名单**：`Services/SaveEntryPlanner.cs` `HookGuard.IsForbiddenScpi` 按 `;` 拆子命令逐条判 + 拦截含 `\r`/`\n` 注入（`AuditFixSelfTest` 新增 7 项）。
- **校准闸门**：`RunAutoCalibrationAsync` 的 Couple 前置 try/catch/finally 确保 `_deviceOpGate.Release()` 不泄漏。
- **托盘**：`EnsureTrayIcon()` 幂等安装；`MainWindow_Closing` 开头 `if (e.Cancel) return;`（隐藏到托盘不断连/不清 CTS）；`TrayIcon.Dispose` 补 `DestroyIcon`、删除图标并清菜单；`/uimode`/`/show` 同步 `ShutdownMode`。
- **校准页**：删除 `CalMinTolCheck` 重复注册；相位 ToolTip 0.5°→1.0°。
- **后门**：`TestClick` 先校验存在/可用再防抖再执行；`TestSet` 拒绝 `IsEnabled=false` 控件；`/save rawMemory` 支持 bool/字符串/数字。
- **Couple 文案/收尾**：模式名与状态文案区分单通道/双通道耦合/差分双通道；收尾差值框复位 0/180/0。
- **`Log()` 去重**：非 UI 线程统一 `BeginInvoke(() => Log(message))`，只在 UI 线程写 `TestLogAppend` + 日志框（修复 `/logs` 每条后台日志两遍）。

### 10.2 双通道耦合自动校准实测（1 kHz / 1 Vpp）

- 条件：Couple 模式、每臂 0.5 Vpp、最小容差 0.02%/0.2mV/0.02%/1.0°/0.05%、最多 12 轮；耦合读回 `FREQ=ON PHAS=ON PHAS:DEV=180`。
- 结果：评分 29.849（第 1 次）→ 1.087（第 12 次，最大迭代次数止）；最终 CH1 0.50006 / CH2 0.50018 Vpp、相位差 179.1°、频率 1000 Hz；DG CH1 0.503789 Vpp/−0.000741 V、CH2 0.504640 Vpp/+0.000941 V。**0 个达标**：CH2 归一化幅度误差 0.036%、不平衡 0.024%，均超过最小容差 0.02%。
- 落表：校准表新增 2 条 `Mode=2 (Couple)`（Channel 1/2，TargetScopeChannel 1/2，NominalVpp 1，ArmRatio 0.5，CoupleDevDeg 180.6，Pass False），总计 287 条；结果表「1/1 个点已保存，0 个达标」。
- 收尾：示波器原设置恢复 15 项（RUN）；DG 两路输出关、耦合全关；卡片联动回读显示 DG 实际值。**待用户决定**：最小容差幅度/不平衡是否由 0.02% 放宽到 0.05%。

### 10.3 显示紧凑舍入（仅显示，不改真值/下发）

- `Controls/NumberUnitBox.xaml.cs`：新增 `_compactDisplay` 与 `SetBaseValueCompact(baseValue, silent, preferredUnit)` / `ClearDisplayRounding()` / `FormatShown`：完整精度放得下 5 字宽标准输入框就保留，否则小数位 5→0 逐位舍入直到不扩宽（`abs<1e-4 || >=1e7` 沿用 G6）。`Text`/`Value` 保持完整精度；用户手改文本清 `_compactDisplay`；`Commit`/单位切换对未改动的舍入文本直接返回，不污染真值。
- 回填接入：`MainWindow.SetGenDisplay` / `LinkSet`、`ReadDgStatusCoreAsync`、`ApplyDgHardwareReading`、`LoadGenSnapshotToUi`、`ApplyCalLinked`、方案应用 4 处。实测：`GenVppBox 0.504 V (0.5037889)`、`GenOffsetBox -741 uV (-0.000741)`、`GenHighBox 251.2 mV (0.25115345)`、`GenLowBox -252.6 mV (-0.25263545)`，卡片不扩宽（截图 `swb_compact.png`/`swb_couple.png`）。

### 10.4 通道耦合按手册 + 真机复核重做（12-19 晚）

- **DG4102 fw 00.01.12 真机结论**：`:COUP?` → `FREQ:ON,PHASE:OFF,AMPL:OFF`；`:COUP:FREQ/PHAS/AMPL ON|OFF` 单项有效；关系 `f2=f1+FREQ:DEV`、`p2=p1+PHAS:DEV`、`V2=V1+AMPL:DEV`（基准 CH1）；`:COUP ON/OFF` 是三项一起开/关总开关（会覆盖单项）；`:COUP:CHAN:BASE` 报 `-113`，必须写 `:COUPling:CHANnel:BASE`；`APPL` 会清耦合状态。
- **原“摆设”根因**：① `SignalGeneratorWindow.ApplyChannel_Click` 总开关放最后覆盖三项且基准通道用 `:CHAN` 报错；② 发生器卡不回读耦合，界面与设备脱节；③ 校准 `ApplyDgCouple` 未清 `FREQ:DEV` 且开关在差值前。
- **修改**：`DgCommandBuilder` 新增 `NormalizeCoupling` / `BuildCouplingCommands`（差值先行、开关在后、范围钳位 0–160MHz / 0–360° / 0–20Vpp、不含总开关）/ `BuildCouplingBaseCommand` / `TryParseCouplingSummary`；`DgController` 新增 `DgCouplingState` / `ReadCoupling()`，`SetCoupling` 改走新组装器；`MainWindow` 将耦合并入 `ApplyGeneratorCoreInnerAsync` 同一 `WriteSequence`（随应用/开启输出原子下发），写后 `ReadCoupling` 回读比对（日志「通道耦合已下发并回读一致：…」/不一致记目标与实机），`ReadDgStatusCoreAsync` 回读耦合并写回卡片（连接/读取/应用/输出都刷新）；完整功能页总开关与单项联动 + 读回同步；`CalibrationRunner.ApplyDgCouple` 显式 `FREQ:DEV 0` / `AMPL:DEV 0`、差值先行；新增 `/dgscpi` 后门（POST `{"cmd":"…"}` → `_dg.Query/Write`，过黑名单与保存闸门，日志 `[后门 DG SCPI]`）。
- **真机验证**：频率耦合 ON + 差 50 Hz（CH1 2000 → CH2 2050）；相位耦合 ON + 90°（CH1 30° → CH2 120°）；幅度耦合 ON + 0.3 Vpp（CH1 1.2 → CH2 1.5）；外部 `/dgscpi` 改耦合（`FREQ:DEV 75`）后点「读取」卡片自动勾选并显示 75 Hz；收尾 `COUP=FREQ:OFF,PHASE:OFF,AMPL:OFF`、两路输出 OFF、`SYST:ERR? 0,"No error"`。
- **自检/文档**：`tools/GenCommandSelfTest` 新增 `RunCouplingCommands` 18 项（共 160 项）；§9.7 后门表补 `/dgscpi`。

### 10.5 推送方法备忘

- 本机网关被 Watt Toolkit MITM 时用 OpenSSL 后端 + 合并 CA：`git -c http.sslBackend=openssl -c http.sslCAInfo=C:/Users/hp/AppData/Local/Temp/combined_ca.pem push`（`git-credential-manager.exe` 路径警告无害）；`ls-remote` 确认远端 `27bf66f`。

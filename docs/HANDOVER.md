# ScopeWorkbench 项目交接文档

- 更新日期：2026-12-15
- 项目：`D:\Libraries\Projects\ScopeWorkbench`（.NET 8 / WPF / WinExe x64 / SDK 风格 csproj）
- 当前基线：12-13 → 12-14 功能批次已整体提交（`e618178`）；12-15 信号发生器卡双通道（`971815c` → `cae5ffc` → `d9bef5c`）已收尾；`git log --oneline -30` 可看全貌
- 配套文档：`docs/DEVLOG-2026-12-15.md`（**12-15 双通道 / 对齐 / 静默验证教训，最新**）、`docs/DEVLOG-2026-12-13_14.md`（**12-13/14 开发经历与经验教训 T1–T12**）、`docs/AUDIT-2026-12-11.md`（审计）、`docs/UI-RESTRUCTURE-DESIGN.md`（重构设计契约）、`docs/UI-TOKENS.md`（令牌说明）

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
| `MainWindow.xaml` | **只剩顶栏 + ScrollViewer + 13 张卡的 `<cards:XxxCard/>` 组合**（约 10 KB） | 卡片内容不要往这里加了 |
| `MainWindow.xaml.cs` | 全部事件处理器（含 42+ async void）、仪器操作核心、`ChanRow` 记录、约 60 个**同名私有转发属性**、信号源双通道快照 `GenChState` + `GenChannelCombo_SelectionChanged` | 转发属性形如 `private TextBox LogBox => LogCard.LogBox;`，让老代码按原名访问卡片内控件；**访问卡内控件前必须先在 MainWindow 加同名转发属性，否则 CS0103**；卡片纯视图，业务逻辑全在这里 |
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
| `Services/DgCommandBuilder.cs` | 纯函数命令组装器（灰化矩阵 + 下发序列 + 回读查询）；方法均带 `int ch = 1` 默认参数：`BuildApplyCommands(..., ch)` / `BuildFunctionCommand(..., ch)` / `QueryFunctionFor(ch)` / `QueryCommandFor(..., ch)`；`QueryFunction` 常量保留为 CH1 | 改命令必须同步跑 `tools/GenCommandSelfTest`（142 项）；新增 `:SOUR2` 前缀断言在 `RunReadbackCommands` 末尾 |
| `Controls/Cards/GeneratorCard.xaml(.cs)` | 信号发生器卡：卡头（标题+chip 两列无按钮），字段 Grid **11 列**（0 标签/1 字段/2 空隙，重复四组）三行逐列对齐：行 A 通道·波形·频率·相位；行 B Vpp·偏置·高·低；行 C 占空比·脉宽·对称度·上升沿 | **不新增行**（高度不变）；列定义 0..10 共 11 列，行 B/C 必须从列 0 起（曾插通道组导致多一列，见 d9bef5c）；`GenChannelCombo` 必须 `HorizontalAlignment="Left"`（否则在 126 宽字段列里居中偏右 23px） |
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
| `971815c` | 信号发生器卡双通道：DgCommandBuilder/DgController 通道化（默认 `ch=1`）、`GenChState` 快照、CH2 SCPI 真机验证、自检 +6 条（共 142 项） |
| `cae5ffc` | 通道切换从卡头按钮改为行 A 第一列下拉 `GenChannelCombo`（不新增行，高度不变） |
| `d9bef5c` | 行 B/C 回到列 0 起逐列对齐（11 列，不多出一列）；`GenChannelCombo` 左对齐（左缘 873 齐平） |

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

# 信号发生器命令组装自检（不需要真机，142 项应全绿；改 DgCommandBuilder/DgController 后必须跑）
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
- **测试**：`ScopeClient` 有硬件无关自检（`tools/ScopeClientSelfTest`，10 项）；信号源命令组装有离线自检（`tools/GenCommandSelfTest`，142 项）。UI/布局与 SCPI 时序仍无自动化，靠编译 + 静默 UIA 坐标断言 + 真机手工。


# AGENTS.md — 接手 ScopeWorkbench 前先读这里

> 本文件是写给任何 AI / 新接手开发者的**强制入口**。项目知识不在某个人的脑子里：
> 手册、实测结论、踩过的坑、硬件环境事实都写在下面列出的文件里。
> **规则：动手前先查；每解决一个新问题，当场回填（不要等用户提醒、不要等上下文被压缩）。**

## 1. 知识在哪里（按优先级查，别问用户）

| 位置 | 内容 | 何时读 |
|---|---|---|
| `docs/HANDOVER.md` | 架构地图、UI 契约、真机坑位表、验证流程、§9 最新增量 | **任何改动前必读** |
| `docs/DEVLOG-2026-12-16.md`（最新 DEVLOG，按日期找最新一篇） | 当天需求、根因、验证数据、环境恢复状态 | 改了东西/排查问题前读；**解决后追加新节** |
| `docs/datasheets/MSO5000_ProgrammingGuide.md`、`docs/datasheets/MSO5000_UserGuide.md`、`docs/datasheets/SPD3303X_QuickStart.md`、`DG4000_ProgrammingGuide_CN.chm` | 仪器官方手册（已转文本，直接 Grep 关键词，如 `:WAV:MODE`、`:SINGle`、`:TRIG:SWEep`） | **任何仪器相关功能/保存/采集问题，先查手册再动手** |
| Obsidian 知识库 `D:\Libraries\Projects\Obsidian\Obsidian\ScopeWorkbench\ScopeWorkbench 00..09 *.md`（与源码仓库分离） | 主题化速查：02 仪器与硬件（协议/坑位）、04 数据与配置、05 测试与构建（验证规程/脚本）、07 历史与决策、08 源码索引、09 行动清单 | 找行号/找约定/找历史决策；**改完按 `docs/HANDOVER.md §8.3` 回填 02/05/08 → 00** |
| 实测脚本与数据 `C:\Users\hp\WorkBuddy\2026-12-15-16-06-10\scratch\`（`appctl.py` 为后门客户端；`pd_sweep_hook25m.py` 为 1 Hz–100 kHz 扫频；`pd_meas.py` 为 CSV 分析口径；`pdtest\*.log` 为逐点日志） | 峰值检测板实测流程、口径、历史数据 | 做硬件测试时直接用/改 |
| 用户级记忆 `C:\Users\hp\.workbuddy\USER.md` | 用户偏好（极度反感直接对仪器发 SCPI、走手机服务远程 API、为省事降低存储深度） | 首次进入会话 |

## 2. 项目与硬件现场（2026-12-16 实测事实）

- 项目：`D:\Libraries\Projects\ScopeWorkbench`（.NET 8 WPF，`bin\Debug\net8.0-windows\ScopeWorkbench.exe`）。
- 仪器：示波器 RIGOL MSO5354（169.254.164.194:5555）、信号源 DG4102（LAN 169.254.102.87:5555 / USB VISA）、电源 SPD3303X-E（VXI-11，169.254.102.100；串联 15 V/0.2 A 给峰值检测板 ±15 V）、ESP8266（192.168.137.13:8080，换频复位；方案A 见 §6）。
- **仪器地址/端口/源码（用户 12-16 要求必须记录在此，别再问）**：
  - 示波器 RIGOL MSO5354：`169.254.164.194:5555`（TCP raw SCPI）；数据手册 `docs/datasheets/MSO5000_ProgrammingGuide.md`、`MSO5000_UserGuide.md`。
  - 信号源 RIGOL DG4102：LAN `169.254.102.87:5555`（资源 `TCPIP::169.254.102.87::5555::SOCKET`）/ USB `USB0::0x1AB1::0x0641::DG4E184350235::INSTR`；峰值检测板用 CH1。
  - 电源 SIGLENT SPD3303X-E：`169.254.102.100`（VXI-11）；CH1/CH2 串联 15 V/0.2 A（CH2 设 15 V）。
  - ESP8266：`192.168.137.13:8080`（TCP，STA 静态 IP，连电脑热点 SSID `test` / `234567890`；AP 模式 `ESP8266_CTRL`）。**固件源码：`D:\Libraries\Projects\AndroidStudioProjects\Peak_Detect\ESP\ESP.ino`**。命令协议：`1` → GPIO0 HIGH（回 `GPIO0 -> HIGH`）、`2` → GPIO0 LOW（回 `GPIO0 -> LOW`）、`S` → 回 `GPIO0 STATE HIGH/LOW`、`P <freqHz> <cycles>` → 先回 `GPIO0 PULSE BEGIN …` 再阻塞发脉冲、结束回 `GPIO0 PULSE DONE …`、`MODE ?`/`MODE AP`、`WIFI <ssid> <pass>`、`WIFI CLEAR`。GPIO0 = D3（启动脚，上电不能被外部拉低）；**固件没有专门 RESET 命令，但 `1`/`2` 带回执 → 方案A 顺序事务（保持复位→写 DG→回读→释放复位）不改固件即可实现**。
  - 热点启动脚本：`D:\Libraries\Misc\热点启动\`（`startCheckMobileHotspot.vbs` 隐藏跑 `checkMobileHotspot.ps1`，脚本先等联网再开热点）；软件 `Services/HotspotLauncher.cs` 只启动该 vbs，自动连接时若无 192.168.137.x 则启动并轮询 ≤20 s。
- 峰值检测板测试接线：CH1=XI_P，CH2=XI_N，CH3=XI_SE，CH4=UO；DG CH1 → 单端转差分转接板 → XI_P/XI_N；误差 = UO 直流 − XI_SE 实际峰值（≈0.5 V）；当前 C10 = 100 pF。
- 方案「方案1」默认：CH1–4 0.17 V/div、偏置 0、BW 20M、DC、1X；MATH1 = CH1−CH2；时基 0.5 s/div；**高分辨率 / 25M**；DG CH1 1 Vpp 0° 输出 ON。注意方案里 CH4 触发 0.3658 V 在 UO≈0.49 V 上永远不过阈 → 实测扫频时把触发改为 **CH3 正沿 0 V**（软件界面设置即可，不改方案文件；若改方案预设先问用户）。

## 3. 硬规则（用户反复强调，违反必返工）

1. **不要绕过软件直接对仪器发 SCPI**（曾把仪器弄卡死）。所有设备动作走 ScopeWorkbench 自身；软件不好用就改软件（如为 AI 留测试后门）。
2. **不要走「手机服务」远程 API**（192.168.137.1:8765）。自动化统一走软件自带**测试后门** `http://127.0.0.1:18765`：
   - `GET /health`、`GET /state`（设备状态 + 当前页所有命名控件值）、`GET /logs?since=N`
   - `POST /click {"target":"控件Name或AutomationId"}`、`POST /set {"target":"控件","value":…,"unit":"V"}`（NumberUnitBox 设值后会补发 Enter 触发提交钩子 → 校准联动生效）
   - `POST /save {"prefix":"可选","directory":"SaveDirectory 下子目录","waveform":true}` → 与界面保存同一条 `SaveToPrefixCoreAsync` 路径（BMP+CSV+JSON）
   - 客户端：`scratch\appctl.py`（`App.state()/logs()/click()/set()/wait_log()`）。
3. **示波器垂直挡位/时基用软件「跟随源」**（勾选 `BatchFollow` + `FollowDgFreqCheck`，换频勾 `EspFollowFreqCheck`），不要手动设挡位掩盖问题。
4. **绝不降低存储深度来换保存成功**（必须保持高分辨率 / 25M）。保存失败按 §4.1 的「单次采集完整帧」流程查，不要降级。
5. **信号源幅度用自动校准匹配**：峰值检测链路标称 1 Vpp（差分）→ 每臂 0.5 Vpp 时，DG 实际需要 1.024–1.034 Vpp 并带 −4…−7 mV 偏置（频响/衰减）。改频前先确认校准表命中，跟随源/联动自动填 `GenVppBox`/`GenOffsetBox`；不要手动把 DG 设成 1.000 Vpp。第二页 `AutoCalibrationPage` 运行/维护校准表 `C:\Users\hp\AppData\Roaming\ScopeWorkbench\calibration.json`。
6. **保存都要留余地**：批量测试每点至少存两次（A/B 一致性）、失败自动重试；不要把超时/失败当一次性事件。
7. **测试流程**：先手动走通一遍，再脚本批量；批量时**每完成一个测试点立刻输出对应日志行**；结合软件保存的 BMP 截图确认波形/挡位/无削顶；不要置前抢焦点，不要点鼠标（用后门）。
8. 改代码后：`dotnet build ScopeWorkbench.csproj -c Debug` 目标 0 错 0 警；改 `ScopeClient`/DG 命令/校准逻辑跑对应离线自检（见 HANDOVER §6）。仪表操作结束**恢复现场**（DG 输出、电源开关、方案、Follow 勾选状态写进日志/DEVLOG）。

## 4. 关键实测结论（别再重新踩）

### 4.1 MSO5000 25M/HRES 保存失败根因与修复（2026-12-16）
- 现象：25M + 高分辨率 + 0.5 s/div，保存时 `:STOP` 若落在运行/触发中（AUTO/TD/慢扫描），`:WAV:DATA?` 永不返回（~8 s 超时，重试/等待 8 s 无效；`:WAV:PRE?` 正常）。
- 手册结论（`docs/datasheets/MSO5000_ProgrammingGuide.md` §`:WAV`/`:SINGle`/`:TRIG:SWEep`）：屏幕波形 `:WAV:SOUR→:WAV:MODE NORMal→:WAV:FORM BYTE→:WAV:DATA?`；内存波形须 STOP 后 `RAW`+`STAR/STOP` 分批；`:SINGle` = 单次触发后自动 STOP（完整一帧）；`:TRIG:STAT?` 返回 TD/WAIT/RUN/AUTO/STOP；`:TFORce` 强制触发；时基 ≥200 ms/div 为慢扫描。
- 修复（`MainWindow.xaml.cs` `SaveToPrefixCoreAsync` + `TrySingleCompleteStopAsync`/`RestoreTriggerSweepAsync`）：保存前若未 STOP → 发 `:SINGle` 等「离开 STOP → 回到 STOP」；`WAIT` ≥1.2 s 自动 `:TFORce`；超时才回退 `:STOP` 并按 `:ACQ:MDEP?` 等停稳（0.8–4 s）；结束恢复 `:TRIG:SWEep?`。若 STOP 帧不完整（脏 STOP）→ CSV 失败时自动重取一帧单次采集并重拍截图（`rescue shot`），最多 4 次。诊断日志写 `C:\Users\hp\AppData\Roaming\ScopeWorkbench\crash.log`（tag `SaveCsv`）。
- 实测：运行中保存 6/6 成功（6.5–8.9 s）；脏 STOP 自动 rescue 成功（16.4 s）；已是 STOP 0.9 s。单次采集自然 STOP 的帧可读（~0.1 s/通道）。

### 4.2 自动校准 / 联动
- 校准表：`calibration.json` Version 3，键 = DG 通道 × 模式 × 目标示波器通道 × 标称差分 Vpp × 每臂系数 × 频点；本电路 1 Vpp 差分 ×0.5 → 每臂 0.5 Vpp。
- 2026-12-16 实测已覆盖 16 频点（1,2,5,10,20,50,100,200,500,1k,2k,5k,10k,20k,50k,100k Hz），DG 实际 Vpp ≈ 1.0238–1.0343 V、偏置 −4.7…−6.7 mV（详见 `docs/DEVLOG-2026-12-16.md` 扫频表）。
- 联动：第二页 `CalLinkCheck` 开；第一页改频率提交（LostFocus/Enter/UnitChanged）→ 查表 → `GenVppBox/GenOffsetBox` 填 DG 实际值 → 点「应用」下发（并触发 ESP 1 ms 复位、跟随源挡位/时基）。**后门 `/set GenFreqBox` 已补发 Enter 触发该钩子**；脚本里设完频率等 `[校准] 联动（改频率）` 日志出现再点 `GenApplyButton`（偶发竞态：立刻点会用到上一次的值）。

### 4.3 测量口径（峰值检测板）
- 解析软件保存的 CSV（`time_s,ch1_v,ch2_v,ch3_v,ch4_v`，屏幕 1000 点、已是实际电压）：`scratch\pd_meas.py` 的 `analyze_csv(path,freq)`：
  - XI_SE（CH3）：max、min、top（峰值 2% 平台均值）、fit_peak（正弦拟合峰值）。
  - UO（CH4）：mean（直流）、max、min、ripple。
  - 误差（mV）：`err_max = UO_max − XI_SE_max`，`err_top = UO_top − XI_SE_top`，`err_dc = UO_mean − XI_SE_fit_peak`，`err_dc_vs_max = UO_mean − XI_SE_max`；至少同时报告 max 与 top 两种口径。
- **读 UO 必须用 CH4 细挡位**：跟随源给的 0.18 V/div 下 CH4 只有 3 个码（485.66/494.33/503.01 mV，LSB 8.67 mV），UO 真实纹波只有 **1.8–6.2 mV p-p（多数 2.64 mV）**，粗挡位把它量化成「8.7–17.3 mV 跳动」的假象。做法：每次 `GenApplyButton`（跟随源把 CH4 复位成 0.18/0）之后重新下发 `CH4 20 mV/div + 偏置 −500 mV`（`/set CH4.ScaleBox 0.02 mV`、`/set CH4.OffsetBox -0.5 V`、`POST /applych {"ch":4}`），CH4 LSB → 0.87 mV，±80 mV 窗口以 +0.5 V 为中心（脚本体内有 0.42–0.58 V 防削顶断言）。
- **Rigol `:OFFS` 符号是反的（用户 12-16 纠正）**：屏幕中心电压 = **−OFFS**。要把 +0.5 V 拉到屏幕中心要写 **−500 mV**；写 +500 mV 会把 0.5 V 推出 8 格屏外 → BYTE 削顶成单码 raw=255 → 读数变成 −0.39 V 一类假值。CSV 换算公式 `(raw − yorig − yref)×yinc` 正确，不用改。给任何通道加偏置都先反号。
- **1 Hz–100 kHz 实测结论（C10=100 pF，25M/HRES；细挡位 CH4 20 mV/div −500 mV；每频点 3 帧、相邻帧间隔 ≥10 周期）**：48 帧 err_dc（UO 均值 − XI_fit）= **−2.26…+3.38 mV，均值 +0.74，|max| 3.38 mV**（预算 5 mV，余量 ≥1.6 mV）；16 个频点均值 −0.42…+2.02 mV。err vs max −4.8…+1.0 mV（max 受 CH3 码格上偏，作保守上界）；err vs top +5.4…+9.0 mV（天然低估，仅趋势）。数据：`scratch\pdtest\sweep_fine.json/_summary.json`、`sweep\c100p_fine\`（脚本 `scratch\pd_sweep_fine.py`、`summarize_fine.py`）。旧粗挡位结果（`sweep_c100p_25m_summary.json`，A/B/C）只作对照：err_dc −0.8…+3.2、单帧最坏 +4.3/−3.7。

### 4.4 LTspice 仿真口径与 C10 结论（2026-12-16）
- 网表来源：`D://DownloadData//Netlist_Schematic1_1_2026-12-13.txt` = 峰值检测板（OPA4192 差放、TLV1832 比较、C10 跨 XI_SE↔`$1N101`（U1B IN−，R4=1 kΩ 接 UO）、C2=2.2 µF 保持、Q2 复位）；`Netlist_Schematic1_2_2026-12-15.txt` = 转接板（THS4531A 单端转差分 0.5×、DG413 复位注入、ESP8266、SMA 监测口/排针）。两板 2×4 排针 H1/H2 对接（+15/GND/−15/UO/XI_P/XI_N/XI_SE/TEST），峰值检测板插在转接板上。
- 仿真模板 `scratch\c10sim\base.net`：**A 必须 = 0.5**（XI_P/XI_N 各 0.25 V 峰值、差分峰值 0.5 V）；旧 A=1.9 是错的（差模 1.9 V）。仿真里 C10 写法：`.param CX 100p` + `C10 1831_IN+ 1831_IN- {CX}`（模板本身**不含 C10**，要插入）。
- 本机 LTspice 并发：**≥4 个 `-b` 同时跑会卡死/超时**，保持 ≤3；1 kHz 长窗约 50–70 s/点，10 kHz/100 kHz 约 10–13 s/点；结果 `scratch\c10sim\c10_matrix2.json`。
- 矩阵误差（mV）：1 kHz 与 C10 无关（+0.6…+1.6，噪声 ±0.4）；10 kHz 随 C 单调升（100p +1.41、150p +1.98、220p +2.28）；100 kHz 68–82p 见顶后回落（100p +1.64、150p +0.68、180p −0.83、220p −2.34、330p −8.10），过零点 ≈160–165 pF。与实测 100 pF 量级一致（100 kHz 仿真 +1.64 vs 实测 +1.26）。
- **C10 推荐：100 pF，C0G/NP0，50 V，0402，Murata `GRM1555C1H101JA01D`；现板已是 100 pF，无需改动。禁用 ≥220 pF（100 kHz 超预算）。料号陷阱：`GRM1555C1H100JA01D` = 10 pF（100=10×10⁰ → 10 pF），不是 100 pF。** 详见 `docs/DEVLOG-2026-12-16.md` §9.3/§10。

### 4.5 环境/工具路径
- Python：`D:\InstallData\ProgrammingTools\Environment\python\python.exe`；LTspice：`D:\InstallData\EmbTools\ADIL\Tspice\LTspice.exe`。
- 软件日志/配置：`C:\Users\hp\AppData\Roaming\ScopeWorkbench\`（`crash.log`、`settings.json`、`presets.json`、`calibration.json`、`calibration-ui.json`）；保存目录 `C:\Users\hp\Documents\ScopeWorkbench\sweep\`。
- 热点启动脚本在 `D:\Libraries\misc\热点启动`（自动连接时软件会开热点方便 ESP）。

### 4.6 12-18 增量（未提交，交接要点）
- **代码改动（4 文件 `+75/−1` 行，Release 编译 0/0，离线自检未重跑）**：`TriggerCard.xaml` 单次源「跟随源」`TrigSingleFollowCheck`（电平 = `GenVppBox/4`）；`PresetStore.cs` `PresetProfile` 增 `TrigSingleSource/Edge/Level/Follow`（旧文件缺字段读默认；`PresetEditorWindow` 未收录）；`MainWindow.xaml.cs` `SyncSingleTrigFollow()` 及 6 个调用点 + 方案组收发；`MainWindow.TestHook.cs` 新增 `POST /scpi {"cmd","query"}`（走 ScopeClient，日志 `[后门 SCPI] cmd → resp`）。客户端 `scratch\bd.py`。
- **测量门限**：MSO5354 默认 `:MEASure:SETup:MAX/MID/MIN` = 90/50/10，软件无默认无 UI；12-18 用 `/scpi` 写 99/1（回读 99/1、MID 50、MODE NORM），**仅仪器会话态，重启即失**；可调门限/`NORMal|PRECision` 入口是待办（用户明确本次不做）。
- **后门 `/scpi` 并发**：查询与后台 1.5 s 轮询/心跳并发会串包（回空/回成他值/`Unable to read data…`）→ 只做写命令与少量回读确认；测量读数从 BMP 截屏目读。`/set TrigSingleFollowCheck` 对 ToggleButton 会翻转 → 用 `/click`；`/set GenVppBox` 静默设值不触发 TextChanged。
- **复位捕获（门限 99/1）**：1 Hz×1.0 Vpp → 第 1 次通过 φ=−20.7°；1 kHz×1.007799 Vpp（跟随源电平 0.25195 V）→ 第 1 次通过 φ=−81.3°；均自动保存 `sweep\20261218_094440_…`、`20261218_094633_…`。**未结疑点**：RTIMe4 221.34 µs vs 旧 788.9 µs（1% 下限 5 mV、残压平台≈7 mV 疑从平台早期起算）；CSV 保持段 ch3 恒 0.9407 V 与截屏矛盾。未完成：100 kHz 复位捕获、光标、方案组往返、手动输入实时跟随。
- **100 kHz 保存异常与现场**：09:54–09:59 三次 100 kHz 自动保存均只落 BMP（RAW 导出反复 `Unable to read data…`/`RAW 读取内存波形要求示波器处于 STOP 状态（当前触发状态 WAIT）`、多次 rescue；第三次 before=TD，ch1/ch2/ch3 ok 后 10:00:01「示波器未连接」应用退出）。应用已退出；**关窗只关 DG CH1+CH2 不关电源**（P1-7）→ 接手先启动、看 `/state` 的 `gen`/`power` 输出并用按钮关闭（间隔 ≥1.5 s、回读确认）；示波器停在 WAIT/100 µs/div/510 mV/div/D=0。
- **测试报告（12-18 11:44 交付，16:10 并入复位测试后为 58 页/58 图/38 表；16:2x 按用户“不要用残压比、要用实际残压 mV”改口径重出 58 页）**：`D:\Libraries\Documents\峰值检测测试报告_20261217_完善版.docx` + `…_预览.pdf`（原报告未改；预览 PDF 已是 mV 版 7,992,462 B，D 盘 docx 被 Word 占用时新版在 `report_build\out_check.docx` 9,636,708 B；残压比版备份 `backup_1218_58p\`）；待测板1/2/3 = autotest6/8/7；可用上限 3.7 / 3.7 / 2.9 Vpp；脚本在 `scratch\report_build\`（`charts.py`/`charts_reset.py`/`build.py`/`docx_kit.py`/`topdf.ps1`），详见 `docs/HANDOVER.md` §9.8/§9.9。待办：报告 1.2 节 100 Ω 分压得 ±1 V、ESP8266 由示波器单独供电待用户核对；待测板2（板③）B 点 100 kHz 3.7 Vpp 与 D 点 1 Hz 1.0 Vpp 待重测；测点表 K–T 列未回填。
- **复位响应测试分析与并入报告（12-18 15:20~16:10，离线，未碰仪器）**：输入 `C:/Users/hp/Documents/ScopeWorkbench/sweep/复位响应测试点表_20261218.xlsx`（26 点：板① 9/板② 8/板③ 9，**板归属以测点表 B 列为准**）+ `sweep\` 12-18 13:40–15:30 帧。脚本在本工作区 `C:\Users\hp\WorkBuddy\2026-12-18-15-31-28\analysis\`：`analyze5.py`→`reset_points.json`（27 项：24 OK/3 BAD_CSV/1 NO_CSV_SCREEN）→`mk_reset_data.py`→`reset_data.json`（拷到 `report_build\`）。口径见报告 1.6 节：`t_rel`=CH3 钳位（>0.62 V 或 >1.88 V）最长游程终点、`V_res`=钳位内 CH4 末 20% 均值、`V_hi`=前 8% 中值、`t_dis`=90%→10%、`t_chg(99%)`=释放到回升到 V_res+0.99(V_hi−V_res)、φ=释放后 CH3 正弦拟合（φ≤0 过初相门）；1 Hz 只看放电/残压，充电考核 100 kHz（B/C/E，<1 ms 通过）。**CSV 时间轴可信，JSON 的 generator/timebase/scale 与文件名前缀取自界面输入框不可用**。4 个异常帧：`142003`（板① E 100 kHz 2.9 Vpp）CSV 坏块→截图读数 V_res 33.33 mV/t_dis 2.208 µs/10–90% 1311.3 µs；`140819`（板③ D 10 kHz 1.0 Vpp）无 CSV→截图 5.0 mV/209.29 µs/322.20 µs；`135655`（板③ B 3.7 Vpp）、`141202`（板③ D 1 Hz 1.0 Vpp）CSV 错帧且截图无复位段→缺测待重测；备用帧 `133222`（疑板③ B 早期，100 kHz 3.715 Vpp，残压 18.4 mV、t_dis 114.5 µs、t_chg 1571.1 µs、φ +170.2°）只作 3.5 节参考未计统计。结论（**只报绝对残压 V_res/mV，不再报残压比**）：待测板1 残压 14.5–21.9 mV（3.7 Vpp 组 21.1–21.9 mV、1.0 Vpp 组 14.5–17.5 mV；E 点截图 33.33 mV）、t_dis 0.83–1.26 µs，100 kHz t_chg 1.0 Vpp 399.2 µs 过 / 3.7 Vpp 1782.3 µs 不过 / 2.9 Vpp 截图 10–90% 1311.3 µs 不过；待测板2 残压最低 0.02–9.35 mV（高幅）、4.23–5.61 mV（1.0 Vpp 组 4.23–5.00 mV，D 10 kHz 截图 5.0 mV；E 点 5.61 mV）、t_dis 106–120 µs，t_chg 1.0 Vpp 440.9 µs 过 / 2.9 Vpp 1225.7 µs 不过；待测板3 残压最高 18.5–25.0 mV（2.9 Vpp 组 18.5–22.0 mV；1.0 Vpp 组 20.4–25.0 mV，C 点 24.98 mV 最高）、t_dis 30.9–50.4 µs，t_chg 6318.9/22984.6 µs 全部不过（约另两板 13–16 倍）；22 个 CSV 测点 13 个过初相门（59%）。详见 `docs/DEVLOG-2026-12-16.md` 12-18 15:20 节与 16:2x 节、`docs/HANDOVER.md` §9.9/§9.10。

## 5. 回填协议（解决新问题后 5 分钟内做完）

1. `docs/DEVLOG-<当天>.md` 追加一节：现象/根因（附手册章节或实测链路）/改动文件与函数/验证数据/现场恢复状态。
2. `docs/HANDOVER.md`：新坑加进 §4 表格；新功能加进 §9；新脚本/路径加进对应节。
3. Obsidian：先改主题笔记（02 仪器/04 数据/05 测试/08 源码索引），再改 00 总览 / 09 行动清单；保留 YAML frontmatter 与 wikilink。
4. 本文件 §4 若出现新「别再踩」结论，补一行。


## 6. 12-16 晚续：换线对照实验 / 方案A / 自动测试页 / 存储口径

### 6.1 换线对照实验（`tools/swap_check.py` + `swap_check.bat`）
- 用户交换 CH1↔CH2、CH3↔CH4 后只需双击 `tools\swap_check.bat`（默认 `--wiring swapped`；换回标准后在命令行加 `--wiring standard`）。脚本用后门 127.0.0.1:18765：触发源切到会过零的通道（对调 CH2、标准 CH3，0 V）→每频点 `/set GenFreqBox`→等 `[校准] 联动`→`GenApplyButton`→等应用/时基→**步1 跟随源截图** `SW_<f>_M_follow`→CH3/CH4 切 20 mV/div、−500 mV 后**步2 截图** `SW_<f>_M_fine`→**步3 每帧** `SW_<f>_S{k}`（BMP+CSV+JSON）→解析拟合（Swapped：diff=CH2−CH1、UO=CH3、XI=CH4 仅 y>0.405；Standard：diff=CH1−CH2、UO=CH4、XI=CH3 全波）→`summary.json/csv/md` + `run.log` 写到 `sweep\swap_check_<ts>\`。
- 实测（20261216_180238，对调，1k/10k/100k 各 3 帧均值，mV）：UO(CH3) 493.95/494.87/496.04；XI(CH4 截顶窗) 489.1/491.4/499.5；差分峰 485.5/485.6/485.0；系统(UO−差分峰) **+8.4/+9.2/+11.0**（换线前标准 −12.9）；S2 +3.6/+5.8/+14.5（换线前 −13.3）；S1 −20.5/−22.0/−26.9（换线前 −4.7…−1.7）。
- **结论**：~11 mV 的跨通道「系统误差」随示波器通道走（换线后符号/幅度翻转），不是板子/电路固有；UO 本身换线前后只差 ~0.8 mV。MSO5000 通道 DC 偏移 ±0.1div ±2mV ±1.5%×偏移量、DC 增益 ±3% FS，跨通道读数差在此量级内。**换线时 CH4 顶部截顶窗拟合在 1k/10k 偏低（489/491，应≈495）不可信** → 自动测试改为两种接线都把 XI_SE 切到全波挡位（`PeakDetOptions.ClippedKeepAboveV = −∞` 关闭 keepAbove 过滤）。
- 注意：旧 48 帧「系统误差」是 UO−XI_SE，与本轮口径 UO−差分峰不是同一个数，不能直接比较。

### 6.2 示波器保存口径（用户问：屏幕波形还是内存波形？哪种更好？）
- **现保存 = 采集内存当前帧的数值波形**：`SaveToPrefixCoreAsync` 先 `:SINGle` 等一帧完整采集自动 STOP，再逐通道 `:WAV:SOUR CHANn` → `:WAV:MODE NORM` → `:WAV:FORM BYTE` → `:WAV:POIN 1000` → `:WAV:PRE?` → `:WAV:DATA?`，按 `volts=(raw−yorig−yref)×yinc` 换算成 CSV（`time_s,ch1_v,ch2_v,ch3_v,ch4_v`，1000 点/通道 = 屏幕窗口 10 格）。截图另由 `:DISP:DATA?` 取 BMP。**不是把屏幕像素当数据**。
- 哪种更好：数值（内存波形）>> 像素截图（可拟合、无 OCR 误差）；现用 NORM 1000 点对 3~5 周期窗口足够。要更多点需 STOP 后 `:WAV:MODE RAW` + `:WAV:STARt/STOP` 分段（25M 点逐通道极慢，未采用）。

### 6.3 方案A：ESP 复位顺序事务（已实现，用户明确只做方案A）
- `MainWindow.xaml.cs` `ApplyGeneratorCoreInnerAsync`：触发条件 `ch==1 && EspFollowFreqCheck==checked && (freq/vpp/offset 相对上次成功应用有变化，NaN=首次也算)`。顺序：`EspClient.Query("S",400)`（须含 `GPIO0 STATE`）→ `Query("1",500)`（须含 `GPIO0 -> HIGH`，保持复位）→ `dg.WriteSequence(cmds)` → `dg.Query(":SOUR1:FREQ?")` 回读与目标差 ≤ `max(0.05 Hz, 0.2%)` → `Query("2",500)`（须含 `GPIO0 -> LOW`，释放）。失败：已保持复位则在 finally 补发 `2`；不更新 `LastAppliedFreq/Vpp/Offset` 基线（下次重试仍走复位）；日志 `[跟随源] 方案A 顺序事务失败：…` + chip，`return false`（不弹框）。
- `GenChState` 新增 `LastAppliedVpp/LastAppliedOffset`；`Services/CalibrationRunner.cs` 新增 `DgApplyTransactionHandler` 委托与 `DgApplyTransaction` 属性，`ApplyDg` 写 DG+开输出经该委托；界面 `RunAutoCalibrationAsync` 在勾选 ESP 跟随时注入 `EspResetTransaction`（同样 S→1→apply→回读→2，ch≠1 直接 apply）。
- 旧的并发 `Fire("P 1000 1")` 已删除。

### 6.4 自动测试页（第三页，只服务峰值检测板）
- 文件：`Controls/AutoTestPage.xaml(.cs)`（UI/配置/结果表/持久化 `%APPDATA%\ScopeWorkbench\autotest-ui.json`）、`MainWindow.AutoTest.cs`（`InitAutoTest/StartAutoTestAsync/RunAutoTestLoopAsync/AutoTestSummarize/WriteAutoTestReportFiles/AutoTestShutdownInstrumentsAsync/HandleAutoTestHookAsync`）、`Analysis/PeakDetAnalysis.cs`（`PeakDetWiring/PeakDetOptions/FitSine/TopQuantileMean/TopThresholdMean/AnalyzeFrame/PeakDetFrameResult`）、`Services/TestReportWriter.cs`（`AutoTestReportPoint/WriteXlsx/WriteErrorChartPng`，手写 OOXML + WPF 图，201 项自测通过）、`Services/HotspotLauncher.cs`、`Services/EspClient.cs`（`Query/TryHandshake`）、`MainWindow.TestHook.cs`（`GET/POST /autotest`、`/state.autotest`）、`MainWindow.xaml.cs`（`PageToggle_Checked/SwitchPage/SyncPageUi` 支持第 3 页、`EnsureHotspotAsync` 自动连接先开热点）。
- 流程：参数（幅度表、频率表、联合/只第一幅度、每点帧数、帧间隔周期、稳等秒、接线 standard/swapped、子目录）→ 预检：示波器/信号源已连接、电源已连接且有输出、ESP `S` 握手（500 ms，失败拒绝启动）、自校准预检（`CalibrationStore.Find(ch1, amp, f, 0.5, Differential, 0)`；缺失：界面弹窗问「是=切校准页准备 / 否=按标称继续」，后门 `missingCalib=stop|continue|calibrate`；未达标只记警告但仍用校准值）→ 测试期间关闭 `BatchFollow`、勾上 `EspFollowFreqCheck`、编辑通道固定 CH1、触发源 CH2(swapped)/CH3(standard) 0 V → 逐点：校准表取 DG 实际 Vpp/偏置（无记录用标称+0）→ `ApplyGeneratorCoreAsync`（方案A）→ `SetTimebaseCoreAsync(TimebaseForFrequency(f, PeriodsBox))` → 读 `_dgLastHw[0]` 实际 dgVpp/dgOff → CH1/CH2/XI_SE 用 `NiceScaleForVpp(dgVpp)` 偏置 0、UO 通道 20 mV/div（峰值大时自动 50/100/200 mV/div）偏置 `−(dgPeak+0.02)` → 稳等 `max(SettleSeconds, min(10, 3/f))` → 每帧 `SaveToPrefixCoreAsync("AT_F{f}_A{amp}_S{k}", true, dir)`（BMP 截图 + 4 通道 1000 点 CSV + JSON；失败重试 1 次；帧起点间隔 ≥ GapPeriods/f）→ `WaveCsv.Parse` + `AnalyzeFrame` → 每帧写日志 → 每点均值汇总（帧间散差 = UO 均值极差；最小间隔周期 = 实际帧起点间隔×f）→ 填表。
- 结束：恢复通道/触发/`BatchFollow`/`EspFollowFreqCheck`；有有效点自动导出 `AT_summary.xlsx`（「误差汇总」27 列 + 「说明」）与 `AT_error_curve.png`（1200×560，4 系列：系统/S3/S2/S1）；写 `AT_points.json`、`AT_frames.json`、`run.log`；**逐个关电**：信号源输出按钮 → 等确认 + 实机回读 Output=OFF → 电源 CH1 → 等确认 + 2 s + `SYST:STAT?` 回读 → 电源 CH2（串联/跟踪模式下关 CH1 两路同时 OFF，日志注明跳过原因）→ 每步间留 1.5 s。
- 后门：`GET /autotest`（状态/结果/校准预检/导出路径）；`POST /autotest {"action":"start","missingCalib":"stop|continue"}`（立即返回，进度轮询）；`stop`；`export`；`calibrate`（切校准页 `AutoCalibPage.PrepareForCalibration` 不自动开始）。
- **误差口径（用户定义，界面/报表一致）**：`Sys = UO 均值 − 差分拟合正峰`（`SysVsMax = UO均值 − 差分采样最大`）；`S1 = 差分拟合峰 − DG 单端峰(Vpp/2+偏置)`，增益 = 差分幅度/(Vpp/2)；`S2 = XI_SE 拟合峰 − 差分拟合峰`（另拆直流/幅度差），增益 = XI 幅度/差分幅度；`S3 = UO 均值 − XI_SE 拟合峰`（+ vs XI 最大采样）；正峰 = sin/cos/常数最小二乘的 直流+幅度。S1/S2/S3 单列，**不计入系统误差**。
- 实跑验证（对调，1k/10k/100k，2 帧，`sweep\autotest\AT_20261216_183737\`）：系统 +7.71/+9.42/+11.10 mV（UO 492.63/494.75/495.61；差分峰 484.91/485.33/484.51；XI 峰 490.76/492.00/495.14）；S1 −21.10/−22.30/−27.40；S2 +5.85/+6.66/+10.63；S3 +1.87/+2.75/+0.47；xlsx 27 列 3 行 + 说明 13 行、PNG 4 系列正常；跑完信号源 OFF、电源两路 OFF（meas 0.00 V）已确认。

### 6.5 热点（自动连接时自动开，最安全方式）
- 脚本在 `D:\Libraries\Misc\热点启动\`：`checkMobileHotspot.ps1`（**先等 `GetInternetConnectionProfile()==InternetAccess` 再 `StartTetheringAsync`**，没联网不会开）、`startCheckMobileHotspot.vbs`（脚本宿主隐藏跑 ps1）、`热点启动（任务计划程序）.xml`。
- 软件：`Services/HotspotLauncher.cs`（只启动用户 vbs，不改脚本、不阻塞、不杀进程）；`AutoConnectAllAsync` 在 scope/dg 连接任务之后 `await EnsureHotspotAsync()`：已有 192.168.137.x → 直接返回；否则用系统脚本宿主隐藏启动 vbs，最多轮询 20 s 等热点网卡出现，超时只记日志继续扫描 ESP（不阻止后续连接）。

### 6.6 仪器操作纪律再强调
- 关输出/关电源**要点按钮**（走后门 `/click` 或界面按钮事件同一路径），然后**等状态变化确认**（`_dgOutputOn`/实机回读、`_powerOut`/`SYST:STAT?` 回读、必要时 `meas` 实测 0 V）再动下一路；**不能频繁开关**，每步之间留 1.5~2 s；电源命令发出到实际响应有延迟，不能假定立即生效。

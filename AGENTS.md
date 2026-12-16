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
- 仪器：示波器 RIGOL MSO5354（169.254.164.194:5555）、信号源 DG4102（USB VISA）、电源 SPD3303X-E（VXI-11，串联 15 V/0.2 A 给峰值检测板 ±15 V，保持 ON）、ESP8266（192.168.137.13:8080，换频复位 1 ms `P 1000 1`）。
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

## 5. 回填协议（解决新问题后 5 分钟内做完）

1. `docs/DEVLOG-<当天>.md` 追加一节：现象/根因（附手册章节或实测链路）/改动文件与函数/验证数据/现场恢复状态。
2. `docs/HANDOVER.md`：新坑加进 §4 表格；新功能加进 §9；新脚本/路径加进对应节。
3. Obsidian：先改主题笔记（02 仪器/04 数据/05 测试/08 源码索引），再改 00 总览 / 09 行动清单；保留 YAML frontmatter 与 wikilink。
4. 本文件 §4 若出现新「别再踩」结论，补一行。

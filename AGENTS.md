# AGENTS.md — 接手 ScopeWorkbench 前先读这里

> **知识库唯一入口**：`D:\Libraries\Projects\Obsidian\Obsidian\ScopeWorkbench\`
> 先读 `ScopeWorkbench 00 总览.md` → `ScopeWorkbench 12 交接与硬规则.md` → `ScopeWorkbench 11 目录导览.md`。
> 2026-12-19 起原仓库 `docs/` 已全部并入该知识库并从本仓库移除（原文在知识库 `归档/`，官方手册在 `资料/datasheets/`）。**本文件只是路标，规则与细节以知识库为准。**
> 规则：动手前先查知识库；每解决一个新问题，按知识库 12 §6 当场回填（不要等用户提醒、不要等上下文被压缩）。

## 1. 项目一句话

`D:\Libraries\Projects\ScopeWorkbench`：.NET 8 / WPF 桌面仪器测量台，控 MSO5354 示波器（LAN `169.254.164.194:5555`）、DG4102 信号源（LAN `169.254.102.87:5555`，fw 00.01.12 / USB VISA）、SPD3303X-E 电源（VXI-11 `169.254.102.100`，fw 1.01.01.02.01R3）、ESP8266 复位脉冲（`192.168.137.13:8080`）。当前分支 `fix/audit-2026-12-15`（已推 GitHub `Nihilistttttt/ScopeWorkbench`）；Release 构建 0 error；离线自检 `ScopeClientSelfTest` 15 / `GenCommandSelfTest` 160 / `AuditFixSelfTest` 385 全绿；校准表 `calibration.json` Version 3 / 287 条。

## 2. 红线（详见知识库 12 §1，违反必返工）

1. **不要绕过软件直接对仪器发 SCPI**（旁路验证阶段除外，且必须恢复）；所有设备动作走软件或软件自带测试后门。
2. **自动化只走 `http://127.0.0.1:18765` 测试后门**，不走手机服务远程 API（8765）；必须静默：不置前、不点击、被遮挡不截图，用 `/state`、`/logs`、坐标/文本断言。
3. **仪器功能先按手册旁路 SCPI 真机验证，再改代码**；先清 `:SYST:ERR?` 队列，写后回读/校验。
4. **绝不降低存储深度**（保持高分辨率/25M）；保存失败走单次完整帧链路，不降级。
5. **布局卡片不扩宽**；显示舍入（`SetBaseValueCompact`）不改真值/下发；不在卡片 XAML 写事件。
6. **测试结束恢复现场**：关输出按按钮 + 回读确认（间隔 ≥1.5 s）；DG 两路输出 OFF、耦合全关、电源输出 OFF（正常关窗不关电源输出，接手先 `/state` 核实）。
7. **默认方案只自动应用一次**；不擅自改用户方案/校准数据。
8. **校准口径**：标称=差分 Vpp，每臂目标=标称×系数（本电路 ×0.5）；不要手设 DG 1.000 Vpp。
9. **证据优先**：静态推断 ≠ 真机实测；知识库写 fix 必须源码已改。
10. **不确定就问用户**；改完编译 + 跑相关自检 + 回填知识库。

## 3. 知识地图（`D:\Libraries\Projects\Obsidian\Obsidian\ScopeWorkbench\`）

| 笔记 | 内容 |
|---|---|
| `00 总览` | 入口、红线速查、任务路由、快速上手 |
| `12 交接与硬规则` | 红线全文、硬件现场、环境/命令/后门接口、验证/回填/推送流程、遗留 |
| `11 目录导览` | 仓库每个目录/文件职责、按“改什么”找文件、原 docs 去向 |
| `01 架构地图` / `02 仪器与硬件` / `03 UI 与交互契约` / `04 数据与配置` | 架构/设备/UI/数据主题 |
| `05 测试与构建` / `06 审计报告 2026-12-15` / `07 历史与决策` / `08 源码索引` / `09 行动清单` / `10 实验日志` | 验证/审计/历史/符号定位/待办/实验流水 |
| `13 设计令牌与重构设计` / `14 旧审计 2026-12-11` / `15 资料与手册索引` | 令牌与设计规则、旧审计、手册/脚本/报告路径 |
| `归档/ScopeWorkbench 90–98` | 原 docs 全文归档（只读） |
| `资料/datasheets/` | MSO5000 编程/用户手册、SPD3303X 快速入门、DG4000 编程手册 CHM |

## 4. 常用命令

```bash
taskkill //IM ScopeWorkbench.exe //F
dotnet build ScopeWorkbench.csproj -c Release          # 目标 0 error（当前 4 个既有 null 警告）
dotnet run -c Release --project tools/ScopeClientSelfTest   # 15
dotnet run -c Release --project tools/GenCommandSelfTest    # 160（改 DgCommandBuilder/耦合必跑）
dotnet run -c Release --project tools/AuditFixSelfTest      # 385（改 Store/校准/审计修复必跑）
```

测试后门 `http://127.0.0.1:18765`：`GET /health /state /logs`；`POST /click /set /save /scpi /dgscpi /applych /autotest /uimode /show /quit`（详见知识库 12 §3.3）。

## 5. 回填协议（解决新问题后尽快做完）

1. 改主题笔记：仪器 → `02`；UI → `03`（令牌/换算 → `13`）；数据 → `04`；测试/构建 → `05`；符号 → `08`；新文件 → `11`。
2. 实验/流水追加到 `10 实验日志`（或新原稿进 `归档/` 并摘要）；历史决策 → `07`。
3. 审计/待办/基线：`06`、`09`、`00` 顶部与 `12` 速查。
4. 校验：区分推断/实测；数据数字（自检数、校准表条数、HEAD）核对；不把知识库 fix 当代码已改。
5. 完整维护约定与 GitHub 推送方法（Watt Toolkit TLS 劫持处理）见知识库 `12 §6`。

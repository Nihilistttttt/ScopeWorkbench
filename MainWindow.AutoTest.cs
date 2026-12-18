using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using ScopeWorkbench.Analysis;
using ScopeWorkbench.Controls;
using ScopeWorkbench.Services;

namespace ScopeWorkbench;

/// <summary>
/// 自动测试（第三页，峰值检测板专用）：
/// 逐点（幅度表 × 频率表，可联合扫描）设置信号源（优先用校准表里的 DG 实际值）→ 方案A ESP 复位顺序事务应用 →
/// UO 细挡位 + XI_SE/CH1/CH2 全波挡位 → 每帧 STOP 保存（BMP 截图 + CSV 数值波形 + JSON）→ 解析分析 →
/// 每点汇总填表 → 测完导出 xlsx + 误差曲线 PNG → 关闭信号源/电源输出并回读确认。
/// 纯逻辑分析在 <see cref="PeakDetAnalysis"/>，报表在 <see cref="TestReportWriter"/>。
/// </summary>
public partial class MainWindow
{
    // ---------------- 状态字段 ----------------

    private CancellationTokenSource? _autoTestCts;
    private bool _autoTestRunning;
    private readonly List<AutoTestReportPoint> _autoTestPoints = new();
    private readonly List<AutoTestFrameRecord> _autoTestFrames = new();
    private string _autoTestDir = "";
    private string _autoTestRunStamp = "";
    private string _autoTestWiringText = "";
    private string _autoTestCaptureText = "";
    private bool _autoTestRawMemory = true;
    private bool _autoTestWithoutEsp;
    private bool _autoTestFixedScaleOn;
    private bool _autoTestHalfCh12 = true;
    private double[] _autoTestFixedScaleCh = new double[5];
    private double[] _autoTestFixedOffsetCh = new double[5];
    private string _autoTestStatus = "空闲";
    private string _autoTestExportXlsx = "";
    private string _autoTestExportPng = "";
    private string _autoTestExportError = "";
    private DateTime _autoTestStartedAt;
    private DateTime _autoTestFinishedAt;
    private readonly Dictionary<int, (double Scale, double Offset)> _autoTestChApplied = new();

    /// <summary>单帧原始记录（落盘 AT_frames.json，便于事后离线复核）。</summary>
    private sealed record AutoTestFrameRecord(
        double FrequencyHz, double NominalVpp, int Frame, string Prefix, bool Ok, string Error, PeakDetFrameResult? Result);

    /// <summary>自动测量模式：一帧记录（AM_frames.json）。每帧 = 统计满 StatCount 次后的 1 张 BMP + 1 份 CSV + 1 份 JSON + 示波器自带测量读数。</summary>
    private sealed class AutoMeasureFrameRecord
    {
        public int SchemeIndex { get; set; }
        public string SchemeName { get; set; } = "";
        public int Frame { get; set; }
        public string Prefix { get; set; } = "";
        public bool Ok { get; set; }
        public string Error { get; set; } = "";
        public double FrequencyHz { get; set; }
        public double DgVpp { get; set; }
        public double DgOffsetV { get; set; }
        public int StatTarget { get; set; }
        public long StatCount { get; set; }
        public string ScaleSummary { get; set; } = "";
        public List<Dictionary<string, object?>> ScopeStats { get; set; } = new();
        public double UoMeanMv { get; set; } = double.NaN;
        public double UoRippleMv { get; set; } = double.NaN;
        public double DiffPeakMv { get; set; } = double.NaN;
        public double XiPeakMv { get; set; } = double.NaN;
        public double SysMv { get; set; } = double.NaN;
        public double S1Mv { get; set; } = double.NaN;
        public double S2Mv { get; set; } = double.NaN;
        public double S3Mv { get; set; } = double.NaN;
    }

    private readonly List<AutoMeasureFrameRecord> _amFrames = new();
    private bool _autoTestMeasureMode;

    /// <summary>可预期的中止（信号源应用失败/设备掉线等）：中止整轮但保留已完成点并正常收尾（导出 + 关电）。</summary>
    private sealed class AutoTestAbortException : Exception
    {
        public AutoTestAbortException(string message) : base(message) { }
    }

    // ---------------- 初始化 ----------------

    private void InitAutoTest()
    {
        if (AutoTestPage == null) return;
        AutoTestPage.Log = msg => Log("[自动测试] " + msg);
        AutoTestPage.RunRequested += () => Fire(AutoTestRunRequestedFromUi, "自动测试");
        AutoTestPage.StopRequested += () => AutoTestStopRequested("界面停止");
        AutoTestPage.ExportRequested += () => Fire(AutoTestExportFromUi, "自动测试导出");
        // 改幅度表/频率表/联合开关后刷新自校准预检提示
        AutoTestPage.AutoTestFreqsBox.LostFocus += (_, _) => RefreshAutoTestCalibInfo();
        AutoTestPage.AutoTestAmpsBox.LostFocus += (_, _) => RefreshAutoTestCalibInfo();
        AutoTestPage.AutoTestJointCheck.Checked += (_, _) => RefreshAutoTestCalibInfo();
        AutoTestPage.AutoTestJointCheck.Unchecked += (_, _) => RefreshAutoTestCalibInfo();
        _autoTestStatus = "空闲";
        AutoTestPage.SetStatus("空闲：设好幅度表/频率表/接线方式后点「开始测试」");
        RefreshAutoTestCalibInfo();
    }

    private static bool NearlyEqual(double a, double b, double relTol = 1e-9)
    {
        if (double.IsNaN(a) || double.IsNaN(b)) return false;
        if (double.IsInfinity(a) || double.IsInfinity(b)) return a.Equals(b);
        return Math.Abs(a - b) <= Math.Max(1e-12, relTol * Math.Max(Math.Abs(a), Math.Abs(b)));
    }

    // ---------------- ESP 无回执自愈（自动测试：多等 + 自动重扫） ----------------

    // 12-17 用户要求：自动测试里 ESP 没有回复时，多给等待时间；仍不通就自动重扫热点网段、更新 IP 再连。
    // 适用两处：开始测试前的在线握手（EnsureEspOnlineWithRediscoveryAsync）；每个频点应用时的方案A 事务（ApplyGeneratorCoreInnerAsync）。
    private const int EspAckTimeoutMs = 1500;          // 单条命令等回执（原 S 400 / 1、2 各 500 ms）
    private const int EspHandshakeTriesPerIp = 3;      // 同一 IP 连续握手次数（每次 1.5 s）
    private const int EspHandshakeRetryDelayMs = 600;  // 同一 IP 两次握手之间
    private const int EspRescanRounds = 3;             // 握手全失败后重扫热点网段的轮数
    private const int EspRescanProbeTimeoutMs = 800;   // 重扫时每个 IP 的 TCP 探测超时（原 350 ms）
    private const int EspRescanRetryDelayMs = 1500;    // 两轮重扫之间 / 重扫后重试前
    private const int EspTxApplyTries = 2;             // 频点应用的方案A 事务最多尝试次数（首次 + ESP 无回执时重扫后再试 1 次）

    private readonly SemaphoreSlim _espScanGate = new(1, 1);

    /// <summary>
    /// 重扫热点网段找 ESP。返回选中的 IP（原 IP 若仍在列表里优先保留，避免无谓改地址）；没找到返回 null。
    /// 只扫描不改界面/设置，由调用方握手成功后再 AdoptEspHostAsync。
    /// </summary>
    private async Task<string?> RescanEspHostsAsync(string? logWhy, int probeTimeoutMs)
    {
        await _espScanGate.WaitAsync();
        try
        {
            if (!string.IsNullOrEmpty(logWhy)) Log(logWhy);
            int timeout = Math.Clamp(probeTimeoutMs, 150, 5000);
            var list = await Task.Run(() => DeviceDiscovery.FindEspAsync(
                new Progress<string>(s => Log("[ESP 重扫] " + s)), default, timeout));
            if (list.Count == 0)
            {
                Log($"[ESP 重扫] 192.168.137.2~254:8080 均无响应（探测超时 {timeout} ms）");
                return null;
            }
            string cur = await OnUiAsync(() => EspIpBox.Text.Trim());
            string pick = list.FirstOrDefault(ip => string.Equals(ip, cur, StringComparison.OrdinalIgnoreCase)) ?? list[0];
            Log($"[ESP 重扫] 发现 {list.Count} 个：{string.Join(", ", list)} → 采用 {pick}" + (list.Contains(cur) ? "（原 IP 仍在）" : ""));
            return pick;
        }
        finally { _espScanGate.Release(); }
    }

    /// <summary>握手成功后把 ESP IP 写回设置、界面输入框和顶栏在线灯（线程安全，可后台调用）。</summary>
    private async Task AdoptEspHostAsync(string host)
    {
        host = host.Trim();
        if (host.Length == 0) return;
        if (!string.Equals(_settings.EspHost, host, StringComparison.Ordinal))
        {
            _settings.EspHost = host;
            _settings.Save();
        }
        await OnUiAsync(() =>
        {
            EspIpBox.Text = host;
            MarkEspOnline(host);
        });
    }

    /// <summary>
    /// 自动测试启动前的 ESP 在线保证：原 IP 先多次长等待握手；全失败就重扫热点网段、采用新 IP 继续握手；
    /// 重扫最多 <see cref="EspRescanRounds"/> 轮。成功返回最终 IP（已更新界面/设置），全失败返回 null。
    /// </summary>
    private async Task<string?> EnsureEspOnlineWithRediscoveryAsync(string initialIp)
    {
        string host = initialIp.Trim();
        for (int round = 0; round <= EspRescanRounds; round++)
        {
            if (round > 0)
            {
                await OnUiAsync(() => AutoTestPage.SetStatus($"ESP 无响应，正在自动重扫连接（第 {round}/{EspRescanRounds} 轮）…"));
                string? found = await RescanEspHostsAsync(
                    $"[自动测试] ESP {host}:8080 握手无响应 → 自动重扫热点网段（第 {round}/{EspRescanRounds} 轮，探测超时 {EspRescanProbeTimeoutMs} ms）",
                    EspRescanProbeTimeoutMs);
                if (found == null)
                {
                    if (round < EspRescanRounds) await Task.Delay(EspRescanRetryDelayMs);
                    continue;
                }
                if (!string.Equals(found, host, StringComparison.OrdinalIgnoreCase))
                    Log($"[自动测试] ESP IP 已自动更新：{host} → {found}（原地址无响应）");
                host = found;
            }
            for (int t = 1; t <= EspHandshakeTriesPerIp; t++)
            {
                bool ok = await Task.Run(() => new EspClient(host).TryHandshake(EspAckTimeoutMs));
                if (ok)
                {
                    await AdoptEspHostAsync(host);
                    Log($"[自动测试] ESP 握手成功（{host}:8080；单次等待 {EspAckTimeoutMs} ms，第 {t}/{EspHandshakeTriesPerIp} 次）");
                    return host;
                }
                Log($"[自动测试] ESP {host}:8080 握手无回执（第 {t}/{EspHandshakeTriesPerIp} 次，单次等待 {EspAckTimeoutMs} ms）");
                if (t < EspHandshakeTriesPerIp) await Task.Delay(EspHandshakeRetryDelayMs);
            }
        }
        await OnUiAsync(MarkEspOffline);
        return null;
    }

    // ---------------- 方案A：ESP 复位顺序事务（供自动校准等后台调用） ----------------

    /// <summary>
    /// 方案A 顺序事务：S 握手 → 1（GPIO0 HIGH 保持复位）→ apply() 写 DG → 回读 :SOUR{ch}:FREQ? 校验 → 2（LOW 释放复位）。
    /// 任何一步无回执/失败：若已保持复位先在 finally 里释放，再返回 false（error 给出原因）。
    /// ch != 1 或未给 ESP IP 时不碰 ESP，直接 apply()（复位捕获只接在 DG CH1→示波器触发源上）。
    /// </summary>
    private bool EspResetTransaction(string espIp, int ch, double freqHz, double vpp, double offsetV,
        Action apply, out string? error)
    {
        error = null;
        if (ch != 1 || string.IsNullOrWhiteSpace(espIp))
        {
            try { apply(); return true; }
            catch (Exception ex) { error = ex.Message; return false; }
        }
        string? txError = null;
        var esp = new EspClient(espIp);
        bool asserted = false;
        try
        {
            string state = esp.Query("S", 400);
            if (!state.Contains("GPIO0 STATE", StringComparison.OrdinalIgnoreCase))
            {
                error = $"S 握手无有效回执（{state}）";
                return false;
            }
            string ack1 = esp.Query("1", 500);
            if (!ack1.Contains("GPIO0 -> HIGH", StringComparison.OrdinalIgnoreCase))
            {
                error = $"保持复位无回执（{ack1}）";
                return false;
            }
            asserted = true;
            apply();
            // 回读频率确认新频率已在复位窗口内就位（只在 DG 仍打开时校验）
            var dg = _dg;
            if (dg is { IsOpen: true })
            {
                string fq = dg.Query($":SOUR{ch}:FREQ?").Trim().Trim('"');
                if (!double.TryParse(fq, NumberStyles.Float, CultureInfo.InvariantCulture, out double rb) ||
                    Math.Abs(rb - freqHz) > Math.Max(0.05, freqHz * 2e-3))
                {
                    error = $"DG 回读频率 {fq} 与目标 {freqHz:G9} Hz 不一致";
                    return false;
                }
            }
            string ack2 = esp.Query("2", 500);
            if (!ack2.Contains("GPIO0 -> LOW", StringComparison.OrdinalIgnoreCase))
            {
                error = $"释放复位无回执（{ack2}），ESP 可能仍保持复位";
                return false;   // asserted 仍 true，finally 再补发一次 2
            }
            asserted = false;
            return true;
        }
        catch (Exception ex)
        {
            txError = ex.Message;
        }
        finally
        {
            if (asserted)
            {
                try { esp.Query("2", 500); }
                catch (Exception ex2) { Log($"[跟随源] 补发释放复位失败：{ex2.Message}"); }
            }
        }
        error = txError;
        return false;
    }

    // ---------------- 校准预检 ----------------

    /// <summary>待测点自校准覆盖检查：缺记录（从未校准）与未达标分开列。</summary>
    private (List<(double Amp, double Freq)> Points, List<string> Missing, List<string> Unpassed) AutoTestCalibCheck(AutoTestConfig cfg)
    {
        var points = new List<(double Amp, double Freq)>();
        foreach (var a in cfg.AmplitudesVpp)
            foreach (var f in cfg.FrequenciesHz)
                points.Add((a, f));
        var missing = new List<string>();
        var unpassed = new List<string>();
        foreach (var (a, f) in points)
        {
            var hit = CalibrationStore.Find(_calTable, 1, a, f,
                CalibrationAdapter.CircuitPerArmRatio, CalibrationMode.Differential, 0);
            if (hit == null) missing.Add($"{a.ToString("0.###", CultureInfo.InvariantCulture)}Vpp@{CalibrationRunner.FreqLabel(f)}Hz");
            else if (!hit.Pass) unpassed.Add($"{a.ToString("0.###", CultureInfo.InvariantCulture)}Vpp@{CalibrationRunner.FreqLabel(f)}Hz");
        }
        return (points, missing, unpassed);
    }

    /// <summary>刷新测试页的「自校准预检」提示（进入测试页/初始化/测试结束时调用）。</summary>
    private void RefreshAutoTestCalibInfo()
    {
        if (AutoTestPage == null) return;
        try
        {
            var cfg = AutoTestPage.ReadConfig();
            var (points, missing, unpassed) = AutoTestCalibCheck(cfg);
            int ok = points.Count - missing.Count;
            string text;
            if (points.Count == 0)
                text = "自校准预检：待测点为 0（检查幅度表/频率表）";
            else if (missing.Count == 0 && unpassed.Count == 0)
                text = $"自校准预检：待测 {points.Count} 点全部已校准且达标（CH1 差分 ×{CalibrationAdapter.CircuitPerArmRatio:0.###}）";
            else
            {
                var sb = new StringBuilder();
                sb.Append($"自校准预检：待测 {points.Count} 点；已校准 {ok}（达标 {ok - unpassed.Count} / 未达标 {unpassed.Count}）");
                if (missing.Count > 0)
                {
                    sb.Append($"，缺校准 {missing.Count} 点（");

                    sb.Append(missing.Count <= 8
                        ? string.Join("、", missing)
                        : string.Join("、", missing.Take(8)) + $" …等 {missing.Count} 点");
                    sb.Append('）');
                }
                if (unpassed.Count > 0)
                    sb.Append($"；未达标：{string.Join("、", unpassed.Take(6))}{(unpassed.Count > 6 ? "…" : "")}");
                text = sb.ToString();
            }
            AutoTestPage.SetCalibInfo(text);
        }
        catch (Exception ex)
        {
            AutoTestPage.SetCalibInfo("自校准预检：配置无效（" + ex.Message + "）");
        }
    }

    // ---------------- 启动 / 停止入口 ----------------

    private async Task AutoTestRunRequestedFromUi()
    {
        AutoTestConfig cfg;
        try
        {
            cfg = AutoTestPage.ReadConfig();
        }
        catch (Exception ex)
        {
            AutoTestPage.SetStatus("参数无效：" + ex.Message);
            Log("[自动测试] 参数无效：" + ex.Message);
            return;
        }
        await StartAutoTestAsync(cfg, interactive: true, missingPolicy: "ask");
    }

    private void AutoTestStopRequested(string reason)
    {
        if (!_autoTestRunning || _autoTestCts == null)
        {
            AutoTestPage?.SetStatus("当前没有正在运行的自动测试");
            return;
        }
        try { _autoTestCts.Cancel(); } catch { /* 已释放 */ }
        _autoTestStatus = "停止中…（" + reason + "）";
        AutoTestPage?.SetStatus("正在停止：等待当前帧/步骤结束…（" + reason + "）");
        Log("[自动测试] 收到停止请求：" + reason);
    }

    /// <summary>
    /// 自动测试主入口：先做全部预检（设备/ESP/电源/自校准），任何一项不满足都不启动；
    /// 通过后进入运行（后台 fire-and-forget 由调用方决定）。
    /// </summary>
    /// <param name="missingPolicy">缺校准时："ask"（仅界面=true 时弹窗询问）、"stop"（拒绝启动）、"continue"（记警告继续）、"calibrate"（去校准页准备）。</param>
    private async Task<bool> StartAutoTestAsync(AutoTestConfig cfg, bool interactive, string missingPolicy)
    {
        if (_autoTestRunning)
        {
            AutoTestPage.SetStatus("自动测试正在进行中，请等待结束或先点「停止」");
            return false;
        }
        if (_scope?.IsConnected != true)
        {
            AutoTestPage.SetStatus("示波器未连接：请先点顶栏「自动连接」");
            Log("[自动测试] 示波器未连接，拒绝启动");
            return false;
        }
        if (_dg is not { IsOpen: true })
        {
            AutoTestPage.SetStatus("信号源未连接：请先点顶栏「自动连接」");
            Log("[自动测试] 信号源未连接，拒绝启动");
            return false;
        }
        if (_spd is not { IsConnected: true } || (_powerOut[0] != true && _powerOut[1] != true))
        {
            AutoTestPage.SetStatus("电源未连接或输出未开启：板子未供电，拒绝启动（请先开启电源输出）");
            Log("[自动测试] 电源未连接或两路输出均未开启，拒绝启动");
            return false;
        }

        if (cfg.MeasureMode)
        {
            // 12-17：自动测量模式只测当前信号，不切换 DG 幅度/频点 → 不需要 ESP 复位事务与自校准预检
            Log("[自动测量模式] 跳过 ESP 在线检查与自校准预检（不切换信号源，只测当前信号）");
        }
        else if (cfg.WithoutEsp)
        {
            // 12-17 用户要求：提供「不使用 ESP」选项（拔掉 ESP 供电排查干扰用）。跳过在线检查与每点方案A 复位。
            Log("[自动测试] 不使用 ESP：跳过 ESP 在线检查，每点直接设 DG + 采集（不做方案A 复位事务）");
        }
        else
        {
            // ESP 在线握手（自动测试每个频点都依赖方案A 复位顺序事务，ESP 必须在线）。
            // 12-17：单次等 1.5 s × 3 次；仍无回执就自动重扫热点网段（最多 3 轮），更新 IP 后再握手。
            string espIp = await OnUiAsync(() => EspIpBox.Text.Trim());
            if (string.IsNullOrWhiteSpace(espIp))
            {
                AutoTestPage.SetStatus("ESP IP 为空：无法进行复位顺序事务，拒绝启动（或勾选「不使用 ESP」）");
                Log("[自动测试] ESP IP 为空，拒绝启动");
                return false;
            }
            AutoTestPage.SetStatus("正在检查 ESP 在线（最长约二十秒，无响应会自动重扫热点网段）…");
            string? espOkIp = await EnsureEspOnlineWithRediscoveryAsync(espIp);
            if (espOkIp == null)
            {
                AutoTestPage.SetStatus($"ESP 无响应（{espIp}:8080，已长等待并重扫 {EspRescanRounds} 轮）：无法进行方案A 复位顺序事务，拒绝启动（或勾选「不使用 ESP」）");
                Log($"[自动测试] ESP {espIp}:8080 握手失败（单次等待 {EspAckTimeoutMs} ms×{EspHandshakeTriesPerIp} 次 + 重扫 {EspRescanRounds} 轮均无回执），拒绝启动");
                return false;
            }
        }

        // 自校准预检（自动测量模式不换 DG 幅度/频点，跳过）
        var (candPoints, missing, unpassed) = cfg.MeasureMode
            ? (new List<(double Amp, double Freq)>(), new List<string>(), new List<string>())
            : AutoTestCalibCheck(cfg);
        RefreshAutoTestCalibInfo();
        if (!cfg.MeasureMode && missing.Count > 0)
        {
            string sample = missing.Count <= 10 ? string.Join("、", missing) : string.Join("、", missing.Take(10)) + $" …等 {missing.Count} 点";
            switch ((missingPolicy ?? "stop").ToLowerInvariant())
            {
                case "ask":
                    if (!interactive)
                    {
                        AutoTestPage.SetStatus($"缺少自校准 {missing.Count} 点：{sample}（未启动；请先自校准）");
                        return false;
                    }
                    var answer = MessageBox.Show(this,
                        $"以下 {missing.Count} 个待测点尚未做过信号源自校准：\n{sample}\n\n" +
                        "这些点只能用标称 DG 值（未经校准），测量结果可能偏离实际输出。\n\n" +
                        "是(Y)：切到自动校准页并准备这些频点，先做自校准（不开始测试）\n" +
                        "否(N)：跳过检查，直接按标称值开始自动测试",
                        "自动测试前自校准检查", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (answer == MessageBoxResult.Yes)
                    {
                        PrepareAutoTestCalibration(cfg, missing);
                        return false;
                    }
                    Log($"[自动测试] 用户选择跳过自校准检查，继续测试（缺校准 {missing.Count} 点：{sample}）");
                    break;
                case "calibrate":
                    PrepareAutoTestCalibration(cfg, missing);
                    return false;
                case "continue":
                    Log($"[自动测试] 按策略继续测试：缺自校准 {missing.Count} 点（{sample}），这些点使用标称 DG 值");
                    break;
                default:
                    AutoTestPage.SetStatus($"缺少自校准 {missing.Count} 点：{sample}。请先到自动校准页校准这些点再开始测试");
                    Log($"[自动测试] 缺少自校准 {missing.Count} 点（{sample}），拒绝启动");
                    return false;
            }
        }
        else if (unpassed.Count > 0)
        {
            Log($"[自动测试] 注意：{unpassed.Count} 个待测点有校准记录但未达标（{string.Join("、", unpassed.Take(8))}），仍按校准后的 DG 实际值测试");
        }

        // ---- 正式启动 ----
        _autoTestRunning = true;
        _autoTestCts = new CancellationTokenSource();
        var ct = _autoTestCts.Token;
        _autoTestPoints.Clear();
        _autoTestFrames.Clear();
        _amFrames.Clear();
        _autoTestChApplied.Clear();
        _autoTestExportXlsx = "";
        _autoTestExportPng = "";
        _autoTestExportError = "";
        _autoTestStartedAt = DateTime.Now;
        _autoTestFinishedAt = default;
        _autoTestWiringText = cfg.Wiring == PeakDetWiring.Swapped
            ? "对调：CH1=XI_N, CH2=XI_P, CH3=UO, CH4=XI_SE（XI_SE 全波挡位）"
            : "标准：CH1=XI_P, CH2=XI_N, CH3=XI_SE, CH4=UO";
        _autoTestRawMemory = cfg.RawMemory;
        _autoTestWithoutEsp = cfg.WithoutEsp;
        _autoTestFixedScaleOn = cfg.FixedScaleOn;
        _autoTestHalfCh12 = cfg.HalfCh12;
        _autoTestFixedScaleCh = (double[])cfg.FixedScaleCh.Clone();
        _autoTestFixedOffsetCh = (double[])cfg.FixedOffsetCh.Clone();
        _autoTestMeasureMode = cfg.MeasureMode;
        _autoTestMathApplied = null;
        if (cfg.HalfCh12)
        {
            double half = Math.Round(cfg.FixedScaleCh[3] / 2.0, 3);
            _autoTestFixedScaleCh[1] = half;
            _autoTestFixedScaleCh[2] = half;
        }
        _autoTestCaptureText = cfg.RawMemory
            ? "内存 RAW 完整深度（仔细；每通道最多 25M 点，CSV 超 1M 行时等步长抽取，分析用内存 RAW）"
            : "屏幕 NORM 1000 点（快速；仅屏显窗口 1000 点/通道，分析用该 1000 点）";

        string baseDir;
        try
        {
            string dirText = await OnUiAsync(() => string.IsNullOrWhiteSpace(SaveDirBox.Text) ? _settings.SaveDirectory : SaveDirBox.Text.Trim());
            baseDir = NormalizeDirPath(dirText);
            if (string.IsNullOrEmpty(baseDir)) baseDir = NormalizeDirPath(_settings.SaveDirectory);
        }
        catch { baseDir = ""; }
        if (string.IsNullOrEmpty(baseDir))
        {
            _autoTestRunning = false;
            _autoTestCts.Dispose();
            _autoTestCts = null;
            AutoTestPage.SetStatus("保存目录无效：无法创建测试目录，未启动");
            Log("[自动测试] 保存目录无效，未启动");
            return false;
        }
        _autoTestRunStamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        _autoTestDir = Path.Combine(baseDir, cfg.Subdirectory, "AT_" + _autoTestRunStamp);
        try { Directory.CreateDirectory(_autoTestDir); }
        catch (Exception ex)
        {
            _autoTestRunning = false;
            _autoTestCts.Dispose();
            _autoTestCts = null;
            AutoTestPage.SetStatus("创建测试目录失败：" + ex.Message);
            Log("[自动测试] 创建测试目录失败：" + ex.Message);
            return false;
        }

        _autoTestStatus = "测试中";
        AutoTestPage.ClearResults();
        AutoTestPage.SetExportInfo("");
        AutoTestPage.SetRunning(true, "准备开始…");
        if (cfg.MeasureMode)
        {
            string schemeText = cfg.MeasureSchemes.Count > 0 ? string.Join("、", cfg.MeasureSchemes) : "全部测量方案";
            AtLog($"自动测量模式开始：测当前信号（不换幅度/频点、不走 ESP）；测量方案：{schemeText}；每方案 {cfg.FramesPerScheme} 帧；每帧统计满 {cfg.StatCount} 次后保存（保存后复位统计）；采波：{_autoTestCaptureText}；挡位：CH3/CH4 同挡 ≈8 格、CH1/CH2 = CH3/2、偏置 0（CH4 不再单独细挡/偏置）；目录：{_autoTestDir}");
        }
        else
            AtLog($"自动测试开始：{cfg.AmplitudesVpp.Count} 幅度 × {cfg.FrequenciesHz.Count} 频率（联合={cfg.JointSweep}），每点 {cfg.FramesPerPoint} 帧，间隔 {cfg.GapPeriods:0.###} 周期，稳等 {cfg.SettleSeconds:0.###} s；接线：{_autoTestWiringText}；采波：{_autoTestCaptureText}；ESP：{(_autoTestWithoutEsp ? "不使用（跳过握手与复位，直接设 DG）" : "方案A 顺序事务")}；挡位：{AutoTestScaleSummary()}；目录：{_autoTestDir}");

        await RunAutoTestLoopAsync(cfg, ct);
        return true;
    }

    /// <summary>把缺校准点准备到自动校准页并切过去（不自动开始校准，由用户点「开始校准」）。</summary>
    private void PrepareAutoTestCalibration(AutoTestConfig cfg, List<string> missing)
    {
        try
        {
            // 缺失点的标称幅度可能不止一个：取第一个缺失点的幅度，把缺校准频率都填进去
            double? amp = null;
            var freqs = new List<double>();
            foreach (var a in cfg.AmplitudesVpp)
            {
                bool any = false;
                foreach (var f in cfg.FrequenciesHz)
                {
                    var hit = CalibrationStore.Find(_calTable, 1, a, f, CalibrationAdapter.CircuitPerArmRatio, CalibrationMode.Differential, 0);
                    if (hit == null) { any = true; if (freqs.Count == 0 || amp == a) { if (amp == null || amp == a) { freqs.Add(f); } } }
                }
                if (any && amp == null) amp = a;
            }
            if (amp == null) amp = cfg.AmplitudesVpp[0];
            SwitchPage(1);
            AutoCalibPage.PrepareForCalibration(amp.Value, freqs.Count > 0 ? freqs : cfg.FrequenciesHz);
            AutoTestPage.SetStatus($"缺自校准 {missing.Count} 点：已切到自动校准页并填好 {amp.Value:G4} Vpp 的待校准频点，请点「开始校准」；完成后回自动测试页再开始");
            Log($"[自动测试] 缺校准 {missing.Count} 点 → 已切到自动校准页并准备 {amp.Value:G4} Vpp / {freqs.Count} 频点（不自动开始）");
        }
        catch (Exception ex)
        {
            Log("[自动测试] 准备自动校准页失败：" + ex.Message);
        }
    }

    // ---------------- 运行主循环 ----------------

    private async Task RunAutoTestLoopAsync(AutoTestConfig cfg, CancellationToken ct)
    {
        // 运行前快照（测试结束恢复）
        bool prevBatchFollow = false;
        bool prevEspFollow = false;
        string prevTrigSource = "", prevTrigEdge = "";
        double prevTrigLevel = 0;
        var chanSnapshot = new Dictionary<int, (double Scale, double Offset)>();
        var mathSnapshot = new Dictionary<int, (double Scale, double Offset, bool En)>();
        await OnUiAsync(() =>
        {
            prevBatchFollow = BatchFollow.IsChecked == true;
            prevEspFollow = EspFollowFreqCheck?.IsChecked == true;
            prevTrigSource = ComboText(TrigSourceBox);
            prevTrigEdge = ComboText(TrigEdgeBox);
            prevTrigLevel = D(TrigLevelBox, 0);
            foreach (var r in _chanRows)
                if (!r.IsMath) chanSnapshot[r.Index] = (r.Scale.Value, r.Offset.Value);
                else mathSnapshot[r.Index] = (r.Scale.Value, r.Offset.Value, r.En.IsChecked == true);
        });

        string stopReason = "";
        bool aborted = false;
        try
        {
            var scope = _scope ?? throw new AutoTestAbortException("示波器未连接");
            var dg = _dg ?? throw new AutoTestAbortException("信号源未连接");

            // 测试期间固定：关「批量跟随源」（否则每次应用会把 UO 细挡位/偏置覆盖回 0.18 V/div、0 偏置）；
            // 勾「ESP 跟随源」（方案A 顺序事务）；编辑通道固定 CH1；触发源切到会过零的通道。
            string trigSrc = cfg.Wiring == PeakDetWiring.Swapped ? "CH2" : "CH3";
            await OnUiAsync(() =>
            {
                if (_genChActive != 0) GenChannelCombo.SelectedIndex = 0;
                if (BatchFollow.IsChecked == true) BatchFollow.IsChecked = false;
                if (!cfg.MeasureMode && !cfg.WithoutEsp && EspFollowFreqCheck is { IsChecked: false } espCheck) espCheck.IsChecked = true;
                SetComboText(TrigSourceBox, trigSrc);
                SetBase(TrigLevelBox, 0);
            });
            Log(cfg.MeasureMode
                ? $"[自动测量模式] 测试期间：批量跟随源=关、ESP 不参与（不切信号源）、信号源通道=CH1、触发源={trigSrc} 0V"
                : cfg.WithoutEsp
                ? $"[自动测试] 测试期间：批量跟随源=关、不使用 ESP（ESP 跟随源不勾、不做方案A 复位）、信号源通道=CH1、触发源={trigSrc} 0V"
                : $"[自动测试] 测试期间：批量跟随源=关、ESP 跟随源=开（方案A 顺序事务）、信号源通道=CH1、触发源={trigSrc} 0V");
            await ApplyTriggerCoreAsync(ComboText(TrigSourceBox), ComboText(TrigEdgeBox), D(TrigLevelBox, 0));
            await AutoTestDelayAsync(TimeSpan.FromMilliseconds(400), ct);

            if (!_dgOutputOn)
            {
                AtLog("信号源 CH1 输出未开：点「开启输出」并等待状态确认…");
                AutoTestPress(GeneratorCard.GenOutputButton);
                bool on = await AutoTestWaitUntilAsync(() => _dgOutputOn, 6000);
                if (!on) throw new AutoTestAbortException("信号源 CH1 输出未能开启");
                await AutoTestDelayAsync(TimeSpan.FromMilliseconds(600), ct);
            }

            double periods = await OnUiAsync(() => D(PeriodsBox, ScopeRanging.DefaultPeriods));
            if (!(periods > 0)) periods = ScopeRanging.DefaultPeriods;
            var opt = new PeakDetOptions { Wiring = cfg.Wiring };
            // 对调接线时 XI_SE 也切到全波挡位（不用顶部截顶窗口），故关闭 keepAbove 过滤（-∞ = 全部点参与拟合）
            opt.ClippedKeepAboveV = cfg.Wiring == PeakDetWiring.Swapped ? double.NegativeInfinity : 0.405;

            if (cfg.MeasureMode)
            {
                await RunAutoMeasureBodyAsync(cfg, scope, periods, opt, ct);
                stopReason = "完成";
            }
            else
            {
            int total = cfg.AmplitudesVpp.Count * cfg.FrequenciesHz.Count;
            int index = 0;

            foreach (var amp in cfg.AmplitudesVpp)
            {
                // 幅度之间也留间隔（电源/板子稳定）
                foreach (var f in cfg.FrequenciesHz)
                {
                    index++;
                    ct.ThrowIfCancellationRequested();
                    string pointLabel = string.Create(CultureInfo.InvariantCulture,
                        $"{amp:0.###} Vpp @ {CalibrationRunner.FreqLabel(f)}Hz（{index}/{total}）");
                    AutoTestPage.SetStatus($"测试中 {pointLabel}…");
                    var pointSw = Stopwatch.StartNew();

                    // 1) 查校准表：有则套校准后的 DG 实际 Vpp/偏置；无则用标称 Vpp、偏置 0
                    var hit = CalibrationStore.Find(_calTable, 1, amp, f,
                        CalibrationAdapter.CircuitPerArmRatio, CalibrationMode.Differential, 0);
                    await OnUiAsync(() =>
                    {
                        var st = _genCh[0];
                        st.ManualOverride = false;
                        st.NominalVpp = amp;
                        SetBase(GenFreqBox, f);
                        if (hit != null)
                        {
                            ApplyCalLinked(1, hit, amp, f, "自动测试");
                        }
                        else
                        {
                            SetBase(GenVppBox, amp);
                            ApplyDgOffsetRange(amp);
                            SetBase(GenOffsetBox, 0);
                            DgLinkFromVppOffset();
                            st.ShowingDgActual = false;
                            st.LinkedVpp = double.NaN;
                            st.LinkedOffset = double.NaN;
                        }
                    });
                    if (hit == null)
                        AtLog($"  {pointLabel}：无自校准记录，按标称 DG {amp:G6} Vpp / 偏置 0 V 测试");
                    else
                        AtLog($"  {pointLabel}：使用校准 DG 实际 {hit.DgVpp:G6} Vpp / 偏置 {hit.DgOffset * 1000:0.##} mV（{(hit.Pass ? "达标" : "未达标")}）");

                    // 2) 应用（方案A：S 握手 → 保持复位 → 写 DG → 回读 → 释放复位；含时基跟随）
                    bool applied = await ApplyGeneratorCoreAsync(useEsp: !cfg.WithoutEsp);
                    if (!applied)
                        throw new AutoTestAbortException(cfg.WithoutEsp
                            ? $"信号源 CH1 应用失败（{pointLabel}；DG 写入/回读失败，见日志）"
                            : $"信号源 CH1 应用失败（{pointLabel}；ESP 无回执或 DG 写入失败，见日志）");
                    if (_scope?.IsConnected != true) throw new AutoTestAbortException("示波器连接丢失");
                    if (_dg is not { IsOpen: true }) throw new AutoTestAbortException("信号源连接丢失");

                    // 时基显式设置（不依赖时基跟随开关）
                    double tbSec = ScopeRanging.TimebaseForFrequency(f, periods);
                    await SetTimebaseCoreAsync(tbSec);

                    // 3) DG 实机参数（分析输入口径）
                    double dgVpp, dgOff;
                    var hw0 = _dgLastHw[0];
                    if (hw0 is { } hwR && hwR.Vpp > 0)
                    {
                        dgVpp = hwR.Vpp;
                        dgOff = hwR.Offset;
                    }
                    else
                    {
                        dgVpp = await OnUiAsync(() => D(GenVppBox, double.NaN));
                        dgOff = await OnUiAsync(() => D(GenOffsetBox, 0));
                    }
                    if (!(dgVpp > 0) || !double.IsFinite(dgOff))
                        throw new AutoTestAbortException($"DG 实际参数无效（Vpp={dgVpp}, 偏置={dgOff}），无法分析");
                    double dgPeak = dgVpp / 2 + dgOff;

                    // 4) 挡位/偏置：
                    //    固定挡位 → 按 CH1~CH4 各自配置下发（不随 Vpp 变、CH4 不细挡；HalfCh12 时 CH1/CH2 = CH3/2）；
                    //    自动 → CH3(XI_SE) 按源 Vpp 占 ≈8 格；CH1/CH2 各承担差分一半幅度 → 取 CH3 的 1/2（HalfCh12，默认）；
                    //           CH4(UO) 细挡位（20 mV/div 起，偏置 −(峰值+20 mV)）
                    int uoCh = cfg.Wiring == PeakDetWiring.Swapped ? 3 : 4;
                    int xiCh = cfg.Wiring == PeakDetWiring.Swapped ? 4 : 3;
                    if (cfg.FixedScaleOn)
                    {
                        for (int ch = 1; ch <= 4; ch++)
                            await AutoTestApplyChannelAsync(ch, cfg.FixedScaleFor(ch), cfg.FixedOffsetFor(ch));
                        // MATH1 随通道一起设竖直挡位（默认与 CH3 同挡、偏置 0）
                        await AutoTestApplyMathAsync(1, cfg.FixedScaleFor(3), 0);
                    }
                    else
                    {
                        double fullScale = AutoTestFullScaleForVpp(dgVpp);
                        double halfScale = cfg.HalfCh12 ? Math.Round(fullScale / 2.0, 3) : fullScale;
                        var (uoScale, uoOffset) = AutoTestUoRange(dgPeak);
                        await AutoTestApplyChannelAsync(1, halfScale, 0);
                        await AutoTestApplyChannelAsync(2, halfScale, 0);
                        await AutoTestApplyChannelAsync(xiCh, fullScale, 0);
                        await AutoTestApplyChannelAsync(uoCh, uoScale, uoOffset);
                        // MATH1 随通道一起设竖直挡位：差分幅值 ≈ 源 Vpp（CH1/CH2 各占一半）→ 与 CH3/CH4 同挡 ≈8 格、偏置 0
                        await AutoTestApplyMathAsync(1, fullScale, 0);
                    }

                    // 5) 稳定等待（低频至少 3 个周期，且不少于配置秒数）
                    double settle = Math.Max(cfg.SettleSeconds, Math.Min(10.0, 3.0 / f));
                    await AutoTestDelayAsync(TimeSpan.FromSeconds(settle), ct);

                    // 6) 逐帧：保存（BMP+CSV+JSON）→ 解析 → 分析
                    var frameResults = new List<PeakDetFrameResult>();
                    var frameStarts = new List<DateTime>();
                    int frameFail = 0;
                    string? lastErr = null;
                    DateTime lastStart = default;
                    string freqToken = f.ToString("0.######", CultureInfo.InvariantCulture);
                    string ampToken = amp.ToString("0.######", CultureInfo.InvariantCulture);

                    for (int k = 0; k < cfg.FramesPerPoint; k++)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (k > 0)
                        {
                            double gapSec = cfg.GapPeriods / f;
                            var target = lastStart + TimeSpan.FromSeconds(gapSec);
                            var wait = target - DateTime.UtcNow;
                            if (wait > TimeSpan.Zero) await AutoTestDelayAsync(wait, ct);
                        }
                        string prefix = $"AT_F{freqToken}_A{ampToken}_S{k + 1}";
                        string csvPath = Path.Combine(_autoTestDir, prefix + ".csv");
                        var frameStart = DateTime.UtcNow;
                        lastStart = frameStart;

                        Exception? saveErr = null;
                        List<WaveformData>? savedWaves = null;
                        for (int attempt = 0; attempt < 2; attempt++)
                        {
                            try
                            {
                                savedWaves = await SaveToPrefixCoreAsync(prefix, true, _autoTestDir, rawMemory: cfg.RawMemory);
                                saveErr = null;
                                break;
                            }
                            catch (Exception ex)
                            {
                                saveErr = ex;
                                AtLog($"  {prefix} 保存失败（第 {attempt + 1}/2 次）：{ex.Message}");
                                if (attempt == 0) await AutoTestDelayAsync(TimeSpan.FromSeconds(1.0), ct);
                            }
                        }
                        if (saveErr != null)
                        {
                            frameFail++;
                            lastErr = "保存失败: " + saveErr.Message;
                            _autoTestFrames.Add(new AutoTestFrameRecord(f, amp, k + 1, prefix, false, lastErr, null));
                            continue;
                        }

                        // 分析输入 = 保存时抓到的内存 RAW 完整深度波形（不回读 CSV：CSV 超 1M 行时是抽取副本）。
                        // 仅在未拿到完整四通道内存波形时退回旧的 CSV 解析路径。
                        double[]? times = null, c1 = null, c2 = null, c3 = null, c4 = null;
                        if (savedWaves is { Count: >= 4 }
                            && savedWaves[0].Times.Length >= 5
                            && savedWaves.All(w => w.Volts.Length == savedWaves[0].Times.Length && w.Times.Length == savedWaves[0].Times.Length))
                        {
                            times = savedWaves[0].Times;
                            c1 = savedWaves[0].Volts;
                            c2 = savedWaves[1].Volts;
                            c3 = savedWaves[2].Volts;
                            c4 = savedWaves[3].Volts;
                        }
                        else
                        {
                            var data = WaveCsv.Parse(csvPath);
                            if (data == null)
                            {
                                frameFail++;
                                lastErr = "CSV 解析失败: " + Path.GetFileName(csvPath);
                                AtLog($"  {prefix} 分析失败：{lastErr}");
                                _autoTestFrames.Add(new AutoTestFrameRecord(f, amp, k + 1, prefix, false, lastErr, null));
                                continue;
                            }
                            foreach (var (name, volts) in data.Channels)
                            {
                                if (string.Equals(name, "CH1", StringComparison.OrdinalIgnoreCase)) c1 = volts;
                                else if (string.Equals(name, "CH2", StringComparison.OrdinalIgnoreCase)) c2 = volts;
                                else if (string.Equals(name, "CH3", StringComparison.OrdinalIgnoreCase)) c3 = volts;
                                else if (string.Equals(name, "CH4", StringComparison.OrdinalIgnoreCase)) c4 = volts;
                            }
                            if (c1 == null || c2 == null || c3 == null || c4 == null
                                || c1.Length != data.Times.Length || c2.Length != data.Times.Length
                                || c3.Length != data.Times.Length || c4.Length != data.Times.Length)
                            {
                                frameFail++;
                                lastErr = "CSV 缺少通道数据（需 CH1~CH4 且与时间列等长）";
                                AtLog($"  {prefix} 分析失败：{lastErr}");
                                _autoTestFrames.Add(new AutoTestFrameRecord(f, amp, k + 1, prefix, false, lastErr, null));
                                continue;
                            }
                            times = data.Times;
                        }

                        PeakDetFrameResult fr;
                        try
                        {
                            fr = PeakDetAnalysis.AnalyzeFrame(times!, c1!, c2!, c3!, c4!, f, dgVpp, dgOff, opt);
                        }
                        catch (Exception ex)
                        {
                            frameFail++;
                            lastErr = "分析失败: " + ex.Message;
                            AtLog($"  {prefix} 分析失败：{ex.Message}");
                            _autoTestFrames.Add(new AutoTestFrameRecord(f, amp, k + 1, prefix, false, lastErr, null));
                            continue;
                        }
                        frameResults.Add(fr);
                        frameStarts.Add(frameStart);
                        _autoTestFrames.Add(new AutoTestFrameRecord(f, amp, k + 1, prefix, true, "", fr));
                        AtLog(string.Create(CultureInfo.InvariantCulture,
                            $"  {prefix} 帧 {k + 1}/{cfg.FramesPerPoint}：dg {dgVpp:G6} Vpp/{dgOff * 1000:0.##} mV → UO {fr.UoMeanV * 1000:0.00} mV（纹波 {fr.UoRippleV * 1000:0.00}）| 差分峰 {fr.DiffPeakV * 1000:0.00} | XI 峰 {fr.XiPeakV * 1000:0.00}（n={fr.XiFitPoints}，rms {fr.XiFitResidRmsV * 1000:0.00}，{(cfg.RawMemory ? "RAW" : "屏显")} {c1!.Length} 点；XI max {fr.XiMaxV * 1000:0.00} / top1% {fr.XiTop1V * 1000:0.00}）| 系统 {fr.SysMv:+0.00;-0.00} | S1 {fr.S1Mv:+0.00;-0.00} | S2 {fr.S2Mv:+0.00;-0.00} | S3 {fr.S3Mv:+0.00;-0.00} | S3_vsMax {fr.S3VsMaxMv:+0.00;-0.00}"));
                    }

                    // 7) 汇总该点
                    if (frameResults.Count == 0)
                    {
                        var failed = AutoTestNewFailedPoint(f, amp, dgVpp, dgOff, "失败：" + (lastErr ?? "无有效帧"));
                        _autoTestPoints.Add(failed);
                        AutoTestPage.OnPointResult(failed, "失败");
                        AtLog($"点 {pointLabel} 失败：{lastErr ?? "无有效帧"}（{pointSw.Elapsed.TotalSeconds:F1} s）");
                        continue;
                    }
                    var pt = AutoTestSummarize(f, amp, frameResults, frameStarts, frameFail, cfg.FramesPerPoint, lastErr);
                    _autoTestPoints.Add(pt);
                    AutoTestPage.OnPointResult(pt, pt.Status);
                    AtLog(string.Create(CultureInfo.InvariantCulture,
                        $"点 {pointLabel} {pt.Status}（{pt.Frames}/{cfg.FramesPerPoint} 帧，{pointSw.Elapsed.TotalSeconds:F1} s）：系统 {pt.SysMv:+0.00;-0.00} mV、S1 {pt.S1Mv:+0.00;-0.00} mV、S2 {pt.S2Mv:+0.00;-0.00} mV、S3 {pt.S3Mv:+0.00;-0.00} mV；UO {pt.UoMeanMv:0.00} mV、差分峰 {pt.DiffPeakMv:0.00} mV、XI 峰 {pt.XiPeakMv:0.00} mV；帧间散差 {pt.FrameSpreadMv:0.00} mV"));
                }
            }
            stopReason = "完成";
            }
        }
        catch (OperationCanceledException)
        {
            stopReason = "已停止（保留已完成点）";
            AtLog($"自动测试停止：{stopReason}，已完成 {_autoTestPoints.Count} 点");
        }
        catch (AutoTestAbortException ex)
        {
            aborted = true;
            stopReason = "已中止：" + ex.Message;
            AtLog($"自动测试中止：{ex.Message}（保留已完成 {_autoTestPoints.Count} 点）");
        }
        catch (Exception ex)
        {
            aborted = true;
            stopReason = "异常中止：" + ex.Message;
            AtLog($"自动测试异常中止：{ex.Message}（保留已完成 {_autoTestPoints.Count} 点）");
        }
        finally
        {
            _autoTestFinishedAt = DateTime.Now;
            _autoTestStatus = stopReason;
            try
            {
                // 恢复现场：通道挡位/偏置 → 触发 → 批量跟随源 → ESP 跟随源
                await AutoTestRestoreWorkspaceAsync(chanSnapshot, prevTrigSource, prevTrigEdge, prevTrigLevel, prevBatchFollow, prevEspFollow, mathSnapshot);
            }
            catch (Exception ex) { AtLog("恢复现场异常：" + ex.Message); }

            // 导出（有有效点就自动导出一份；失败也导出已完成部分）
            try
            {
                if (_autoTestPoints.Any(p => p.Frames > 0))
                {
                    var (xlsx, png) = await Task.Run(() => WriteAutoTestReportFiles(_autoTestDir, _autoTestPoints.ToList()));
                    _autoTestExportXlsx = xlsx;
                    _autoTestExportPng = png;
                    AutoTestPage.EnableExport(true);
                    AutoTestPage.SetExportInfo($"已自动导出：{Path.GetFileName(xlsx)}（误差汇总） / {Path.GetFileName(png)}（误差曲线）→ {_autoTestDir}");
                    AtLog($"已导出报告：{xlsx}；{png}");
                }
                else if (cfg.MeasureMode && _amFrames.Count > 0)
                {
                    AutoTestPage.EnableExport(false);
                    AutoTestPage.SetExportInfo($"自动测量模式：已保存 {_amFrames.Count(f => f.Ok)}/{_amFrames.Count} 帧（AM_frames.json + 每帧 BMP/CSV/JSON）→ {_autoTestDir}");
                }
                else
                {
                    AutoTestPage.SetExportInfo("本次没有有效测试点，未导出报告");
                }
            }
            catch (Exception ex)
            {
                _autoTestExportError = ex.Message;
                AutoTestPage.EnableExport(_autoTestPoints.Count > 0);
                AutoTestPage.SetExportInfo("导出失败：" + ex.Message + "（可稍后点「导出」重试）");
                AtLog("导出报告失败：" + ex.Message);
            }

            // 关电：信号源输出 OFF → 电源 CH1、CH2 输出 OFF（逐个点按钮并等状态确认，不频繁开关）
            await AutoTestShutdownInstrumentsAsync();

            RefreshAutoTestCalibInfo();
            _autoTestRunning = false;
            try { _autoTestCts?.Dispose(); } catch { }
            _autoTestCts = null;
            if (cfg.MeasureMode)
            {
                AutoTestPage.SetRunning(false, $"自动测量{stopReason}：{_amFrames.Count} 帧（有效 {_amFrames.Count(f => f.Ok)}），耗时 {(_autoTestFinishedAt - _autoTestStartedAt).TotalSeconds:F0} s");
                AtLog($"自动测量结束：{stopReason}；共 {_amFrames.Count} 帧，有效 {_amFrames.Count(f => f.Ok)} 帧，总耗时 {(_autoTestFinishedAt - _autoTestStartedAt).TotalSeconds:F0} s");
            }
            else
            {
                AutoTestPage.SetRunning(false, $"自动测试{stopReason}：共 {_autoTestPoints.Count} 点（有效 {_autoTestPoints.Count(p => p.Frames > 0)}），耗时 {(_autoTestFinishedAt - _autoTestStartedAt).TotalSeconds:F0} s");
                AtLog($"自动测试结束：{stopReason}；共 {_autoTestPoints.Count} 点，有效 {_autoTestPoints.Count(p => p.Frames > 0)} 点，总耗时 {(_autoTestFinishedAt - _autoTestStartedAt).TotalSeconds:F0} s");
            }
        }

        // 写 points/frames JSON（best-effort）
        try
        {
            var opts = new JsonSerializerOptions
            {
                WriteIndented = true,
                NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,   // 失败点的 NaN 字段可落盘
            };
            File.WriteAllText(Path.Combine(_autoTestDir, "AT_points.json"),
                JsonSerializer.Serialize(_autoTestPoints, opts), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(_autoTestDir, "AT_frames.json"),
                JsonSerializer.Serialize(_autoTestFrames, opts), new UTF8Encoding(false));
            if (cfg.MeasureMode)
                File.WriteAllText(Path.Combine(_autoTestDir, "AM_frames.json"),
                    JsonSerializer.Serialize(_amFrames, opts), new UTF8Encoding(false));
        }
        catch (Exception ex) { AtLog("写 JSON 失败：" + ex.Message); }
        _ = aborted;
    }

    // ---------------- 自动测量模式主体（12-17 用户要求） ----------------
    // 不扫幅度/频率，用当前信号按「测量方案」逐个测：应用方案 → 统计显示 ON → 复位统计 → 等统计计数满 StatCount 次 →
    // 保存 1 帧（BMP 截图 + CSV + JSON，走 SaveToPrefixCoreAsync）→ 立即复位统计 → 下一帧；每方案保存 FramesPerScheme 帧。
    // 挡位：CH3/CH4 同挡（按当前 DG 实际 Vpp 占 ≈8 格）、CH1/CH2 = CH3/2、偏置全 0 —— CH4 不再单独细挡/偏置。

    private static string AutoMeasureStatSource(string? src)
    {
        var s = (src ?? "").Trim();
        if (s.StartsWith("MATH", StringComparison.OrdinalIgnoreCase)) return "MATH1";
        foreach (var c in s) if (c >= '1' && c <= '4') return "CHANnel" + c;
        return "CHANnel1";
    }

    private static async Task<string> AutoMeasureTryQueryAsync(ScopeClient scope, string scpi, int timeoutMs = 3000)
    {
        try { return await Task.Run(() => scope.Query(scpi, timeoutMs)); }
        catch (Exception ex) { return "ERR:" + ex.Message; }
    }

    private static bool TryParseStatNum(string? raw, out double v)
    {
        v = double.NaN;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var t = raw.Trim().Split(new[] { ' ', ',', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
    }

    /// <summary>挑一个能正常回读 CNT 的已开测量项作统计计数探针（按方案项顺序试）。</summary>
    private static async Task<(string Item, string Source, string Label)> AutoMeasurePickProbeAsync(ScopeClient scope, IReadOnlyList<MeasurePreset> items)
    {
        foreach (var m in items.Take(10))
        {
            string item = m.Item, src = AutoMeasureStatSource(m.Source);
            string raw = await AutoMeasureTryQueryAsync(scope, $":MEASure:STATistic:ITEM? CNT,{item},{src}", 3000);
            if (TryParseStatNum(raw, out _)) return (item, src, $"{item}/{src}");
        }
        var f = items.FirstOrDefault();
        string fi = f?.Item ?? "VPP";
        string fs = AutoMeasureStatSource(f?.Source);
        return (fi, fs, $"{fi}/{fs}");
    }

    /// <summary>逐项回读示波器自带统计值（CNT / 当前值 / 均值 / 最大 / 最小），失败记 ERR 文本不打断流程。</summary>
    private static async Task<List<Dictionary<string, object?>>> AutoMeasureReadStatsAsync(ScopeClient scope, IReadOnlyList<MeasurePreset> items)
    {
        var list = new List<Dictionary<string, object?>>();
        foreach (var m in items.Take(10))
        {
            string item = m.Item, src = AutoMeasureStatSource(m.Source);
            var row = new Dictionary<string, object?> { ["item"] = item, ["source"] = src };
            foreach (var (type, key) in new (string Type, string Key)[]
            {
                ("CNT", "cnt"), ("CURRent", "current"), ("AVERages", "average"), ("MAXimum", "max"), ("MINimum", "min"),
            })
            {
                var raw = await AutoMeasureTryQueryAsync(scope, $":MEASure:STATistic:ITEM? {type},{item},{src}", 3000);
                row[key] = raw.Trim();
            }
            list.Add(row);
        }
        return list;
    }

    private void WriteAutoMeasureFramesJsonBestEffort()
    {
        if (string.IsNullOrEmpty(_autoTestDir)) return;
        try
        {
            var opts = new JsonSerializerOptions
            {
                WriteIndented = true,
                NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
            };
            File.WriteAllText(Path.Combine(_autoTestDir, "AM_frames.json"), JsonSerializer.Serialize(_amFrames, opts), new UTF8Encoding(false));
        }
        catch (Exception ex) { AtLog("写 AM_frames.json 失败：" + ex.Message); }
    }

    private async Task RunAutoMeasureBodyAsync(AutoTestConfig cfg, ScopeClient scope, double periods, PeakDetOptions opt, CancellationToken ct)
    {
        int statTarget = Math.Max(1, cfg.StatCount);
        int framesPerScheme = Math.Max(1, cfg.FramesPerScheme);

        List<MeasureSet> sets = await OnUiAsync(() =>
        {
            var names = (cfg.MeasureSchemes ?? new List<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToList();
            var list = new List<MeasureSet>();
            if (names.Count == 0) { list.AddRange(_measureSets); return list; }
            foreach (var n in names)
            {
                var hit = _measureSets.FirstOrDefault(s => string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase));
                if (hit == null) throw new AutoTestAbortException($"测量方案不存在：{n}");
                list.Add(hit);
            }
            return list;
        });
        if (sets.Count == 0) throw new AutoTestAbortException("没有可用的测量方案（请先在测量卡保存/新建方案）");

        // 当前信号参数：优先取信号源实机回读（不扫幅度/频率，不动 DG 设置）
        double dgVpp = double.NaN, dgOff = double.NaN, freq = double.NaN;
        var hw0 = _dgLastHw[0];
        if (hw0 is { } hwR && hwR.Vpp > 0 && hwR.Freq > 0)
        {
            dgVpp = hwR.Vpp; dgOff = hwR.Offset; freq = hwR.Freq;
        }
        if (!(dgVpp > 0) || !(freq > 0))
        {
            var ui = await OnUiAsync(() => (Vpp: D(GenVppBox, double.NaN), Off: D(GenOffsetBox, 0), F: D(GenFreqBox, double.NaN)));
            if (!(ui.Vpp > 0) || !(ui.F > 0)) throw new AutoTestAbortException("信号源当前 Vpp/频率无效（无实机回读，请确认信号源已连接且输出开启）");
            dgVpp = ui.Vpp; dgOff = ui.Off; freq = ui.F;
        }
        if (!double.IsFinite(dgOff)) dgOff = 0;

        // 最佳挡位（保持当前类似）：CH3/CH4 同挡 ≈8 格、CH1/CH2 = CH3/2、偏置全 0（CH4 不再单独细挡/偏置）
        double fullScale = AutoTestFullScaleForVpp(dgVpp);
        double halfScale = cfg.HalfCh12 ? Math.Round(fullScale / 2.0, 3) : fullScale;
        string scaleText = string.Create(CultureInfo.InvariantCulture,
            $"CH1/CH2 {halfScale:G5} V/div、CH3/CH4/MATH1 {fullScale:G5} V/div、偏置全 0（当前 {dgVpp:G6} Vpp @ {freq:G6} Hz，每挡 ≈8 格）");
        double tbSec = ScopeRanging.TimebaseForFrequency(freq, periods);
        await SetTimebaseCoreAsync(tbSec);
        await AutoTestApplyChannelAsync(1, halfScale, 0);
        await AutoTestApplyChannelAsync(2, halfScale, 0);
        await AutoTestApplyChannelAsync(3, fullScale, 0);
        await AutoTestApplyChannelAsync(4, fullScale, 0);
        // MATH1（CH1−CH2）也带着改竖直挡位：差分 ≈ 源 Vpp，与 CH3/CH4 同挡（≈8 格）、偏置 0
        await AutoTestApplyMathAsync(1, fullScale, 0);
        AtLog($"自动测量：当前信号 {dgVpp:G6} Vpp / 偏置 {dgOff * 1000:0.##} mV @ {freq:G6} Hz；时基 {tbSec:G4} s/div；挡位：{scaleText}");

        double settle = Math.Max(cfg.SettleSeconds, Math.Min(10.0, 3.0 / freq));
        double frameWindow = Math.Max(1.0 / freq, tbSec * 14.0);
        double pollTimeout = Math.Max(20.0, statTarget * frameWindow * 2.5 + 20.0);

        for (int si = 0; si < sets.Count; si++)
        {
            ct.ThrowIfCancellationRequested();
            var set = sets[si];
            string schemeLabel = string.Create(CultureInfo.InvariantCulture, $"{set.Name}（{si + 1}/{sets.Count}）");
            AutoTestPage.SetStatus($"自动测量：{schemeLabel} 应用测量方案…");
            await OnUiAsync(() =>
            {
                SetComboText(MeasurePresetSelectBox, set.Name);
                LoadMeasureRows(set.Items);
            });
            await SyncMeasureOrderAsync();
            // 统计显示 ON（统计覆盖全部已开测量项；CLEAR ALL 后重新确保打开并对齐 UI 状态）
            await Task.Run(() => scope.Write(":MEASure:STATistic:DISPlay ON"));
            await OnUiAsync(() => SyncStatUi(true));
            await AutoTestDelayAsync(TimeSpan.FromMilliseconds(300), ct);
            var items = (set.Items ?? new List<MeasurePreset>()).Take(10).ToList();
            if (items.Count == 0) throw new AutoTestAbortException($"测量方案「{set.Name}」没有测量项");
            var (probeItem, probeSrc, probeLabel) = await AutoMeasurePickProbeAsync(scope, items);
            AtLog($"自动测量：方案「{set.Name}」已应用 {items.Count} 项：{string.Join("、", items.Select(m => $"{m.Item}/{m.Source}"))}；统计计数探针 {probeLabel}，目标 {statTarget} 次/帧，共 {framesPerScheme} 帧");

            await AutoTestDelayAsync(TimeSpan.FromSeconds(settle), ct);

            for (int k = 1; k <= framesPerScheme; k++)
            {
                ct.ThrowIfCancellationRequested();
                string prefix = string.Create(CultureInfo.InvariantCulture, $"AM_M{si + 1}_S{k}");
                AutoTestPage.SetStatus($"自动测量：{schemeLabel} 第 {k}/{framesPerScheme} 帧 复位统计并等待 {statTarget} 次…");
                await Task.Run(() => scope.Write(":MEASure:STATistic:RESet"));
                await AutoTestDelayAsync(TimeSpan.FromMilliseconds(300), ct);

                var waitSw = Stopwatch.StartNew();
                long cnt = -1;
                int badReads = 0;
                string lastBad = "";
                while (waitSw.Elapsed.TotalSeconds < pollTimeout)
                {
                    ct.ThrowIfCancellationRequested();
                    string raw = await AutoMeasureTryQueryAsync(scope, $":MEASure:STATistic:ITEM? CNT,{probeItem},{probeSrc}", 4000);
                    if (TryParseStatNum(raw, out var d) && d >= 0)
                    {
                        badReads = 0;
                        cnt = (long)Math.Round(d);
                        if (cnt >= statTarget) break;
                    }
                    else
                    {
                        lastBad = (raw ?? "").Trim();
                        if (++badReads >= 5)
                            throw new AutoTestAbortException($"统计计数查询无有效回读（探针 {probeLabel}，回读 \"{lastBad}\"）");
                    }
                    AutoTestPage.SetStatus($"自动测量：{schemeLabel} 第 {k}/{framesPerScheme} 帧 统计 {Math.Max(0, cnt)}/{statTarget}（{waitSw.Elapsed.TotalSeconds:0} s）");
                    await AutoTestDelayAsync(TimeSpan.FromMilliseconds(350), ct);
                }
                if (cnt < statTarget)
                    AtLog($"自动测量：{schemeLabel} 第 {k} 帧统计未满（{cnt}/{statTarget}，已等 {waitSw.Elapsed.TotalSeconds:F1} s，超时 {pollTimeout:F0} s）→ 仍保存本帧（StatCount 如实记录）");
                else
                    AtLog($"自动测量：{schemeLabel} 第 {k} 帧统计满 {cnt}/{statTarget}（等待 {waitSw.Elapsed.TotalSeconds:F1} s）");

                var stats = await AutoMeasureReadStatsAsync(scope, items);
                var rec = new AutoMeasureFrameRecord
                {
                    SchemeIndex = si + 1,
                    SchemeName = set.Name,
                    Frame = k,
                    Prefix = prefix,
                    FrequencyHz = freq,
                    DgVpp = dgVpp,
                    DgOffsetV = dgOff,
                    StatTarget = statTarget,
                    StatCount = cnt,
                    ScaleSummary = scaleText,
                    ScopeStats = stats,
                };

                Exception? saveErr = null;
                List<WaveformData>? savedWaves = null;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        savedWaves = await SaveToPrefixCoreAsync(prefix, true, _autoTestDir, rawMemory: cfg.RawMemory);
                        saveErr = null;
                        break;
                    }
                    catch (Exception ex)
                    {
                        saveErr = ex;
                        AtLog($"  {prefix} 保存失败（第 {attempt + 1}/2 次）：{ex.Message}");
                        if (attempt == 0) await AutoTestDelayAsync(TimeSpan.FromSeconds(1.0), ct);
                    }
                }
                // 保存后立即复位统计：下一帧重新从 0 计满 statTarget 次
                try { await Task.Run(() => scope.Write(":MEASure:STATistic:RESet")); } catch { /* 复位失败不影响下一帧等待（CNT 只会更大） */ }

                if (saveErr != null)
                {
                    rec.Ok = false;
                    rec.Error = "保存失败: " + saveErr.Message;
                    _amFrames.Add(rec);
                    WriteAutoMeasureFramesJsonBestEffort();
                    continue;
                }

                rec.Ok = true;
                try
                {
                    string csvPath = Path.Combine(_autoTestDir, prefix + ".csv");
                    double[]? times = null, c1 = null, c2 = null, c3 = null, c4 = null;
                    if (savedWaves is { Count: >= 4 }
                        && savedWaves[0].Times.Length >= 5
                        && savedWaves.All(w => w.Volts.Length == savedWaves[0].Times.Length && w.Times.Length == savedWaves[0].Times.Length))
                    {
                        times = savedWaves[0].Times;
                        c1 = savedWaves[0].Volts; c2 = savedWaves[1].Volts; c3 = savedWaves[2].Volts; c4 = savedWaves[3].Volts;
                    }
                    else
                    {
                        var data = WaveCsv.Parse(csvPath);
                        if (data != null)
                        {
                            foreach (var (name, volts) in data.Channels)
                            {
                                if (string.Equals(name, "CH1", StringComparison.OrdinalIgnoreCase)) c1 = volts;
                                else if (string.Equals(name, "CH2", StringComparison.OrdinalIgnoreCase)) c2 = volts;
                                else if (string.Equals(name, "CH3", StringComparison.OrdinalIgnoreCase)) c3 = volts;
                                else if (string.Equals(name, "CH4", StringComparison.OrdinalIgnoreCase)) c4 = volts;
                            }
                            if (c1 != null && c2 != null && c3 != null && c4 != null
                                && c1.Length == data.Times.Length && c2.Length == data.Times.Length
                                && c3.Length == data.Times.Length && c4.Length == data.Times.Length)
                                times = data.Times;
                        }
                    }
                    if (times == null || c1 == null || c2 == null || c3 == null || c4 == null)
                        throw new InvalidOperationException("未取到完整四通道波形（CSV 解析失败/通道缺失）");
                    var fr = PeakDetAnalysis.AnalyzeFrame(times, c1, c2, c3, c4, freq, dgVpp, dgOff, opt);
                    rec.UoMeanMv = fr.UoMeanV * 1000;
                    rec.UoRippleMv = fr.UoRippleV * 1000;
                    rec.DiffPeakMv = fr.DiffPeakV * 1000;
                    rec.XiPeakMv = fr.XiPeakV * 1000;
                    rec.SysMv = fr.SysMv;
                    rec.S1Mv = fr.S1Mv;
                    rec.S2Mv = fr.S2Mv;
                    rec.S3Mv = fr.S3Mv;
                    AtLog(string.Create(CultureInfo.InvariantCulture,
                        $"自动测量帧 {prefix}（{set.Name} 第 {k}/{framesPerScheme} 帧，统计 {cnt}/{statTarget}）：UO {rec.UoMeanMv:0.00} mV（纹波 {rec.UoRippleMv:0.00}）| 差分峰 {rec.DiffPeakMv:0.00} | XI 峰 {rec.XiPeakMv:0.00} | 系统 {rec.SysMv:+0.00;-0.00} mV | S1 {rec.S1Mv:+0.00;-0.00} | S2 {rec.S2Mv:+0.00;-0.00} | S3 {rec.S3Mv:+0.00;-0.00}"));
                }
                catch (Exception ex)
                {
                    rec.Ok = false;
                    rec.Error = "分析失败: " + ex.Message;
                    AtLog($"自动测量帧 {prefix} 分析失败：{ex.Message}");
                }
                _amFrames.Add(rec);
                WriteAutoMeasureFramesJsonBestEffort();
            }
        }
    }

    // ---------------- 辅助：延迟 / 等待 / 点击 ----------------

    private static async Task AutoTestDelayAsync(TimeSpan delay, CancellationToken ct)
    {
        if (delay <= TimeSpan.Zero) { ct.ThrowIfCancellationRequested(); return; }
        await Task.Delay(delay, ct);
    }

    private async Task<bool> AutoTestWaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            await Task.Delay(100);
        }
        return condition();
    }

    /// <summary>用 UIA Invoke（与测试后门 /click 同路径）点按钮；没有 Invoke 模式时退化为 RaiseEvent(Click)。</summary>
    private static void AutoTestPress(ButtonBase button)
    {
        var peer = UIElementAutomationPeer.CreatePeerForElement(button);
        if (peer?.GetPattern(PatternInterface.Invoke) is IInvokeProvider inv)
        {
            inv.Invoke();
            return;
        }
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    // ---------------- 辅助：挡位设置 ----------------

    /// <summary>
    /// UO 通道细挡位：按预期峰值选 20/50/100/200 mV/div（默认 20 mV/div），
    /// UI 偏置 = −(峰值 + 20 mV)：屏幕中心落在 UO 电平上方 20 mV（实测屏幕中心 ≈ −偏置 − ~33 mV，
    /// 故 UO≈0.985×峰值 时基本居中，窗口 ±80 mV 覆盖 1 Vpp 的 0.41~0.57 V）。
    /// </summary>
    private static (double Scale, double Offset) AutoTestUoRange(double dgPeak)
    {
        double a = Math.Abs(dgPeak);
        double scale = a <= 0.55 ? 0.02 : a <= 1.0 ? 0.05 : a <= 2.0 ? 0.1 : 0.2;
        return (scale, -(dgPeak + 0.02));
    }

    /// <summary>自动测试全波挡位：按 Vpp 约占 8 格（峰值 ±4 格，留 1 格余量防毛刺削顶）取整数 mV 挡位。</summary>
    private static double AutoTestFullScaleForVpp(double vpp)
    {
        double desiredMv = Math.Max(1e-6, vpp) / 8.0 * 1000.0;
        double step = desiredMv < 10 ? 1.0 : desiredMv < 100 ? 5.0 : 10.0;
        double roundedMv = Math.Ceiling(desiredMv / step - 1e-9) * step;
        if (roundedMv < 1) roundedMv = 1;
        return Math.Clamp(Math.Round(roundedMv / 1000.0, 9), 0.001, 10.0);
    }

    private (double Scale, double Offset)? _autoTestMathApplied;

    /// <summary>
    /// 12-17 用户要求：通道改竖直挡位时，MATH（数学/数字）通道也一起改——MATH1 与 CH3/CH4 同挡、偏置 0（差分幅值 ≈ 源 Vpp，占 ≈8 格）。
    /// 走 ApplyMathCoreAsync 的收敛循环：写 OPER/SOUR 后示波器会异步把 MATH 的 SCAL/OFFS 重设回默认，不是一次写就完。
    /// 与通道挡位同样做缓存：目标（挡位, 偏置）未变就跳过（避免每个频点都花收敛等待）。
    /// </summary>
    private async Task AutoTestApplyMathAsync(int n, double scale, double offset = 0)
    {
        if (_autoTestMathApplied is { } prev && NearlyEqual(prev.Scale, scale, 1e-4) && Math.Abs(prev.Offset - offset) <= 1e-3)
            return;
        string op = "SUBT", a = "CHAN1", b = "CHAN2";
        bool en = true, inv = false, hasRow = false;
        await OnUiAsync(() =>
        {
            var mrow = _chanRows.FirstOrDefault(r => r.IsMath && r.Index == n);
            if (mrow == null) return;
            hasRow = true;
            // 测量项 MATH1 要出数，必须显示；MATH1 = CH1−CH2（方案里 MATH1 VAVG/VMAX/VMIN/VTOP 都依赖它）
            if (mrow.En.IsChecked != true) mrow.En.IsChecked = true;
            mrow.Scale.SetBaseValue(scale, silent: true);
            mrow.Offset.SetBaseValue(offset, silent: true);
            op = MathOp(ComboText(mrow.Oper));
            a = MathSourceChan(ComboText(mrow.SrcA));
            b = MathSourceChan(ComboText(mrow.SrcB));
            inv = mrow.Inv.IsChecked == true;
        });
        if (!hasRow) AtLog($"MATH{n} 行不存在：直接按默认 CH1−CH2 下发挡位 {scale:G6} V/div、偏置 {offset:G6} V");
        bool ok = await ApplyMathCoreAsync(n, en, op, a, b, scale, offset, inv);
        _autoTestMathApplied = (scale, offset);
        string rb;
        try
        {
            var scope = _scope;
            rb = scope is { IsConnected: true }
                ? $"设备回读 SCAL {await Task.Run(() => scope.Query($":MATH{n}:SCAL?").Trim())} V/div, OFFS {await Task.Run(() => scope.Query($":MATH{n}:OFFS?").Trim())} V"
                : "无示波器连接，未回读";
        }
        catch (Exception ex) { rb = "回读失败: " + ex.Message; }
        AtLog($"MATH{n} 挡位/偏置：{scale:G6} V/div, {offset:G6} V（{(ok ? "已收敛" : "未收敛（被示波器异步重设覆盖）")}；{rb}）");
    }

    /// <summary>当前生效挡位说明（固定=分通道；自动=CH3 ≈8 格、CH1/CH2=CH3/2、CH4 细挡）。</summary>
    private string AutoTestScaleSummary()
    {
        if (!_autoTestFixedScaleOn)
            return _autoTestHalfCh12
                ? "自动：CH3(XI_SE) 按源 Vpp 占 ≈8 格、CH1/CH2 = CH3/2（各占 ≈8 格）、CH4(UO) 细挡 20 mV/div 起（偏置 −(DG 峰值+20 mV)）、MATH1 = CH3 同挡偏置 0"
                : "自动：CH1/CH2/CH3 按源 Vpp 占 ≈8 格（同挡）、CH4(UO) 细挡 20 mV/div 起（偏置 −(DG 峰值+20 mV)）、MATH1 = CH3 同挡偏置 0";
        var parts = new string[4];
        for (int ch = 1; ch <= 4; ch++)
            parts[ch - 1] = $"CH{ch} {_autoTestFixedScaleCh[ch]:G5} V/div 偏置 {_autoTestFixedOffsetCh[ch]:G5} V";
        return "固定分通道：" + string.Join("；", parts) + (_autoTestHalfCh12 ? "（CH1/CH2 = CH3/2）" : "")
            + string.Create(CultureInfo.InvariantCulture, $"；MATH1 {_autoTestFixedScaleCh[3]:G5} V/div 偏置 0");
    }

    /// <summary>把某通道设到指定挡位/偏置并下发（与界面通道行同一路径）；与已下发值一致则跳过。</summary>
    private async Task AutoTestApplyChannelAsync(int ch, double scale, double offset)
    {
        if (_autoTestChApplied.TryGetValue(ch, out var prev) &&
            NearlyEqual(prev.Scale, scale, 1e-4) && Math.Abs(prev.Offset - offset) <= 1e-3)
            return;
        var row = _chanRows.FirstOrDefault(r => !r.IsMath && r.Index == ch);
        if (row == null) throw new InvalidOperationException($"找不到 CH{ch} 通道行");
        string bw = "", coup = "", probe = "";
        bool inv = false;
        await OnUiAsync(() =>
        {
            if (row.En.IsChecked != true) row.En.IsChecked = true;
            row.Scale.SetBaseValue(scale, silent: true);
            row.Offset.SetBaseValue(offset, silent: true);
            bw = ComboText(row.Bw);
            coup = ComboText(row.Coup);
            probe = ComboText(row.Probe);
            inv = row.Inv.IsChecked == true;
        });
        await ApplyChannelCoreAsync(ch, true, bw, scale, offset, coup, probe, inv);
        _autoTestChApplied[ch] = (scale, offset);
        // 回读确认（只记日志，不改判定：写后 :SYST:ERR? 已在 ApplyChannelCoreAsync 校验）
        try
        {
            var scope = _scope;
            if (scope is { IsConnected: true })
            {
                string rb = await Task.Run(() => $"{scope.Query($":CHAN{ch}:SCAL?").Trim()} V/div, OFFS {scope.Query($":CHAN{ch}:OFFS?").Trim()} V");
                AtLog($"CH{ch} 挡位/偏置：{scale:G6} V/div, {offset:G6} V（设备回读 {rb}）");
            }
        }
        catch (Exception ex)
        {
            AtLog($"CH{ch} 挡位回读失败（不影响继续）：{ex.Message}");
        }
    }

    // ---------------- 辅助：汇总 / 失败点 ----------------

    private static AutoTestReportPoint AutoTestNewFailedPoint(double f, double amp, double dgVpp, double dgOff, string status)
    {
        double nan = double.NaN;
        return new AutoTestReportPoint
        {
            FrequencyHz = f,
            NominalVpp = amp,
            DgVpp = dgVpp,
            DgOffsetV = dgOff,
            Frames = 0,
            Status = status,
            UoMeanMv = nan, UoRippleMv = nan, XiPeakMv = nan, XiMaxMv = nan, XiTop1Mv = nan,
            DiffPeakMv = nan, DiffAmpMv = nan, DiffOffsetMv = nan, DgPeakMv = nan,
            S1Mv = nan, S1Gain = nan, S2Mv = nan, S2DcMv = nan, S2AmpMv = nan, S2Gain = nan,
            S3Mv = nan, S3VsMaxMv = nan, SysMv = nan, SysVsMaxMv = nan,
            FrameSpreadMv = nan, MinGapPeriods = nan,
        };
    }

    private static AutoTestReportPoint AutoTestSummarize(double freq, double amp,
        IReadOnlyList<PeakDetFrameResult> frames, IReadOnlyList<DateTime> starts,
        int frameFail, int totalFrames, string? lastErr)
    {
        double Avg(Func<PeakDetFrameResult, double> sel)
        {
            double s = 0;
            for (int i = 0; i < frames.Count; i++) s += sel(frames[i]);
            return s / frames.Count;
        }
        double minGapPeriods = double.NaN;
        if (starts.Count >= 2)
        {
            double minSec = double.MaxValue;
            for (int i = 1; i < starts.Count; i++)
            {
                double d = (starts[i] - starts[i - 1]).TotalSeconds;
                if (d < minSec) minSec = d;
            }
            minGapPeriods = minSec * freq;
        }
        double uoMin = frames.Min(x => x.UoMeanV), uoMax = frames.Max(x => x.UoMeanV);
        double dgVpp = Avg(x => x.DgVpp);
        double dgOff = Avg(x => x.DgOffsetV);
        string status = frameFail > 0
            ? $"部分失败（{frames.Count}/{totalFrames} 帧{(string.IsNullOrEmpty(lastErr) ? "" : "：" + lastErr)}）"
            : "完成";
        return new AutoTestReportPoint
        {
            FrequencyHz = freq,
            NominalVpp = amp,
            DgVpp = dgVpp,
            DgOffsetV = dgOff,
            Frames = frames.Count,
            Status = status,
            UoMeanMv = Avg(x => x.UoMeanV) * 1000,
            UoRippleMv = Avg(x => x.UoRippleV) * 1000,
            XiPeakMv = Avg(x => x.XiPeakV) * 1000,
            XiMaxMv = Avg(x => x.XiMaxV) * 1000,
            XiTop1Mv = Avg(x => x.XiTop1V) * 1000,
            DiffPeakMv = Avg(x => x.DiffPeakV) * 1000,
            DiffAmpMv = Avg(x => x.DiffAmpV) * 1000,
            DiffOffsetMv = Avg(x => x.DiffOffsetV) * 1000,
            DgPeakMv = (dgVpp / 2 + dgOff) * 1000,
            S1Mv = Avg(x => x.S1Mv),
            S1Gain = Avg(x => x.S1Gain),
            S2Mv = Avg(x => x.S2Mv),
            S2DcMv = Avg(x => x.S2DcMv),
            S2AmpMv = Avg(x => x.S2AmpMv),
            S2Gain = Avg(x => x.S2Gain),
            S3Mv = Avg(x => x.S3Mv),
            S3VsMaxMv = Avg(x => x.S3VsMaxMv),
            SysMv = Avg(x => x.SysMv),
            SysVsMaxMv = Avg(x => x.SysVsMaxMv),
            FrameSpreadMv = (uoMax - uoMin) * 1000,
            MinGapPeriods = minGapPeriods,
        };
    }

    // ---------------- 导出（xlsx + 误差曲线 PNG） ----------------

    private (string Xlsx, string Png) WriteAutoTestReportFiles(string dir, List<AutoTestReportPoint> points)
    {
        Directory.CreateDirectory(dir);
        string stamp = string.IsNullOrEmpty(_autoTestRunStamp) ? DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) : _autoTestRunStamp;
        string wiring = string.IsNullOrEmpty(_autoTestWiringText)
            ? "未记录（由导出按钮导出）"
            : _autoTestWiringText;
        var meta = new Dictionary<string, string>
        {
            ["生成时间"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            ["测试批次"] = stamp,
            ["示波器接线"] = wiring,
            ["测试目录"] = dir,
            ["系统误差口径"] = "Sys = UO 均值 − 差分拟合正峰值（正峰值 = 直流 + 幅度）；S1/S2 单列，不计入系统误差",
            ["S1 转接板 单端→差分（不计入系统）"] = "差分拟合正峰值 − DG 单端峰值(Vpp/2+偏置)；增益 = 差分拟合幅度 / (Vpp/2)",
            ["S2 差分→单端（不计入系统）"] = "XI_SE 拟合正峰值 − 差分拟合正峰值；增益 = XI_SE 拟合幅度 / 差分拟合幅度",
            ["S3 峰值检测 XI_SE→UO"] = "UO 均值 − XI_SE 拟合正峰值（拟合与采样统计基于" + (_autoTestRawMemory ? "示波器内存 RAW 完整深度波形" : "示波器屏显 NORM 1000 点波形（快速模式）") + "）；另附对 XI_SE 采样最大值口径",
            ["对照口径 vsMax"] = (_autoTestRawMemory
                ? "系统_vsMax = UO 均值 − 差分 RAW 采样最大值；S3_vsMax = UO 均值 − XI_SE RAW 采样最大值（保守上界：含真实毛刺与噪声极值，N 点白噪声最大期望≈√(2lnN)·σ）"
                : "系统_vsMax = UO 均值 − 差分屏显 1000 点采样最大值；S3_vsMax = UO 均值 − XI_SE 屏显 1000 点采样最大值（快速模式下仅 1000 点，受采样与量化限制，只作参考）"),
            ["波形来源"] = (_autoTestRawMemory
                ? "示波器内存 RAW（:WAV:MODE RAW + :WAV:STAR/STOP 分段读取，完整深度）；CSV 记录超 1M 行时等步长抽取，分析不读 CSV（见同名 .json 的 waveform_capture）"
                : "示波器屏显 NORM（:WAV:MODE NORM，1000 点/通道，快速）；分析直接用保存时抓到的 1000 点内存数组（见同名 .json 的 waveform_capture.mode=NORM）"),
            ["DG 值来源"] = "各点优先取校准表中的 DG 实际 Vpp/偏置；缺校准点用标称值（状态/日志已注明）",
            ["ESP 方式"] = _autoTestWithoutEsp
                ? "不使用 ESP（跳过启动前 ESP 在线检查与每点方案A 复位事务，直接设 DG + 采集）"
                : "方案A 顺序事务（S 握手 → 保持复位 → 写 DG → 回读频率 → 释放复位；每点执行）",
            ["正峰值定义"] = "正弦最小二乘拟合 y = a·sin(2πft) + b·cos(2πft) + c，Peak = 直流 c + 幅度 √(a²+b²)",
            ["UO 挡位"] = _autoTestFixedScaleOn
                ? "固定挡位模式：CH1~CH4 各自按配置的挡位/偏置下发（CH4 不再自动细挡）"
                : "UO 通道 20 mV/div 起（偏置 = −(DG 峰值+20 mV)）；CH3(XI_SE) 按源 Vpp 占 ≈8 格；CH1/CH2 = CH3 的 1/2",
            ["通道挡位"] = AutoTestScaleSummary(),
            ["测试点"] = $"{_autoTestPoints.Count(p => p.Frames > 0)}/{points.Count} 有效",
        };
        string xlsx = Path.Combine(dir, "AT_summary.xlsx");
        string png = Path.Combine(dir, "AT_error_curve.png");
        TestReportWriter.WriteXlsx(xlsx, points, meta);
        TestReportWriter.WriteErrorChartPng(png, points, 1200, 560,
            $"自动测试误差曲线（{stamp}）  系统=UO−差分峰  S1=差分−DG  S2=XI−差分  S3=UO−XI");
        return (xlsx, png);
    }

    private async Task AutoTestExportFromUi()
    {
        if (_autoTestPoints.Count == 0)
        {
            AutoTestPage.SetExportInfo("暂无结果可导出");
            return;
        }
        if (string.IsNullOrEmpty(_autoTestDir))
        {
            AutoTestPage.SetExportInfo("没有测试目录（尚未运行过自动测试）");
            return;
        }
        try
        {
            var dir = _autoTestDir;
            var pts = _autoTestPoints.ToList();
            var (xlsx, png) = await Task.Run(() => WriteAutoTestReportFiles(dir, pts));
            _autoTestExportXlsx = xlsx;
            _autoTestExportPng = png;
            AutoTestPage.EnableExport(true);
            AutoTestPage.SetExportInfo($"已导出：{Path.GetFileName(xlsx)}（误差汇总） / {Path.GetFileName(png)}（误差曲线）→ {dir}");
            Log($"[自动测试] 已导出报告：{xlsx}；{png}");
        }
        catch (Exception ex)
        {
            AutoTestPage.SetExportInfo("导出失败：" + ex.Message);
            Log("[自动测试] 导出失败：" + ex.Message);
        }
    }

    // ---------------- 恢复现场 / 关电 ----------------

    private async Task AutoTestRestoreWorkspaceAsync(
        Dictionary<int, (double Scale, double Offset)> chanSnapshot,
        string prevTrigSource, string prevTrigEdge, double prevTrigLevel,
        bool prevBatchFollow, bool prevEspFollow,
        Dictionary<int, (double Scale, double Offset, bool En)>? mathSnapshot = null)
    {
        try
        {
            // 1) 通道挡位/偏置恢复（快照，仅在变化时下发）
            foreach (var kv in chanSnapshot)
            {
                int ch = kv.Key;
                var row = _chanRows.FirstOrDefault(r => !r.IsMath && r.Index == ch);
                if (row == null) continue;
                bool same = NearlyEqual(row.Scale.Value, kv.Value.Scale, 1e-4) && Math.Abs(row.Offset.Value - kv.Value.Offset) <= 1e-3;
                if (!same)
                {
                    await OnUiAsync(() =>
                    {
                        row.Scale.SetBaseValue(kv.Value.Scale, silent: true);
                        row.Offset.SetBaseValue(kv.Value.Offset, silent: true);
                    });
                    await ApplyChannelCoreAsync(ch, row.En.IsChecked == true, ComboText(row.Bw),
                        kv.Value.Scale, kv.Value.Offset, ComboText(row.Coup), ComboText(row.Probe), row.Inv.IsChecked == true);
                    AtLog($"恢复 CH{ch} 挡位/偏置：{kv.Value.Scale:G6} V/div, {kv.Value.Offset:G6} V");
                }
            }
            _autoTestChApplied.Clear();

            // 1b) MATH 挡位/偏置恢复（快照；走收敛方法，仅在变化时下发）
            if (mathSnapshot != null)
            {
                foreach (var kv in mathSnapshot)
                {
                    string mop = "SUBT", ma = "CHAN1", mb = "CHAN2";
                    bool men = true, minv = false, need = false;
                    await OnUiAsync(() =>
                    {
                        var mr = _chanRows.FirstOrDefault(r => r.IsMath && r.Index == kv.Key);
                        if (mr == null) return;
                        need = !(NearlyEqual(mr.Scale.Value, kv.Value.Scale, 1e-4) && Math.Abs(mr.Offset.Value - kv.Value.Offset) <= 1e-3)
                               || (mr.En.IsChecked == true) != kv.Value.En;
                        if (!need) return;
                        mop = MathOp(ComboText(mr.Oper));
                        ma = MathSourceChan(ComboText(mr.SrcA));
                        mb = MathSourceChan(ComboText(mr.SrcB));
                        men = kv.Value.En;
                        minv = mr.Inv.IsChecked == true;
                        mr.En.IsChecked = men;
                        mr.Scale.SetBaseValue(kv.Value.Scale, silent: true);
                        mr.Offset.SetBaseValue(kv.Value.Offset, silent: true);
                    });
                    if (!need) continue;
                    await ApplyMathCoreAsync(kv.Key, men, mop, ma, mb, kv.Value.Scale, kv.Value.Offset, minv);
                    AtLog($"恢复 MATH{kv.Key} 挡位/偏置：{kv.Value.Scale:G6} V/div, {kv.Value.Offset:G6} V（DISP={(kv.Value.En ? "ON" : "OFF")}）");
                }
            }
            _autoTestMathApplied = null;

            // 2) 触发恢复
            if (!string.IsNullOrEmpty(prevTrigSource) && _scope?.IsConnected == true)
            {
                await OnUiAsync(() =>
                {
                    SetComboText(TrigSourceBox, prevTrigSource);
                    if (!string.IsNullOrEmpty(prevTrigEdge)) SetComboText(TrigEdgeBox, prevTrigEdge);
                    SetBase(TrigLevelBox, prevTrigLevel);
                });
                await ApplyTriggerCoreAsync(ComboText(TrigSourceBox), ComboText(TrigEdgeBox), D(TrigLevelBox, 0));
            }

            // 3) 批量跟随源恢复（放最后：勾上会触发跟随源下发，此时通道已恢复为快照值，一般判定"不变"）
            await OnUiAsync(() =>
            {
                if (BatchFollow.IsChecked != prevBatchFollow) BatchFollow.IsChecked = prevBatchFollow;
                if (EspFollowFreqCheck != null && EspFollowFreqCheck.IsChecked != prevEspFollow)
                    EspFollowFreqCheck.IsChecked = prevEspFollow;
            });
            await AutoTestDelayAsync(TimeSpan.FromMilliseconds(300), CancellationToken.None);
        }
        catch (Exception ex)
        {
            AtLog("恢复通道/触发/跟随开关异常：" + ex.Message);
        }
    }

    /// <summary>
    /// 测试结束关电：信号源 CH1 输出 → 电源 CH1 → 电源 CH2，逐项点按钮并等状态确认（回读），
    /// 每一步之间留出等待时间（电源不能频繁开关，命令发出到实际响应有延迟）。
    /// </summary>
    private async Task AutoTestShutdownInstrumentsAsync()
    {
        try
        {
            if (_dgOutputOn)
            {
                AtLog("结束关电：点「信号源输出」关闭 CH1 输出…");
                AutoTestPress(GeneratorCard.GenOutputButton);
                bool off = await AutoTestWaitUntilAsync(() => _dgOutputOn == false, 6000);
                await AutoTestDelayAsync(TimeSpan.FromSeconds(1.0), CancellationToken.None);
                var hw = _dgLastHw[0];
                AtLog(off && hw is { Output: false }
                    ? "信号源 CH1 输出已确认 OFF（实机回读 Output=OFF）"
                    : off ? "信号源 CH1 输出已关闭（实机状态待下一轮同步确认）" : "信号源 CH1 输出关闭超时未确认！");
            }
            for (int ch = 1; ch <= 2; ch++)
            {
                if (_powerOut[ch - 1] != true)
                {
                    AtLog($"电源 CH{ch} 输出已为 OFF（跳过；串联/跟踪模式下关闭 CH1 可能同时关闭两路）");
                    continue;
                }
                AtLog($"结束关电：点「电源 CH{ch} 关闭输出」…");
                AutoTestPress(ch == 1 ? PowerCard.PowerOut1Button : PowerCard.PowerOut2Button);
                bool off = await AutoTestWaitUntilAsync(() => _powerOut[ch - 1] == false, 8000);
                await AutoTestDelayAsync(TimeSpan.FromSeconds(2.0), CancellationToken.None);
                int? stat = null;
                try
                {
                    var spd = _spd;
                    if (spd is { IsConnected: true }) stat = await Task.Run(() => spd.QueryStatus());
                }
                catch (Exception ex) { AtLog($"电源 CH{ch} 状态寄存器回读失败：{ex.Message}"); }
                if (stat is int s)
                {
                    bool bit = ch == 1 ? (s & 0x10) != 0 : (s & 0x20) != 0;
                    await OnUiAsync(() => SyncPowerStatusUi(s));
                    AtLog(off && !bit
                        ? $"电源 CH{ch} 输出已确认 OFF（SYST:STAT? 回读）"
                        : $"电源 CH{ch} 关闭确认异常：界面={off}，SYST:STAT? 回读={(bit ? "ON" : "OFF")}");
                }
                else
                {
                    AtLog(off ? $"电源 CH{ch} 输出已关闭（状态寄存器回读失败）" : $"电源 CH{ch} 输出关闭超时未确认！");
                }
                // 两路之间留间隔，避免连续快速开关
                await AutoTestDelayAsync(TimeSpan.FromSeconds(1.5), CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            AtLog("结束关电异常：" + ex.Message);
        }
    }

    // ---------------- 日志（同时写文件） ----------------

    private void AtLog(string message)
    {
        Log("[自动测试] " + message);
        if (string.IsNullOrEmpty(_autoTestDir)) return;
        try
        {
            Directory.CreateDirectory(_autoTestDir);
            File.AppendAllText(Path.Combine(_autoTestDir, "run.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}", new UTF8Encoding(false));
        }
        catch { /* 日志写失败不打断测试 */ }
    }

    // ---------------- 测试后门 /autotest ----------------

    private string JsonAutoTestError(string error) =>
        JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = error });

    private async Task<string> HandleAutoTestHookAsync(string method, string bodyText)
    {
        if (method == "GET")
            return await Dispatcher.InvokeAsync(BuildAutoTestState);

        string action = "status";
        string policy = "stop";
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
            var root = doc.RootElement;
            if (root.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String)
                action = a.GetString() ?? "status";
            if (root.TryGetProperty("missingCalib", out var p) && p.ValueKind == JsonValueKind.String)
                policy = p.GetString() ?? "stop";
        }
        catch (Exception ex) { return JsonAutoTestError("请求体不是有效 JSON：" + ex.Message); }

        switch (action.Trim().ToLowerInvariant())
        {
            case "start":
            {
                string? err = null;
                string? cfgErr = null;
                bool started = false;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_autoTestRunning) { err = "自动测试正在进行中"; return; }
                    AutoTestConfig cfg;
                    try { cfg = AutoTestPage.ReadConfig(); }
                    catch (Exception ex) { cfgErr = "参数无效：" + ex.Message; return; }
                    Fire(() => StartAutoTestAsync(cfg, interactive: false, missingPolicy: policy), "自动测试(后门)");
                    started = true;
                });
                if (err != null) return JsonAutoTestError(err);
                if (cfgErr != null) return JsonAutoTestError(cfgErr);
                return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = true, ["started"] = started, ["missingCalib"] = policy });
            }
            case "stop":
                await Dispatcher.InvokeAsync(() => AutoTestStopRequested("后门停止"));
                return "{\"ok\":true,\"stopping\":true}";
            case "calibrate":
            {
                string? err = null;
                await Dispatcher.InvokeAsync(() =>
                {
                    AutoTestConfig cfg;
                    try { cfg = AutoTestPage.ReadConfig(); }
                    catch (Exception ex) { err = "参数无效：" + ex.Message; return; }
                    var (_, missing, _) = AutoTestCalibCheck(cfg);
                    if (missing.Count == 0) { err = "没有缺失的自校准点"; return; }
                    PrepareAutoTestCalibration(cfg, missing);
                });
                return err != null ? JsonAutoTestError(err) : "{\"ok\":true,\"prepared\":true}";
            }
            case "export":
            {
                var op = Dispatcher.InvokeAsync(async () =>
                {
                    if (_autoTestPoints.Count == 0 || string.IsNullOrEmpty(_autoTestDir))
                        return JsonAutoTestError("没有可导出的结果");
                    try
                    {
                        var dir = _autoTestDir;
                        var pts = _autoTestPoints.ToList();
                        var (xlsx, png) = await WriteAutoTestReportFilesAsync(dir, pts);
                        _autoTestExportXlsx = xlsx;
                        _autoTestExportPng = png;
                        AutoTestPage.EnableExport(true);
                        AutoTestPage.SetExportInfo($"已导出：{Path.GetFileName(xlsx)} / {Path.GetFileName(png)} → {dir}");
                        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = true, ["xlsx"] = xlsx, ["png"] = png, ["dir"] = dir });
                    }
                    catch (Exception ex) { return JsonAutoTestError("导出失败：" + ex.Message); }
                });
                return await await op;
            }
            case "status":
                return await Dispatcher.InvokeAsync(BuildAutoTestState);
            default:
                return JsonAutoTestError("未知 action：" + action + "（支持 start / stop / export / calibrate / status）");
        }
    }

    private Task<(string Xlsx, string Png)> WriteAutoTestReportFilesAsync(string dir, List<AutoTestReportPoint> pts)
        => Task.Run(() => WriteAutoTestReportFiles(dir, pts));

    private string BuildAutoTestState()
    {
        string wiring = AutoTestPage?.SelectedWiring == PeakDetWiring.Swapped ? "swapped" : "standard";
        List<string> missing = new(), unpassed = new();
        int candidates = 0;
        bool withoutEsp = _autoTestWithoutEsp;
        bool fixedScaleOn = _autoTestFixedScaleOn;
        bool halfCh12 = _autoTestHalfCh12;
        bool measureMode = _autoTestMeasureMode;
        double[] fixedScales = (double[])_autoTestFixedScaleCh.Clone(), fixedOffsets = (double[])_autoTestFixedOffsetCh.Clone();
        try
        {
            var cfg = AutoTestPage!.ReadConfig();
            var (pts, m, u) = AutoTestCalibCheck(cfg);
            candidates = pts.Count;
            missing = m;
            unpassed = u;
            if (!_autoTestRunning)
            {
                withoutEsp = cfg.WithoutEsp;
                fixedScaleOn = cfg.FixedScaleOn;
                halfCh12 = cfg.HalfCh12;
                fixedScales = (double[])cfg.FixedScaleCh.Clone();
                fixedOffsets = (double[])cfg.FixedOffsetCh.Clone();
                measureMode = cfg.MeasureMode;
                if (cfg.FixedScaleOn && cfg.HalfCh12)
                {
                    double half = Math.Round(cfg.FixedScaleCh[3] / 2.0, 3);
                    fixedScales[1] = half;
                    fixedScales[2] = half;
                }
            }
        }
        catch { /* 配置无效时仍返回运行状态 */ }
        var state = new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["running"] = _autoTestRunning,
            ["status"] = _autoTestStatus,
            ["wiring"] = wiring,
            ["withoutEsp"] = withoutEsp,
            ["fixedScaleOn"] = fixedScaleOn,
            ["halfCh12"] = halfCh12,
            ["fixedScales"] = new[] { fixedScales[1], fixedScales[2], fixedScales[3], fixedScales[4] },
            ["fixedOffsets"] = new[] { fixedOffsets[1], fixedOffsets[2], fixedOffsets[3], fixedOffsets[4] },
            ["dir"] = _autoTestDir,
            ["stamp"] = _autoTestRunStamp,
            ["startedAt"] = _autoTestStartedAt == default ? "" : _autoTestStartedAt.ToString("yyyy-MM-dd HH:mm:ss"),
            ["finishedAt"] = _autoTestFinishedAt == default ? "" : _autoTestFinishedAt.ToString("yyyy-MM-dd HH:mm:ss"),
            ["pointsDone"] = _autoTestPoints.Count,
            ["pointsValid"] = _autoTestPoints.Count(p => p.Frames > 0),
            ["candidatePoints"] = candidates,
            ["missingCalib"] = missing,
            ["unpassedCalib"] = unpassed,
            ["exportXlsx"] = _autoTestExportXlsx,
            ["exportPng"] = _autoTestExportPng,
            ["exportError"] = _autoTestExportError,
            ["points"] = _autoTestPoints,
            ["framesDone"] = _autoTestFrames.Count,
            ["measureMode"] = measureMode,
            ["amFrames"] = _amFrames.Count,
            ["amFramesOk"] = _amFrames.Count(f => f.Ok),
            ["statTarget"] = AutoTestPage?.AutoTestStatCountBox != null && int.TryParse(AutoTestPage.AutoTestStatCountBox.Text.Trim(), out var stc) ? stc : 10,
            ["framesPerScheme"] = AutoTestPage?.AutoTestSchemeFramesBox != null && int.TryParse(AutoTestPage.AutoTestSchemeFramesBox.Text.Trim(), out var fsc) ? fsc : 3,
            ["schemeNames"] = AutoTestPage?.AutoTestSchemeNamesBox?.Text ?? "",
        };
        return JsonSerializer.Serialize(state);
    }
}

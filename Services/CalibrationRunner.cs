using System.Globalization;
using System.IO;
using System.Text;
using ScopeWorkbench.Analysis;

namespace ScopeWorkbench.Services;

/// <summary>方案A 顺序事务委托：先保持复位 → apply() 写 DG → 回读 → 释放复位；失败返回 false + error。</summary>
public delegate bool DgApplyTransactionHandler(int channel, double frequencyHz, double vpp, double offset,
    Action apply, out string? error);

/// <summary>一次自动校准运行的参数。</summary>
public sealed class CalibrationRunOptions
{
    /// <summary>每通道采集点数（100~1000，NORM 模式屏幕点数）。</summary>
    public int Points { get; set; } = 1000;
    /// <summary>单频点最大测量次数（含首次）。</summary>
    public int MaxIterations { get; set; } = 6;
    /// <summary>每次下发后最少等待时间（ms）；低频点会按整屏窗口自动延长。</summary>
    public int SettleMs { get; set; } = 400;
    /// <summary>
    /// 时基「周期数」：沿用时基卡「自动匹配」口径 <c>周期数 / 频率 / 10</c>（默认 5 = 5 周期铺满 10 格）。
    /// 设 0/非法回退 <see cref="ScopeRanging.DefaultPeriods"/>。
    /// </summary>
    public double Periods { get; set; } = ScopeRanging.DefaultPeriods;
    /// <summary>
    /// 电路模式：Differential = 差分双通道（默认，本电路单端转差分，示波器 CH1=XI_P / CH2=XI_N 两臂都采）；
    /// Single = 单通道（只校准示波器一路 <see cref="TargetScopeChannel"/>，目标 = 该路 Vpp 等于标称、均值 0 V）。
    /// </summary>
    public CalibrationMode Mode { get; set; } = CalibrationMode.Differential;
    /// <summary>单通道模式校准的示波器通道（1 = CH1，2 = CH2）；差分模式忽略（归一化为 0）。</summary>
    public int TargetScopeChannel { get; set; } = 1;
    /// <summary>
    /// 电路适配每臂系数（仅差分双通道模式）：每臂目标 = 用户标称 × 该系数。默认 0.5 = 本电路单端转差分
    /// （标称 1 Vpp 单端/差分峰峰值 → 两臂各 0.5 Vpp）；通用每臂=标称用 1，也支持自定义。单通道恒按 1.0。
    /// </summary>
    public double ArmRatio { get; set; } = CalibrationAdapter.CircuitPerArmRatio;
    /// <summary>容差/权重。</summary>
    public CalibrationTolerances Tolerances { get; set; } = new();
    /// <summary>若指定目录，每个频点最优迭代采信的至少两份 CSV 会另存到该目录（calib_ch…_s1/_s2.csv）。</summary>
    public string? CsvDirectory { get; set; }
}

/// <summary>
/// 一次迭代的记录（给页面结果表 / CLI 输出）。
/// <see cref="CsvPaths"/> 为本轮采信的至少两份 CSV（同一测量点前后重复测量一致后融合）。
/// </summary>
public sealed record CalibrationIterationInfo(
    int Index, double DgVpp, double DgOffset, CalibrationMetrics Metrics, IReadOnlyList<string> CsvPaths)
{
    /// <summary>最后一份采信 CSV 的路径（完整多份见 <see cref="CsvPaths"/>）。</summary>
    public string? CsvPath => CsvPaths.Count > 0 ? CsvPaths[^1] : null;
    // [12-19 couple] 双通道耦合：DG CH2 的 Vpp/偏置与耦合相位差（仅 couple 模式填，表格分列显示）。
    public double Dg2Vpp { get; init; }
    public double Dg2Offset { get; init; }
    public double CoupleDevDeg { get; init; }
}

public sealed record CalibrationPointResult(
    bool Success,
    string? Error,
    int Channel,
    double NominalVpp,
    double ArmRatio,
    double FrequencyHz,
    CalibrationEntry? Entry,
    IReadOnlyList<CalibrationIterationInfo> Iterations,
    string? StopReason,
    IReadOnlyList<string> CsvPaths)
{
    /// <summary>每臂目标 Vpp = NominalVpp × ArmRatio（本电路默认 0.5；单通道模式 ArmRatio=1 → 目标即标称）。</summary>
    public double PerArmTargetVpp => CalibrationAdapter.PerArmTarget(NominalVpp, ArmRatio);

    /// <summary>电路模式（差分双通道 / 单通道）。</summary>
    public CalibrationMode Mode { get; init; } = CalibrationMode.Differential;

    /// <summary>单通道模式被测的示波器通道（1 = CH1，2 = CH2）；差分模式为 0。</summary>
    public int TargetScopeChannel { get; init; }

    /// <summary>是否单通道校准。</summary>
    public bool IsSingle => Mode == CalibrationMode.Single;
    /// <summary>[12-19] 双通道耦合校准：每频点除主记录（DG CH1）外的第二路记录（DG CH2）。</summary>
    public List<CalibrationEntry> ExtraEntries { get; init; } = new();

    /// <summary>最后一份采信 CSV 的路径（完整多份见 <see cref="CsvPaths"/>）。</summary>
    public string? CsvPath => CsvPaths.Count > 0 ? CsvPaths[^1] : null;
}

/// <summary>
/// 自动校准确认闭环（无界面、同步阻塞）：示波器 CH1/CH2 采 CSV → <see cref="CalibrationAnalyzer"/> 分析 →
/// <see cref="CalibrationPlanner"/> 迭代 DG 实际 Vpp/偏置，直到达到容差或收敛。
/// <para>
/// 时基/垂直挡位沿用主界面既有"最佳便于测量"公式（<see cref="ScopeRanging"/>）：时基 = 周期数/频率/10
/// （默认 5 周期铺满 10 格），CH1/CH2 垂直挡位 = 按每臂 Vpp 占约 6 格的整数 mV 挡位；触发源 CHAN1 上升沿 0V、
/// AUTO 扫描；整个运行开始前保存、结束后（含异常/取消）恢复原设置。
/// </para>
/// <para>
/// <b>每个测量点至少采两份 CSV</b>：同一 DG 参数下连续采集，要求前后两份（或多份中相邻两份）指标一致
/// （<see cref="Consistent"/>）才算一次有效测量，并取这两份 CSV 融合（<see cref="CalibrationAnalyzer.Fuse"/>）；
/// 单帧有效不会被采信。每轮每份原始帧各写一个独立 CSV（<c>...-it{轮}-s{序号}.csv</c>）。
/// </para>
/// <para>
/// 每个频点：DG 先按种子（校准表旧值）或标称/0.49 的估计值设正弦并开输出 → 每轮至少两份一致 CSV 融合测量
/// → 规划下一步；结束后 DG 停在最优参数上且输出保持 ON（注释/日志会写明）。
/// </para>
/// </summary>
public sealed class CalibrationRunner
{
    private readonly ScopeClient _scope;
    private readonly DgController _dg;
    private readonly string _tempDir;

    public CalibrationRunner(ScopeClient scope, DgController dg, string? tempDir = null)
    {
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        _dg = dg ?? throw new ArgumentNullException(nameof(dg));
        _tempDir = string.IsNullOrWhiteSpace(tempDir)
            ? Path.Combine(Path.GetTempPath(), "ScopeWorkbench", "calib")
            : tempDir!;
    }

    /// <summary>最后写入临时 CSV 的目录（排查用）。</summary>
    public string TempDirectory => _tempDir;

    // ---------------- 档位/时基的纯计算（可离线断言） ----------------

    /// <summary>向上取到 1-2-5 序列（10 的整数次幂）；x&lt;=0 返回 1。</summary>
    public static double Nice125(double x)
    {
        if (!(x > 0) || !double.IsFinite(x)) return 1;
        int exp = (int)Math.Floor(Math.Log10(x));
        double baseVal = x / Math.Pow(10, exp);
        foreach (var m in new[] { 1.0, 2.0, 5.0 })
            if (m >= baseVal - 1e-9) return m * Math.Pow(10, exp);
        return Math.Pow(10, exp + 1);
    }

    /// <summary>
    /// 时基（秒/格）：与主界面「自动匹配 / 跟随源」同一公式 <see cref="ScopeRanging.TimebaseForFrequency"/> ——
    /// 默认 5 个周期铺满 10 格（<c>周期数 / 频率 / 10</c>）；夹到示波器可用范围 [100ns, 50s]。
    /// </summary>
    public static double TimebaseForFrequency(double frequencyHz)
        => ScopeRanging.TimebaseForFrequency(frequencyHz, ScopeRanging.DefaultPeriods);

    /// <summary>
    /// 垂直挡位（V/格）：与主界面「跟随源」同一公式 <see cref="ScopeRanging.ScaleForVpp"/> ——
    /// 预计每臂 Vpp 约占 6 格的整数 mV 挡位（10mV 步进向上取整，小信号 1mV）；再夹到 [2mV, 5V]。
    /// </summary>
    public static double VerticalScaleFor(double expectedVpp)
    {
        if (!(expectedVpp > 0) || !double.IsFinite(expectedVpp)) return 0.5;
        return Math.Clamp(ScopeRanging.ScaleForVpp(expectedVpp), ScopeRanging.MinVerticalScale, ScopeRanging.MaxVerticalScale);
    }

    // ---------------- 运行入口 ----------------

    /// <summary>
    /// 执行一次（可能多频点）自动校准，阻塞直到结束或取消。
    /// </summary>
    /// <param name="channel">DG 通道（1/2）。</param>
    /// <param name="nominalVpp">用户标称幅度（Vpp）：口径由 <see cref="CalibrationRunOptions.ArmRatio"/> 决定
    /// （默认 0.5 = 本电路单端转差分，标称 = 单端输入/差分输出峰峰值，每臂目标 = 标称×0.5）。</param>
    /// <param name="frequenciesHz">频点列表。</param>
    /// <param name="options">采样/迭代/容差。</param>
    /// <param name="seedLookup">按频点提供起始 DG 参数（校准表已有记录时用）；返回 null 走初始估计。</param>
    /// <param name="ct">取消令牌（每个频点/迭代边界检查）。</param>
    /// <param name="log">日志回调（后台线程调用）。</param>
    /// <param name="progress">每次迭代结束回调（后台线程调用）。</param>
    public IReadOnlyList<CalibrationPointResult> Run(
        int channel,
        double nominalVpp,
        IReadOnlyList<double> frequenciesHz,
        CalibrationRunOptions? options = null,
        Func<double, (double DgVpp, double DgOffset)?>? seedLookup = null,
        CancellationToken ct = default,
        Action<string>? log = null,
        Action<CalibrationIterationInfo>? progress = null)
    {
        if (channel != 1 && channel != 2) throw new ArgumentOutOfRangeException(nameof(channel), "DG 通道只能是 1 或 2");
        if (!double.IsFinite(nominalVpp) || nominalVpp <= 0) throw new ArgumentException("标称幅度必须大于 0", nameof(nominalVpp));
        if (frequenciesHz == null || frequenciesHz.Count == 0) throw new ArgumentException("至少需要一个频点", nameof(frequenciesHz));
        options ??= new CalibrationRunOptions();
        var tol = options.Tolerances?.Clone() ?? new CalibrationTolerances();
        tol.Normalize();
        options.Tolerances = tol;
        int maxIterations = Math.Clamp(options.MaxIterations, 1, 30);
        int points = Math.Clamp(options.Points, 100, 1000);
        double periods = double.IsFinite(options.Periods) && options.Periods > 0 ? options.Periods : ScopeRanging.DefaultPeriods;
        var mode = CalibrationAdapter.NormalizeMode(options.Mode);
        int targetScope = CalibrationAdapter.NormalizeTargetChannel(mode, options.TargetScopeChannel);
        double armRatio = CalibrationAdapter.EffectiveArmRatio(mode, options.ArmRatio);
        double perArmTarget = CalibrationAdapter.PerArmTarget(nominalVpp, armRatio);
        options.Points = points;
        options.MaxIterations = maxIterations;
        options.Periods = periods;
        options.Mode = mode;
        options.TargetScopeChannel = targetScope;
        options.ArmRatio = armRatio;
        Directory.CreateDirectory(_tempDir);

        var results = new List<CalibrationPointResult>();
        if (mode == CalibrationMode.Single)
        {
            log?.Invoke(string.Create(CultureInfo.InvariantCulture,
                $"自动校准开始（单通道）：DG CH{channel} → 示波器 CH{targetScope}，标称 {nominalVpp:G6} Vpp（该通道目标峰峰值，直流均值目标 0V），" +
                $"频点 [{string.Join(", ", frequenciesHz.Select(f => FreqLabel(f) + "Hz"))}]，" +
                $"每点最多 {maxIterations} 次，{points} 点；每轮至少两份一致 CSV 融合；" +
                $"时基按 {periods:G4} 周期/10 格、垂直挡位按该路 Vpp 约 6 格自动设置（触发源 CH{targetScope} 上升沿 0V），结束后恢复"));
        }
        else
        {
            log?.Invoke(string.Create(CultureInfo.InvariantCulture,
                $"自动校准开始：DG CH{channel}，标称 {nominalVpp:G6} Vpp（单端输入/差分输出峰峰值），每臂目标 {perArmTarget:G6} Vpp（每臂系数 {armRatio:G6}），" +
                $"频点 [{string.Join(", ", frequenciesHz.Select(f => FreqLabel(f) + "Hz"))}]，" +
                $"每点最多 {maxIterations} 次，{points} 点；每轮至少两份一致 CSV 融合；" +
                $"时基按 {periods:G4} 周期/10 格、垂直挡位按每臂 Vpp 约 6 格自动设置，结束后恢复"));
        }
        // [12-19 couple] 双通道耦合前置：开频率+相位耦合（差值 180° 起步）并打开 DG 两路输出
        //（直通差分激励必须两路都输出；幅度耦合保持 OFF——幅度靠实际迭代矫正）。结束后在 finally 恢复。
        if (mode == CalibrationMode.Couple)
        {
            // [12-19 复核] 相位差先就位再开耦合（与 DgController.SetCoupling 同序），并回读确认三项状态。
            _dg.SetCoupling(true, 0.0, true, 180.0, false, 0.0);
            _dg.SetOutput(true, 1);
            _dg.SetOutput(true, 2);
            // [12-19 读后动] 回读耦合寄存器，确认设备侧真的开了（简写命令可能被固件忽略，读回为准）。
            var freqOn = _dg.Query(":COUP:FREQ:STAT?").Trim().Trim('"');
            var phasOn = _dg.Query(":COUP:PHAS:STAT?").Trim().Trim('"');
            var devQ = _dg.Query(":COUP:PHAS:DEV?").Trim().Trim('"');
            log?.Invoke($"双通道耦合：DG CH1/CH2 输出已打开；耦合读回 FREQ={freqOn} PHAS={phasOn} DEV={devQ}");
        }
        var snapshot = SaveScopeSnapshot(log);
        try
        {
            foreach (var f in frequenciesHz)
            {
                if (ct.IsCancellationRequested)
                {
                    log?.Invoke("自动校准已取消，已完成频点的结果保留");
                    break;
                }
                if (!double.IsFinite(f) || f <= 0)
                {
                    results.Add(new CalibrationPointResult(false, "频率必须大于 0", channel, nominalVpp, armRatio, f, null,
                        Array.Empty<CalibrationIterationInfo>(), "频点非法", Array.Empty<string>())
                    { Mode = mode, TargetScopeChannel = targetScope });
                    continue;
                }
                try
                {
                    results.Add(CalibratePoint(channel, nominalVpp, armRatio, perArmTarget, mode, targetScope, f, options, tol, seedLookup, ct, log, progress));
                }
                catch (OperationCanceledException)
                {
                    log?.Invoke("自动校准已取消，已完成频点的结果保留");
                    break;
                }
                catch (Exception ex)
                {
                    log?.Invoke($"  [{FreqLabel(f)}Hz] 校准失败：{ex.Message}");
                    results.Add(new CalibrationPointResult(false, ex.Message, channel, nominalVpp, armRatio, f, null,
                        Array.Empty<CalibrationIterationInfo>(), "异常", Array.Empty<string>())
                    { Mode = mode, TargetScopeChannel = targetScope });
                }
            }
        }
        finally
        {
            RestoreScopeSnapshot(snapshot, log);
            // [12-19 couple] 收尾：关闭 DG 两路输出并把耦合恢复全关（快照只覆盖示波器，DG 侧这里恢复）。
            if (mode == CalibrationMode.Couple)
            {
                try
                {
                    _dg.SetOutput(false, 1);
                    _dg.SetOutput(false, 2);
                    _dg.SetCoupling(false, false, 180.0);
                    log?.Invoke("双通道耦合结束：DG CH1/CH2 输出关闭，耦合恢复全关");
                }
                catch (Exception ex) { log?.Invoke("双通道耦合收尾失败: " + ex.Message); }
            }
        }
        return results;
    }

    // ---------------- 单频点 ----------------

    private CalibrationPointResult CalibratePoint(
        int channel, double nominalVpp, double armRatio, double perArmTargetVpp, CalibrationMode mode, int targetScope,
        double frequencyHz, CalibrationRunOptions options,
        CalibrationTolerances tol, Func<double, (double DgVpp, double DgOffset)?>? seedLookup,
        CancellationToken ct, Action<string>? log, Action<CalibrationIterationInfo>? progress)
    {
        // [12-19 couple] 双通道耦合走独立迭代：DG CH1/CH2 双路激励 + 耦合相位差矫正（评估复用差分分析器）。
        if (mode == CalibrationMode.Couple)
            return CalibratePointCouple(channel, nominalVpp, armRatio, perArmTargetVpp, frequencyHz, options, tol, ct, log, progress);
        var iterations = new List<CalibrationIterationInfo>();
        var seed = seedLookup?.Invoke(frequencyHz);
        var (guessVpp, guessOff) = CalibrationPlanner.InitialGuess(perArmTargetVpp,
            mode == CalibrationMode.Single ? CalibrationPlanner.DefaultSingleAmpGain : CalibrationAnalyzer.DefaultAmpGain);
        double dgVpp = Math.Clamp(seed?.DgVpp ?? guessVpp, CalibrationPlanner.MinVpp, CalibrationPlanner.MaxVpp);
        double dgOffset = seed?.DgOffset ?? guessOff;

        CalibrationIterationInfo? best = null;
        string stopReason = "";
        double appliedVpp = double.NaN, appliedOffset = double.NaN;
        int index = 0;
        bool hasPrev = false;
        double prevDgOffset = 0, prevMean = 0;
        const int HardIterationGuard = 50;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            ClampDg(ref dgVpp, ref dgOffset);
            ApplyDg(channel, frequencyHz, dgVpp, dgOffset);
            appliedVpp = dgVpp;
            appliedOffset = dgOffset;
            ct.WaitHandle.WaitOne(200);   // DG 写入后给输出一点建立时间（相对容差很小，200ms 足够）

            var (metrics, csvPaths) = MeasureOnce(channel, frequencyHz, nominalVpp, armRatio, perArmTargetVpp, mode, targetScope, dgVpp, index, options, tol, ct);
            var info = new CalibrationIterationInfo(index, dgVpp, dgOffset, metrics, csvPaths);
            iterations.Add(info);
            progress?.Invoke(info);
            var csvNote = csvPaths.Count >= 2 ? $"（采用 CSV×{csvPaths.Count} 融合）" : "";
            log?.Invoke(string.Create(CultureInfo.InvariantCulture,
                $"  [{FreqLabel(frequencyHz)}Hz] 第 {index + 1} 次：DG {dgVpp:G6}Vpp 偏置 {dgOffset:G6}V → {metrics.Describe()}{csvNote}"));

            // 必须至少两份一致 CSV 融合成功（MeasureOnce 成功时已保证 ≥2 份；这里再守一次）
            if (metrics.Success && csvPaths.Count >= 2
                && (best == null || metrics.Score < best.Metrics.Score || (metrics.Pass && !best.Metrics.Pass)))
                best = info;

            var step = CalibrationPlanner.NextStep(dgVpp, dgOffset, metrics, tol, iterations.Count, options.MaxIterations,
                hasPrev ? prevDgOffset : null, hasPrev ? prevMean : null);
            if (metrics.Success)
            {
                hasPrev = true;
                prevDgOffset = dgOffset;
                prevMean = metrics.TargetMean;
            }
            if (step.Done)
            {
                stopReason = step.Reason;
                break;
            }
            dgVpp = step.DgVpp;
            dgOffset = step.DgOffset;
            index++;
            if (index > HardIterationGuard)
            {
                stopReason = "迭代保护上限";
                break;
            }
        }

        if (best == null)
        {
            var err = iterations.Count > 0 ? iterations[^1].Metrics.Error : "无测量结果";
            return new CalibrationPointResult(false, err ?? "无测量结果", channel, nominalVpp, armRatio, frequencyHz, null,
                iterations, stopReason.Length > 0 ? stopReason : "测量失败", Array.Empty<string>())
            { Mode = mode, TargetScopeChannel = targetScope };
        }

        // 让 DG 停在最优参数上（若最优不是最后一轮）
        if (Math.Abs(best.DgVpp - appliedVpp) > 1e-12 || Math.Abs(best.DgOffset - appliedOffset) > 1e-12)
        {
            ct.ThrowIfCancellationRequested();
            ApplyDg(channel, frequencyHz, best.DgVpp, best.DgOffset);
        }

        // 最优迭代采信的 ≥2 份 CSV：指定目录时逐份复制（_s1/_s2…），否则沿用临时目录路径
        var finalCsvs = new List<string>();
        bool copyToDir = !string.IsNullOrWhiteSpace(options.CsvDirectory);
        if (copyToDir)
        {
            try { Directory.CreateDirectory(options.CsvDirectory!); }
            catch (Exception ex) { log?.Invoke($"  [{FreqLabel(frequencyHz)}Hz] 创建 CSV 目录失败：{ex.Message}"); }
        }
        int copyNo = 0;
        foreach (var src in best.CsvPaths)
        {
            if (string.IsNullOrWhiteSpace(src) || !File.Exists(src)) continue;
            if (!copyToDir)
            {
                finalCsvs.Add(src);
                continue;
            }
            copyNo++;
            try
            {
                string modeTag = mode == CalibrationMode.Single ? $"singleCH{targetScope}" : $"arm{ArmLabel(armRatio)}";
                var dest = Path.Combine(options.CsvDirectory!,
                    $"calib_ch{channel}_{FreqLabel(frequencyHz)}Hz_nominal{NominalLabel(nominalVpp)}Vpp_{modeTag}_s{copyNo}.csv");
                File.Copy(src, dest, overwrite: true);
                finalCsvs.Add(dest);
            }
            catch (Exception ex)
            {
                log?.Invoke($"  [{FreqLabel(frequencyHz)}Hz] 保存 CSV 失败：{ex.Message}");
            }
        }
        if (finalCsvs.Count < 2)
            log?.Invoke($"  [{FreqLabel(frequencyHz)}Hz] 警告：最优结果保留的 CSV 少于两份（{finalCsvs.Count}）");

        var m = best.Metrics;
        var entry = new CalibrationEntry
        {
            Channel = channel,
            Mode = mode,
            TargetScopeChannel = targetScope,
            NominalVpp = nominalVpp,
            ArmRatio = armRatio,
            FrequencyHz = frequencyHz,
            DgVpp = best.DgVpp,
            DgOffset = best.DgOffset,
            Ch1Vpp = m.Ch1Vpp,
            Ch2Vpp = m.Ch2Vpp,
            Ch1Mean = m.Ch1Mean,
            Ch2Mean = m.Ch2Mean,
            MeasuredFrequencyHz = m.MeasuredFrequencyHz,
            PhaseDiffDeg = m.PhaseDiffDeg,
            Score = m.Score,
            Pass = m.Pass,
            Iterations = iterations.Count,
            UpdatedAt = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture),
            Source = "auto",
        };
        if (mode == CalibrationMode.Single)
        {
            log?.Invoke(string.Create(CultureInfo.InvariantCulture,
                $"  [{FreqLabel(frequencyHz)}Hz] 完成（{stopReason}）：单通道 CH{targetScope} 标称 {nominalVpp:G6} Vpp（该路目标峰峰值，均值目标 0V）；" +
                $"DG {entry.DgVpp:G6}Vpp 偏置 {entry.DgOffset:G6}V → " +
                $"CH{targetScope} {m.TargetVpp:G5}Vpp（均 {m.TargetMean:G5} V），评分 {entry.Score:0.000} {(entry.Pass ? "达标" : "未达标")}（采用 CSV×{finalCsvs.Count} 融合）"));
        }
        else
        {
            log?.Invoke(string.Create(CultureInfo.InvariantCulture,
                $"  [{FreqLabel(frequencyHz)}Hz] 完成（{stopReason}）：标称 {nominalVpp:G6} Vpp × {armRatio:G6} → 每臂目标 {perArmTargetVpp:G6} Vpp；" +
                $"DG {entry.DgVpp:G6}Vpp 偏置 {entry.DgOffset:G6}V → " +
                $"CH1 {entry.Ch1Vpp:G5}Vpp / CH2 {entry.Ch2Vpp:G5}Vpp，评分 {entry.Score:0.000} {(entry.Pass ? "达标" : "未达标")}（采用 CSV×{finalCsvs.Count} 融合）"));
        }
        return new CalibrationPointResult(true, null, channel, nominalVpp, armRatio, frequencyHz, entry, iterations, stopReason, finalCsvs)
        { Mode = mode, TargetScopeChannel = targetScope };
    }

    private static void ClampDg(ref double vpp, ref double offset)
    {
        if (!double.IsFinite(vpp)) vpp = 1.0;
        if (!double.IsFinite(offset)) offset = 0;
        vpp = Math.Clamp(vpp, CalibrationPlanner.MinVpp, CalibrationPlanner.MaxVpp);
        double limit = Math.Max(0, CalibrationPlanner.MaxOffset - vpp / 2.0);
        offset = Math.Clamp(offset, -limit, limit);
    }

    // ---------------- DG ----------------

    /// <summary>
    /// 方案A（ESP 跟随源顺序事务）钩子：由界面注入，自动校准每次改 DG 参数都经过它。
    /// 参数 (channel, frequencyHz, vpp, offset, apply, out error)：钩子内部完成「握手 → 保持复位 → 调 apply() 写 DG + 开输出
    /// → 回读校验 → 释放复位」，任一步无回执/失败返回 false 并在 error 写原因；null = 不经 ESP，直接 apply()。
    /// </summary>
    public DgApplyTransactionHandler? DgApplyTransaction { get; set; }

    private void ApplyDg(int channel, double frequencyHz, double vpp, double offset)
    {
        var cmds = DgCommandBuilder.BuildApplyCommands(
            DgCommandBuilder.ShapeSin, frequencyHz, 0, vpp, offset,
            offset + vpp / 2.0, offset - vpp / 2.0,
            null, null, null, null, channel);
        void Apply()
        {
            _dg.WriteSequence(cmds);
            _dg.SetOutput(true, channel);
        }
        if (DgApplyTransaction != null)
        {
            if (!DgApplyTransaction(channel, frequencyHz, vpp, offset, Apply, out string? error))
                throw new InvalidOperationException("DG 应用（ESP 复位顺序事务）失败：" + (error ?? "无回执"));
            return;
        }
        Apply();
    }

    // ---------------- 单次测量 ----------------

    /// <summary>
    /// 在同一个调试点采集并分析，<b>至少选两份一致的 CSV 才算有效测量</b>：示波器 8bit 垂直分辨率 + AUTO 扫描
    /// 下"过渡帧/旧帧"不可避免（实测 10Hz 一屏 0.5s，等 0.4s 会读到上一轮 DG 幅度的波形；切时基后第一帧也
    /// 可能残留旧采集），所以这里：等 ≥2 屏 → 连续采集直到相邻两份有效帧指标一致（<see cref="Consistent"/>）
    /// → 这两份 CSV 一起返回并融合为一次测量（<see cref="CalibrationAnalyzer.Fuse"/>）；只有一个有效帧不算数。
    /// 幅度逼近满量程 88%（削顶）则放大挡位重测。
    /// 分析/融合的目标是<b>每臂目标</b>（标称 × 每臂系数，本电路 1 Vpp 标称 → 每臂 0.5 Vpp）。
    /// </summary>
    // ---------------- 双通道耦合（12-19）：DG CH1/CH2 直通示波器 CH1/CH2 ----------------

    /// <summary>
    /// 双通道耦合单频点：DG 两路输出同频反相正弦（各 0.5×标称起步，直通增益假设 1.0），
    /// 相位由通道耦合差值 :COUP:PHAS:DEV 控制（180° 起步）；采集复用差分分析器评估
    /// （两臂 Vpp 平衡 / 相位 180° / 直流均值 ≈0），迭代矫正 CH1/CH2 的 Vpp·偏置与耦合差值。
    /// 产物：每频点两条记录（主 Entry = DG CH1；ExtraEntries = DG CH2），DgVpp/DgOffset 为该通道下发值。
    /// </summary>
    private CalibrationPointResult CalibratePointCouple(
        int channel, double nominalVpp, double armRatio, double perArmTargetVpp, double frequencyHz,
        CalibrationRunOptions options, CalibrationTolerances tol,
        CancellationToken ct, Action<string>? log, Action<CalibrationIterationInfo>? progress)
    {
        var iterations = new List<CalibrationIterationInfo>();
        const double AmpDamping = 0.9;
        double ch1Vpp = Math.Clamp(perArmTargetVpp, CalibrationPlanner.MinVpp, CalibrationPlanner.MaxVpp);
        double ch2Vpp = ch1Vpp;
        double ch1Off = 0, ch2Off = 0;
        double dev = 180.0;
        CalibrationIterationInfo? best = null;
        var bestCh2 = (Vpp: ch2Vpp, Off: ch2Off, Dev: dev);
        string stopReason = "";
        var applied = (Ch1Vpp: ch1Vpp, Ch1Off: ch1Off, Ch2Vpp: ch2Vpp, Ch2Off: ch2Off, Dev: dev);
        int index = 0;
        const int HardIterationGuard = 50;
        int maxIter = Math.Max(options.MaxIterations, 1);

        log?.Invoke(string.Create(CultureInfo.InvariantCulture,
            $"  [{FreqLabel(frequencyHz)}Hz] 双通道耦合：DG CH1/CH2 各 {ch1Vpp:G6}Vpp 直通 CH1/CH2（耦合差值 {dev:G4}° 起步）"));

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            ch1Vpp = Math.Clamp(ch1Vpp, CalibrationPlanner.MinVpp, CalibrationPlanner.MaxVpp);
            ch2Vpp = Math.Clamp(ch2Vpp, CalibrationPlanner.MinVpp, CalibrationPlanner.MaxVpp);
            ch1Off = Math.Clamp(ch1Off, -(5.0 - ch1Vpp / 2), 5.0 - ch1Vpp / 2);
            ch2Off = Math.Clamp(ch2Off, -(5.0 - ch2Vpp / 2), 5.0 - ch2Vpp / 2);
            dev = Math.Clamp(dev, 0, 360);
            ApplyDgCouple(frequencyHz, ch1Vpp, ch1Off, ch2Vpp, ch2Off, dev);
            applied = (ch1Vpp, ch1Off, ch2Vpp, ch2Off, dev);
            ct.WaitHandle.WaitOne(200);

            // 采集与评估复用差分路径（mode 传 Differential：CH1/CH2 双路挡位 + 差分分析器）。
            var (metrics, csvPaths) = MeasureOnce(channel, frequencyHz, nominalVpp, armRatio, perArmTargetVpp,
                CalibrationMode.Differential, 0, ch1Vpp, index, options, tol, ct);
            var info = new CalibrationIterationInfo(index, ch1Vpp, ch1Off, metrics, csvPaths)
            {
                Dg2Vpp = ch2Vpp,
                Dg2Offset = ch2Off,
                CoupleDevDeg = dev,
            };
            iterations.Add(info);
            progress?.Invoke(info);
            log?.Invoke(string.Create(CultureInfo.InvariantCulture,
                $"  [{FreqLabel(frequencyHz)}Hz] 第 {index + 1} 次：DG CH1 {ch1Vpp:G6}Vpp/{ch1Off:G6}V · CH2 {ch2Vpp:G6}Vpp/{ch2Off:G6}V · 差值 {dev:G4}° → {metrics.Describe()}"));

            if (metrics.Success && csvPaths.Count >= 2
                && (best == null || metrics.Score < best.Metrics.Score || (metrics.Pass && !best.Metrics.Pass)))
            {
                best = info;
                bestCh2 = (ch2Vpp, ch2Off, dev);
            }

            if (metrics.Success && metrics.Pass)
            {
                stopReason = "达标";
                break;
            }
            if (!metrics.Success)
            {
                stopReason = "测量失败";
                break;
            }
            if (iterations.Count >= maxIter || index >= HardIterationGuard)
            {
                stopReason = "达到最大迭代次数";
                break;
            }

            // 迭代步：幅度各自向目标比例步（阻尼 0.9）；偏置直接扣实测均值；耦合差值向 180° 修正。
            if (metrics.Ch1Vpp > 1e-9)
                ch1Vpp = ch1Vpp * (1 + AmpDamping * (perArmTargetVpp - metrics.Ch1Vpp) / metrics.Ch1Vpp);
            if (metrics.Ch2Vpp > 1e-9)
                ch2Vpp = ch2Vpp * (1 + AmpDamping * (perArmTargetVpp - metrics.Ch2Vpp) / metrics.Ch2Vpp);
            ch1Off -= metrics.Ch1Mean;
            ch2Off -= metrics.Ch2Mean;
            // [12-19 三轮实测标定] 真实相位差 ≈ DEV − 0.75（±0.3 测量抖动）；显示 = 真实 ≤180 ? 真实 : 360−真实（折叠）。
            // 最小容差要求显示 ≥179.5° → 真实 ∈[179.5,180] → DEV ∈[180.25,180.75]，取 **180.6°** 并夹上限
            // （DEV>180.75 会折叠回 <179.25 永不达标；DEV<180.25 显示 <179.5 也永不达标）。
            dev = Math.Clamp(dev + 0.9 * (180.6 - dev), 0, 180.6);
            index++;
        }

        if (best == null)
        {
            var err = iterations.Count > 0 ? iterations[^1].Metrics.Error : "无测量结果";
            return new CalibrationPointResult(false, err ?? "无测量结果", channel, nominalVpp, armRatio, frequencyHz, null,
                iterations, stopReason.Length > 0 ? stopReason : "测量失败", Array.Empty<string>())
            { Mode = CalibrationMode.Couple, TargetScopeChannel = 1 };
        }

        // 停在最优参数上（若最优不是最后一轮）
        if (Math.Abs(best.DgVpp - applied.Ch1Vpp) > 1e-12 || Math.Abs(best.DgOffset - applied.Ch1Off) > 1e-12
            || Math.Abs(bestCh2.Vpp - applied.Ch2Vpp) > 1e-12 || Math.Abs(bestCh2.Off - applied.Ch2Off) > 1e-12)
        {
            ct.ThrowIfCancellationRequested();
            ApplyDgCouple(frequencyHz, best.DgVpp, best.DgOffset, bestCh2.Vpp, bestCh2.Off, bestCh2.Dev);
        }

        // 最优迭代的 ≥2 份 CSV 复制到指定目录（与 diff 口径一致）
        var finalCsvs = new List<string>();
        bool copyToDir = !string.IsNullOrWhiteSpace(options.CsvDirectory);
        if (copyToDir)
        {
            try { Directory.CreateDirectory(options.CsvDirectory!); }
            catch (Exception ex) { log?.Invoke($"  [{FreqLabel(frequencyHz)}Hz] 创建 CSV 目录失败：{ex.Message}"); }
        }
        int copyNo = 0;
        foreach (var src in best.CsvPaths)
        {
            if (string.IsNullOrWhiteSpace(src) || !File.Exists(src)) continue;
            if (!copyToDir)
            {
                finalCsvs.Add(src);
                continue;
            }
            copyNo++;
            try
            {
                var dest = Path.Combine(options.CsvDirectory!,
                    $"calib_ch{channel}_{FreqLabel(frequencyHz)}Hz_nominal{NominalLabel(nominalVpp)}Vpp_couple_s{copyNo}.csv");
                File.Copy(src, dest, overwrite: true);
                finalCsvs.Add(dest);
            }
            catch (Exception ex)
            {
                log?.Invoke($"  [{FreqLabel(frequencyHz)}Hz] 保存 CSV 失败：{ex.Message}");
            }
        }

        var m = best.Metrics;
        string now = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);
        var entry1 = new CalibrationEntry
        {
            Channel = 1,
            Mode = CalibrationMode.Couple,
            TargetScopeChannel = 1,
            NominalVpp = nominalVpp,
            ArmRatio = armRatio,
            FrequencyHz = frequencyHz,
            DgVpp = best.DgVpp,
            DgOffset = best.DgOffset,
            Ch1Vpp = m.Ch1Vpp,
            Ch2Vpp = m.Ch2Vpp,
            Ch1Mean = m.Ch1Mean,
            Ch2Mean = m.Ch2Mean,
            MeasuredFrequencyHz = m.MeasuredFrequencyHz,
            PhaseDiffDeg = m.PhaseDiffDeg,
            Score = m.Score,
            Pass = m.Pass,
            Iterations = iterations.Count,
            UpdatedAt = now,
            Source = "auto",
            CoupleDevDeg = bestCh2.Dev,
        };
        var entry2 = new CalibrationEntry
        {
            Channel = 2,
            Mode = CalibrationMode.Couple,
            TargetScopeChannel = 2,
            NominalVpp = nominalVpp,
            ArmRatio = armRatio,
            FrequencyHz = frequencyHz,
            DgVpp = bestCh2.Vpp,
            DgOffset = bestCh2.Off,
            Ch1Vpp = m.Ch1Vpp,
            Ch2Vpp = m.Ch2Vpp,
            Ch1Mean = m.Ch1Mean,
            Ch2Mean = m.Ch2Mean,
            MeasuredFrequencyHz = m.MeasuredFrequencyHz,
            PhaseDiffDeg = m.PhaseDiffDeg,
            Score = m.Score,
            Pass = m.Pass,
            Iterations = iterations.Count,
            UpdatedAt = now,
            Source = "auto",
            CoupleDevDeg = bestCh2.Dev,
        };

        log?.Invoke(string.Create(CultureInfo.InvariantCulture,
            $"  [{FreqLabel(frequencyHz)}Hz] 完成（{stopReason}）：双通道耦合 标称 {nominalVpp:G6} Vpp → 每臂目标 {perArmTargetVpp:G6} Vpp；" +
            $"DG CH1 {entry1.DgVpp:G6}Vpp/{entry1.DgOffset:G6}V · CH2 {entry2.DgVpp:G6}Vpp/{entry2.DgOffset:G6}V · 差值 {bestCh2.Dev:G4}° → " +
            $"CH1 {m.Ch1Vpp:G5}Vpp（均 {m.Ch1Mean:G5}V）/ CH2 {m.Ch2Vpp:G5}Vpp（均 {m.Ch2Mean:G5}V），相位差 {m.PhaseDiffDeg:0.0}°，" +
            $"评分 {m.Score:0.000} {(m.Pass ? "达标" : "未达标")}（采用 CSV×{finalCsvs.Count} 融合）"));

        return new CalibrationPointResult(true, null, channel, nominalVpp, armRatio, frequencyHz, entry1, iterations, stopReason, finalCsvs)
        { Mode = CalibrationMode.Couple, TargetScopeChannel = 1, ExtraEntries = { entry2 } };
    }

    /// <summary>[12-19 couple] 双通道激励：CH1/CH2 同频正弦（APPL 只写三参数）。
    /// **每次迭代都在 APPL 之后重发耦合组**——APPL 独立设置通道参数，实测会把耦合状态清掉
    /// （12-19 用户在 DG 屏上确认频率耦合没开；上一版 APPL 带相位参数时相位差跑成 5.4° 也是同一机理）。
    /// 相位关系完全由 :COUP:PHAS:DEV 控制。</summary>
    private void ApplyDgCouple(double frequencyHz, double ch1Vpp, double ch1Off, double ch2Vpp, double ch2Off, double dev)
    {
        // [12-19 复核] APPL 会清耦合（实测），所以每轮迭代重发；差值先行、开关在后（真机验证命令有效）：
        // 频率耦合差显式归 0（否则沿用卡片里可能非 0 的 FREQ:DEV，CH2 频率会偏 f+dev），幅度耦合归 0/关。
        _dg.WriteSequence(new[]
        {
            ":SOUR1:APPL:SIN " + Inv(frequencyHz) + "," + Inv(ch1Vpp) + "," + Inv(ch1Off),
            ":SOUR2:APPL:SIN " + Inv(frequencyHz) + "," + Inv(ch2Vpp) + "," + Inv(ch2Off),
            ":COUP:FREQ:DEV 0",
            ":COUP:PHAS:DEV " + Inv(dev),
            ":COUP:AMPL:DEV 0",
            ":COUP:FREQ ON",
            ":COUP:PHAS ON",
            ":COUP:AMPL OFF",
        });
    }

    private (CalibrationMetrics metrics, List<string> csvPaths) MeasureOnce(
        int channel, double frequencyHz, double nominalVpp, double armRatio, double perArmTargetVpp, CalibrationMode mode,
        int targetScope, double dgVpp, int index, CalibrationRunOptions options, CalibrationTolerances tol, CancellationToken ct)
    {
        // 预计被测幅度：差分模式取每臂目标与 0.5×DG Vpp 的较大者（实测增益≈0.49，留安全余量避免削顶）；
        // 单通道模式取目标与 1.0×DG Vpp 的较大者（直通链路增益≈1）
        double expected = Math.Max(perArmTargetVpp, (mode == CalibrationMode.Single ? 1.0 : 0.5) * Math.Max(dgVpp, CalibrationPlanner.MinVpp));
        string channelHint = mode == CalibrationMode.Single ? $"CH{targetScope}" : "CH1/CH2";
        string? lastError = null;

        for (int scaleTry = 0; scaleTry < 3; scaleTry++)
        {
            double scale = ApplyScopeForMeasurement(frequencyHz, expected, options.Points, options.Periods, mode, targetScope, ct);

            // 等至少 2 个整屏采集窗口（10 格 × 时基/格）：低频 10Hz 时基 0.05s/格 → 一屏 0.5s、等 1s，
            // 保证读到的是本轮 DG 参数下的新采集而不是上一轮的旧显示；高频由 SettleMs（默认 400ms）兜底。
            double tb = ScopeRanging.TimebaseForFrequency(frequencyHz, options.Periods);
            // 整屏采集窗口（10 格）：1 Hz → 5 s。不能夹到 3 s：否则 6 s 等待只够 1.2 屏，切时基/挡位后第一次读到
            // 的常是上一档设置的旧屏（12-17 实测 0.2Vpp@1Hz 首帧幅度×2、0.1Vpp@1Hz 首帧 0.44 Hz 乱码）。
            // 所以等待至少 2 个整屏 + 1 s，且一致性比对两次采集之间至少间隔 1 个整屏，保证来自不同次扫描。
            int windowMs = (int)Math.Clamp(10.0 * tb * 1000.0, 0, 6000);
            int settleMs = (int)Math.Clamp(Math.Max(options.SettleMs, 2.0 * windowMs) + 1000, options.SettleMs, 14000);
            ct.WaitHandle.WaitOne(settleMs);
            WaitTriggerReady(ct);

            CalibrationMetrics? prev = null;
            string? prevCsv = null;
            bool clipped = false;
            bool sawValid = false;
            int captureSeq = 0;
            const int MaxCapturesPerScale = 8;
            for (int attempt = 0; attempt < MaxCapturesPerScale; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var (m, csv) = CaptureAndAnalyze(channel, frequencyHz, nominalVpp, armRatio, perArmTargetVpp, mode, targetScope, options.Points, index, captureSeq++, tol);
                if (!m.Success || csv == null)
                {
                    lastError = m.Error ?? "采集失败";
                    ct.WaitHandle.WaitOne(200);
                    continue;
                }
                sawValid = true;
                double fullRange = 8.0 * scale;
                double measuredPeak = mode == CalibrationMode.Single ? m.TargetVpp : Math.Max(m.Ch1Vpp, m.Ch2Vpp);
                if (measuredPeak > 0.88 * fullRange)
                {
                    clipped = true;   // 逼近满量程：可能削顶（读数偏小会把迭代带偏）→ 放大挡位重测
                    break;
                }
                if (prev != null && prevCsv != null && Consistent(prev, m, perArmTargetVpp))
                {
                    // 同一测量点前后至少两份一致 CSV → 取这两份融合，两份路径都保留/返回
                    var fused = CalibrationAnalyzer.Fuse(new[] { prev, m }, perArmTargetVpp, frequencyHz, tol);
                    if (fused.Success)
                        return (fused, new List<string> { prevCsv, csv });
                    lastError = fused.Error ?? "两份 CSV 融合失败";
                }
                prev = m;
                prevCsv = csv;
                ct.WaitHandle.WaitOne(Math.Max(220, windowMs));
            }
            if (clipped)
            {
                expected *= 1.8;
                continue;
            }
            if (sawValid)
                lastError = "连续采集未得到两份一致的 CSV（同一测量点需前后至少两次测量一致）";
            else
                lastError ??= $"示波器连续采集未得到有效波形（检查 {channelHint} 接线、DG 输出与电源供电）";
        }
        return (CalibrationMetrics.Fail(
            lastError ?? $"示波器连续采集未得到两份有效一致的 CSV（检查 {channelHint} 接线、DG 输出与电源供电）",
            perArmTargetVpp, frequencyHz, mode, targetScope), new List<string>());
    }

    /// <summary>连续两帧指标是否一致（同一稳态信号；不一致说明是过渡帧/旧帧，丢弃重采）。</summary>
    private static bool Consistent(CalibrationMetrics a, CalibrationMetrics b, double perArmTargetVpp)
    {
        if (!a.Success || !b.Success) return false;
        double vppTol = Math.Max(0.004, perArmTargetVpp * 0.012);
        double meanTol = Math.Max(0.003, perArmTargetVpp * 0.006);
        if (a.Mode == CalibrationMode.Single || b.Mode == CalibrationMode.Single)
        {
            // 单通道：只比被测通道的 Vpp / 均值 / 频率（无相位/另一路）
            if (a.Mode != b.Mode || a.TargetScopeChannel != b.TargetScopeChannel) return false;
            if (Math.Abs(a.TargetVpp - b.TargetVpp) > vppTol) return false;
            if (Math.Abs(a.TargetMean - b.TargetMean) > meanTol) return false;
            double fRefS = Math.Max(Math.Max(a.MeasuredFrequencyHz, b.MeasuredFrequencyHz), 1e-9);
            return Math.Abs(a.MeasuredFrequencyHz - b.MeasuredFrequencyHz) <= 0.02 * fRefS;
        }
        if (Math.Abs(a.Ch1Vpp - b.Ch1Vpp) > vppTol) return false;
        if (Math.Abs(a.Ch2Vpp - b.Ch2Vpp) > vppTol) return false;
        if (Math.Abs(a.Ch1Mean - b.Ch1Mean) > meanTol) return false;
        if (Math.Abs(a.Ch2Mean - b.Ch2Mean) > meanTol) return false;
        if (Math.Abs(a.PhaseDiffDeg - b.PhaseDiffDeg) > 4.0) return false;
        double fRef = Math.Max(Math.Max(a.MeasuredFrequencyHz, b.MeasuredFrequencyHz), 1e-9);
        if (Math.Abs(a.MeasuredFrequencyHz - b.MeasuredFrequencyHz) > 0.02 * fRef) return false;
        return true;
    }

    private (CalibrationMetrics metrics, string? csvPath) CaptureAndAnalyze(
        int channel, double frequencyHz, double nominalVpp, double armRatio, double perArmTargetVpp, CalibrationMode mode,
        int targetScope, int points, int index, int seq, CalibrationTolerances tol)
    {
        // 每份原始帧独立文件：it = 迭代轮次，s = 该轮第几份（同一测量点需至少两份一致才采信）
        string csvPath = Path.Combine(_tempDir, mode == CalibrationMode.Single
            ? string.Create(CultureInfo.InvariantCulture,
                $"calib-ch{channel}-singleCH{targetScope}-{FreqLabel(frequencyHz)}Hz-nominal{NominalLabel(nominalVpp)}Vpp-it{index}-s{seq}.csv")
            : string.Create(CultureInfo.InvariantCulture,
                $"calib-ch{channel}-{FreqLabel(frequencyHz)}Hz-nominal{NominalLabel(nominalVpp)}Vpp-arm{ArmLabel(armRatio)}-it{index}-s{seq}.csv"));
        try
        {
            if (mode == CalibrationMode.Single)
            {
                // 单通道：只采被测示波器通道，写单列 CSV（列名 ch{n}_v）
                var (t1, v1) = CaptureChannel(targetScope, points);
                int n = Math.Min(t1.Length, v1.Length);
                if (n < 32)
                    return (CalibrationMetrics.Fail("示波器返回采样点不足", perArmTargetVpp, frequencyHz, mode, targetScope), null);
                var times = new double[n];
                var volts = new double[n];
                Array.Copy(t1, times, n);
                Array.Copy(v1, volts, n);
                WaveCsvWriter.WriteFile(csvPath, times, "ch" + targetScope.ToString(CultureInfo.InvariantCulture) + "_v", volts);

                // 走与"打开 CSV/波形的分析"同一条解析链：写 CSV → WaveCsv.Parse → 分析
                var data1 = WaveCsv.Parse(csvPath);
                if (data1 == null)
                    return (CalibrationMetrics.Fail("生成的 CSV 解析失败", perArmTargetVpp, frequencyHz, mode, targetScope), csvPath);
                var metrics1 = CalibrationAnalyzer.Analyze(data1, perArmTargetVpp, frequencyHz, tol, mode, targetScope);
                return (metrics1, csvPath);
            }

            var (t1d, v1d) = CaptureChannel(1, points);
            var (t2, v2) = CaptureChannel(2, points);
            int nd = Math.Min(t1d.Length, v1d.Length);
            nd = Math.Min(nd, v2.Length);
            nd = Math.Min(nd, t2.Length);
            if (nd < 32) return (CalibrationMetrics.Fail("示波器返回采样点不足", perArmTargetVpp, frequencyHz), null);
            var timesD = new double[nd];
            var ch1 = new double[nd];
            var ch2 = new double[nd];
            Array.Copy(t1d, timesD, nd);
            Array.Copy(v1d, ch1, nd);
            Array.Copy(v2, ch2, nd);
            WaveCsvWriter.WriteFile(csvPath, timesD, ch1, ch2);

            // 走与"打开 CSV/波形的分析"同一条解析链：写 CSV → WaveCsv.Parse → 分析
            var data = WaveCsv.Parse(csvPath);
            if (data == null) return (CalibrationMetrics.Fail("生成的 CSV 解析失败", perArmTargetVpp, frequencyHz), csvPath);
            var metrics = CalibrationAnalyzer.Analyze(data, perArmTargetVpp, frequencyHz, tol);
            return (metrics, csvPath);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (CalibrationMetrics.Fail("采集/分析失败: " + ex.Message, perArmTargetVpp, frequencyHz, mode, targetScope), null);
        }
    }

    private void WaitTriggerReady(CancellationToken ct)
    {
        // AUTO 扫描下状态在 TD/AUTO/RUN 之间跳动；给最多 3 秒等到非 WAIT/非 STOP
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var st = _scope.Query(":TRIG:STAT?").Trim().ToUpperInvariant();
                if (st is "TD" or "AUTO" or "RUN" or "TRIG'D") return;
            }
            catch (OperationCanceledException) { throw; }
            catch { /* 查询抖动不致命，继续等或超时后照常尝试采集 */ }
            ct.WaitHandle.WaitOne(100);
        }
    }

    private double ApplyScopeForMeasurement(double frequencyHz, double expectedVpp, int points, double periods,
        CalibrationMode mode, int targetScope, CancellationToken ct)
    {
        double scale = VerticalScaleFor(expectedVpp);
        double tb = ScopeRanging.TimebaseForFrequency(frequencyHz, periods);
        string[] cmds;
        if (mode == CalibrationMode.Single)
        {
            // 单通道：只设置被测通道的挡位/耦合，触发源同用该通道（另一路保持用户原设置，结束后仍按快照恢复）
            int ch = targetScope == 2 ? 2 : 1;
            cmds = new[]
            {
                $":CHAN{ch}:DISP ON",
                $":CHAN{ch}:SCAL " + Inv(scale),
                $":CHAN{ch}:OFFS 0",
                $":CHAN{ch}:COUP DC",
                ":TIM:SCAL " + Inv(tb),
                ":TIM:OFFS 0",
                ":TRIG:MODE EDGE",
                ":TRIG:SWE AUTO",
                $":TRIG:EDGE:SOUR CHAN{ch}",
                ":TRIG:EDGE:SLOPE POSitive",
                ":TRIG:EDGE:LEV 0",
                ":RUN",
            };
        }
        else
        {
            cmds = new[]
            {
                ":CHAN1:DISP ON",
                ":CHAN2:DISP ON",
                ":CHAN1:SCAL " + Inv(scale),
                ":CHAN2:SCAL " + Inv(scale),
                ":CHAN1:OFFS 0",
                ":CHAN2:OFFS 0",
                ":CHAN1:COUP DC",
                ":CHAN2:COUP DC",
                ":TIM:SCAL " + Inv(tb),
                ":TIM:OFFS 0",
                ":TRIG:MODE EDGE",
                ":TRIG:SWE AUTO",
                ":TRIG:EDGE:SOUR CHAN1",
                ":TRIG:EDGE:SLOPE POSitive",
                ":TRIG:EDGE:LEV 0",
                ":RUN",
            };
        }
        foreach (var cmd in cmds)
        {
            ct.ThrowIfCancellationRequested();
            _scope.Write(cmd);
            ct.WaitHandle.WaitOne(20);
        }
        return scale;
    }

    private (double[] times, double[] volts) CaptureChannel(int ch, int points)
    {
        _scope.Write($":WAV:SOUR CHAN{ch}");
        _scope.Write(":WAV:MODE NORM");
        _scope.Write(":WAV:FORM BYTE");
        _scope.Write($":WAV:POIN {points}");

        // 实测 :WAV:PRE? 偶尔首个字段为空/条数不足 → 重试到前 10 个字段都是有效数字
        double[]? vals = null;
        string pre = "";
        for (int attempt = 0; attempt < 5 && vals == null; attempt++)
        {
            pre = _scope.Query(":WAV:PRE?");
            var parts = pre.Split(',');
            if (parts.Length >= 10)
            {
                var parsed = new double[10];
                bool ok = true;
                for (int i = 0; i < 10; i++)
                {
                    if (!double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed[i]) ||
                        !double.IsFinite(parsed[i]))
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok && parsed[2] >= 1 && parsed[4] > 0) vals = parsed;
            }
            if (vals == null) Thread.Sleep(120);
        }
        if (vals == null) throw new InvalidOperationException("波形前导信息解析失败: " + pre);

        int pts = (int)Math.Round(vals[2]);
        double xinc = vals[4], xorig = vals[5], yinc = vals[7], yorig = vals[8], yref = vals[9];
        var raw = _scope.QueryBinary(":WAV:DATA?");
        int n = Math.Min(pts, raw.Length);
        if (n < 32) throw new InvalidOperationException($"通道 CH{ch} 采样点不足（{n}）");
        var times = new double[n];
        var volts = new double[n];
        for (int i = 0; i < n; i++)
        {
            times[i] = xorig + i * xinc;
            volts[i] = (raw[i] - yorig - yref) * yinc;
        }
        return (times, volts);
    }

    // ---------------- 示波器设置快照/恢复 ----------------

    /// <summary>需要保存并在结束后恢复的示波器设置（查询 → 恢复命令）。</summary>
    private static readonly (string Query, string SetPrefix)[] SnapshotFields =
    {
        (":CHAN1:DISP?", ":CHAN1:DISP "),
        (":CHAN2:DISP?", ":CHAN2:DISP "),
        (":CHAN1:SCAL?", ":CHAN1:SCAL "),
        (":CHAN2:SCAL?", ":CHAN2:SCAL "),
        (":CHAN1:OFFS?", ":CHAN1:OFFS "),
        (":CHAN2:OFFS?", ":CHAN2:OFFS "),
        (":CHAN1:COUP?", ":CHAN1:COUP "),
        (":CHAN2:COUP?", ":CHAN2:COUP "),
        (":TIM:SCAL?", ":TIM:SCAL "),
        (":TIM:OFFS?", ":TIM:OFFS "),
        (":TRIG:MODE?", ":TRIG:MODE "),
        (":TRIG:SWE?", ":TRIG:SWE "),
        (":TRIG:EDGE:SOUR?", ":TRIG:EDGE:SOUR "),
        (":TRIG:EDGE:SLOPE?", ":TRIG:EDGE:SLOPE "),
        (":TRIG:EDGE:LEV?", ":TRIG:EDGE:LEV "),
    };

    private sealed class ScopeSnapshot
    {
        public List<(string Set, string Value)> Items { get; } = new();
        public bool Valid { get; set; }
        public bool WasStopped { get; set; }
    }

    private ScopeSnapshot SaveScopeSnapshot(Action<string>? log)
    {
        var snap = new ScopeSnapshot();
        try
        {
            foreach (var (query, setPrefix) in SnapshotFields)
            {
                try
                {
                    var v = _scope.Query(query).Trim();
                    if (v.Length > 0) snap.Items.Add((setPrefix, v));
                }
                catch (Exception ex)
                {
                    log?.Invoke($"  [示波器快照] {query} 读取失败（该字段不恢复）：{ex.Message}");
                }
            }
            try { snap.WasStopped = _scope.Query(":TRIG:STAT?").Trim().Equals("STOP", StringComparison.OrdinalIgnoreCase); }
            catch { snap.WasStopped = false; }
            snap.Valid = snap.Items.Count > 0;
        }
        catch (Exception ex)
        {
            log?.Invoke("  [示波器快照] 保存失败：" + ex.Message);
        }
        return snap;
    }

    private void RestoreScopeSnapshot(ScopeSnapshot snap, Action<string>? log)
    {
        if (snap == null || !snap.Valid) return;
        try
        {
            foreach (var (setPrefix, value) in snap.Items)
            {
                try
                {
                    // 用户 12-16：校准结束把示波器通道直流偏置（垂直偏移）拉回 0，不恢复校准前的旧偏置
                    if (setPrefix == ":CHAN1:OFFS " || setPrefix == ":CHAN2:OFFS ")
                        _scope.Write(setPrefix + "0");
                    else
                        _scope.Write(setPrefix + value);
                }
                catch { /* 单项恢复失败不影响其它项 */ }
            }
            try { _scope.Write(snap.WasStopped ? ":STOP" : ":RUN"); } catch { }
            log?.Invoke($"示波器原设置已恢复（{snap.Items.Count} 项，{(snap.WasStopped ? "STOP" : "RUN")}；CH1/CH2 偏置已归 0）");
        }
        catch (Exception ex)
        {
            log?.Invoke("示波器设置恢复失败：" + ex.Message);
        }
    }

    // ---------------- 格式化 ----------------

    private static string Inv(double v) => v.ToString("G12", CultureInfo.InvariantCulture);

    /// <summary>频率显示：整千进位成 k/M（文件名与日志用）。</summary>
    public static string FreqLabel(double hz)
    {
        if (!double.IsFinite(hz)) return "0";
        double a = Math.Abs(hz);
        if (a >= 1e6) return (hz / 1e6).ToString("0.######", CultureInfo.InvariantCulture) + "M";
        if (a >= 1e3) return (hz / 1e3).ToString("0.######", CultureInfo.InvariantCulture) + "k";
        return hz.ToString("0.######", CultureInfo.InvariantCulture);
    }

    private static string NominalLabel(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>每臂系数标签（文件名用，如 0.5 / 1）。</summary>
    private static string ArmLabel(double ratio) => CalibrationAdapter.NormalizeRatio(ratio).ToString("0.######", CultureInfo.InvariantCulture);
}

using System.Globalization;

namespace ScopeWorkbench.Analysis;

/// <summary>
/// 自动校准的电路模式：
/// <list type="bullet">
///   <item><see cref="Differential"/>（默认，现有电路）：示波器 CH1=XI_P / CH2=XI_N 两臂都采，
///   评每臂 Vpp、不平衡、差模直流、相位差(180°)、频率；</item>
///   <item><see cref="Single"/>：只校准示波器一路（CH1 或 CH2），评该路 Vpp、直流均值（目标 0 V）、频率，
///   不评估不平衡/相位（两臂关系不存在）。</item>
/// </list>
/// </summary>
public enum CalibrationMode
{
    Differential = 0,
    Single = 1,
    /// <summary>
    /// [12-19] 双通道耦合：DG CH1/CH2 分别直通示波器 CH1/CH2（新接线），经通道耦合
    /// （频率耦合 + 相位耦合差值 180°）产生差分激励；评估口径与差分完全一致
    /// （两臂 Vpp 平衡 = 各 0.5×标称、相位 180°、直流均值 ≈0），迭代矫正 DG 两路的
    /// Vpp/Offset 与耦合相位差，使 CH1/CH2 接近。
    /// </summary>
    Couple = 2,
}

/// <summary>
/// 自动校准的容差与评分权重。全部是"相对量纲"的阈值（相对标称 Vpp、绝对偏置 V、度、相对频率），
/// 评分把各误差除以对应容差归一后加权 RMS —— 分数 ≤ 1 且每项 ≤ 1 视为达标。
/// 可序列化（页面参数落盘到校准设置），<see cref="Normalize"/> 把非法值夹回安全范围。
/// </summary>
public sealed class CalibrationTolerances
{
    /// <summary>CH1/CH2 各自 Vpp 相对标称的允许误差（0.005 = 0.5%，"尽量接近标称"）。</summary>
    public double VppRelative { get; set; } = 0.005;
    /// <summary>CH1/CH2 直流均值允许偏离 0 的绝对值（V，RMS 口径 5mV）。</summary>
    public double OffsetAbsV { get; set; } = 0.005;
    /// <summary>CH1 与 CH2 幅度不平衡 |Vpp1−Vpp2|/标称 的允许值（0.5%）。</summary>
    public double ImbalanceRelative { get; set; } = 0.005;
    /// <summary>相位差偏离 180° 的允许值（度）。</summary>
    public double PhaseDeg { get; set; } = 5.0;
    /// <summary>实测频率相对目标频率的允许误差（1%）。</summary>
    public double FrequencyRelative { get; set; } = 0.01;

    public double WeightVpp { get; set; } = 1.0;
    public double WeightOffset { get; set; } = 1.0;
    public double WeightImbalance { get; set; } = 0.5;
    public double WeightPhase { get; set; } = 0.2;
    public double WeightFrequency { get; set; } = 0.2;

    public CalibrationTolerances Clone() => (CalibrationTolerances)MemberwiseClone();

    /// <summary>把非法/越界参数夹回可用范围（容差不能为 0，否则归一化除零）。</summary>
    public void Normalize()
    {
        VppRelative = Clamp(VppRelative, 1e-6, 1.0, 0.01);
        OffsetAbsV = Clamp(OffsetAbsV, 1e-9, 10.0, 0.01);
        ImbalanceRelative = Clamp(ImbalanceRelative, 1e-6, 1.0, 0.01);
        PhaseDeg = Clamp(PhaseDeg, 1e-3, 180.0, 5.0);
        FrequencyRelative = Clamp(FrequencyRelative, 1e-6, 1.0, 0.01);
        WeightVpp = Clamp(WeightVpp, 0, 100.0, 1.0);
        WeightOffset = Clamp(WeightOffset, 0, 100.0, 1.0);
        WeightImbalance = Clamp(WeightImbalance, 0, 100.0, 0.5);
        WeightPhase = Clamp(WeightPhase, 0, 100.0, 0.2);
        WeightFrequency = Clamp(WeightFrequency, 0, 100.0, 0.2);
        if (WeightVpp + WeightOffset + WeightImbalance + WeightPhase + WeightFrequency <= 0)
        {
            WeightVpp = WeightOffset = WeightImbalance = WeightPhase = WeightFrequency = 1.0;
        }
    }

    private static double Clamp(double value, double min, double max, double fallback)
        => double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}

/// <summary>
/// 一次波形测量的校准指标。所有误差字段都是"实测 − 目标"的口径（偏离 0 即理想）；
/// 归一化后的 n* 字段 = |误差| / 对应容差（≤1 达标），<see cref="Score"/> 是加权 RMS。
/// <para>
/// 直流口径说明：<see cref="OffsetErrorV"/> 是两臂差分直流 |mean1−mean2|/2 —— 这是 DG 偏置唯一能推动的
/// 自由度，也是"差分信号"真正关心的误差；<see cref="CommonOffsetV"/> = (mean1+mean2)/2 是硬件共模失调
/// （DG 偏置调不动，只作诊断展示，不计入评分/达标）。
/// </para>
/// </summary>
public sealed record CalibrationMetrics(
    bool Success,
    string? Error,
    double NominalVpp,
    double TargetFrequencyHz,
    double Ch1Vpp,
    double Ch2Vpp,
    double Ch1Mean,
    double Ch2Mean,
    double CommonOffsetV,
    double MeasuredFrequencyHz,
    double PhaseDiffDeg,
    double VppErrorCh1Rel,
    double VppErrorCh2Rel,
    double ImbalanceRel,
    double OffsetErrorV,
    double PhaseErrorDeg,
    double FrequencyErrorRel,
    double NormVpp,
    double NormImbalance,
    double NormOffset,
    double NormPhase,
    double NormFrequency,
    double Score,
    bool Pass)
{
    /// <summary>本指标所属电路模式（差分双通道 / 单通道）；默认差分为旧口径。</summary>
    public CalibrationMode Mode { get; init; } = CalibrationMode.Differential;

    /// <summary>单通道模式：被测的示波器通道（1 = CH1，2 = CH2）；差分模式固定 0。</summary>
    public int TargetScopeChannel { get; init; }

    /// <summary>是否单通道模式。</summary>
    public bool IsSingle => Mode == CalibrationMode.Single;

    /// <summary>单通道模式：被测通道实测 Vpp（其槽位 Ch1Vpp 或 Ch2Vpp）；差分模式为 0。</summary>
    public double TargetVpp => IsSingle ? (TargetScopeChannel == 2 ? Ch2Vpp : Ch1Vpp) : 0.0;

    /// <summary>单通道模式：被测通道实测直流均值（V）；差分模式为 0。</summary>
    public double TargetMean => IsSingle ? (TargetScopeChannel == 2 ? Ch2Mean : Ch1Mean) : 0.0;

    /// <summary>失败时的占位结果（非有限值一律写 0，便于表格显示）。</summary>
    public static CalibrationMetrics Fail(string error, double nominalVpp = 0, double targetFreqHz = 0,
        CalibrationMode mode = CalibrationMode.Differential, int targetScopeChannel = 0) =>
        new(false, error, nominalVpp, targetFreqHz, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, double.PositiveInfinity, false)
        {
            Mode = mode == CalibrationMode.Single ? CalibrationMode.Single : CalibrationMode.Differential,
            TargetScopeChannel = mode == CalibrationMode.Single ? (targetScopeChannel == 2 ? 2 : 1) : 0,
        };

    /// <summary>
    /// 把本次测量实际落在的是哪个误差项上，汇总成一句话（日志/CLI 用）。
    /// </summary>
    public string Describe()
    {
        if (!Success) return "测量失败: " + Error;
        if (Mode == CalibrationMode.Single)
        {
            int ch = TargetScopeChannel == 2 ? 2 : 1;
            return string.Create(CultureInfo.InvariantCulture,
                $"单通道 CH{ch}={TargetVpp:G5}Vpp(均{Signed4(TargetMean)}V，目标 0V，偏置误差 {OffsetErrorV * 1000:0.0}mV) " +
                $"f={MeasuredFrequencyHz:G5}Hz 评分={Score:0.000} {(Pass ? "达标" : "未达标")}");
        }
        return string.Create(CultureInfo.InvariantCulture,
            $"CH1={Ch1Vpp:G5}Vpp(均{Ch1Mean:+0.0000;-0.0000}V) CH2={Ch2Vpp:G5}Vpp(均{Ch2Mean:+0.0000;-0.0000}V) " +
            $"差模偏置={OffsetErrorV * 1000:0.0}mV 共模={CommonOffsetV * 1000:+0.0;-0.0}mV " +
            $"f={MeasuredFrequencyHz:G5}Hz 相位差={PhaseDiffDeg:0.0}° 评分={Score:0.000} {(Pass ? "达标" : "未达标")}");
    }

    /// <summary>带符号 4 位小数（避免负零被格式化成 "-+0.0000"）。</summary>
    private static string Signed4(double v)
    {
        var body = Math.Abs(v).ToString("0.0000", CultureInfo.InvariantCulture);
        if (body == "0.0000") return "0.0000";
        return v < 0 ? "-" + body : "+" + body;
    }
}

/// <summary>
/// 单端 → 差分自动校准的波形分析（纯函数、无 IO/无界面）。
/// 输入是示波器 CH1/CH2 采到的差分两臂（XI_P / XI_N）波形：
/// 目标 = 两臂各自 Vpp 等于标称值、各自直流均值 ≈ 0、两臂反相（180°）、频率等于目标。
/// <para>
/// 误差定义（①/② 是主目标，其余是必须不坏的约束）：
/// ① 各自幅度误差 (Vpp−标称)/标称；
/// ② 各自直流均值（把均值折算成 RMS 一个量）、两臂不平衡 (Vpp1−Vpp2)/标称；
/// ③ 相关系数反推相位差 φ=acos(corr)，φ 越接近 180° 越好（corr→−1）；
/// ④ 过零周期法估计频率（滞回 10% 幅度，避免噪声误触发）。
/// </para>
/// </summary>
public static class CalibrationAnalyzer
{
    /// <summary>实测单端转差分幅度增益（DG Vpp → 示波器每臂 Vpp）的初始估计，仅用于迭代起点/偏置步长回退。</summary>
    public const double DefaultAmpGain = 0.49;

    /// <summary>VP-P 计算的截尾比例：各去掉 0.2% 极值样本（抑制 8bit 量化毛刺，同时不显著压低正弦峰值）。</summary>
    private const double VppTrimRatio = 0.002;

    /// <summary>过零频率估计的滞回比例（相对半幅）。</summary>
    private const double FreqHysteresisRatio = 0.1;

    /// <summary>
    /// 直接分析一份 CSV 解析结果（列按 CH1/CH2 名称匹配；没有名称列时按前两列）。
    /// <paramref name="mode"/> = <see cref="CalibrationMode.Single"/> 时只取 <paramref name="targetScopeChannel"/>
    /// 指定的一列（<c>ch1_v</c> / <c>ch2_v</c> 对应 CH1/CH2）做单通道分析。
    /// </summary>
    public static CalibrationMetrics Analyze(WaveCsvData? data, double nominalVpp, double targetFrequencyHz,
        CalibrationTolerances? tolerances = null, CalibrationMode mode = CalibrationMode.Differential, int targetScopeChannel = 1)
    {
        if (mode == CalibrationMode.Single)
        {
            int ch = targetScopeChannel == 2 ? 2 : 1;
            if (data == null) return CalibrationMetrics.Fail("CSV 解析失败或文件为空", nominalVpp, targetFrequencyHz, mode, ch);
            if (data.Channels == null || data.Channels.Count < 1)
                return CalibrationMetrics.Fail("CSV 不含电压通道列（单通道需要 ch1_v 或 ch2_v 列）", nominalVpp, targetFrequencyHz, mode, ch);
            int idx = IndexOfChannelOrMinusOne(data.Channels, "CH" + ch);
            if (idx < 0)
            {
                // 仅当 CSV 只有一列电压且用户没有指定另一路名称时宽松采用；多列时按名称严格匹配
                if (data.Channels.Count == 1) idx = 0;
                else return CalibrationMetrics.Fail($"CSV 中找不到 CH{ch} 列（单通道模式需要 ch{ch}_v 列）", nominalVpp, targetFrequencyHz, mode, ch);
            }
            var col = data.Channels[idx];
            return AnalyzeSingle(data.Times, col.Volts, nominalVpp, targetFrequencyHz, tolerances, ch);
        }

        if (data == null) return CalibrationMetrics.Fail("CSV 解析失败或文件为空", nominalVpp, targetFrequencyHz);
        if (data.Channels.Count < 2)
            return CalibrationMetrics.Fail("CSV 少于两列通道（需要 CH1=XI_P 与 CH2=XI_N）", nominalVpp, targetFrequencyHz);

        int i1 = IndexOfChannel(data.Channels, "CH1", 0);
        int i2 = IndexOfChannel(data.Channels, "CH2", i1 == 0 ? 1 : 0);
        if (i1 == i2) i2 = i1 == 0 ? 1 : 0;
        var c1 = data.Channels[i1];
        var c2 = data.Channels[i2];
        return Analyze(data.Times, c1.Volts, c2.Volts, nominalVpp, targetFrequencyHz, tolerances);
    }

    private static int IndexOfChannel(List<(string Name, double[] Volts)> channels, string name, int fallback)
    {
        int i = IndexOfChannelOrMinusOne(channels, name);
        return i >= 0 ? i : Math.Clamp(fallback, 0, channels.Count - 1);
    }

    private static int IndexOfChannelOrMinusOne(List<(string Name, double[] Volts)> channels, string name)
    {
        for (int i = 0; i < channels.Count; i++)
            if (string.Equals(channels[i].Name, name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>
    /// 对两路共享时间轴的波形做校准指标分析。
    /// </summary>
    /// <param name="times">时间（秒，与电压等长且严格递增）。</param>
    /// <param name="ch1Volts">CH1（XI_P）电压。</param>
    /// <param name="ch2Volts">CH2（XI_N）电压。</param>
    /// <param name="nominalVpp">标称幅度（希望示波器 CSV 测得的每臂 Vpp）。</param>
    /// <param name="targetFrequencyHz">目标频率（0 = 不评估频率误差）。</param>
    /// <param name="tolerances">容差/权重；null 用默认。</param>
    public static CalibrationMetrics Analyze(double[]? times, double[]? ch1Volts, double[]? ch2Volts,
        double nominalVpp, double targetFrequencyHz, CalibrationTolerances? tolerances = null)
    {
        var tol = tolerances?.Clone() ?? new CalibrationTolerances();
        tol.Normalize();
        if (times == null || ch1Volts == null || ch2Volts == null)
            return CalibrationMetrics.Fail("波形数组为空", nominalVpp, targetFrequencyHz);
        if (!double.IsFinite(nominalVpp) || nominalVpp <= 0)
            return CalibrationMetrics.Fail("标称幅度必须大于 0", nominalVpp, targetFrequencyHz);
        if (!double.IsFinite(targetFrequencyHz) || targetFrequencyHz < 0)
            return CalibrationMetrics.Fail("目标频率非法", nominalVpp, targetFrequencyHz);

        int n = Math.Min(times.Length, Math.Min(ch1Volts.Length, ch2Volts.Length));
        if (n < 32) return CalibrationMetrics.Fail("采样点不足（<32），无法分析", nominalVpp, targetFrequencyHz);
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(times[i]) || !double.IsFinite(ch1Volts[i]) || !double.IsFinite(ch2Volts[i]))
                return CalibrationMetrics.Fail("波形含非有限值（NaN/Inf）", nominalVpp, targetFrequencyHz);
            if (i > 0 && times[i] <= times[i - 1])
                return CalibrationMetrics.Fail("时间轴非严格递增", nominalVpp, targetFrequencyHz);
        }

        var x1 = new double[n];
        var x2 = new double[n];
        Array.Copy(ch1Volts, x1, n);
        Array.Copy(ch2Volts, x2, n);

        double mean1 = Mean(x1), mean2 = Mean(x2);
        double vpp1 = MeasureVpp(x1, mean1), vpp2 = MeasureVpp(x2, mean2);
        if (!(vpp1 > 0) || !(vpp2 > 0))
            return CalibrationMetrics.Fail("波形无交流分量（Vpp=0），无法校准", nominalVpp, targetFrequencyHz);

        // ---- 相位差（归一化相关系数 → acos） ----
        double s11 = 0, s22 = 0, s12 = 0;
        for (int i = 0; i < n; i++)
        {
            double a = x1[i] - mean1, b = x2[i] - mean2;
            s11 += a * a; s22 += b * b; s12 += a * b;
        }
        double denom = Math.Sqrt(s11 * s22);
        double corr = denom > 0 ? Math.Clamp(s12 / denom, -1.0, 1.0) : 0.0;
        // corr = -1 ↔ 反相 180°；相位差 φ=acos(corr)，偏差 = acos(-corr)
        double phaseError = Math.Acos(Math.Clamp(-corr, -1.0, 1.0)) * 180.0 / Math.PI;
        double phaseDiff = 180.0 - phaseError;

        // ---- 频率（滞回过零） ----
        double freq = EstimateFrequency(times, x1, n, mean1);

        return BuildMetrics(nominalVpp, targetFrequencyHz, vpp1, vpp2, mean1, mean2, phaseDiff, freq, tol);
    }

    /// <summary>
    /// 单通道分析：只对一路波形做校准指标分析（目标：该路 Vpp = 标称、直流均值 ≈ 0 V、频率 = 目标）。
    /// 不评估两臂不平衡与相位差（<c>NormImbalance</c> / <c>NormPhase</c> 恒为 0，不计入评分/达标）。
    /// </summary>
    /// <param name="times">时间（秒，与电压等长且严格递增）。</param>
    /// <param name="volts">被测示波器通道的电压。</param>
    /// <param name="nominalVpp">标称幅度（希望该通道测得的 Vpp）。</param>
    /// <param name="targetFrequencyHz">目标频率（0 = 不评估频率误差）。</param>
    /// <param name="tolerances">容差/权重；null 用默认。</param>
    /// <param name="targetScopeChannel">被测示波器通道（1 = CH1，2 = CH2），决定结果落在 Ch1* / Ch2* 槽位。</param>
    public static CalibrationMetrics AnalyzeSingle(double[]? times, double[]? volts,
        double nominalVpp, double targetFrequencyHz, CalibrationTolerances? tolerances = null, int targetScopeChannel = 1)
    {
        int ch = targetScopeChannel == 2 ? 2 : 1;
        var tol = tolerances?.Clone() ?? new CalibrationTolerances();
        tol.Normalize();
        if (times == null || volts == null)
            return CalibrationMetrics.Fail("波形数组为空", nominalVpp, targetFrequencyHz, CalibrationMode.Single, ch);
        if (!double.IsFinite(nominalVpp) || nominalVpp <= 0)
            return CalibrationMetrics.Fail("标称幅度必须大于 0", nominalVpp, targetFrequencyHz, CalibrationMode.Single, ch);
        if (!double.IsFinite(targetFrequencyHz) || targetFrequencyHz < 0)
            return CalibrationMetrics.Fail("目标频率非法", nominalVpp, targetFrequencyHz, CalibrationMode.Single, ch);

        int n = Math.Min(times.Length, volts.Length);
        if (n < 32) return CalibrationMetrics.Fail("采样点不足（<32），无法分析", nominalVpp, targetFrequencyHz, CalibrationMode.Single, ch);
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(times[i]) || !double.IsFinite(volts[i]))
                return CalibrationMetrics.Fail("波形含非有限值（NaN/Inf）", nominalVpp, targetFrequencyHz, CalibrationMode.Single, ch);
            if (i > 0 && times[i] <= times[i - 1])
                return CalibrationMetrics.Fail("时间轴非严格递增", nominalVpp, targetFrequencyHz, CalibrationMode.Single, ch);
        }

        var x = new double[n];
        Array.Copy(volts, x, n);
        double mean = Mean(x);
        double vpp = MeasureVpp(x, mean);
        if (!(vpp > 0))
            return CalibrationMetrics.Fail("波形无交流分量（Vpp=0），无法校准", nominalVpp, targetFrequencyHz, CalibrationMode.Single, ch);
        double freq = EstimateFrequency(times, x, n, mean);
        return BuildSingleMetrics(nominalVpp, targetFrequencyHz, ch, vpp, mean, freq, tol);
    }

    /// <summary>
    /// 融合同一测量点的多份（≥2 份）CSV 测量结果：对实测物理量（两臂 Vpp、两臂均值、相位差、频率）
    /// 取算术平均，再按同一口径重算误差/归一化/评分/达标。用于“同一测量点前后至少测两次、选两份
    /// 一致的 CSV”降低单帧量化与噪声误差；份数不足 2 或任一份失败返回失败。
    /// </summary>
    public static CalibrationMetrics Fuse(IReadOnlyList<CalibrationMetrics>? samples, double nominalVpp,
        double targetFrequencyHz, CalibrationTolerances? tolerances = null)
    {
        var tol = tolerances?.Clone() ?? new CalibrationTolerances();
        tol.Normalize();
        if (!double.IsFinite(nominalVpp) || nominalVpp <= 0)
            return CalibrationMetrics.Fail("标称幅度必须大于 0", nominalVpp, targetFrequencyHz);
        if (!double.IsFinite(targetFrequencyHz) || targetFrequencyHz < 0)
            return CalibrationMetrics.Fail("目标频率非法", nominalVpp, targetFrequencyHz);
        if (samples == null || samples.Count < 2)
            return CalibrationMetrics.Fail("至少需要两份 CSV 测量结果（同一测量点前后至少测两次）", nominalVpp, targetFrequencyHz);

        var first = samples[0];
        if (first == null || !first.Success)
            return CalibrationMetrics.Fail($"第 1 份 CSV 测量无效：{first?.Error ?? "空结果"}", nominalVpp, targetFrequencyHz);

        // ---- 单通道模式：只平均被测通道的 Vpp / 均值 / 频率 ----
        if (first.Mode == CalibrationMode.Single)
        {
            int ch = first.TargetScopeChannel == 2 ? 2 : 1;
            double vppMean = 0, dcMean = 0, freqMean = 0;
            for (int i = 0; i < samples.Count; i++)
            {
                var s = samples[i];
                if (s == null || !s.Success)
                    return CalibrationMetrics.Fail($"第 {i + 1} 份 CSV 测量无效：{s?.Error ?? "空结果"}", nominalVpp, targetFrequencyHz, CalibrationMode.Single, ch);
                if (s.Mode != CalibrationMode.Single || SingleChannelOf(s) != ch)
                    return CalibrationMetrics.Fail($"第 {i + 1} 份 CSV 的通道/模式与第 1 份不一致（无法融合）", nominalVpp, targetFrequencyHz, CalibrationMode.Single, ch);
                if (!double.IsFinite(s.TargetVpp) || !double.IsFinite(s.TargetMean) || !double.IsFinite(s.MeasuredFrequencyHz))
                    return CalibrationMetrics.Fail($"第 {i + 1} 份 CSV 测量含非有限值", nominalVpp, targetFrequencyHz, CalibrationMode.Single, ch);
                vppMean += s.TargetVpp;
                dcMean += s.TargetMean;
                freqMean += s.MeasuredFrequencyHz;
            }
            double invS = 1.0 / samples.Count;
            vppMean *= invS; dcMean *= invS; freqMean *= invS;
            if (!(vppMean > 0))
                return CalibrationMetrics.Fail("融合后波形无交流分量（Vpp=0）", nominalVpp, targetFrequencyHz, CalibrationMode.Single, ch);
            var tolS = tol; // 已 Clone + Normalize
            return BuildSingleMetrics(nominalVpp, targetFrequencyHz, ch, vppMean, dcMean, freqMean, tolS);
        }

        double vpp1 = 0, vpp2 = 0, mean1 = 0, mean2 = 0, phaseDiff = 0, freq = 0;
        for (int i = 0; i < samples.Count; i++)
        {
            var s = samples[i];
            if (s == null || !s.Success)
                return CalibrationMetrics.Fail($"第 {i + 1} 份 CSV 测量无效：{s?.Error ?? "空结果"}", nominalVpp, targetFrequencyHz);
            if (s.Mode == CalibrationMode.Single)
                return CalibrationMetrics.Fail($"第 {i + 1} 份 CSV 是单通道测量，无法与差分双通道结果融合", nominalVpp, targetFrequencyHz);
            if (!double.IsFinite(s.Ch1Vpp) || !double.IsFinite(s.Ch2Vpp) || !double.IsFinite(s.Ch1Mean) ||
                !double.IsFinite(s.Ch2Mean) || !double.IsFinite(s.PhaseDiffDeg) || !double.IsFinite(s.MeasuredFrequencyHz))
                return CalibrationMetrics.Fail($"第 {i + 1} 份 CSV 测量含非有限值", nominalVpp, targetFrequencyHz);
            vpp1 += s.Ch1Vpp;
            vpp2 += s.Ch2Vpp;
            mean1 += s.Ch1Mean;
            mean2 += s.Ch2Mean;
            phaseDiff += s.PhaseDiffDeg;
            freq += s.MeasuredFrequencyHz;
        }
        double inv = 1.0 / samples.Count;
        vpp1 *= inv; vpp2 *= inv; mean1 *= inv; mean2 *= inv; phaseDiff *= inv; freq *= inv;
        if (!(vpp1 > 0) || !(vpp2 > 0))
            return CalibrationMetrics.Fail("融合后波形无交流分量（Vpp=0）", nominalVpp, targetFrequencyHz);
        return BuildMetrics(nominalVpp, targetFrequencyHz, vpp1, vpp2, mean1, mean2, phaseDiff, freq, tol);
    }

    /// <summary>单通道指标的被测示波器通道（1/2）。</summary>
    private static int SingleChannelOf(CalibrationMetrics m) => m.TargetScopeChannel == 2 ? 2 : 1;

    /// <summary>
    /// 由实测物理量按统一误差口径构造指标（<see cref="Analyze(double[], double[], double[], double, double, CalibrationTolerances?)"/>
    /// 与 <see cref="Fuse"/> 共用，保证融合前后评分规则一致）。
    /// </summary>
    private static CalibrationMetrics BuildMetrics(double nominalVpp, double targetFrequencyHz,
        double vpp1, double vpp2, double mean1, double mean2, double phaseDiffDeg, double measuredFreqHz,
        CalibrationTolerances tol)
    {
        double e1 = (vpp1 - nominalVpp) / nominalVpp;
        double e2 = (vpp2 - nominalVpp) / nominalVpp;
        double imbalance = (vpp1 - vpp2) / nominalVpp;
        double commonOffset = (mean1 + mean2) / 2.0;
        double offsetErr = Math.Abs(mean1 - mean2) / 2.0;   // 差模直流（DG 偏置可调的自由度）
        double phaseError = Math.Abs(180.0 - phaseDiffDeg); // phaseDiff = 180° − phaseError

        double freqErrRel = 0;
        if (targetFrequencyHz > 0)
            freqErrRel = measuredFreqHz > 0 ? (measuredFreqHz - targetFrequencyHz) / targetFrequencyHz : double.NaN;
        if (!double.IsFinite(freqErrRel)) freqErrRel = 1.0; // 测不到周期按最大频率误差处理

        // ---- 归一化 + 评分 ----
        double nVpp1 = Math.Abs(e1) / tol.VppRelative;
        double nVpp2 = Math.Abs(e2) / tol.VppRelative;
        double nImb = Math.Abs(imbalance) / tol.ImbalanceRelative;
        double nOff = offsetErr / tol.OffsetAbsV;
        double nPhase = phaseError / tol.PhaseDeg;
        double nFreq = Math.Abs(freqErrRel) / tol.FrequencyRelative;

        double sumW = 2 * tol.WeightVpp + tol.WeightOffset + tol.WeightImbalance + tol.WeightPhase + tol.WeightFrequency;
        double sum = tol.WeightVpp * (nVpp1 * nVpp1 + nVpp2 * nVpp2)
                     + tol.WeightOffset * nOff * nOff
                     + tol.WeightImbalance * nImb * nImb
                     + tol.WeightPhase * nPhase * nPhase
                     + tol.WeightFrequency * nFreq * nFreq;
        double score = sumW > 0 ? Math.Sqrt(sum / sumW) : double.PositiveInfinity;
        bool pass = nVpp1 <= 1 && nVpp2 <= 1 && nImb <= 1 && nOff <= 1 && nPhase <= 1 && nFreq <= 1;

        return new CalibrationMetrics(
            true, null, nominalVpp, targetFrequencyHz,
            vpp1, vpp2, mean1, mean2, commonOffset, measuredFreqHz, phaseDiffDeg,
            e1, e2, imbalance, offsetErr, phaseError, freqErrRel,
            Math.Max(nVpp1, nVpp2), nImb, nOff, nPhase, nFreq, score, pass);
    }

    /// <summary>
    /// 单通道指标构造（<see cref="AnalyzeSingle"/> 与单通道 <see cref="Fuse"/> 共用）：
    /// ① 幅度误差 (Vpp−标称)/标称；② 直流均值偏离 0 V（DG 偏置可调自由度）；③ 目标频率相对误差。
    /// 不平衡/相位恒 0 且不计入权重与达标；被测通道实测值写入 Ch1* 或 Ch2* 对应槽位，另一路为 0。
    /// </summary>
    private static CalibrationMetrics BuildSingleMetrics(double nominalVpp, double targetFrequencyHz, int channel,
        double vpp, double mean, double measuredFreqHz, CalibrationTolerances tol)
    {
        bool ch1 = channel != 2;
        double e = (vpp - nominalVpp) / nominalVpp;
        double offsetErr = Math.Abs(mean);   // 均值目标 0 V

        double freqErrRel = 0;
        if (targetFrequencyHz > 0)
            freqErrRel = measuredFreqHz > 0 ? (measuredFreqHz - targetFrequencyHz) / targetFrequencyHz : double.NaN;
        if (!double.IsFinite(freqErrRel)) freqErrRel = 1.0;

        double nVpp = Math.Abs(e) / tol.VppRelative;
        double nOff = offsetErr / tol.OffsetAbsV;
        double nFreq = Math.Abs(freqErrRel) / tol.FrequencyRelative;

        double sumW = tol.WeightVpp + tol.WeightOffset + tol.WeightFrequency;
        double sum = tol.WeightVpp * nVpp * nVpp
                     + tol.WeightOffset * nOff * nOff
                     + tol.WeightFrequency * nFreq * nFreq;
        double score = sumW > 0 ? Math.Sqrt(sum / sumW) : double.PositiveInfinity;
        bool pass = nVpp <= 1 && nOff <= 1 && nFreq <= 1;

        return new CalibrationMetrics(
            true, null, nominalVpp, targetFrequencyHz,
            ch1 ? vpp : 0, ch1 ? 0 : vpp, ch1 ? mean : 0, ch1 ? 0 : mean, 0, measuredFreqHz, 0,
            ch1 ? e : 0, ch1 ? 0 : e, 0, offsetErr, 0, freqErrRel,
            nVpp, 0, nOff, 0, nFreq, score, pass)
        {
            Mode = CalibrationMode.Single,
            TargetScopeChannel = ch1 ? 1 : 2,
        };
    }

    /// <summary>
    /// 幅度测量口径：正弦类波形用 2√2×标准差（RMS 折算 Vpp）——8bit 示波器下峰值采样量化步长
    /// 可达 0.6~0.9%（0.2V/div 时约 6mV/步），而 RMS 用全部样本平均、重复性高一个数量级；
    /// 非正弦类（方波/三角/失真大）退回截尾峰峰值 <see cref="RobustVpp"/>。
    /// 判据：峰峰值/有效值折算 Vpp 在 0.90~1.10（纯正弦 = 1.00，方波 ≈ 0.707，三角 ≈ 1.225）。
    /// </summary>
    public static double MeasureVpp(double[] volts, double mean)
    {
        double pp = RobustVpp(volts);
        double sum = 0;
        for (int i = 0; i < volts.Length; i++)
        {
            double d = volts[i] - mean;
            sum += d * d;
        }
        double sigma = Math.Sqrt(sum / volts.Length);
        if (!(sigma > 0)) return pp;
        double rmsVpp = 2.0 * Math.Sqrt(2.0) * sigma;
        double ratio = pp / rmsVpp;
        return ratio >= 0.90 && ratio <= 1.10 ? rmsVpp : pp;
    }

    private static double Mean(double[] v)
    {
        double s = 0;
        for (int i = 0; i < v.Length; i++) s += v[i];
        return s / v.Length;
    }

    /// <summary>
    /// 截尾峰峰值：排序后各去掉 0.2% 极端样本取首尾差（样本太少时退化为 max−min）。
    /// 比直接 max−min 抗量化毛刺，又不明显压低正弦峰值。
    /// </summary>
    public static double RobustVpp(double[] volts)
    {
        int n = volts.Length;
        if (n == 0) return 0;
        if (n < 2) return 0;
        var sorted = (double[])volts.Clone();
        Array.Sort(sorted);
        int trim = n >= 100 ? Math.Max(1, (int)Math.Floor(n * VppTrimRatio)) : 0;
        trim = Math.Min(trim, (n - 1) / 2);
        return sorted[n - 1 - trim] - sorted[trim];
    }

    /// <summary>
    /// 滞回过零法测频：去均值归一后用 10% 幅度的施密特门限找上升过零点，
    /// 相邻间隔取中位数附近的样本求均值，避免偶发噪声跳变。
    /// 返回 0 表示周期不稳定/未检测到。
    /// </summary>
    public static double EstimateFrequency(double[] times, double[] volts, int n, double mean)
    {
        if (n < 8) return 0;
        double lo = double.MaxValue, hi = double.MinValue;
        for (int i = 0; i < n; i++)
        {
            double x = volts[i] - mean;
            if (x < lo) lo = x;
            if (x > hi) hi = x;
        }
        double amp = (hi - lo) / 2.0;
        if (!(amp > 0)) return 0;
        double h = amp * FreqHysteresisRatio;

        // 记录每次"从 −h 以下回升并越过 +h"的时刻：取越过后第一次 ≥ +h 的样本，用相邻两点线性插值过 +h 的时刻。
        var upTimes = new List<double>();
        bool armed = false;
        for (int i = 0; i < n; i++)
        {
            double x = volts[i] - mean;
            if (!armed)
            {
                if (x <= -h) armed = true;
                continue;
            }
            if (x >= h)
            {
                double xPrev = i > 0 ? volts[i - 1] - mean : x;
                double frac = 1.0;
                if (x > xPrev) frac = (h - xPrev) / (x - xPrev);
                frac = Math.Clamp(frac, 0.0, 1.0);
                double t = i > 0 ? times[i - 1] + (times[i] - times[i - 1]) * frac : times[i];
                upTimes.Add(t);
                armed = false;
            }
        }
        if (upTimes.Count < 2) return 0;

        var periods = new List<double>(upTimes.Count - 1);
        for (int i = 1; i < upTimes.Count; i++)
        {
            double d = upTimes[i] - upTimes[i - 1];
            if (d > 0) periods.Add(d);
        }
        if (periods.Count == 0) return 0;
        var ordered = periods.OrderBy(v => v).ToList();
        double median = ordered.Count % 2 == 1
            ? ordered[ordered.Count / 2]
            : (ordered[ordered.Count / 2 - 1] + ordered[ordered.Count / 2]) / 2.0;
        if (!(median > 0)) return 0;
        var kept = periods.Where(p => p >= 0.5 * median && p <= 2.0 * median).ToList();
        if (kept.Count == 0) return 0;
        double period = kept.Average();
        return period > 0 ? 1.0 / period : 0;
    }
}

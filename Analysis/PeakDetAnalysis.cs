using System;

namespace ScopeWorkbench.Analysis;

/// <summary>峰值检测板测试的示波器接线方式。</summary>
public enum PeakDetWiring
{
    /// <summary>标准接线：示波器 CH1=XI_P、CH2=XI_N、CH3=XI_SE、CH4=UO。</summary>
    Standard = 0,

    /// <summary>
    /// 交换接线：示波器 CH1=XI_N、CH2=XI_P、CH3=UO、CH4=XI_SE。
    /// 此时 CH4 以 20 mV/div、−500 mV 偏置只看到 XI_SE 顶部 0.4~0.6 V 窗口，底部被削顶，
    /// 因此 XI_SE 只能取 y &gt; <see cref="PeakDetOptions.ClippedKeepAboveV"/> 的点做正弦拟合（见 <see cref="PeakDetOptions.Wiring"/>）。
    /// </summary>
    Swapped = 1,
}

/// <summary>单帧峰值检测分析的选项。</summary>
public sealed class PeakDetOptions
{
    /// <summary>示波器接线方式，默认 <see cref="PeakDetWiring.Standard"/>。</summary>
    public PeakDetWiring Wiring { get; set; } = PeakDetWiring.Standard;

    /// <summary>
    /// Swapped 接线时 CH4（XI_SE）被底部削顶，只用 y &gt; 该值（V）的点做正弦拟合；默认 0.405 V
    /// （削顶平台在 0.40 V 附近，留 5 mV 余量避开平台边沿）。
    /// </summary>
    public double ClippedKeepAboveV { get; set; } = 0.405;
}

/// <summary>
/// 正弦最小二乘拟合结果（模型 <c>y = a·sin(2πft) + b·cos(2πft) + c</c>）。
/// <para><b>正峰值口径：<see cref="PeakV"/> = 直流 <see cref="OffsetV"/> + 幅度 <see cref="AmplitudeV"/></b>（正弦正峰值 = 直流 + 幅度）。</para>
/// </summary>
/// <param name="AmplitudeV">交流幅度 √(a²+b²)（V，峰值而非峰峰值）。</param>
/// <param name="OffsetV">直流分量 c（V）。</param>
/// <param name="PeakV">正峰值 = OffsetV + AmplitudeV（V）。</param>
/// <param name="ResidRmsV">参与拟合点上的残差均方根 √(mean((y−model)²))（V）。</param>
/// <param name="Points">实际参与拟合的点数（应用 keepAboveV 过滤之后）。</param>
/// <param name="MinV">全部输入 y 的最小值（不受 keepAboveV 过滤影响，V）。</param>
/// <param name="MaxV">全部输入 y 的最大值（不受 keepAboveV 过滤影响，V）。</param>
/// <param name="MeanV">全部输入 y 的算术平均（不受 keepAboveV 过滤影响，V）。</param>
public sealed record SineFitInfo(
    double AmplitudeV, double OffsetV, double PeakV, double ResidRmsV,
    int Points, double MinV, double MaxV, double MeanV);

/// <summary>单帧峰值检测分析结果（全部电压单位 V，误差/增益单位为 mV 的字段后缀为 Mv）。</summary>
/// <param name="FrequencyHz">信号频率（Hz）。</param>
/// <param name="DgVpp">信号源设定峰峰值（V）。</param>
/// <param name="DgOffsetV">信号源设定直流偏置（V）。</param>
/// <param name="UoMeanV">UO 算术平均（V）——峰值保持输出的直流电平。</param>
/// <param name="UoRippleV">UO 纹波 = max − min（V，峰峰值）。</param>
/// <param name="UoMaxV">UO 最大值（V）。</param>
/// <param name="UoMinV">UO 最小值（V）。</param>
/// <param name="XiAmpV">XI_SE 正弦拟合幅度（V）。</param>
/// <param name="XiOffsetV">XI_SE 正弦拟合直流（V）。</param>
/// <param name="XiPeakV">XI_SE 拟合正峰值 = 直流 + 幅度（V）。</param>
/// <param name="XiMaxV">XI_SE 采样最大值（V，受 ADC 码格上偏，作保守上界）。</param>
/// <param name="XiTop1V">XI_SE 最高 1% 分位均值（排序分位口径，V）。</param>
/// <param name="XiFitResidRmsV">XI_SE 拟合残差 RMS（V）。</param>
/// <param name="XiFitPoints">XI_SE 实际参与拟合的点数。</param>
/// <param name="DiffAmpV">差分（XI_P−XI_N）正弦拟合幅度（V）。</param>
/// <param name="DiffOffsetV">差分正弦拟合直流（V）。</param>
/// <param name="DiffPeakV">差分拟合正峰值 = 直流 + 幅度（V）。</param>
/// <param name="DiffMaxV">差分采样最大值（V）。</param>
/// <param name="DiffFitResidRmsV">差分拟合残差 RMS（V）。</param>
/// <param name="S1Mv">S1（转接板 单端→差分）峰值误差 = (差分拟合峰值 − DG 单端峰值)×1000（mV）。</param>
/// <param name="S1DcMv">S1 直流误差 = (差分拟合直流 − DG 偏置)×1000（mV）。</param>
/// <param name="S1AmpMv">S1 幅度误差 = (差分拟合幅度 − DG 单端幅度)×1000（mV）。</param>
/// <param name="S1Gain">S1 增益 = 差分拟合幅度 / DG 单端幅度（除数为 0 时 NaN）。</param>
/// <param name="S2Mv">S2（差分→单端）峰值误差 = (XI_SE 拟合峰值 − 差分拟合峰值)×1000（mV）。</param>
/// <param name="S2DcMv">S2 直流误差 = (XI_SE 拟合直流 − 差分拟合直流)×1000（mV）。</param>
/// <param name="S2AmpMv">S2 幅度误差 = (XI_SE 拟合幅度 − 差分拟合幅度)×1000（mV）。</param>
/// <param name="S2Gain">S2 增益 = XI_SE 拟合幅度 / 差分拟合幅度（除数为 0 时 NaN）。</param>
/// <param name="S3Mv">S3（峰值检测 XI_SE→UO）误差 = (UO 均值 − XI_SE 拟合正峰值)×1000（mV）。</param>
/// <param name="S3VsMaxMv">S3 对采样最大值口径 = (UO 均值 − XI_SE 采样最大值)×1000（mV）。</param>
/// <param name="SysMv">系统误差（只看 UO 对差分正峰，S1/S2 不计入）= (UO 均值 − 差分拟合正峰值)×1000（mV）。</param>
/// <param name="SysVsMaxMv">系统误差对采样最大值口径 = (UO 均值 − 差分采样最大值)×1000（mV，保守上界）。</param>
public sealed record PeakDetFrameResult(
    double FrequencyHz, double DgVpp, double DgOffsetV,
    double UoMeanV, double UoRippleV, double UoMaxV, double UoMinV,
    double XiAmpV, double XiOffsetV, double XiPeakV, double XiMaxV, double XiTop1V, double XiFitResidRmsV, int XiFitPoints,
    double DiffAmpV, double DiffOffsetV, double DiffPeakV, double DiffMaxV, double DiffFitResidRmsV,
    double S1Mv, double S1DcMv, double S1AmpMv, double S1Gain,
    double S2Mv, double S2DcMv, double S2AmpMv, double S2Gain,
    double S3Mv, double S3VsMaxMv,
    double SysMv, double SysVsMaxMv);

/// <summary>
/// 峰值检测板单帧分析（纯计算、无 UI 依赖，便于独立工程离线验证）。
/// <para>
/// 链路与口径（与实测脚本 pd_meas.py / 扫频脚本一致）：
/// </para>
/// <list type="bullet">
/// <item><description><b>正峰值 = 直流 + 幅度</b>（正弦拟合 Peak = Offset + Amplitude），全文所有“峰”均指正峰值。</description></item>
/// <item><description>S1 = 转接板 单端→差分（DG 单端峰 vs 差分拟合峰）；S2 = 差分→单端（差分拟合峰 vs XI_SE 拟合峰）；
/// S3 = 峰值检测（XI_SE 拟合峰 vs UO 均值）。</description></item>
/// <item><description><b>系统误差只看 UO 均值 对 差分正峰，S1/S2 不计入系统误差，仅单列</b>（SysMv = (UoMean − DiffPeak)×1000）。</description></item>
/// <item><description>所有字段 Mv 后缀 = mV（V×1000）；增益除数为 0 时返回 NaN（不抛异常）。</description></item>
/// </list>
/// </summary>
public static class PeakDetAnalysis
{
    /// <summary>拟合至少需要的有效点数。</summary>
    private const int MinFitPoints = 5;

    /// <summary>
    /// 正弦最小二乘拟合：<c>y = a·sin(2πft) + b·cos(2πft) + c</c>，自己解法方程（3×3 高斯消元，部分主元）。
    /// <para>Amplitude = √(a²+b²)，Offset = c，<b>Peak = Offset + Amplitude</b>（正弦正峰值 = 直流 + 幅度）。</para>
    /// <para>ResidRms 只在参与拟合的点上统计；MinV/MaxV/MeanV 用全部输入 y 统计（不受 keepAboveV 影响）。</para>
    /// </summary>
    /// <param name="t">采样时刻（秒），与 <paramref name="y"/> 等长。</param>
    /// <param name="y">采样电压（V）。</param>
    /// <param name="frequencyHz">信号频率（Hz，必须为有限正数）。</param>
    /// <param name="keepAboveV">给定时只用 <c>y[i] &gt; keepAboveV</c> 的点（用于被底部削顶的 XI_SE 顶部窗口拟合）；null = 全波拟合。</param>
    /// <exception cref="InvalidOperationException">数组为空/长度不一致/频率无效/有效点不足 5 个/法方程奇异/解非有限。</exception>
    public static SineFitInfo FitSine(double[] t, double[] y, double frequencyHz, double? keepAboveV = null)
    {
        if (t is null || y is null)
            throw new InvalidOperationException("正弦拟合失败：输入数组为空");
        if (t.Length != y.Length)
            throw new InvalidOperationException($"正弦拟合失败：时间与电压数组长度不一致（t={t.Length}，y={y.Length}）");
        if (!double.IsFinite(frequencyHz) || frequencyHz <= 0)
            throw new InvalidOperationException($"正弦拟合失败：频率无效（{frequencyHz} Hz，必须为有限正数）");
        if (double.IsNaN(keepAboveV ?? 0))
            throw new InvalidOperationException("正弦拟合失败：keepAboveV 不能为 NaN");

        int n = y.Length;

        // 全部输入 y 的统计量（不过滤 keepAboveV）——用于与采样最大值口径对照。
        double minV = double.PositiveInfinity, maxV = double.NegativeInfinity, sumAll = 0;
        for (int i = 0; i < n; i++)
        {
            double v = y[i];
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
            sumAll += v;
        }
        double meanV = n > 0 ? sumAll / n : double.NaN;

        // 法方程 M·[a,b,c]ᵀ = r，基函数 s=sin(ωt)、c=cos(ωt)、1。
        double omega = 2.0 * Math.PI * frequencyHz;
        double ss = 0, sc = 0, s1 = 0, cc = 0, c1 = 0, cnt = 0;
        double rs = 0, rc = 0, r1 = 0;
        // 保存参与拟合的点用于残差统计：不另存副本（RAW 25M 点时常量内存），
        // 第二遍用同一过滤条件重新遍历原数组即可（条件确定性一致）。
        int used = 0;
        for (int i = 0; i < n; i++)
        {
            double ti = t[i];
            double yi = y[i];
            // 非有限样本无法参与最小二乘，直接跳过（不计入有效点）。
            if (!double.IsFinite(ti) || !double.IsFinite(yi)) continue;
            if (keepAboveV.HasValue && !(yi > keepAboveV.Value)) continue;

            double ph = omega * ti;
            double sv = Math.Sin(ph);
            double cv = Math.Cos(ph);
            ss += sv * sv;
            sc += sv * cv;
            s1 += sv;
            cc += cv * cv;
            c1 += cv;
            rs += sv * yi;
            rc += cv * yi;
            r1 += yi;
            cnt += 1;
            used++;
        }
        if (used < MinFitPoints)
        {
            string filterNote = keepAboveV.HasValue ? $"（keepAboveV={keepAboveV.Value.ToString("G6", System.Globalization.CultureInfo.InvariantCulture)}）" : "";
            throw new InvalidOperationException($"正弦拟合失败：有效拟合点不足（需要 ≥{MinFitPoints} 点，实际 {used} 点{filterNote}）");
        }

        var m = new double[3, 3];
        m[0, 0] = ss; m[0, 1] = sc; m[0, 2] = s1;
        m[1, 0] = sc; m[1, 1] = cc; m[1, 2] = c1;
        m[2, 0] = s1; m[2, 1] = c1; m[2, 2] = cnt;
        var rhs = new[] { rs, rc, r1 };
        double[] sol = Solve3(m, rhs);
        double a = sol[0], b = sol[1], c = sol[2];

        double amp = Math.Sqrt(a * a + b * b);
        double offset = c;
        double peak = offset + amp;

        // 残差 RMS 只在参与拟合的点上统计（第二遍原样重放第一遍的过滤条件）。
        double residSq = 0;
        double w = 2.0 * Math.PI * frequencyHz;
        for (int i = 0; i < n; i++)
        {
            double ti = t[i];
            double yi = y[i];
            if (!double.IsFinite(ti) || !double.IsFinite(yi)) continue;
            if (keepAboveV.HasValue && !(yi > keepAboveV.Value)) continue;
            double ph = w * ti;
            double model = a * Math.Sin(ph) + b * Math.Cos(ph) + c;
            double d = yi - model;
            residSq += d * d;
        }
        double residRms = Math.Sqrt(residSq / used);

        if (!double.IsFinite(amp) || !double.IsFinite(offset) || !double.IsFinite(residRms))
            throw new InvalidOperationException("正弦拟合失败：拟合结果非有限值（输入幅值异常？）");

        return new SineFitInfo(amp, offset, peak, residRms, used, minV, maxV, meanV);
    }

    /// <summary>
    /// 排序分位口径：把 <paramref name="y"/> 升序排序，取最大的 <c>max(1, ceil(n·fraction))</c> 个值的算术平均。
    /// <para>并列值不做插值——并列在顶部的值有多少个算多少个（例如 1..100 取 0.01 → 只取 100 → 均值 100）。</para>
    /// </summary>
    /// <param name="y">样本（不修改输入）。空数组返回 NaN。</param>
    /// <param name="fraction">比例，夹到 (0, 1]；例如 0.01 = 最高 1%。</param>
    public static double TopQuantileMean(double[] y, double fraction)
    {
        if (y is null) throw new ArgumentNullException(nameof(y));
        if (double.IsNaN(fraction)) throw new ArgumentException("fraction 不能为 NaN", nameof(fraction));
        if (y.Length == 0) return double.NaN;
        if (fraction <= 0) fraction = 1e-12;
        if (fraction > 1) fraction = 1.0;

        int n = y.Length;
        // 排序分位口径：k = max(1, ceil(n·fraction))。减去 1e-9 消除二进制浮点误差
        // （如 100×0.07 = 7.000000000000001 在数学上应取 7 个，直接 Ceil 会多取 1 个）。
        int k = (int)Math.Ceiling(n * fraction - 1e-9);
        if (k < 1) k = 1;
        if (k > n) k = n;

        var sorted = new double[n];
        Array.Copy(y, sorted, n);
        Array.Sort(sorted);
        double sum = 0;
        for (int i = n - k; i < n; i++) sum += sorted[i];
        return sum / k;
    }

    /// <summary>
    /// 旧口径（阈值口径）：阈值 = <c>max − fractionOfVpp·(max − min)</c>，取 <c>y ≥ 阈值</c> 的<b>所有点</b>求均值。
    /// <para>
    /// ⚠ 这<b>不是“最高 q%”</b>：阈值以上的点数随波形形状/占空比变化（正弦顶部平坦时可能远多于 q%）；
    /// 只在与历史脚本（pd_meas.py 的 top 平台均值）对照时使用，新口径优先用 <see cref="TopQuantileMean"/>。
    /// </para>
    /// </summary>
    /// <param name="y">样本。空数组返回 NaN。</param>
    /// <param name="fractionOfVpp">阈值下探的峰峰值比例，夹到 [0, 1]；0 = 只取等于最大值的点，1 = 全部点。</param>
    public static double TopThresholdMean(double[] y, double fractionOfVpp)
    {
        if (y is null) throw new ArgumentNullException(nameof(y));
        if (double.IsNaN(fractionOfVpp)) throw new ArgumentException("fractionOfVpp 不能为 NaN", nameof(fractionOfVpp));
        if (y.Length == 0) return double.NaN;
        if (fractionOfVpp < 0) fractionOfVpp = 0;
        if (fractionOfVpp > 1) fractionOfVpp = 1.0;

        // 用比较而非 Math.Max/Min：NaN 样本自然被忽略。
        double max = double.NegativeInfinity, min = double.PositiveInfinity;
        for (int i = 0; i < y.Length; i++)
        {
            double v = y[i];
            if (v > max) max = v;
            if (v < min) min = v;
        }
        if (!double.IsFinite(max) || !double.IsFinite(min)) return double.NaN;

        double threshold = max - fractionOfVpp * (max - min);
        double sum = 0;
        int count = 0;
        for (int i = 0; i < y.Length; i++)
        {
            double v = y[i];
            if (v >= threshold) { sum += v; count++; }
        }
        return count > 0 ? sum / count : double.NaN;
    }

    /// <summary>
    /// 单帧分析：按接线方式拆分通道，做正弦拟合与误差计算。
    /// <list type="bullet">
    /// <item><description>Standard：UO = ch4、XI = ch3（全波拟合）、差分 = ch1 − ch2。</description></item>
    /// <item><description>Swapped：UO = ch3、XI = ch4（只用 y &gt; <see cref="PeakDetOptions.ClippedKeepAboveV"/> 的点拟合）、差分 = ch2 − ch1。
    /// 两种接线下差分都等于 XI_P − XI_N，正峰值符号一致。</description></item>
    /// </list>
    /// <para>
    /// 增益保护：S1Gain = DiffAmp/dgAmp、S2Gain = XiAmp/DiffAmp，除数为 0 时返回 NaN。
    /// 所有 Mv 字段 = V×1000。
    /// </para>
    /// </summary>
    /// <param name="t">采样时刻（秒）。</param>
    /// <param name="ch1">示波器 CH1（V）。</param>
    /// <param name="ch2">示波器 CH2（V）。</param>
    /// <param name="ch3">示波器 CH3（V）。</param>
    /// <param name="ch4">示波器 CH4（V）。</param>
    /// <param name="frequencyHz">信号频率（Hz）。</param>
    /// <param name="dgVpp">信号源设定峰峰值（V）。</param>
    /// <param name="dgOffsetV">信号源设定直流偏置（V）。</param>
    /// <param name="options">接线方式等选项；null 按默认（Standard）。</param>
    /// <exception cref="InvalidOperationException">数组为空/长度不一致/点数 &lt; 5/频率无效/拟合失败。</exception>
    public static PeakDetFrameResult AnalyzeFrame(double[] t, double[] ch1, double[] ch2, double[] ch3, double[] ch4,
        double frequencyHz, double dgVpp, double dgOffsetV, PeakDetOptions options)
    {
        if (t is null || ch1 is null || ch2 is null || ch3 is null || ch4 is null)
            throw new InvalidOperationException("分析失败：输入通道数组存在 null");
        int n = t.Length;
        if (ch1.Length != n || ch2.Length != n || ch3.Length != n || ch4.Length != n)
            throw new InvalidOperationException(
                $"分析失败：各通道数组长度不一致（t={n}，ch1={ch1.Length}，ch2={ch2.Length}，ch3={ch3.Length}，ch4={ch4.Length}）");
        if (n < MinFitPoints)
            throw new InvalidOperationException($"分析失败：采样点不足（{n} 点，至少需要 {MinFitPoints} 点）");
        if (!double.IsFinite(frequencyHz) || frequencyHz <= 0)
            throw new InvalidOperationException($"分析失败：频率无效（{frequencyHz} Hz，必须为有限正数）");

        options ??= new PeakDetOptions();
        bool swapped = options.Wiring == PeakDetWiring.Swapped;

        // 通道角色：Swapped 时 CH3=UO、CH4=XI_SE（顶部窗口）；Standard 时 CH4=UO、CH3=XI_SE（全波）。
        double[] uo = swapped ? ch3 : ch4;
        double[] xi = swapped ? ch4 : ch3;
        double? xiKeepAbove = swapped ? options.ClippedKeepAboveV : null;

        // 差分始终构造为 XI_P − XI_N：Standard = ch1−ch2；Swapped = ch2−ch1（CH1=XI_N、CH2=XI_P）。
        var diff = new double[n];
        if (swapped)
        {
            for (int i = 0; i < n; i++) diff[i] = ch2[i] - ch1[i];
        }
        else
        {
            for (int i = 0; i < n; i++) diff[i] = ch1[i] - ch2[i];
        }

        // ---- UO：均值（直流电平）、最大、最小、纹波（峰峰值 = max−min）----
        double uoSum = 0, uoMax = double.NegativeInfinity, uoMin = double.PositiveInfinity;
        for (int i = 0; i < n; i++)
        {
            double v = uo[i];
            uoSum += v;
            if (v > uoMax) uoMax = v;
            if (v < uoMin) uoMin = v;
        }
        double uoMean = uoSum / n;
        double uoRipple = uoMax - uoMin;

        // ---- XI_SE：正弦拟合（Swapped 时只用削顶窗口以上的点）；并给采样最大值与最高 1% 均值 ----
        SineFitInfo xiFit = FitSine(t, xi, frequencyHz, xiKeepAbove);
        double xiMax = double.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            if (xi[i] > xiMax) xiMax = xi[i];
        }
        double xiTop1 = TopQuantileMean(xi, 0.01);

        // ---- 差分：全波正弦拟合 ----
        SineFitInfo diffFit = FitSine(t, diff, frequencyHz, null);
        double diffMax = double.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            if (diff[i] > diffMax) diffMax = diff[i];
        }

        // ---- 信号源侧理想参考：DG 单端峰 = Vpp/2 + 偏置，DG 单端幅度 = Vpp/2 ----
        double dgAmp = dgVpp / 2.0;
        double dgPeak = dgVpp / 2.0 + dgOffsetV;

        // S1 = 转接板 单端→差分：差分拟合值 vs DG 单端理想值
        double s1Mv = (diffFit.PeakV - dgPeak) * 1000.0;
        double s1DcMv = (diffFit.OffsetV - dgOffsetV) * 1000.0;
        double s1AmpMv = (diffFit.AmplitudeV - dgAmp) * 1000.0;
        double s1Gain = SafeDiv(diffFit.AmplitudeV, dgAmp);

        // S2 = 差分→单端：XI_SE 拟合值 vs 差分拟合值
        double s2Mv = (xiFit.PeakV - diffFit.PeakV) * 1000.0;
        double s2DcMv = (xiFit.OffsetV - diffFit.OffsetV) * 1000.0;
        double s2AmpMv = (xiFit.AmplitudeV - diffFit.AmplitudeV) * 1000.0;
        double s2Gain = SafeDiv(xiFit.AmplitudeV, diffFit.AmplitudeV);

        // S3 = 峰值检测 XI_SE→UO：UO 均值 vs XI_SE 拟合正峰值；另给对采样最大值的对照口径
        double s3Mv = (uoMean - xiFit.PeakV) * 1000.0;
        double s3VsMaxMv = (uoMean - xiMax) * 1000.0;

        // 系统误差：只看 UO 均值 对 差分正峰值（S1/S2 不计入，仅单列）；另给对差分采样最大值的对照口径
        double sysMv = (uoMean - diffFit.PeakV) * 1000.0;
        double sysVsMaxMv = (uoMean - diffMax) * 1000.0;

        // 用命名参数构造，杜绝位置参数错位。
        return new PeakDetFrameResult(
            FrequencyHz: frequencyHz, DgVpp: dgVpp, DgOffsetV: dgOffsetV,
            UoMeanV: uoMean, UoRippleV: uoRipple, UoMaxV: uoMax, UoMinV: uoMin,
            XiAmpV: xiFit.AmplitudeV, XiOffsetV: xiFit.OffsetV, XiPeakV: xiFit.PeakV,
            XiMaxV: xiMax, XiTop1V: xiTop1, XiFitResidRmsV: xiFit.ResidRmsV, XiFitPoints: xiFit.Points,
            DiffAmpV: diffFit.AmplitudeV, DiffOffsetV: diffFit.OffsetV, DiffPeakV: diffFit.PeakV,
            DiffMaxV: diffMax, DiffFitResidRmsV: diffFit.ResidRmsV,
            S1Mv: s1Mv, S1DcMv: s1DcMv, S1AmpMv: s1AmpMv, S1Gain: s1Gain,
            S2Mv: s2Mv, S2DcMv: s2DcMv, S2AmpMv: s2AmpMv, S2Gain: s2Gain,
            S3Mv: s3Mv, S3VsMaxMv: s3VsMaxMv,
            SysMv: sysMv, SysVsMaxMv: sysVsMaxMv);
    }

    /// <summary>增益保护：除数为 0（或非有限）时返回 NaN，避免 Infinity 污染报表。</summary>
    private static double SafeDiv(double numerator, double denominator)
    {
        if (denominator == 0 || !double.IsFinite(denominator)) return double.NaN;
        return numerator / denominator;
    }

    /// <summary>
    /// 3×3 线性方程组 <c>A·x = b</c>：列主元高斯消元 + 回代。奇异（主元相对过小）或解非有限时抛
    /// <see cref="InvalidOperationException"/>。不修改调用方感觉之外的东西（a/b 为内部新建数组，可原地改写）。
    /// </summary>
    private static double[] Solve3(double[,] a, double[] b)
    {
        double scale = 0;
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
            {
                double v = Math.Abs(a[i, j]);
                if (v > scale) scale = v;
            }
        if (!(scale > 0) || !double.IsFinite(scale))
            throw new InvalidOperationException("正弦拟合失败：法方程矩阵奇异（频率为 0 或采样窗口内基函数线性相关）");

        for (int col = 0; col < 3; col++)
        {
            int piv = col;
            for (int r = col + 1; r < 3; r++)
            {
                if (Math.Abs(a[r, col]) > Math.Abs(a[piv, col])) piv = r;
            }
            if (Math.Abs(a[piv, col]) <= 1e-12 * scale)
                throw new InvalidOperationException("正弦拟合失败：法方程矩阵奇异（频率为 0 或采样点过于集中）");
            if (piv != col)
            {
                for (int c = 0; c < 3; c++)
                {
                    double t = a[col, c]; a[col, c] = a[piv, c]; a[piv, c] = t;
                }
                double tb = b[col]; b[col] = b[piv]; b[piv] = tb;
            }
            double pivot = a[col, col];
            for (int r = col + 1; r < 3; r++)
            {
                double factor = a[r, col] / pivot;
                if (factor == 0) continue;
                for (int c = col; c < 3; c++) a[r, c] -= factor * a[col, c];
                b[r] -= factor * b[col];
            }
        }

        var x = new double[3];
        for (int i = 2; i >= 0; i--)
        {
            double s = b[i];
            for (int j = i + 1; j < 3; j++) s -= a[i, j] * x[j];
            x[i] = s / a[i, i];
            if (!double.IsFinite(x[i]))
                throw new InvalidOperationException("正弦拟合失败：法方程解为非有限值（输入含异常幅值？）");
        }
        return x;
    }
}

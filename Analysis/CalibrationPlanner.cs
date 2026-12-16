namespace ScopeWorkbench.Analysis;

/// <summary>规划器的一步输出：<see cref="Done"/> = true 时不再下发，<see cref="Reason"/> 说明停止原因。</summary>
/// <param name="Done">是否结束迭代。</param>
/// <param name="Reason">结束原因（或"迭代 n"）。</param>
/// <param name="DgVpp">下一轮（或结束时保持）的 DG 实际 Vpp。</param>
/// <param name="DgOffset">下一轮（或结束时保持）的 DG 实际偏置（V）。</param>
/// <param name="AmpGain">本次估计的幅度增益（每臂实测 Vpp / DG Vpp）。</param>
/// <param name="OffsetGain">本次估计的偏置增益（(CH1 均值 − CH2 均值)/2 / DG 偏置）。</param>
public sealed record CalibrationPlanStep(
    bool Done, string Reason, double DgVpp, double DgOffset, double AmpGain, double OffsetGain);

/// <summary>
/// 自动校准迭代规划器（纯函数）。
/// <para>
/// 链路模型（DG CH1 单端 → 单端转差分 → 示波器 CH1/CH2）：
/// 每臂 Vpp ≈ g_amp × DG_Vpp；两臂直流均值近似 ±(g_off × DG_Offset)（DG 偏置产生差分直流）。
/// 因此可观测量只有两个自由度：
/// <list type="bullet">
///   <item>平均幅度 avgVpp = (CH1+CH2)/2 → 调 DG_Vpp = 标称 / g_amp；</item>
///   <item>差分直流 dOff = (mean1−mean2)/2 → 调 DG_Offset 使 dOff → 0。</item>
/// </list>
/// 两臂增益/共模直流的固有不对称不是 DG 能执行的自由度，只作为不平衡/偏置残差记录（评分里体现）。
/// 增益每轮按实测值重估（g_amp = avgVpp / DG_Vpp），阻尼 0.9 防测量噪声过冲；结果夹到 DG 允许范围。
/// </para>
/// </summary>
public static class CalibrationPlanner
{
    public const double MinVpp = 0.001;
    public const double MaxVpp = 4.0;
    public const double MaxOffset = 5.0;

    /// <summary>单通道模式无历史可参考时的初始幅度增益估计（DG 直连/直通按 1:1，首轮实测后立即校正）。</summary>
    public const double DefaultSingleAmpGain = 1.0;
    /// <summary>直流偏置增益的合法斜率范围（允许反相放大器为负；超出视为估计无效回退）。</summary>
    private const double MinGainAbs = 0.05;
    private const double MaxGainAbs = 5.0;

    /// <summary>没有历史可参考时的初始 DG 参数：按实测增益 0.49 反推 Vpp，偏置 0。</summary>
    public static (double Vpp, double Offset) InitialGuess(double nominalVpp, double ampGain = CalibrationAnalyzer.DefaultAmpGain)
    {
        if (!double.IsFinite(nominalVpp) || nominalVpp <= 0) return (1.0, 0);
        double g = double.IsFinite(ampGain) && ampGain > 0.05 ? ampGain : CalibrationAnalyzer.DefaultAmpGain;
        return (Math.Clamp(nominalVpp / g, MinVpp, MaxVpp), 0);
    }

    /// <summary>
    /// 由当前 DG 设定与本次测量计算下一步。
    /// </summary>
    /// <param name="currentDgVpp">本轮使用的 DG Vpp。</param>
    /// <param name="currentDgOffset">本轮使用的 DG 偏置。</param>
    /// <param name="metrics">本轮测量指标。</param>
    /// <param name="tolerances">容差（先 Normalize）。</param>
    /// <param name="measurementsDone">包含本轮在内已完成的测量次数。</param>
    /// <param name="maxIterations">最大测量次数。</param>
    /// <param name="previousDgOffset">上一轮 DG 偏置（单通道模式用于精确估计直流偏置斜率；差分模式忽略）。</param>
    /// <param name="previousMean">上一轮被测通道直流均值（单通道模式配合 <paramref name="previousDgOffset"/> 用；差分模式忽略）。</param>
    public static CalibrationPlanStep NextStep(double currentDgVpp, double currentDgOffset, CalibrationMetrics metrics,
        CalibrationTolerances tolerances, int measurementsDone, int maxIterations,
        double? previousDgOffset = null, double? previousMean = null)
    {
        var tol = tolerances?.Clone() ?? new CalibrationTolerances();
        tol.Normalize();
        if (metrics == null || !metrics.Success)
            return new CalibrationPlanStep(true, "测量失败：" + (metrics?.Error ?? "无结果"), currentDgVpp, currentDgOffset, 0, 0);
        if (metrics.Mode == CalibrationMode.Single)
            return NextStepSingle(currentDgVpp, currentDgOffset, metrics, tol, measurementsDone, maxIterations, previousDgOffset, previousMean);

        // 幅度增益估计：每臂平均实测 Vpp / DG Vpp
        double avgVpp = (metrics.Ch1Vpp + metrics.Ch2Vpp) / 2.0;
        double ampGain = currentDgVpp > 1e-9 && avgVpp > 0 ? avgVpp / currentDgVpp : CalibrationAnalyzer.DefaultAmpGain;
        if (!double.IsFinite(ampGain) || ampGain <= 0.05 || ampGain > 5.0) ampGain = CalibrationAnalyzer.DefaultAmpGain;

        // 偏置增益估计：(mean1−mean2)/2 / DG 偏置；首轮偏置为 0 时用实测经验值 0.49
        double dOff = (metrics.Ch1Mean - metrics.Ch2Mean) / 2.0;
        double offsetGain = Math.Abs(currentDgOffset) > 1e-6 && double.IsFinite(dOff)
            ? dOff / currentDgOffset
            : 0;
        if (!(offsetGain > 0.05 && offsetGain < 2.0)) offsetGain = 0.49;

        // 线性模型目标值
        double vppTarget = metrics.NominalVpp / ampGain;
        double offTarget = currentDgOffset - dOff / offsetGain;

        // 阻尼 0.9：线性链路一步基本到位，留一点余量抑制测量噪声造成的来回
        const double Damping = 0.9;
        double nextVpp = currentDgVpp + Damping * (vppTarget - currentDgVpp);
        double nextOff = currentDgOffset + Damping * (offTarget - currentDgOffset);

        if (metrics.Pass)
            return new CalibrationPlanStep(true, "达到容差", currentDgVpp, currentDgOffset, ampGain, offsetGain);
        if (measurementsDone >= Math.Max(1, maxIterations))
            return new CalibrationPlanStep(true, $"达到最大迭代次数 {Math.Max(1, maxIterations)}", currentDgVpp, currentDgOffset, ampGain, offsetGain);

        nextVpp = Math.Clamp(nextVpp, MinVpp, MaxVpp);
        double offLimit = Math.Max(0, MaxOffset - nextVpp / 2.0);
        nextOff = Math.Clamp(nextOff, -offLimit, offLimit);

        bool atVppCeiling = currentDgVpp >= MaxVpp - 1e-6 && vppTarget > MaxVpp + 1e-6;
        if (atVppCeiling && Math.Abs(nextOff - currentDgOffset) < 2e-4)
            return new CalibrationPlanStep(true, $"DG 幅度达到上限 {MaxVpp}Vpp，无法继续逼近标称 {metrics.NominalVpp:G4}Vpp（每臂实测 {avgVpp:G4}Vpp）",
                currentDgVpp, currentDgOffset, ampGain, offsetGain);

        if (Math.Abs(nextVpp - currentDgVpp) < 2e-4 && Math.Abs(nextOff - currentDgOffset) < 2e-4)
            return new CalibrationPlanStep(true, "已收敛（参数变化低于 0.2mV）", currentDgVpp, currentDgOffset, ampGain, offsetGain);

        return new CalibrationPlanStep(false, $"迭代 {measurementsDone + 1}", nextVpp, nextOff, ampGain, offsetGain);
    }

    /// <summary>
    /// 单通道模式的下一步：只观测一路实测 Vpp 与直流均值。
    /// <list type="bullet">
    ///   <item>幅度：实测 Vpp ≈ g_amp × DG_Vpp → DG_Vpp = 标称 / g_amp；</item>
    ///   <item>直流：实测均值 ≈ h + g_off × DG_Offset（h 为电路固有失调）→ 用牛顿步
    ///   <c>off' = off − mean / g_off</c> 使该路均值 → 0 V；斜率优先用上一轮到本轮的变化量估计，允许反相（负斜率）。</item>
    /// </list>
    /// </summary>
    private static CalibrationPlanStep NextStepSingle(double currentDgVpp, double currentDgOffset, CalibrationMetrics metrics,
        CalibrationTolerances tol, int measurementsDone, int maxIterations, double? previousDgOffset, double? previousMean)
    {
        double vpp = metrics.TargetVpp;
        double mean = metrics.TargetMean;

        double ampGain = currentDgVpp > 1e-9 && vpp > 0 ? vpp / currentDgVpp : DefaultSingleAmpGain;
        if (!double.IsFinite(ampGain) || ampGain <= MinGainAbs || ampGain > MaxGainAbs) ampGain = DefaultSingleAmpGain;

        // 偏置→均值斜率：有上一轮实测则用差分斜率（与固有失调 h 无关）；否则用 mean/offset；再退回幅度增益
        double offsetGain = 0;
        if (previousDgOffset.HasValue && previousMean.HasValue && double.IsFinite(previousDgOffset.Value) &&
            double.IsFinite(previousMean.Value) && Math.Abs(currentDgOffset - previousDgOffset.Value) > 1e-6)
        {
            offsetGain = (mean - previousMean.Value) / (currentDgOffset - previousDgOffset.Value);
        }
        else if (Math.Abs(currentDgOffset) > 1e-6)
        {
            offsetGain = mean / currentDgOffset;
        }
        if (!double.IsFinite(offsetGain) || Math.Abs(offsetGain) <= MinGainAbs || Math.Abs(offsetGain) > MaxGainAbs)
            offsetGain = ampGain;

        double vppTarget = metrics.NominalVpp / ampGain;
        double offTarget = currentDgOffset - mean / offsetGain;

        const double Damping = 0.9;
        double nextVpp = currentDgVpp + Damping * (vppTarget - currentDgVpp);
        double nextOff = currentDgOffset + Damping * (offTarget - currentDgOffset);

        if (metrics.Pass)
            return new CalibrationPlanStep(true, "达到容差", currentDgVpp, currentDgOffset, ampGain, offsetGain);
        if (measurementsDone >= Math.Max(1, maxIterations))
            return new CalibrationPlanStep(true, $"达到最大迭代次数 {Math.Max(1, maxIterations)}", currentDgVpp, currentDgOffset, ampGain, offsetGain);

        nextVpp = Math.Clamp(nextVpp, MinVpp, MaxVpp);
        double offLimit = Math.Max(0, MaxOffset - nextVpp / 2.0);
        nextOff = Math.Clamp(nextOff, -offLimit, offLimit);

        bool atVppCeiling = currentDgVpp >= MaxVpp - 1e-6 && vppTarget > MaxVpp + 1e-6;
        if (atVppCeiling && Math.Abs(nextOff - currentDgOffset) < 2e-4)
            return new CalibrationPlanStep(true,
                string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"DG 幅度达到上限 {MaxVpp}Vpp，无法继续逼近标称 {metrics.NominalVpp:G4}Vpp（实测 {vpp:G4}Vpp）"),
                currentDgVpp, currentDgOffset, ampGain, offsetGain);

        if (Math.Abs(nextVpp - currentDgVpp) < 2e-4 && Math.Abs(nextOff - currentDgOffset) < 2e-4)
            return new CalibrationPlanStep(true, "已收敛（参数变化低于 0.2mV）", currentDgVpp, currentDgOffset, ampGain, offsetGain);

        return new CalibrationPlanStep(false, $"迭代 {measurementsDone + 1}", nextVpp, nextOff, ampGain, offsetGain);
    }
}

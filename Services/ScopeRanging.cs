namespace ScopeWorkbench.Services;

/// <summary>
/// 示波器时基/垂直挡位的"最佳便于测量"自动选择——沿用主界面既有公式，保证自动校准与
/// 时基卡「自动匹配」/ 跟随源 完全同一条口径（用户 12-15 指正：按之前软件里写的来）：
/// <list type="bullet">
/// <item><b>垂直挡位</b>：<c>NiceScaleForVpp</c>（12-13 跟随源实现）——按每臂 Vpp/6 选"整数 mV 挡位"，
/// ≥10 mV 用 10 mV 步进向上取整、极小信号用 1 mV 步进，让正弦约占 6 格，既不削顶也不过小；</item>
/// <item><b>时基</b>：<c>AutoTimebase</c>（时基卡「自动匹配」/跟随源实现）——<c>周期数 / 频率 / 10</c>，
/// 默认 5 个周期铺满 10 格（周期数默认值来自 <c>TimebaseCard.xaml</c> 的 PeriodsBox=5）。</item>
/// </list>
/// </summary>
public static class ScopeRanging
{
    /// <summary>时基卡「周期数」默认值（<c>Controls/Cards/TimebaseCard.xaml</c> 的 <c>PeriodsBox Text="5"</c>）。</summary>
    public const double DefaultPeriods = 5.0;

    /// <summary>示波器可用时基范围（秒/格）。</summary>
    public const double MinTimebaseSeconds = 1e-7;
    public const double MaxTimebaseSeconds = 50.0;

    /// <summary>示波器通道垂直挡位可用范围（V/格）。</summary>
    public const double MinVerticalScale = 0.002;
    public const double MaxVerticalScale = 5.0;

    /// <summary>
    /// 垂直挡位（V/格）：按每臂 Vpp 约占 6 格选"整数 mV 挡位"（与主界面 <c>NiceScaleForVpp</c> 完全一致）。
    /// 不改写示波器上下限：调用方按需夹到 <see cref="MinVerticalScale"/>..<see cref="MaxVerticalScale"/>。
    /// </summary>
    public static double ScaleForVpp(double vpp)
    {
        double desiredMv = Math.Max(1e-6, vpp) / 6.0 * 1000.0;
        double step = desiredMv < 10 ? 1.0 : 10.0;
        double roundedMv = Math.Ceiling(desiredMv / step) * step;
        if (roundedMv < 1) roundedMv = 1;
        return Math.Round(roundedMv / 1000.0, 9);
    }

    /// <summary>
    /// 时基（秒/格）：<c>周期数 / 频率 / 10</c>（默认 5 周期铺 10 格，与主界面「自动匹配 / 跟随源」一致）；
    /// 结果夹到示波器可用范围 [100 ns, 50 s]。
    /// </summary>
    public static double TimebaseForFrequency(double frequencyHz, double periods = DefaultPeriods)
    {
        if (!(frequencyHz > 0) || !double.IsFinite(frequencyHz)) return 0.001;
        if (!(periods > 0) || !double.IsFinite(periods)) periods = DefaultPeriods;
        return Math.Clamp(periods / frequencyHz / 10.0, MinTimebaseSeconds, MaxTimebaseSeconds);
    }
}

using System.Globalization;

namespace ScopeWorkbench.Services;

/// <summary>
/// 电源一次实机回读的快照（SPD3303X-E，实机同步轮询用）：两路设定电压/电流 +
/// SYST:STAT? 原始寄存器（输出/跟踪模式位图，读不到为 null）+ 六项实测原始文本（"0.00"）。
/// </summary>
public readonly record struct PowerReading(
    double V1Set, double I1Set, double V2Set, double I2Set, int? Stat,
    string V1Meas, string I1Meas, string P1Meas, string V2Meas, string I2Meas, string P2Meas);

/// <summary>
/// 电源实机同步（2026-12-16 用户要求：电源状态实时回读实机状态，和信号发生器一样）的纯比较/文案逻辑。
/// 与 WPF 解耦，可在 AuditFixSelfTest 里离线断言（含 de-DE 区域下的格式化）。
/// </summary>
/// <remarks>
/// 判定口径：
/// <list type="bullet">
/// <item>设定值（CHn:VOLT? / CHn:CURR?）回读固定两位小数（步进 0.01），用绝对容差
/// <see cref="SettingTolerance"/>=0.004 判等：步进 0.01 一定能识别，末位表示误差（浮点解析）不误报。</item>
/// <item>NaN = 该次回读没拿到/解析失败（未知）：不参与比较、也不回填界面，保持现状不误判。</item>
/// <item>STAT 寄存器位图沿用 SpdController / SyncPowerStatusUi 口径：bit4=CH1 输出、bit5=CH2 输出，
/// bit2-3 跟踪模式（0x04=分开、0x0C=串联、0x08=并联）。</item>
/// </list>
/// </remarks>
public static class PowerLiveFollow
{
    /// <summary>设定值判等容差（V/A 同一数值）：设定回读步进 0.01，0.004 能识别每个步进又不被解析噪声触发。</summary>
    public const double SettingTolerance = 0.004;

    /// <summary>设定值是否「没有变化」（任一方为 NaN/非有限 = 未知 → 不参与比较，视为相同）。</summary>
    public static bool SameSetting(double a, double b)
        => !double.IsFinite(a) || !double.IsFinite(b) || Math.Abs(a - b) <= SettingTolerance;

    /// <summary>两次回读的设定与状态是否完全一致（输出/跟踪/两路 V、I）。</summary>
    public static bool SameState(in PowerReading a, in PowerReading b)
        => (!a.Stat.HasValue || !b.Stat.HasValue || a.Stat == b.Stat)
           && SameSetting(a.V1Set, b.V1Set) && SameSetting(a.I1Set, b.I1Set)
           && SameSetting(a.V2Set, b.V2Set) && SameSetting(a.I2Set, b.I2Set);

    /// <summary>SYST:STAT? 位图 → 通道输出状态（CH1=bit4，CH2=bit5）；寄存器未知返回 null。</summary>
    public static bool? OutOn(int? stat, int channel)
        => stat is int s ? (channel == 1 ? (s & 0x10) != 0 : (s & 0x20) != 0) : null;

    /// <summary>SYST:STAT? 位图 → 跟踪模式（0=分开 1=串联 2=并联）；寄存器未知/位型未知返回 null。</summary>
    public static int? TrackOf(int? stat)
        => stat is int s
            ? (s & 0x0C) switch { 0x04 => 0, 0x0C => 1, 0x08 => 2, _ => (int?)null }
            : null;

    public static string TrackName(int? track) => track switch { 0 => "分开", 1 => "串联", 2 => "并联", _ => "未知" };

    /// <summary>实测行文案（与「刷新」按钮 / RefreshPowerMeasCoreAsync 完全同格式）。</summary>
    public static string FormatMeas(in PowerReading r)
        => $"CH1 {r.V1Meas}V {r.I1Meas}A {r.P1Meas}W   CH2 {r.V2Meas}V {r.I2Meas}A {r.P2Meas}W";

    /// <summary>把「旧 → 新」的实机变化（设定 + 输出/模式）描述成一句中文（无变化返回「无变化」）。</summary>
    public static string DescribeChange(in PowerReading prev, in PowerReading cur)
    {
        var parts = new List<string>();
        int? pTrack = TrackOf(prev.Stat), cTrack = TrackOf(cur.Stat);
        if (pTrack.HasValue && cTrack.HasValue && pTrack != cTrack)
            parts.Add($"模式 {TrackName(pTrack)} → {TrackName(cTrack)}");
        bool? p1 = OutOn(prev.Stat, 1), c1 = OutOn(cur.Stat, 1);
        if (p1.HasValue && c1.HasValue && p1 != c1)
            parts.Add($"CH1 输出 {(p1.Value ? "ON" : "OFF")} → {(c1.Value ? "ON" : "OFF")}");
        bool? p2 = OutOn(prev.Stat, 2), c2 = OutOn(cur.Stat, 2);
        if (p2.HasValue && c2.HasValue && p2 != c2)
            parts.Add($"CH2 输出 {(p2.Value ? "ON" : "OFF")} → {(c2.Value ? "ON" : "OFF")}");
        if (double.IsFinite(prev.V1Set) && double.IsFinite(cur.V1Set) && !SameSetting(prev.V1Set, cur.V1Set))
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"CH1 电压 {prev.V1Set:0.###} → {cur.V1Set:0.###} V"));
        if (double.IsFinite(prev.I1Set) && double.IsFinite(cur.I1Set) && !SameSetting(prev.I1Set, cur.I1Set))
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"CH1 电流 {prev.I1Set:0.###} → {cur.I1Set:0.###} A"));
        if (double.IsFinite(prev.V2Set) && double.IsFinite(cur.V2Set) && !SameSetting(prev.V2Set, cur.V2Set))
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"CH2 电压 {prev.V2Set:0.###} → {cur.V2Set:0.###} V"));
        if (double.IsFinite(prev.I2Set) && double.IsFinite(cur.I2Set) && !SameSetting(prev.I2Set, cur.I2Set))
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"CH2 电流 {prev.I2Set:0.###} → {cur.I2Set:0.###} A"));
        return parts.Count == 0 ? "无变化" : string.Join("，", parts);
    }
}

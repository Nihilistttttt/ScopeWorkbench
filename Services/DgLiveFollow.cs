using System.Globalization;

namespace ScopeWorkbench.Services;

/// <summary>
/// 信号源一次实机回读的快照。实机同步轮询（1.5 s）只比较/回填这 8 项：
/// 频率、Vpp、偏置、相位、输出状态、高/低电平（由偏置±Vpp/2 推得）、波形令牌（:FUNC?）。
/// </summary>
public readonly record struct DgReading(
    double Freq, double Vpp, double Offset, double Phase, bool Output, double High, double Low, string Func);

/// <summary>
/// 信号源实机同步（实机手动调节时软件自动跟上读数）的纯比较/文案逻辑。
/// 与 WPF 解耦，可在 AuditFixSelfTest 里离线断言（含 de-DE 区域下的格式化）。
/// </summary>
/// <remarks>
/// 判定口径：
/// <list type="bullet">
/// <item>数值用「相对 1e-4（0.01%）+ 绝对下限 1e-9」判等：面板旋钮的步进远大于此，
/// 而设备回读本身的末位抖动（如 1.0000001）远小于此，不会把噪声当成手动调节。</item>
/// <item>波形令牌（<see cref="DgReading.Func"/>）为空表示「未知」（只回读基础六项的旧路径，
/// 不带 :FUNC?）：未知不参与比较，见 <see cref="SameReading"/>——避免手动「读取」之后
/// 第一次轮询把「未知 → SIN」误报成换波形。</item>
/// </list>
/// </remarks>
public static class DgLiveFollow
{
    /// <summary>数值判等的相对容差（0.01%）。</summary>
    public const double RelativeTolerance = 1e-4;

    /// <summary>数值判等的绝对下限（避免 0 附近把 1e-12 级噪声当成变化）。</summary>
    public const double AbsoluteTolerance = 1e-9;

    public static bool NearlyEqual(double a, double b)
    {
        if (!double.IsFinite(a) || !double.IsFinite(b))
            return a.Equals(b);
        double span = Math.Max(Math.Abs(a), Math.Abs(b));
        return Math.Abs(a - b) <= Math.Max(AbsoluteTolerance, span * RelativeTolerance);
    }

    /// <summary>:FUNC? 回读（"SIN" / " SQU " / 带引号）→ 归一化的大写波形令牌；空/空白 → ""（未知）。</summary>
    public static string NormalizeFunc(string? raw)
        => (raw ?? "").Trim().Trim('"').Trim().ToUpperInvariant();

    /// <summary>卡片 chip 文案（与手动「读取」完全同格式）。</summary>
    public static string FormatStatus(int ch, in DgReading s)
        => string.Create(CultureInfo.InvariantCulture,
            $"CH{ch} F={s.Freq:G6} Hz, Vpp={s.Vpp:G6}, Offset={s.Offset:G6}, Phase={s.Phase:G6}°, Output={(s.Output ? "ON" : "OFF")}");

    /// <summary>两次实机回读是否「没有值得跟进的实机变化」。波形令牌任一方未知时不比波形。</summary>
    public static bool SameReading(in DgReading a, in DgReading b)
    {
        string fa = NormalizeFunc(a.Func), fb = NormalizeFunc(b.Func);
        bool funcKnown = fa.Length > 0 && fb.Length > 0;
        return a.Output == b.Output
               && (!funcKnown || string.Equals(fa, fb, StringComparison.Ordinal))
               && NearlyEqual(a.Freq, b.Freq)
               && NearlyEqual(a.Vpp, b.Vpp)
               && NearlyEqual(a.Offset, b.Offset)
               && NearlyEqual(a.Phase, b.Phase);
    }

    /// <summary>把「旧 → 新」的实机变化描述成一句中文（无变化返回「无变化」）。</summary>
    public static string DescribeChange(in DgReading prev, in DgReading cur)
    {
        var parts = new List<string>();
        string pf = NormalizeFunc(prev.Func), cf = NormalizeFunc(cur.Func);
        if (pf.Length > 0 && cf.Length > 0 && !string.Equals(pf, cf, StringComparison.Ordinal))
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"波形 {pf} → {cf}"));
        if (!NearlyEqual(prev.Freq, cur.Freq))
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"频率 {prev.Freq:G6} → {cur.Freq:G6} Hz"));
        if (!NearlyEqual(prev.Vpp, cur.Vpp))
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"幅度 {prev.Vpp:G6} → {cur.Vpp:G6} Vpp"));
        if (!NearlyEqual(prev.Offset, cur.Offset))
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"偏置 {prev.Offset:G6} → {cur.Offset:G6} V"));
        if (!NearlyEqual(prev.Phase, cur.Phase))
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"相位 {prev.Phase:G6} → {cur.Phase:G6} °"));
        if (prev.Output != cur.Output)
            parts.Add($"输出 {(prev.Output ? "ON" : "OFF")} → {(cur.Output ? "ON" : "OFF")}");
        return parts.Count == 0 ? "无变化" : string.Join("，", parts);
    }
}

using ScopeWorkbench.Analysis;

namespace ScopeWorkbench.Services;

/// <summary>
/// 校准的"标称口径 / 电路适配"：把用户输入的标称幅度换算成每臂（XI_P / XI_N）目标 Vpp。
/// <para>
/// 本电路（DG 单端 → THS4531 单端转差分 → XI_P/XI_N）是 1:0.5 的反相分路：
/// 标称 1 Vpp（单端输入峰峰值 = 差分输出峰峰值）落在两臂上各为 0.5 Vpp，故默认
/// <see cref="CircuitPerArmRatio"/> = 0.5；通用场景可选每臂 = 标称（系数 1）或自定义系数。
/// </para>
/// <para>
/// 另有电路模式 <see cref="CalibrationMode"/>：差分双通道（默认，上面两臂口径）与单通道
/// （只校准示波器一路 CH1 或 CH2，目标 = 该路实测 Vpp 等于标称，系数恒为 1.0）。
/// </para>
/// </summary>
public static class CalibrationAdapter
{
    /// <summary>本电路（单端转差分）每臂系数：每臂目标 = 标称 × 0.5（1 Vpp 单端 → 两臂各 0.5 Vpp）。</summary>
    public const double CircuitPerArmRatio = 0.5;

    /// <summary>通用直通模式每臂系数：每臂目标 = 标称。</summary>
    public const double DirectPerArmRatio = 1.0;

    public const double MinArmRatio = 0.01;
    public const double MaxArmRatio = 100.0;

    /// <summary>把每臂系数夹到合法正数范围；非法/缺失回退本电路 0.5。</summary>
    public static double NormalizeRatio(double ratio)
    {
        if (!double.IsFinite(ratio) || ratio <= 0) return CircuitPerArmRatio;
        return Math.Clamp(ratio, MinArmRatio, MaxArmRatio);
    }

    /// <summary>每臂目标 Vpp = 标称（用户输入） × 每臂系数。</summary>
    public static double PerArmTarget(double nominalVpp, double armRatio)
    {
        if (!double.IsFinite(nominalVpp) || nominalVpp <= 0) return 0;
        return nominalVpp * NormalizeRatio(armRatio);
    }

    /// <summary>该系数是否本电路（单端转差分，每臂减半）。</summary>
    public static bool IsCircuitHalf(double armRatio) => Math.Abs(NormalizeRatio(armRatio) - CircuitPerArmRatio) < 1e-9;

    /// <summary>该系数是否通用每臂=标称。</summary>
    public static bool IsDirect(double armRatio) => Math.Abs(NormalizeRatio(armRatio) - DirectPerArmRatio) < 1e-9;

    // ---------------- 电路模式（差分双通道 / 单通道） ----------------

    /// <summary>非法/未知模式一律回退差分双通道（默认电路）。</summary>
    public static CalibrationMode NormalizeMode(CalibrationMode mode)
        => mode == CalibrationMode.Single ? CalibrationMode.Single : CalibrationMode.Differential;

    /// <summary>单通道模式：示波器被测通道夹到 1/2（默认 CH1）；差分模式固定 0（不适用）。</summary>
    public static int NormalizeTargetChannel(CalibrationMode mode, int channel)
        => NormalizeMode(mode) == CalibrationMode.Single ? (channel == 2 ? 2 : 1) : 0;

    /// <summary>
    /// 该模式下实际生效的每臂系数：单通道恒为 1.0（目标 = 标称）；差分双通道为归一化后的每臂系数。
    /// </summary>
    public static double EffectiveArmRatio(CalibrationMode mode, double armRatio)
        => NormalizeMode(mode) == CalibrationMode.Single ? DirectPerArmRatio : NormalizeRatio(armRatio);

    /// <summary>CSV/JSON 友好的模式记号：diff / single。</summary>
    public static string ModeToken(CalibrationMode mode)
        => NormalizeMode(mode) == CalibrationMode.Single ? "single" : "diff";

    /// <summary>界面/日志用的模式名：差分双通道 / 单通道。</summary>
    public static string ModeLabel(CalibrationMode mode)
        => NormalizeMode(mode) == CalibrationMode.Single ? "单通道" : "差分双通道";

    /// <summary>解析模式文本（diff/differential/差分/双通道/双路 ↔ single/单通道/单路），忽略大小写与空白。</summary>
    public static bool TryParseMode(string? raw, out CalibrationMode mode)
    {
        mode = CalibrationMode.Differential;
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return false;
        if (s.Equals("single", StringComparison.OrdinalIgnoreCase) || s.Equals("s", StringComparison.OrdinalIgnoreCase)
            || s.Equals("single-ch", StringComparison.OrdinalIgnoreCase) || s.Equals("单通道", StringComparison.Ordinal)
            || s.Equals("单路", StringComparison.Ordinal) || s.Equals("单通道校准", StringComparison.Ordinal))
        {
            mode = CalibrationMode.Single;
            return true;
        }
        if (s.Equals("diff", StringComparison.OrdinalIgnoreCase) || s.Equals("d", StringComparison.OrdinalIgnoreCase)
            || s.Equals("differential", StringComparison.OrdinalIgnoreCase) || s.Equals("dual", StringComparison.OrdinalIgnoreCase)
            || s.Equals("差分", StringComparison.Ordinal) || s.Equals("差分双通道", StringComparison.Ordinal)
            || s.Equals("双通道", StringComparison.Ordinal) || s.Equals("双路", StringComparison.Ordinal))
        {
            mode = CalibrationMode.Differential;
            return true;
        }
        return false;
    }

    /// <summary>解析模式文本；无法识别时回退 <paramref name="fallback"/>（默认差分双通道）。</summary>
    public static CalibrationMode ParseMode(string? raw, CalibrationMode fallback = CalibrationMode.Differential)
        => TryParseMode(raw, out var m) ? m : NormalizeMode(fallback);
}

using System.Globalization;

namespace ScopeWorkbench.Services;

/// <summary>
/// 信号发生器卡里"随波形变化"的参数分组。
/// </summary>
/// <remarks>
/// 这张枚举是**灰化矩阵与命令组装的同一条真源**：
/// <see cref="DgCommandBuilder.IsUsed"/> 决定某个参数在当前波形下是否有意义，
/// 界面拿它决定 <c>IsEnabled</c>，<see cref="DgCommandBuilder.BuildApplyCommands"/>
/// 拿它决定发不发对应命令 —— 两边永不脱节（不可能出现"界面上能填、实际不发"）。
/// </remarks>
public enum GenField
{
    /// <summary>频率（<c>:FREQ</c>）。</summary>
    Freq,

    /// <summary>相位（<c>:PHAS</c>）。</summary>
    Phase,

    /// <summary>幅度 Vpp（<c>:VOLT:UNIT VPP</c> + <c>:VOLT</c>）。</summary>
    Vpp,

    /// <summary>直流偏置（<c>:VOLT:OFFS</c>）。</summary>
    Offset,

    /// <summary>
    /// 高/低电平两个输入框。
    /// </summary>
    /// <remarks>
    /// 注意：高低电平**没有独立命令**。它们是 Vpp/偏置的派生镜像（<c>high = offs + vpp/2</c>），
    /// 由界面双向联动保证一致，真值最终由 <c>:VOLT</c> + <c>:VOLT:OFFS</c> 表达。
    /// 不用 <c>:VOLT:HIGH</c>/<c>:VOLT:LOW</c> 下发的原因见
    /// <see cref="DgCommandBuilder.BuildApplyCommands"/> 的 remarks。
    /// </remarks>
    HighLow,

    /// <summary>方波占空比（<c>:FUNC:SQU:DCYC</c>）。</summary>
    Duty,

    /// <summary>脉冲宽度（<c>:PULS:WIDT</c>）。</summary>
    PulseWidth,

    /// <summary>锯齿对称度（<c>:FUNC:RAMP:SYMM</c>）。</summary>
    Symmetry,

    /// <summary>脉冲上升沿（<c>:PULS:TRAN:LEAD</c>）。</summary>
    Lead,
}

/// <summary>
/// 信号发生器命令组装器（纯函数，无 IO、无界面依赖）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单独抽出来</b>：仪器现在离线（DG 走 USB VISA，<c>IsOpen=false</c>），
/// 任何新命令都无法实机验证。把"哪个波形发哪些命令"抽成纯函数后，
/// 可以用 <c>tools/GenCommandSelfTest</c> 离线断言完整命令序列，不依赖硬件。
/// </para>
/// <para>
/// <b>命令白名单（全部来自已实机验证的代码，禁止新增）</b>：
/// <list type="bullet">
///   <item><c>:SOUR1:FUNC &lt;SIN|SQU|RAMP|PULS|NOIS|DC&gt;</c> —— SignalGeneratorWindow.ApplyBasic_Click</item>
///   <item><c>:SOUR1:FREQ</c> / <c>:SOUR1:PHAS</c> / <c>:SOUR1:VOLT:UNIT VPP</c> /
///     <c>:SOUR1:VOLT</c> / <c>:SOUR1:VOLT:OFFS</c> —— DgController.SetSine（同一顺序）</item>
///   <item><c>:SOUR1:FUNC:SQU:DCYC</c> —— SignalGeneratorWindow.ApplyBasic_Click（方波分支）</item>
///   <item><c>:SOUR1:FUNC:RAMP:SYMM</c> —— 同上（锯齿分支）</item>
///   <item><c>:SOUR1:PULS:HOLD WIDTh</c> / <c>:SOUR1:PULS:WIDT</c> /
///     <c>:SOUR1:PULS:TRAN:LEAD</c> —— SignalGeneratorWindow.ApplyPulse_Click</item>
/// </list>
/// </para>
/// <para>
/// <b>脉冲联动坑（12-10 实机记录）</b>：DG 内部先写 <c>:PULS:WIDT</c> 再写 <c>:PULS:DCYC</c> 时，
/// 后者会用"占空比 × 周期"覆盖掉脉宽。本组装器对脉冲**只发 WIDT、永不发 DCYC**，
/// 并且显式写一条 <c>:PULS:HOLD WIDTh</c> 把"脉宽才是权威"钉死（该命令在
/// SignalGeneratorWindow 里也是先于 WIDT 发的那一条）。占空比在脉冲波形下由界面灰掉，
/// 调用方也拿不到非 null 的 <paramref name="dutyPct"/>，双保险。
/// </para>
/// </remarks>
public static class DgCommandBuilder
{
    /// <summary>波形关键字：正弦。</summary>
    public const string ShapeSin = "SIN";

    /// <summary>波形关键字：方波。</summary>
    public const string ShapeSquare = "SQU";

    /// <summary>波形关键字：锯齿（斜波）。</summary>
    public const string ShapeRamp = "RAMP";

    /// <summary>波形关键字：脉冲。</summary>
    public const string ShapePulse = "PULS";

    /// <summary>波形关键字：噪声。</summary>
    public const string ShapeNoise = "NOIS";

    /// <summary>波形关键字：直流。</summary>
    public const string ShapeDc = "DC";

    /// <summary>界面上可选的六种波形（顺序即下拉框顺序）。</summary>
    public static readonly IReadOnlyList<string> Shapes = new[]
    {
        ShapeSin, ShapeSquare, ShapeRamp, ShapePulse, ShapeNoise, ShapeDc,
    };

    /// <summary>
    /// 命令前缀（2026-12-15 起通道化：卡上可编辑 CH1/CH2，默认 CH1 与历史口径一致）。
    /// </summary>
    /// <remarks>
    /// CH2 命令集（:SOUR2:* / :OUTP2:STAT）已于 2026-12-15 真机验证与 CH1 完全同构：
    /// FUNC/FREQ/VOLT/VOLT:UNIT/VOLT:OFFS/PHAS/FUNC:SQU:DCYC/APPL:SIN 写入回读一致，
    /// OUTP2:STAT ON/OFF 有效，CH1 状态不受 CH2 写入影响（DG4102 网线 5555，旁路脚本实测）。
    /// </remarks>
    private static string P(int ch) => ":SOUR" + ch.ToString(CultureInfo.InvariantCulture);

    /// <summary>CH1 前缀（历史 const，供 tools/GenCommandSelfTest 等旧断言引用）。</summary>
    private const string P1 = ":SOUR1";

    /// <summary>最小幅度（与 <see cref="DgController.SetSine"/> 的下限一致）。</summary>
    public const double MinVpp = 0.001;

    /// <summary>最大幅度：直接复用 <see cref="DgController.MaxVpp"/>，不另立语义。</summary>
    public const double MaxVpp = DgController.MaxVpp;

    /// <summary>偏置/高低的绝对值上限（与主窗口 UI 钳位一致）。</summary>
    public const double MaxOffset = 5.0;

    /// <summary>占空比允许范围（%）。</summary>
    public const double MinDutyPct = 0.001;

    /// <summary>占空比允许范围（%）上限。</summary>
    public const double MaxDutyPct = 99.999;

    /// <summary>归一化波形关键字。</summary>
    /// <param name="shape">用户/界面给的关键字，可写全称（如 <c>SINusoid</c>、<c>PULSe</c>）。</param>
    /// <returns>六种规范关键字之一：SIN / SQU / RAMP / PULS / NOIS / DC。</returns>
    /// <exception cref="ArgumentException">关键字不属于已知六种波形。</exception>
    public static string NormalizeShape(string? shape)
    {
        if (TryNormalizeShape(shape, out var key)) return key;
        throw new ArgumentException($"未知波形关键字 \"{shape}\"（只支持 SIN/SQU/RAMP/PULS/NOIS/DC）", nameof(shape));
    }

    /// <summary>同 <see cref="NormalizeShape(string)"/>，但未知波形返回 false 而不抛异常。</summary>
    /// <remarks>
    /// 回读 <c>:FUNC?</c> 时仪器可能正处于本卡不支持的波形（HARMonic / USER / 任意波等），
    /// 那种情况要"照实说、不清空界面"，不能因为一个不认识的关键字就把回读整段打断。
    /// </remarks>
    /// <param name="shape">仪器或界面给的关键字。</param>
    /// <param name="key">规范化后的关键字（失败时为 <c>SIN</c>）。</param>
    /// <returns>是否识别。</returns>
    public static bool TryNormalizeShape(string? shape, out string key)
    {
        var s = (shape ?? string.Empty).Trim().ToUpperInvariant();
        key = ShapeSin;
        if (s.Length == 0) return false;

        if (s.StartsWith("SIN", StringComparison.Ordinal)) { key = ShapeSin; return true; }
        if (s.StartsWith("SQU", StringComparison.Ordinal)) { key = ShapeSquare; return true; }
        if (s.StartsWith("RAMP", StringComparison.Ordinal)) { key = ShapeRamp; return true; }
        if (s.StartsWith("PULS", StringComparison.Ordinal)) { key = ShapePulse; return true; }
        if (s.StartsWith("NOIS", StringComparison.Ordinal)) { key = ShapeNoise; return true; }
        if (s.Equals(ShapeDc, StringComparison.Ordinal)) { key = ShapeDc; return true; }
        return false;
    }

    /// <summary>
    /// 灰化矩阵（也是下发矩阵）：该参数在当前波形下是否有意义。
    /// </summary>
    /// <remarks>
    /// 逐项对照产品要求：方波只开放占空比、锯齿只开放对称度、脉冲只开放脉宽与上升沿，
    /// 三者的专属参数互斥；噪声没有频率/相位/偏置（噪声无相位与偏置语义），
    /// 直流只开放偏置（频率、相位、幅度、高低电平对 DC 都无意义）。
    /// </remarks>
    /// <param name="shape">波形关键字（可写全称）。</param>
    /// <param name="field">参数分组。</param>
    /// <returns>true = 该波形下有效（界面可编辑、下发时也会带上）。</returns>
    public static bool IsUsed(string shape, GenField field)
    {
        var k = NormalizeShape(shape);
        bool periodic = k is ShapeSin or ShapeSquare or ShapeRamp or ShapePulse;

        return field switch
        {
            GenField.Freq => periodic,
            GenField.Phase => periodic,
            GenField.Vpp => k != ShapeDc,
            GenField.Offset => k != ShapeNoise,
            GenField.HighLow => k != ShapeDc,
            GenField.Duty => k == ShapeSquare,
            GenField.PulseWidth => k == ShapePulse,
            GenField.Symmetry => k == ShapeRamp,
            GenField.Lead => k == ShapePulse,
            _ => false,
        };
    }

    /// <summary>
    /// 按波形组装一次「应用」要下发的全部命令（含钳位与 InvariantCulture 格式化）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>幅度口径 = SetSine 那一路</b>（<c>:VOLT:UNIT VPP</c> → <c>:VOLT</c> → <c>:VOLT:OFFS</c>），
    /// 不用 <c>:VOLT:HIGH</c>/<c>:VOLT:LOW</c>：<see cref="DgController.SetHighLow"/> 是给"只调电平"的
    /// 场景写的，它开头会先发 <c>:APPL:SIN</c> 把波形强制拉回正弦，套到方波/脉冲/锯齿上会毁掉波形；
    /// 而高低电平与 Vpp/偏置是同一个量的两种表达（界面双向联动保证一致），
    /// 由 Vpp+偏置下发得到的是**完全相同**的仪器状态，少两条命令、少两处出错机会。
    /// </para>
    /// <para>
    /// <b>高低电平参数的用途</b>：Vpp/偏置是权威口径；只有当调用方给不出可用 Vpp
    /// （NaN / ≤0，例如直流波形下 Vpp 被灰掉）但给了合法的高低电平时，才用
    /// <c>high − low</c> / <c>(high + low)/2</c> 反推幅度与偏置（SetHighLow 口径），
    /// 避免"幅度缺失就静默下发 0 V"。两者都不可用时抛异常，绝不下发 0 V 幅度。
    /// </para>
    /// <para>
    /// 灰掉的参数一律不发：传 null 或该波形 <see cref="IsUsed"/> 为 false，对应命令不会出现在结果里。
    /// </para>
    /// </remarks>
    /// <param name="shape">波形关键字。</param>
    /// <param name="freqHz">频率（Hz）。</param>
    /// <param name="phaseDeg">相位（度）。</param>
    /// <param name="vpp">幅度（Vpp）。</param>
    /// <param name="offsetV">直流偏置（V）。</param>
    /// <param name="highV">高电平（V），Vpp 不可用时才参与计算。</param>
    /// <param name="lowV">低电平（V），同上。</param>
    /// <param name="dutyPct">占空比（%），仅方波；null = 不下发。</param>
    /// <param name="pulseWidthS">脉宽（s），仅脉冲；null = 不下发。</param>
    /// <param name="symmetryPct">对称度（%），仅锯齿；null = 不下发。</param>
    /// <param name="leadS">上升沿（s），仅脉冲；null = 不下发。</param>
    /// <returns>按顺序下发的命令列表（不含换行，<see cref="DgController.Write"/> 自己补）。</returns>
    /// <exception cref="ArgumentException">
    /// 波形未知；或周期性波形下频率非正；或幅度既拿不到 Vpp 也拿不到合法高低电平。
    /// </exception>
    public static IReadOnlyList<string> BuildApplyCommands(
        string shape,
        double freqHz,
        double phaseDeg,
        double vpp,
        double offsetV,
        double highV,
        double lowV,
        double? dutyPct,
        double? pulseWidthS,
        double? symmetryPct,
        double? leadS,
        int ch = 1)
    {
        var k = NormalizeShape(shape);
        var p = P(ch);
        var cmds = new List<string>(10);

        // ---- 幅度 / 偏置：先定真值（钳位 + 互补校验），再决定发哪几条 ----
        // 只有该波形下"幅度有效"时才要求幅度存在；直流波形只发送偏置，不因缺 Vpp 报错。
        bool needAmp = IsUsed(k, GenField.Vpp);
        bool needOffs = IsUsed(k, GenField.Offset);

        double amp = double.NaN;
        double offs = double.NaN;

        if (needAmp)
        {
            bool ampUsable = double.IsFinite(vpp) && vpp > 0;
            bool pairUsable = double.IsFinite(highV) && double.IsFinite(lowV) && highV - lowV > 0;

            if (ampUsable)
            {
                amp = Clamp(vpp, MinVpp, MaxVpp);
                offs = offsetV;
            }
            else if (pairUsable)
            {
                // Vpp 不可用 → 退回"高低电平"口径反推（SetHighLow 的 high−low / 中点）。
                amp = Clamp(highV - lowV, MinVpp, MaxVpp);
                offs = (highV + lowV) / 2.0;
            }
            else
            {
                throw new ArgumentException("幅度缺失：Vpp 与高低电平都不可用，拒绝下发 0 V 幅度");
            }
        }

        if (needOffs)
        {
            if (double.IsNaN(offs)) offs = double.IsNaN(offsetV) ? 0 : offsetV;
            if (!double.IsFinite(offs) && !double.IsNaN(offs))
                throw new ArgumentException("偏置必须是有限数", nameof(offsetV));
            // 偏置上限随幅度收窄（B2 口径，与 MainWindow.ApplyDgOffsetRange 一致）；
            // 幅度无效时（直流）退化为 ±MaxOffset。
            double offsetLimit = needAmp ? Math.Max(MinVpp, MaxOffset - amp / 2.0) : MaxOffset;
            offs = Clamp(offs, -offsetLimit, offsetLimit);
        }

        if (double.IsNaN(phaseDeg)) phaseDeg = 0;
        if (!double.IsFinite(phaseDeg))
            throw new ArgumentException("相位必须是有限数", nameof(phaseDeg));

        // ---- 命令序列：顺序与 DgController.SetSine 一致 ----
        cmds.Add($"{p}:FUNC {k}");

        if (IsUsed(k, GenField.Freq))
        {
            if (double.IsNaN(freqHz) || freqHz <= 0)
                throw new ArgumentException($"{k} 波形的频率必须为正（当前 {freqHz:G6}）", nameof(freqHz));
            cmds.Add($"{p}:FREQ {Inv(freqHz)}");
        }

        if (IsUsed(k, GenField.Vpp))
        {
            cmds.Add($"{p}:VOLT:UNIT VPP");
            cmds.Add($"{p}:VOLT {Inv(amp)}");
        }
        if (IsUsed(k, GenField.Offset))
            cmds.Add($"{p}:VOLT:OFFS {Inv(offs)}");

        if (IsUsed(k, GenField.Phase))
            cmds.Add($"{p}:PHAS {Inv(phaseDeg)}");

        // ---- 波形专属参数：三者互斥 ----
        if (IsUsed(k, GenField.Duty) && dutyPct.HasValue)
            cmds.Add($"{p}:FUNC:SQU:DCYC {Inv(Clamp(dutyPct.Value, MinDutyPct, MaxDutyPct))}");

        if (IsUsed(k, GenField.Symmetry) && symmetryPct.HasValue)
            cmds.Add($"{p}:FUNC:RAMP:SYMM {Inv(Clamp(symmetryPct.Value, 0, 100))}");

        if (IsUsed(k, GenField.PulseWidth))
        {
            // 先把"脉宽优先"钉死，再写脉宽；全程不碰 :PULS:DCYC。
            cmds.Add($"{p}:PULS:HOLD WIDTh");
            if (pulseWidthS.HasValue)
                cmds.Add($"{p}:PULS:WIDT {Inv(Clamp(pulseWidthS.Value, 1e-9, 1e3))}");
            if (leadS.HasValue)
                cmds.Add($"{p}:PULS:TRAN:LEAD {Inv(Clamp(leadS.Value, 0, 1e3))}");
        }

        return cmds;
    }

    /// <summary>单条切波形命令（只切波形，不改其它参数）。</summary>
    /// <param name="shape">波形关键字。</param>
    /// <param name="ch">通道（1/2），默认 CH1。</param>
    /// <returns><c>:SOUR{ch}:FUNC &lt;shape&gt;</c>。</returns>
    public static string BuildFunctionCommand(string shape, int ch = 1) => $"{P(ch)}:FUNC {NormalizeShape(shape)}";

    /// <summary>回读命令：当前波形（CH1 口径的 const，供旧断言/工具引用）。</summary>
    public const string QueryFunction = P1 + ":FUNC?";

    /// <summary>回读命令：指定通道的当前波形。</summary>
    public static string QueryFunctionFor(int ch) => P(ch) + ":FUNC?";

    /// <summary>按参数分组给出回读命令；该波形下无效的参数返回 null。</summary>
    /// <param name="shape">波形关键字。</param>
    /// <param name="field">参数分组（只支持 Freq/Phase/Vpp/Offset/Duty/PulseWidth/Symmetry/Lead）。</param>
    /// <param name="ch">通道（1/2），默认 CH1。</param>
    /// <returns>查询命令，或 null（该波形下无此参数）。</returns>
    public static string? QueryCommandFor(string shape, GenField field, int ch = 1)
    {
        var k = NormalizeShape(shape);
        if (!IsUsed(k, field)) return null;

        var p = P(ch);
        return field switch
        {
            GenField.Freq => p + ":FREQ?",
            GenField.Phase => p + ":PHAS?",
            GenField.Vpp => p + ":VOLT?",
            GenField.Offset => p + ":VOLT:OFFS?",
            GenField.Duty => p + ":FUNC:SQU:DCYC?",
            GenField.Symmetry => p + ":FUNC:RAMP:SYMM?",
            GenField.PulseWidth => p + ":PULS:WIDT?",
            GenField.Lead => p + ":PULS:TRAN:LEAD?",
            _ => null,
        };
    }

    /// <summary>
    /// 数值格式化：定点、InvariantCulture。
    /// </summary>
    /// <remarks>
    /// 口径与 SignalGeneratorWindow.Inv 完全相同（<c>0.############</c>）：
    /// 不用 <c>G12</c> 是为了避免 1e-9 这类小值被格式化成 <c>1E-09</c>（指数写法某些仪器固件不接受），
    /// 用 InvariantCulture 是为了在逗号小数区域（de-DE）不会发出 <c>1,5</c> 这种致命格式。
    /// </remarks>
    /// <summary>数值格式化：定点、InvariantCulture；P1-3：非有限数（NaN/±Inf）直接拒绝，绝不格式化成命令。</summary>
    /// <param name="value">数值。</param>
    /// <returns>不带指数、用小数点分隔的字符串。</returns>
    /// <exception cref="ArgumentException">数值为 NaN 或 ±Infinity。</exception>
    public static string Inv(double value)
    {
        if (!double.IsFinite(value))
            throw new ArgumentException($"数值非法（{value}）：拒绝下发非有限数", nameof(value));
        return value.ToString("0.############", CultureInfo.InvariantCulture);
    }

    /// <summary>钳位；NaN 原样返回（表示"该参数未提供"由上层决定缺省），±Infinity 视为非法参数。</summary>
    private static double Clamp(double value, double min, double max)
    {
        if (double.IsNaN(value)) return value;
        if (double.IsInfinity(value))
            throw new ArgumentException("数值非法（Infinity）：拒绝下发非有限数", nameof(value));
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }

    // ---------------- 通道耦合（DG4000 编程手册 COUPling 子系统；2026-12-19 DG4102 真机逐条复核） ----------------
    // 复核结论（DG4102 fw 00.01.12）：
    //   :COUP? 返回 "FREQ:ON,PHASE:OFF,AMPL:OFF"；:COUP:FREQ/PHAS/AMPL ON|OFF 单项有效；
    //   耦合关系：f2 = f1 + FREQ:DEV；p2 = p1 + PHAS:DEV；V2 = V1 + AMPL:DEV（基准 CH1，写 CH1 即带动 CH2）。
    //   注意：:COUP ON/OFF 是「三项一起开/关」的总开关，会覆盖单项设置，所以下发单项时不发总开关；
    //   基准通道 :COUPling:CHANnel:BASE 的缩写 :CHAN 在该固件报 -113（不识别），必须写 CHANnel/CHANNEL。

    /// <summary>频率耦合差上限（Hz，手册 0 Hz–160 MHz）。</summary>
    public const double MaxCoupleFreqDev = 160e6;
    /// <summary>相位耦合差上限（°，手册 0°–360°）。</summary>
    public const double MaxCouplePhaseDev = 360.0;
    /// <summary>幅度耦合差上限（Vpp，手册 0–20 Vpp）。</summary>
    public const double MaxCoupleAmplDev = 20.0;

    /// <summary>钳位后的耦合状态（NaN 差值按 0；顺序：频率开/差、相位开/差、幅度开/差）。</summary>
    public static DgCouplingState NormalizeCoupling(bool freqOn, double freqDev, bool phasOn, double phasDev, bool amplOn, double amplDev)
    {
        double fd = double.IsNaN(freqDev) ? 0 : Clamp(freqDev, 0, MaxCoupleFreqDev);
        double pd = double.IsNaN(phasDev) ? 0 : Clamp(phasDev, 0, MaxCouplePhaseDev);
        double ad = double.IsNaN(amplDev) ? 0 : Clamp(amplDev, 0, MaxCoupleAmplDev);
        return new DgCouplingState(freqOn, fd, phasOn, pd, amplOn, ad);
    }

    /// <summary>
    /// 组装通道耦合命令序列：三差值先行、三开关在后（差值先就位再开耦合，避免先按旧差值把 CH2 拽过去一次）。
    /// 不包含总开关 :COUP ON/OFF（那会一次性覆盖三项）。
    /// </summary>
    public static IReadOnlyList<string> BuildCouplingCommands(bool freqOn, double freqDev, bool phasOn, double phasDev, bool amplOn, double amplDev)
    {
        var s = NormalizeCoupling(freqOn, freqDev, phasOn, phasDev, amplOn, amplDev);
        return new[]
        {
            ":COUP:FREQ:DEV " + Inv(s.FreqDev),
            ":COUP:PHAS:DEV " + Inv(s.PhasDev),
            ":COUP:AMPL:DEV " + Inv(s.AmplDev),
            ":COUP:FREQ " + (s.FreqOn ? "ON" : "OFF"),
            ":COUP:PHAS " + (s.PhasOn ? "ON" : "OFF"),
            ":COUP:AMPL " + (s.AmplOn ? "ON" : "OFF"),
        };
    }

    /// <summary>耦合基准通道命令（仅三项耦合全关时设备才接受；关键字必须写 CHANnel，缩写 CHAN 固件报 -113）。</summary>
    public static string BuildCouplingBaseCommand(int baseChannel) =>
        ":COUPling:CHANnel:BASE CH" + (baseChannel == 2 ? "2" : "1");

    /// <summary>解析 :COUP? / :COUPling:STATe? 回包（"FREQ:ON,PHASE:OFF,AMPL:OFF"）。</summary>
    public static bool TryParseCouplingSummary(string? raw, out bool freqOn, out bool phasOn, out bool amplOn)
    {
        freqOn = phasOn = amplOn = false;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        bool seenF = false, seenP = false, seenA = false;
        foreach (var part in raw.Trim().Trim('"')
                     .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int k = part.IndexOf(':');
            if (k <= 0) continue;
            string key = part[..k].Trim().ToUpperInvariant();
            string val = part[(k + 1)..].Trim().ToUpperInvariant();
            bool on = val == "ON" || val == "1";
            if (key.StartsWith("FREQ", StringComparison.Ordinal)) { freqOn = on; seenF = true; }
            else if (key.StartsWith("PHAS", StringComparison.Ordinal)) { phasOn = on; seenP = true; }
            else if (key.StartsWith("AMPL", StringComparison.Ordinal)) { amplOn = on; seenA = true; }
        }
        return seenF && seenP && seenA;
    }
}

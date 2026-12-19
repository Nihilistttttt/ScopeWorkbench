using System.Globalization;
using ScopeWorkbench.Services;

namespace GenCommandSelfTest;

/// <summary>
/// 信号发生器命令组装器的离线断言套件。
/// </summary>
/// <remarks>
/// <para>
/// 覆盖产品明确要求的两件事：<b>①</b> 灰化矩阵（哪个波形开放哪些参数）与
/// <b>②</b> 命令序列（灰掉的参数不许出现在下发列表里）。尤其盯住脉冲的
/// WIDT / DCYC 联动坑：脉冲波形下任何输入都不能让 <c>:PULS:DCYC</c> 出现。
/// </para>
/// <para>
/// 全部断言不依赖硬件：<see cref="DgCommandBuilder.BuildApplyCommands"/> 是纯函数。
/// </para>
/// </remarks>
internal static class Program
{
    private static int _pass;
    private static int _fail;
    private static readonly List<string> _failures = new();

    private static int Main()
    {
        // de-DE：小数点必须是 '.'，不能被区域设置改成 ','（实机踩过的坑）。
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        CultureInfo.CurrentUICulture = new CultureInfo("de-DE");

        RunShapeSequences();
        RunGreyMatrix();
        RunClamping();
        RunInvalids();
        RunReadbackCommands();
        RunCouplingCommands();

        Console.WriteLine();
        Console.WriteLine(new string('-', 60));
        if (_fail == 0)
        {
            Console.WriteLine($"全部通过（{_pass} 项）");
            return 0;
        }

        Console.WriteLine($"失败 {_fail} 项，通过 {_pass} 项：");
        foreach (var f in _failures) Console.WriteLine("  " + f);
        return 1;
    }

    // ---------------- 逐波形命令序列 ----------------

    private static void RunShapeSequences()
    {
        Console.WriteLine("=== 五种波形实际下发的命令序列 ===");

        // 正弦：基础六条，不带任何波形专属参数。
        ExpectSeq("SIN", "SIN",
            freq: 1000, phase: 30, vpp: 1.5, offs: 0.2,
            high: 0.95, low: -0.55,
            duty: 50, width: 0.0005, sym: 40, lead: 1e-9,
            new[]
            {
                ":SOUR1:FUNC SIN",
                ":SOUR1:FREQ 1000",
                ":SOUR1:VOLT:UNIT VPP",
                ":SOUR1:VOLT 1.5",
                ":SOUR1:VOLT:OFFS 0.2",
                ":SOUR1:PHAS 30",
            });

        // 方波：多一条 DCYC；不许出现 WIDT / SYMM（即使调用方传了值）。
        ExpectSeq("SQU", "方波",
            freq: 20000, phase: 0, vpp: 2, offs: 0,
            high: 1, low: -1,
            duty: 25, width: 0.0005, sym: 40, lead: 1e-9,
            new[]
            {
                ":SOUR1:FUNC SQU",
                ":SOUR1:FREQ 20000",
                ":SOUR1:VOLT:UNIT VPP",
                ":SOUR1:VOLT 2",
                ":SOUR1:VOLT:OFFS 0",
                ":SOUR1:PHAS 0",
                ":SOUR1:FUNC:SQU:DCYC 25",
            });

        // 锯齿：多一条 SYMM；不许出现 DCYC / WIDT。
        ExpectSeq("RAMP", "锯齿",
            freq: 500, phase: 0, vpp: 1, offs: 0.5,
            high: 1, low: 0,
            duty: 25, width: 0.0005, sym: 40, lead: 1e-9,
            new[]
            {
                ":SOUR1:FUNC RAMP",
                ":SOUR1:FREQ 500",
                ":SOUR1:VOLT:UNIT VPP",
                ":SOUR1:VOLT 1",
                ":SOUR1:VOLT:OFFS 0.5",
                ":SOUR1:PHAS 0",
                ":SOUR1:FUNC:RAMP:SYMM 40",
            });

        // 脉冲：WIDT + 上升沿，且**绝不**出现 :PULS:DCYC（哪怕调用方硬塞了 duty）。
        ExpectSeq("PULS", "脉冲",
            freq: 1000, phase: 0, vpp: 3, offs: 0,
            high: 1.5, low: -1.5,
            duty: 50, width: 0.0005, sym: 40, lead: 1e-9,
            new[]
            {
                ":SOUR1:FUNC PULS",
                ":SOUR1:FREQ 1000",
                ":SOUR1:VOLT:UNIT VPP",
                ":SOUR1:VOLT 3",
                ":SOUR1:VOLT:OFFS 0",
                ":SOUR1:PHAS 0",
                ":SOUR1:PULS:HOLD WIDTh",
                ":SOUR1:PULS:WIDT 0.0005",
                ":SOUR1:PULS:TRAN:LEAD 0.000000001",
            });

        // 直流：只发 FUNC + 偏置，频率/相位/幅度/高低全部不发。
        ExpectSeq("DC", "直流",
            freq: 1000, phase: 30, vpp: 2, offs: 1.5,
            high: 2, low: 0,
            duty: 50, width: 0.0005, sym: 40, lead: 1e-9,
            new[]
            {
                ":SOUR1:FUNC DC",
                ":SOUR1:VOLT:OFFS 1.5",
            });

        // 噪声：只发 FUNC + 幅度（噪声无相位/偏置语义）single。
        ExpectSeq("NOIS", "噪声",
            freq: 1000, phase: 30, vpp: 2, offs: 1.5,
            high: 2, low: 0,
            duty: 50, width: 0.0005, sym: 40, lead: 1e-9,
            new[]
            {
                ":SOUR1:FUNC NOIS",
                ":SOUR1:VOLT:UNIT VPP",
                ":SOUR1:VOLT 2",
            });

        Console.WriteLine();
    }

    private static void ExpectSeq(
        string shape, string label,
        double freq, double phase, double vpp, double offs, double high, double low,
        double? duty, double? width, double? sym, double? lead,
        string[] expected)
    {
        IReadOnlyList<string> got;
        try
        {
            got = DgCommandBuilder.BuildApplyCommands(shape, freq, phase, vpp, offs, high, low, duty, width, sym, lead);
        }
        catch (Exception ex)
        {
            Fail($"{label}({shape}) 组装抛异常: {ex.Message}");
            return;
        }

        Console.WriteLine($"  {label}({shape}) → " + string.Join(" | ", got));

        Check($"{label} 命令条数", expected.Length.ToString(), got.Count.ToString());
        int n = Math.Min(expected.Length, got.Count);
        for (int i = 0; i < n; i++)
            Check($"{label} 第{i + 1}条", expected[i], got[i]);

        // 三条铁律：脉冲不许有 DCYC；非方波不许有 DCYC；非锯齿不许有 SYMM。
        bool hasDcyc = got.Any(c => c.Contains("DCYC", StringComparison.Ordinal));
        bool hasWidt = got.Any(c => c.Contains("WIDT", StringComparison.Ordinal));
        bool hasSymm = got.Any(c => c.Contains("SYMM", StringComparison.Ordinal));

        Check($"{label} 是否发 DCYC", (shape == "SQU").ToString(), hasDcyc.ToString());
        Check($"{label} 是否发 WIDT", (shape == "PULS").ToString(), hasWidt.ToString());
        Check($"{label} 是否发 SYMM", (shape == "RAMP").ToString(), hasSymm.ToString());
    }

    // ---------------- 灰化矩阵 ----------------

    private static void RunGreyMatrix()
    {
        Console.WriteLine("=== 灰化矩阵 ===");

        // 行 = 参数，列 = SIN/SQU/RAMP/PULS/NOIS/DC（true = 该波形下有效）
        var table = new (GenField field, string name, bool[] on)[]
        {
            (GenField.Freq,       "频率  ", new[] { true,  true,  true,  true,  false, false }),
            (GenField.Phase,      "相位  ", new[] { true,  true,  true,  true,  false, false }),
            (GenField.Vpp,        "Vpp   ", new[] { true,  true,  true,  true,  true,  false }),
            (GenField.Offset,     "偏置  ", new[] { true,  true,  true,  true,  false, true  }),
            (GenField.HighLow,    "高/低 ", new[] { true,  true,  true,  true,  true,  false }),
            (GenField.Duty,       "占空比", new[] { false, true,  false, false, false, false }),
            (GenField.PulseWidth, "脉宽  ", new[] { false, false, false, true,  false, false }),
            (GenField.Symmetry,   "对称度", new[] { false, false, true,  false, false, false }),
            (GenField.Lead,       "上升沿", new[] { false, false, false, true,  false, false }),
        };

        var shapes = DgCommandBuilder.Shapes;
        Console.WriteLine("        " + string.Join(" ", shapes.Select(s => s.PadLeft(4))));
        foreach (var (field, name, on) in table)
        {
            var cells = new List<string>();
            for (int i = 0; i < shapes.Count; i++)
            {
                bool actual = DgCommandBuilder.IsUsed(shapes[i], field);
                cells.Add((actual ? "on" : "灰").PadLeft(4));
                Check($"矩阵 {field} @ {shapes[i]}", on[i].ToString(), actual.ToString());
            }
            Console.WriteLine($"  {name} " + string.Join(" ", cells));
        }
        Console.WriteLine();
    }

    // ---------------- 钳位 / 格式化 ----------------

    private static void RunClamping()
    {
        Console.WriteLine("=== 钳位与格式化 ===");

        // Vpp 超过 4 V → 夹到 4（用 DgController.MaxVpp 同一个常量）。
        var over = DgCommandBuilder.BuildApplyCommands("SIN", 1000, 0, 5.0, 0, 2.5, -2.5, null, null, null, null);
        Check("Vpp 5 V 被钳到 4", ":SOUR1:VOLT 4", Line(over, ":SOUR1:VOLT "));

        // 偏置上限随幅度收窄：Vpp=4 → ±3，传 4.9 应夹到 3。
        var offsClamp = DgCommandBuilder.BuildApplyCommands("SIN", 1000, 0, 4.0, 4.9, 2, -2, null, null, null, null);
        Check("Vpp=4 时偏置上限 3", ":SOUR1:VOLT:OFFS 3", Line(offsClamp, ":SOUR1:VOLT:OFFS "));

        // Vpp 太小 → 抬到 0.001。
        var under = DgCommandBuilder.BuildApplyCommands("SIN", 1000, 0, 1e-9, 0, 0.5, -0.5, null, null, null, null);
        Check("Vpp 1e-9 抬到 0.001", ":SOUR1:VOLT 0.001", Line(under, ":SOUR1:VOLT "));

        // 占空比越界夹取。
        var duty = DgCommandBuilder.BuildApplyCommands("SQU", 1000, 0, 1, 0, 0.5, -0.5, 150, null, null, null);
        Check("占空比 150% 夹到 99.999", ":SOUR1:FUNC:SQU:DCYC 99.999", Line(duty, ":SOUR1:FUNC:SQU:DCYC "));

        var dutyLow = DgCommandBuilder.BuildApplyCommands("SQU", 1000, 0, 1, 0, 0.5, -0.5, -5, null, null, null);
        Check("占空比 -5% 夹到 0.001", ":SOUR1:FUNC:SQU:DCYC 0.001", Line(dutyLow, ":SOUR1:FUNC:SQU:DCYC "));

        // 对称度越界夹取。
        var sym = DgCommandBuilder.BuildApplyCommands("RAMP", 1000, 0, 1, 0, 0.5, -0.5, null, null, 120, null);
        Check("对称度 120% 夹到 100", ":SOUR1:FUNC:RAMP:SYMM 100", Line(sym, ":SOUR1:FUNC:RAMP:SYMM "));

        // 小数格式：不能出现 ','（de-DE 区域下仍必须用小数点），也不能是科学计数法。
        var fmt = DgCommandBuilder.BuildApplyCommands("PULS", 1e6, 12.5, 1.25, 0.125, 0.75, -0.5, null, 1e-9, null, 2e-9);
        string widt = Line(fmt, ":SOUR1:PULS:WIDT ");
        string lead = Line(fmt, ":SOUR1:PULS:TRAN:LEAD ");
        Check("脉宽 1 ns 用定点", ":SOUR1:PULS:WIDT 0.000000001", widt);
        Check("上升沿 2 ns 用定点", ":SOUR1:PULS:TRAN:LEAD 0.000000002", lead);
        Check("频率 1 MHz 无逗号", ":SOUR1:FREQ 1000000", Line(fmt, ":SOUR1:FREQ "));
        Check("相位 12.5 用小数点", ":SOUR1:PHAS 12.5", Line(fmt, ":SOUR1:PHAS "));
        Check("无科学计数法", "0", Count(fmt, "E-").ToString());

        // 高低电平口径兜底：Vpp 缺失（NaN）时用 high−low / 中点反推。
        var fromPair = DgCommandBuilder.BuildApplyCommands("SIN", 1000, 0, double.NaN, 0, 1.5, -0.5, null, null, null, null);
        Check("Vpp 缺失→高−低=2", ":SOUR1:VOLT 2", Line(fromPair, ":SOUR1:VOLT "));
        Check("Vpp 缺失→中点=0.5", ":SOUR1:VOLT:OFFS 0.5", Line(fromPair, ":SOUR1:VOLT:OFFS "));

        Console.WriteLine();
    }

    // ---------------- 非法输入 ----------------

    private static void RunInvalids()
    {
        Console.WriteLine("=== 非法输入必须抛异常（不静默下发） ===");

        ExpectThrow("未知波形", () =>
            DgCommandBuilder.BuildApplyCommands("TRIANGLE", 1000, 0, 1, 0, 0.5, -0.5, null, null, null, null));

        ExpectThrow("正弦频率 0", () =>
            DgCommandBuilder.BuildApplyCommands("SIN", 0, 0, 1, 0, 0.5, -0.5, null, null, null, null));

        ExpectThrow("幅度全缺失", () =>
            DgCommandBuilder.BuildApplyCommands("SIN", 1000, 0, double.NaN, 0, double.NaN, double.NaN, null, null, null, null));

        // 直流没有 Vpp 也不该抛（它本来就不发幅度）。
        ExpectNoThrow("直流缺 Vpp 不抛", () =>
            DgCommandBuilder.BuildApplyCommands("DC", double.NaN, double.NaN, double.NaN, 2.0, double.NaN, double.NaN, null, null, null, null));

        Console.WriteLine();
    }

    // ---------------- 回读命令 ----------------

    private static void RunReadbackCommands()
    {
        Console.WriteLine("=== 回读命令按波形收敛 ===");

        Check("SIN 回读厚度", "4", new[] { GenField.Freq, GenField.Phase, GenField.Vpp, GenField.Offset }
            .Count(f => DgCommandBuilder.QueryCommandFor("SIN", f) != null).ToString());
        Check("PULS 有 WIDT 查询", ":SOUR1:PULS:WIDT?", DgCommandBuilder.QueryCommandFor("PULS", GenField.PulseWidth) ?? "(null)");
        Check("SIN 无 WIDT 查询", "(null)", DgCommandBuilder.QueryCommandFor("SIN", GenField.PulseWidth) ?? "(null)");
        Check("DC 无 FREQ 查询", "(null)", DgCommandBuilder.QueryCommandFor("DC", GenField.Freq) ?? "(null)");
        Check("SQU 有 DCYC 查询", ":SOUR1:FUNC:SQU:DCYC?", DgCommandBuilder.QueryCommandFor("SQU", GenField.Duty) ?? "(null)");
        Check("RAMP 有 SYMM 查询", ":SOUR1:FUNC:RAMP:SYMM?", DgCommandBuilder.QueryCommandFor("RAMP", GenField.Symmetry) ?? "(null)");
        Check("波形查询", ":SOUR1:FUNC?", DgCommandBuilder.QueryFunction);

        // ---------------- 双通道（2026-12-15）：ch=2 前缀 ----------------
        Console.WriteLine("=== 双通道前缀 ===");
        var ch2 = DgCommandBuilder.BuildApplyCommands("SIN", 2000, 0, 0.5, 0, 0.25, -0.25,
            null, null, null, null, ch: 2);
        Check("CH2 FUNC 前缀", ":SOUR2:FUNC SIN", Line(ch2, ":SOUR2:FUNC"));
        Check("CH2 FREQ", ":SOUR2:FREQ 2000", Line(ch2, ":SOUR2:FREQ"));
        Check("CH2 不含 CH1 前缀", "0", Count(ch2, ":SOUR1:").ToString());
        Check("CH2 波形查询", ":SOUR2:FUNC?", DgCommandBuilder.QueryFunctionFor(2));
        Check("CH2 DCYC 查询", ":SOUR2:FUNC:SQU:DCYC?", DgCommandBuilder.QueryCommandFor("SQU", GenField.Duty, 2) ?? "(null)");
        Check("默认通道仍是 CH1", ":SOUR1:FUNC SQU", DgCommandBuilder.BuildFunctionCommand("SQU"));

        Console.WriteLine();
    }

    // ---------------- 断言基础设施 ----------------

    private static string Line(IReadOnlyList<string> cmds, string prefix)
        => cmds.FirstOrDefault(c => c.StartsWith(prefix, StringComparison.Ordinal)) ?? "(缺失)";

    private static int Count(IReadOnlyList<string> cmds, string token)
        => cmds.Count(c => c.Contains(token, StringComparison.Ordinal));

    private static void ExpectThrow(string what, Action body)
    {
        try
        {
            body();
            Fail($"{what} 应当抛异常但没抛");
        }
        catch (ArgumentException)
        {
            Pass($"{what} 抛 ArgumentException");
        }
        catch (Exception ex)
        {
            Fail($"{what} 抛了非 ArgumentException: {ex.GetType().Name}");
        }
    }

    // ---------------- 通道耦合（12-19 真机复核） ----------------

    private static void RunCouplingCommands()
    {
        Console.WriteLine("=== 通道耦合命令（真机复核：差值先行、开关在后；总开关不混入） ===");
        var cfg = DgCommandBuilder.BuildCouplingCommands(true, 100, true, 180.6, false, 0);
        Check("耦合序列 6 条", "6", cfg.Count.ToString());
        Check("耦合 1/6 频率差", ":COUP:FREQ:DEV 100", cfg[0]);
        Check("耦合 2/6 相位差(de-DE 小数点)", ":COUP:PHAS:DEV 180.6", cfg[1]);
        Check("耦合 3/6 幅度差", ":COUP:AMPL:DEV 0", cfg[2]);
        Check("耦合 4/6 频率开", ":COUP:FREQ ON", cfg[3]);
        Check("耦合 5/6 相位开", ":COUP:PHAS ON", cfg[4]);
        Check("耦合 6/6 幅度关", ":COUP:AMPL OFF", cfg[5]);
        Check("耦合不混入总开关", "false", cfg.Any(x => x == ":COUP ON" || x == ":COUP OFF").ToString().ToLowerInvariant());
        var cl = DgCommandBuilder.NormalizeCoupling(true, -5, true, 400, true, 99);
        Check("频差负值钳位 0", "0", DgCommandBuilder.Inv(cl.FreqDev));
        Check("相差钳位 360", "360", DgCommandBuilder.Inv(cl.PhasDev));
        Check("幅差钳位 20", "20", DgCommandBuilder.Inv(cl.AmplDev));
        var nan = DgCommandBuilder.NormalizeCoupling(true, double.NaN, false, double.NaN, false, double.NaN);
        Check("NaN 差值按 0", "0|0|0", $"{DgCommandBuilder.Inv(nan.FreqDev)}|{DgCommandBuilder.Inv(nan.PhasDev)}|{DgCommandBuilder.Inv(nan.AmplDev)}");
        Check("解析 :COUP? 全开", "True|True|True", ParseCoupling("FREQ:ON,PHASE:ON,AMPL:ON"));
        Check("解析 :COUP? 混合", "True|True|False", ParseCoupling("FREQ:ON,PHASE:ON,AMPL:OFF"));
        Check("解析带引号", "False|False|True", ParseCoupling("\"FREQ:OFF,PHASE:OFF,AMPL:ON\""));
        Check("解析非法串返回 false", "False", DgCommandBuilder.TryParseCouplingSummary("bogus", out _, out _, out _).ToString());
        Check("基准通道命令用 CHANnel（CHAN 固件 -113）", ":COUPling:CHANnel:BASE CH2", DgCommandBuilder.BuildCouplingBaseCommand(2));
        Check("基准通道 CH1", ":COUPling:CHANnel:BASE CH1", DgCommandBuilder.BuildCouplingBaseCommand(1));
    }

    private static string ParseCoupling(string raw)
    {
        bool ok = DgCommandBuilder.TryParseCouplingSummary(raw, out bool f, out bool p, out bool a);
        return ok ? $"{f}|{p}|{a}" : "ERR";
    }

    private static void ExpectNoThrow(string what, Action body)
    {
        try
        {
            body();
            Pass($"{what}");
        }
        catch (Exception ex)
        {
            Fail($"{what} 抛异常: {ex.Message}");
        }
    }

    private static void Check(string what, string expected, string actual)
    {
        if (string.Equals(expected, actual, StringComparison.Ordinal)) Pass(what);
        else Fail($"{what}：期望 [{expected}] 实际 [{actual}]");
    }

    private static void Pass(string what)
    {
        _pass++;
        Console.WriteLine($"PASS  {what}");
    }

    private static void Fail(string what)
    {
        _fail++;
        _failures.Add(what);
        Console.WriteLine($"FAIL  {what}");
    }
}

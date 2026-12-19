using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ScopeWorkbench.Analysis;
using ScopeWorkbench.Services;

namespace AuditFixSelfTest;

/// <summary>JsonFileStore 测试用的小配置对象。</summary>
public sealed class SampleConfig
{
    public string Name { get; set; } = "";
    public int Value { get; set; }
}

/// <summary>
/// 审计修复项的硬件无关断言套件（P0-1/P0-2/P0-4、P1-2/P1-3/P1-4/P1-5/P1-6 等）。
/// </summary>
/// <remarks>
/// <para>
/// 全程不连接真实仪器、不启动 WPF：持久化用临时目录、HTTP 用 127.0.0.1 随机端口的原始
/// TCP 请求、分析器/格式化器直接调纯函数。整个套件在 de-DE（逗号小数）区域下运行，
/// 任何漏用 InvariantCulture 的格式化都会在这里暴露。
/// </para>
/// </remarks>
internal static class Program
{
    private static int _pass;
    private static readonly List<string> _failures = new();

    private static async Task<int> Main()
    {
        // de-DE：逗号作小数点，暴露所有未指定 InvariantCulture 的格式化。
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        CultureInfo.CurrentUICulture = new CultureInfo("de-DE");

        RunJsonFileStore();
        RunDgCommandBuilderFinite();
        RunDgControllerParseAndValidation();
        RunLiveFollowCore();
        RunWaveCsv();
        RunCyclePeakAnalyzer();
        RunCalibrationCore();
        RunSingleChannelCalibrationCore();
        RunSpdController();
        RunPresetProfileNormalize();
        RunCalibrationCoupleAdapter();
        RunSaveStateMachine();
        RunSaveErrorArtifacts();
        RunScpiBlocklist();
        RunConnectionFailures();
        await RunRemoteServerAsync();

        Console.WriteLine();
        Console.WriteLine(new string('-', 60));
        if (_failures.Count == 0)
        {
            Console.WriteLine($"全部通过（{_pass} 项）");
            return 0;
        }

        Console.WriteLine($"失败 {_failures.Count} 项，通过 {_pass} 项：");
        foreach (var f in _failures) Console.WriteLine("  " + f);
        return 1;
    }

    // ---------------- 断言辅助 ----------------

    private static void Check(bool condition, string name, string? detail = null)
    {
        if (condition)
        {
            _pass++;
            Console.WriteLine("PASS  " + name);
            return;
        }
        var line = detail == null ? name : $"{name} :: {detail}";
        _failures.Add(line);
        Console.WriteLine("FAIL  " + line);
    }

    private static void Throws<T>(Action action, string name) where T : Exception
    {
        try
        {
            action();
            Check(false, name, "未抛异常");
        }
        catch (T)
        {
            Check(true, name);
        }
        catch (Exception ex)
        {
            Check(false, name, $"抛了 {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string TempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"swb-auditfix-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---------------- P0-4 JsonFileStore ----------------

    private static void RunJsonFileStore()
    {
        Console.WriteLine("=== JsonFileStore 读错误语义与写保护（P0-4） ===");
        var dir = TempDir("json");
        try
        {
            var notices = new List<string>();
            JsonFileStore.Notice = notices.Add;   // 同时会把此前排队的告警 flush 出来

            // 1) Missing 与 Loaded 的区分
            var pMissing = Path.Combine(dir, "missing.json");
            var rMissing = JsonFileStore.Load<SampleConfig>(pMissing);
            Check(rMissing.Status == JsonLoadStatus.Missing && rMissing.Value == null && !rMissing.IsFailure,
                "文件不存在 → Missing（不算读取失败）");
            Check(!JsonFileStore.IsWriteProtected(pMissing), "Missing 不进入写保护");

            var pOk = Path.Combine(dir, "ok.json");
            Check(JsonFileStore.Save(pOk, new SampleConfig { Name = "a", Value = 1 }), "首次保存成功");
            var rOk = JsonFileStore.Load<SampleConfig>(pOk);
            Check(rOk.Status == JsonLoadStatus.Loaded && rOk.Value?.Name == "a" && rOk.Value?.Value == 1,
                "保存后可读回");

            // 2) 第二次保存生成 .bak，旧值保留，不留 .tmp
            Check(JsonFileStore.Save(pOk, new SampleConfig { Name = "b", Value = 2 }), "第二次保存成功");
            Check(File.Exists(pOk + JsonFileStore.BackupSuffix), "第二次保存保留 .bak");
            Check(File.Exists(pOk + JsonFileStore.BackupSuffix)
                  && File.ReadAllText(pOk + JsonFileStore.BackupSuffix).Contains("\"a\"", StringComparison.Ordinal),
                ".bak 内容是上一版");
            Check(!File.Exists(pOk + ".tmp"), "保存后不遗留 .tmp");
            Check(JsonFileStore.Load<SampleConfig>(pOk).Value?.Name == "b", "新值已生效");

            // 3) 损坏文件：归档成 .bad-*、原路径受写保护、拒绝写回
            var pCorrupt = Path.Combine(dir, "corrupt.json");
            File.WriteAllText(pCorrupt, "{ not-json");
            var rCorrupt = JsonFileStore.Load<SampleConfig>(pCorrupt);
            Check(rCorrupt.Status == JsonLoadStatus.Corrupt && rCorrupt.IsFailure && rCorrupt.Value == null,
                "坏 JSON → Corrupt");
            Check(rCorrupt.QuarantinePath != null
                  && rCorrupt.QuarantinePath.StartsWith(pCorrupt + JsonFileStore.BadSuffix, StringComparison.Ordinal)
                  && File.Exists(rCorrupt.QuarantinePath),
                "坏文件改名为 .bad-*");
            Check(!File.Exists(pCorrupt), "原路径不再保留坏文件");
            Check(JsonFileStore.IsWriteProtected(pCorrupt), "损坏路径进入写保护");
            Check(!JsonFileStore.Save(pCorrupt, new SampleConfig { Name = "default", Value = 0 }),
                "写保护期间 Save 被拒绝");
            Check(!File.Exists(pCorrupt), "写保护期间不会用默认值重建原文件");
            Check(notices.Any(n => n.Contains("损坏", StringComparison.Ordinal)), "损坏告警经 Notice 发出");

            // 4) 字面量 null 也按损坏归档
            var pNull = Path.Combine(dir, "null.json");
            File.WriteAllText(pNull, "null");
            Check(JsonFileStore.Load<SampleConfig>(pNull).Status == JsonLoadStatus.Corrupt, "字面 null → Corrupt");

            // 5) 读取失败（被独占占用）→ IoError：不改名、不覆盖、写保护
            var pLocked = Path.Combine(dir, "locked.json");
            File.WriteAllText(pLocked, "{\"Name\":\"orig\",\"Value\":7}");
            using (var fs = new FileStream(pLocked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var rLocked = JsonFileStore.Load<SampleConfig>(pLocked);
                Check(rLocked.Status == JsonLoadStatus.IoError && rLocked.IsFailure,
                    "文件被独占占用 → IoError（不是 Missing）");
                Check(File.Exists(pLocked), "读取失败不改名原文件");
                Check(JsonFileStore.IsWriteProtected(pLocked), "IoError 进入写保护");
                Check(!JsonFileStore.Save(pLocked, new SampleConfig { Name = "default", Value = 0 }),
                    "IoError 后 Save 被拒绝（不覆盖原文件）");
            }

            // 6) 解除占用后恢复读取并解除写保护
            var rRecovered = JsonFileStore.Load<SampleConfig>(pLocked);
            Check(rRecovered.Status == JsonLoadStatus.Loaded && rRecovered.Value?.Name == "orig",
                "解除占用后恢复 Loaded");
            Check(!JsonFileStore.IsWriteProtected(pLocked), "成功读取后解除写保护");
            Check(JsonFileStore.Save(pLocked, new SampleConfig { Name = "new", Value = 8 }),
                "解除保护后可以保存");

            // 7) P0-4 收尾：损坏 + 可解析 .bak → 自动恢复为备份内容（而不是退回默认值）
            var pBak = Path.Combine(dir, "recover.json");
            Check(JsonFileStore.Save(pBak, new SampleConfig { Name = "v1", Value = 1 }), "恢复用例：首次保存 v1");
            Check(JsonFileStore.Save(pBak, new SampleConfig { Name = "v2", Value = 2 }), "恢复用例：再次保存 v2（.bak=v1）");
            File.WriteAllText(pBak, "{ broken");
            var rBak = JsonFileStore.Load<SampleConfig>(pBak);
            Check(rBak.Status == JsonLoadStatus.Loaded && rBak.RecoveredFromBackup
                  && rBak.Value?.Name == "v1" && rBak.Value?.Value == 1,
                "损坏 + 有效 .bak → Loaded 且值为 .bak 内容（v1）", rBak.Message);
            Check(rBak.QuarantinePath != null && File.Exists(rBak.QuarantinePath)
                  && rBak.QuarantinePath.StartsWith(pBak + JsonFileStore.BadSuffix, StringComparison.Ordinal),
                "自动恢复时坏文件仍归档为 .bad-*");
            Check(File.Exists(pBak) && File.ReadAllText(pBak).Contains("\"v1\"", StringComparison.Ordinal),
                "自动恢复后原路径写回备份内容");
            Check(!JsonFileStore.IsWriteProtected(pBak), "自动恢复后解除写保护");
            Check(JsonFileStore.Save(pBak, new SampleConfig { Name = "v3", Value = 3 })
                  && JsonFileStore.Load<SampleConfig>(pBak).Value?.Name == "v3",
                "自动恢复后可继续正常保存（v3）");
            Check(notices.Any(n => n.Contains("自动恢复", StringComparison.Ordinal)), "自动恢复经 Notice 通知用户");
            Check(!File.Exists(pBak + ".restore.tmp"), "自动恢复不遗留 .restore.tmp");

            // 8) 损坏 + .bak 也损坏 → 仍 Corrupt、写保护、提示人工恢复
            var pBothBad = Path.Combine(dir, "bothbad.json");
            File.WriteAllText(pBothBad, "{ broken");
            File.WriteAllText(pBothBad + JsonFileStore.BackupSuffix, "{ also broken");
            var rBothBad = JsonFileStore.Load<SampleConfig>(pBothBad);
            Check(rBothBad.Status == JsonLoadStatus.Corrupt && rBothBad.IsFailure && !rBothBad.RecoveredFromBackup,
                "损坏 + 坏 .bak → Corrupt（不自动恢复）");
            Check(JsonFileStore.IsWriteProtected(pBothBad) && !File.Exists(pBothBad),
                "坏备份时不重建原路径且保持写保护");
            Check(rBothBad.Message != null && rBothBad.Message.Contains("人工恢复", StringComparison.Ordinal),
                "无可用备份时给出人工恢复指引", rBothBad.Message);

            JsonFileStore.Notice = null;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ---------------- P1-3 DgCommandBuilder 非有限数 ----------------

    private static void RunDgCommandBuilderFinite()
    {
        Console.WriteLine("=== DgCommandBuilder 非有限数防护（P1-3） ===");

        static IReadOnlyList<string> Cmds(string shape, double freq, double phase, double vpp, double offs,
            double hi, double lo, double? duty = null, double? width = null, double? sym = null, double? lead = null)
            => DgCommandBuilder.BuildApplyCommands(shape, freq, phase, vpp, offs, hi, lo, duty, width, sym, lead);

        Throws<ArgumentException>(() => DgCommandBuilder.Inv(double.NaN), "Inv(NaN) 抛 ArgumentException");
        Throws<ArgumentException>(() => DgCommandBuilder.Inv(double.PositiveInfinity), "Inv(+Inf) 抛 ArgumentException");
        Throws<ArgumentException>(() => DgCommandBuilder.Inv(double.NegativeInfinity), "Inv(-Inf) 抛 ArgumentException");
        Check(DgCommandBuilder.Inv(1.5) == "1.5", "Inv(1.5) 在 de-DE 下仍是 1.5");

        Throws<ArgumentException>(() => Cmds(DgCommandBuilder.ShapeSquare, 1000, 0, 1, 0, 0.5, -0.5, duty: double.NaN),
            "方波 DCYC=NaN 抛异常");
        Throws<ArgumentException>(() => Cmds(DgCommandBuilder.ShapeSquare, 1000, 0, 1, 0, 0.5, -0.5, duty: double.PositiveInfinity),
            "方波 DCYC=+Inf 抛异常");
        Throws<ArgumentException>(() => Cmds(DgCommandBuilder.ShapeRamp, 1000, 0, 1, 0, 0.5, -0.5, sym: double.NaN),
            "锯齿 SYMM=NaN 抛异常");
        Throws<ArgumentException>(() => Cmds(DgCommandBuilder.ShapePulse, 1000, 0, 1, 0, 0.5, -0.5, width: double.NaN),
            "脉冲 WIDT=NaN 抛异常");
        Throws<ArgumentException>(() => Cmds(DgCommandBuilder.ShapePulse, 1000, 0, 1, 0, 0.5, -0.5, width: double.PositiveInfinity),
            "脉冲 WIDT=+Inf 抛异常");
        Throws<ArgumentException>(() => Cmds(DgCommandBuilder.ShapePulse, 1000, 0, 1, 0, 0.5, -0.5, lead: double.NaN),
            "脉冲 LEAD=NaN 抛异常");
        Throws<ArgumentException>(() => Cmds(DgCommandBuilder.ShapeSin, double.NaN, 0, 1, 0, 0.5, -0.5),
            "正弦 FREQ=NaN 抛异常");
        Throws<ArgumentException>(() => Cmds(DgCommandBuilder.ShapeSin, 1000, double.PositiveInfinity, 1, 0, 0.5, -0.5),
            "相位=+Inf 抛异常");
        Throws<ArgumentException>(() => Cmds(DgCommandBuilder.ShapeSin, 1000, 0, 1, double.PositiveInfinity, 0.5, -0.5),
            "偏置=+Inf 抛异常");
        Throws<ArgumentException>(() => Cmds(DgCommandBuilder.ShapeSin, 1000, 0, double.NaN, 0, double.NaN, double.NaN),
            "Vpp/高低电平全为 NaN 时拒绝下发");

        var ok = Cmds(DgCommandBuilder.ShapeSquare, 1000, 0, 1, 0, 0.5, -0.5, duty: 25);
        Check(ok.Any(l => l.EndsWith("DCYC 25", StringComparison.Ordinal)), "合法方波仍正常下发 DCYC 25");
        Check(!ok.Any(l => l.Contains("NaN", StringComparison.OrdinalIgnoreCase)), "合法命令里不出现 NaN");
    }

    // ---------------- P1-4 DgController 解析与校验 ----------------

    private static void RunDgControllerParseAndValidation()
    {
        Console.WriteLine("=== DgController 回读解析与参数校验（P1-4） ===");

        Check(DgController.Parse("1.5", "FREQ") == 1.5, "Parse(\"1.5\") 在 de-DE 下按 Invariant 解析");
        Check(DgController.Parse(" \"12\" ", "VOLT") == 12, "Parse 能去引号/空白");
        Throws<InvalidDataException>(() => DgController.Parse("NaN", "FREQ"), "Parse(NaN) 抛 InvalidDataException");
        Throws<InvalidDataException>(() => DgController.Parse("INF", "FREQ"), "Parse(INF) 抛 InvalidDataException");
        Throws<InvalidDataException>(() => DgController.Parse("abc", "FREQ"), "Parse(abc) 抛 InvalidDataException");
        Throws<InvalidDataException>(() => DgController.Parse("", "FREQ"), "Parse(空) 抛 InvalidDataException");

        using var dg = new DgController();
        Throws<ArgumentException>(() => dg.SetSine(double.NaN, 1, 0), "SetSine 频率 NaN 拒绝");
        Throws<ArgumentException>(() => dg.SetSine(1000, 1, double.PositiveInfinity), "SetSine 偏置 +Inf 拒绝");
        Throws<ArgumentException>(() => dg.SetSine(1000, 1, 0, double.NaN), "SetSine 相位 NaN 拒绝");
        Throws<ArgumentOutOfRangeException>(() => dg.SetSine(1000, 10, 0), "SetSine 幅度超上限拒绝");
        Throws<ArgumentException>(() => dg.SetHighLow(1, 1), "SetHighLow 高≤低 拒绝");
        Throws<ArgumentException>(() => dg.SetHighLow(1, double.NaN), "SetHighLow 电平 NaN 拒绝");
        Throws<ArgumentException>(() => dg.SetHighLow(double.NaN, 0), "SetHighLow 高电平 NaN 拒绝");
        Throws<ArgumentOutOfRangeException>(() => dg.SetOutput(true, 3), "SetOutput 通道 3 拒绝");
        Throws<ArgumentOutOfRangeException>(() => dg.SetOutput(true, 0), "SetOutput 通道 0 拒绝");
        Throws<ArgumentOutOfRangeException>(() => dg.ReadAll(3), "ReadAll 通道 3 拒绝");
        Throws<ArgumentNullException>(() => dg.WriteSequence(null!), "WriteSequence(null) 拒绝");
        Throws<InvalidOperationException>(() => dg.WriteSequence(new[] { ":SOUR1:FUNC SIN" }),
            "未连接时 WriteSequence 抛未连接");
    }

    // ---------------- 实机同步（信号源 / 电源）纯比较逻辑 ----------------

    private static void RunLiveFollowCore()
    {
        Console.WriteLine("=== 实机同步：信号源 DgLiveFollow / 电源 PowerLiveFollow ===");

        // ---- DgLiveFollow.NearlyEqual ----
        Check(DgLiveFollow.NearlyEqual(10, 10), "NearlyEqual：同值相等");
        Check(DgLiveFollow.NearlyEqual(10, 10.0005), "NearlyEqual：0.005% 偏差视为相同");
        Check(!DgLiveFollow.NearlyEqual(10, 10.002), "NearlyEqual：0.02% 偏差视为变化");
        Check(DgLiveFollow.NearlyEqual(1.0, 1.00005), "NearlyEqual：1V 的 0.005% 抖动视为相同");
        Check(!DgLiveFollow.NearlyEqual(1.0, 1.0002), "NearlyEqual：1V 的 0.02% 视为变化");
        Check(DgLiveFollow.NearlyEqual(0, 5e-10), "NearlyEqual：0 附近 5e-10 视为相同（绝对下限）");
        Check(!DgLiveFollow.NearlyEqual(0, 1e-6), "NearlyEqual：0 附近 1e-6 视为变化");
        Check(!DgLiveFollow.NearlyEqual(0, 0.0001), "NearlyEqual：偏置 0 → 0.1mV 判为变化");
        Check(DgLiveFollow.NearlyEqual(double.NaN, double.NaN), "NearlyEqual：NaN 与 NaN 视为相同（未知不参与比较）");
        Check(!DgLiveFollow.NearlyEqual(double.NaN, 1), "NearlyEqual：NaN 与数值视为变化");

        // ---- DgLiveFollow.NormalizeFunc ----
        Check(DgLiveFollow.NormalizeFunc(" \"sin\" ") == "SIN", "NormalizeFunc：去空白引号并转大写");
        Check(DgLiveFollow.NormalizeFunc("SQU") == "SQU", "NormalizeFunc：原样大写令牌");
        Check(DgLiveFollow.NormalizeFunc(null) == "" && DgLiveFollow.NormalizeFunc("  ") == "", "NormalizeFunc：空/空白 → 空（未知）");

        // ---- SameReading ----
        var r0 = new DgReading(1000, 1.0, 0.0, 0.0, false, 0.5, -0.5, "SIN");
        Check(DgLiveFollow.SameReading(r0, r0 with { Func = "sin" }), "SameReading：波形令牌大小写不敏感 → 相同");
        Check(DgLiveFollow.SameReading(r0, r0 with { Freq = 1000.02 }), "SameReading：频率 0.02Hz（2e-5）抖动 → 相同");
        Check(!DgLiveFollow.SameReading(r0, r0 with { Freq = 1001 }), "SameReading：频率 1000 → 1001 → 变化");
        Check(!DgLiveFollow.SameReading(r0, r0 with { Vpp = 1.001 }), "SameReading：幅度 1 → 1.001 → 变化");
        Check(!DgLiveFollow.SameReading(r0, r0 with { Offset = 0.0001 }), "SameReading：偏置 0 → 0.1mV → 变化");
        Check(DgLiveFollow.SameReading(r0, r0 with { Offset = 1e-10 }), "SameReading：偏置 1e-10 噪声 → 相同");
        Check(!DgLiveFollow.SameReading(r0, r0 with { Phase = 1 }), "SameReading：相位 0 → 1° → 变化");
        Check(!DgLiveFollow.SameReading(r0, r0 with { Output = true }), "SameReading：输出 OFF → ON → 变化");
        Check(!DgLiveFollow.SameReading(r0, r0 with { Func = "SQU" }), "SameReading：波形 SIN → SQU → 变化");
        Check(DgLiveFollow.SameReading(r0 with { Func = "" }, r0), "SameReading：波形令牌未知（空）不参与比较 → 相同");
        Check(DgLiveFollow.SameReading(r0 with { Func = "" }, r0 with { Func = "" }), "SameReading：双方未知 → 相同");

        // ---- DescribeChange ----
        var r1 = new DgReading(20, 2.0, 0.5, 90, true, 1.5, -0.5, "SQU");
        Check(DgLiveFollow.DescribeChange(r0, r1) ==
              "波形 SIN → SQU，频率 1000 → 20 Hz，幅度 1 → 2 Vpp，偏置 0 → 0.5 V，相位 0 → 90 °，输出 OFF → ON",
              "DescribeChange：六项变化按固定顺序/Invariant 格式输出（de-DE 下仍为小数点）",
              DgLiveFollow.DescribeChange(r0, r1));
        Check(DgLiveFollow.DescribeChange(r0, r0) == "无变化", "DescribeChange：无变化返回「无变化」");
        Check(DgLiveFollow.DescribeChange(r0 with { Func = "" }, r0) == "无变化", "DescribeChange：旧波形未知时不写波形段");
        Check(DgLiveFollow.DescribeChange(r0, r0 with { Freq = 10, Output = true }) == "频率 1000 → 10 Hz，输出 OFF → ON",
              "DescribeChange：只写实际变化的项", DgLiveFollow.DescribeChange(r0, r0 with { Freq = 10, Output = true }));

        // ---- FormatStatus（与手动读取同格式） ----
        Check(DgLiveFollow.FormatStatus(2, new DgReading(1000, 1.5, 0.25, 0, true, 1.0, 0.0, "SIN")) ==
              "CH2 F=1000 Hz, Vpp=1.5, Offset=0.25, Phase=0°, Output=ON", "FormatStatus：CH2 文案与手动读取一致");
        Check(DgLiveFollow.FormatStatus(1, r0) ==
              "CH1 F=1000 Hz, Vpp=1, Offset=0, Phase=0°, Output=OFF", "FormatStatus：CH1 文案与手动读取一致");

        // ---- PowerLiveFollow ----
        var p0 = new PowerReading(15.00, 0.20, 15.00, 0.20, 0x0C,
            "0.00", "0.00", "0.00", "0.00", "0.00", "0.00");
        Check(PowerLiveFollow.SameSetting(15.00, 15.004), "SameSetting：差 0.004 视为相同（容差 0.004）");
        Check(!PowerLiveFollow.SameSetting(15.00, 15.01), "SameSetting：步进 0.01 视为变化");
        Check(!PowerLiveFollow.SameSetting(0.20, 0.21), "SameSetting：电流 0.20 → 0.21 视为变化");
        Check(PowerLiveFollow.SameSetting(double.NaN, 15) && PowerLiveFollow.SameSetting(15, double.NaN),
            "SameSetting：NaN（未知）不参与比较 → 相同");

        Check(PowerLiveFollow.TrackOf(0x0C) == 1, "TrackOf：0x0C → 串联(1)");
        Check(PowerLiveFollow.TrackOf(0x08) == 2, "TrackOf：0x08 → 并联(2)");
        Check(PowerLiveFollow.TrackOf(0x04) == 0, "TrackOf：0x04 → 分开(0)");
        Check(PowerLiveFollow.TrackOf(0x14) == 0, "TrackOf：0x14（CH1 输出 ON + 分开）→ 分开(0)");
        Check(PowerLiveFollow.TrackOf(0x00) == null && PowerLiveFollow.TrackOf(null) == null, "TrackOf：未知位型/寄存器未知 → null");
        Check(PowerLiveFollow.OutOn(0x1C, 1) == true && PowerLiveFollow.OutOn(0x1C, 2) == false, "OutOn：0x1C → CH1 ON / CH2 OFF");
        Check(PowerLiveFollow.OutOn(0x2C, 1) == false && PowerLiveFollow.OutOn(0x2C, 2) == true, "OutOn：0x2C → CH1 OFF / CH2 ON");
        Check(PowerLiveFollow.OutOn(null, 1) == null, "OutOn：寄存器未知 → null");
        Check(PowerLiveFollow.TrackName(0) == "分开" && PowerLiveFollow.TrackName(1) == "串联" && PowerLiveFollow.TrackName(2) == "并联",
            "TrackName：0/1/2 → 分开/串联/并联");

        Check(PowerLiveFollow.SameState(p0, p0 with { V1Set = 15.004 }), "SameState：设定微小抖动 → 相同");
        Check(!PowerLiveFollow.SameState(p0, p0 with { V1Set = 15.01 }), "SameState：CH1 电压 15 → 15.01 → 变化");
        Check(!PowerLiveFollow.SameState(p0, p0 with { I2Set = 0.21 }), "SameState：CH2 电流 0.20 → 0.21 → 变化");
        Check(!PowerLiveFollow.SameState(p0, p0 with { Stat = 0x1C }), "SameState：输出状态位变化 → 变化");
        Check(!PowerLiveFollow.SameState(p0, p0 with { Stat = 0x08 }), "SameState：跟踪模式变化 → 变化");
        Check(PowerLiveFollow.SameState(p0, p0 with { V1Set = double.NaN }), "SameState：设定未知(NaN) 不参与比较 → 相同");
        Check(PowerLiveFollow.SameState(p0, p0 with { Stat = null }), "SameState：寄存器未知(null) 不参与比较 → 相同");
        Check(PowerLiveFollow.SameState(p0, p0 with { V1Meas = "12.34" }), "SameState：只看设定/状态，实测值波动不算状态变化");

        var p1 = new PowerReading(18.00, 0.20, 15.00, 0.20, 0x08,
            "18.00", "0.10", "1.80", "0.00", "0.00", "0.00");
        Check(PowerLiveFollow.DescribeChange(p0, p1) == "模式 串联 → 并联，CH1 电压 15 → 18 V",
            "DescribeChange：只写模式与 CH1 电压变化（Invariant 格式）", PowerLiveFollow.DescribeChange(p0, p1));
        Check(PowerLiveFollow.DescribeChange(p0, p0 with { Stat = 0x1C, I1Set = 0.5, V2Set = 16, I2Set = 0.3 }) ==
              "CH1 输出 OFF → ON，CH1 电流 0.2 → 0.5 A，CH2 电压 15 → 16 V，CH2 电流 0.2 → 0.3 A",
              "DescribeChange：输出 + 电流/电压变化按固定顺序输出",
              PowerLiveFollow.DescribeChange(p0, p0 with { Stat = 0x1C, I1Set = 0.5, V2Set = 16, I2Set = 0.3 }));
        Check(PowerLiveFollow.DescribeChange(p0, p0) == "无变化", "DescribeChange：无变化返回「无变化」");
        Check(PowerLiveFollow.DescribeChange(p0, p0 with { Stat = null, V1Meas = "9.99" }) == "无变化",
            "DescribeChange：寄存器未知 + 实测变化 → 不算设定/状态变化");
        Check(PowerLiveFollow.FormatMeas(p1) == "CH1 18.00V 0.10A 1.80W   CH2 0.00V 0.00A 0.00W",
            "FormatMeas：实测行格式与「刷新」一致", PowerLiveFollow.FormatMeas(p1));
    }

    // ---------------- P1-2 WaveCsv ----------------

    private static void RunWaveCsv()
    {
        Console.WriteLine("=== WaveCsv 完整性校验（P1-2） ===");
        var dir = TempDir("csv");
        try
        {
            WaveCsvData? Parse(string content, string name)
            {
                var p = Path.Combine(dir, name);
                File.WriteAllText(p, content);
                return WaveCsv.Parse(p);
            }

            var ok = Parse("time_s,ch1_v,ch2_v\r\n0,1.0,2.0\r\n0.001,3.0,4.0\r\n0.002,5.0,6.0\r\n", "ok.csv");
            Check(ok != null && ok.Times.Length == 3 && ok.Channels.Count == 2 && ok.Channels[0].Name == "CH1",
                "合法 CSV 正常解析");
            Check(ok != null && ok.Times[2] == 0.002 && ok.Channels[1].Volts[1] == 4.0, "数值按 Invariant 解析正确");

            var blank = Parse("\r\n\r\n \r\ntime_s,ch1_v\r\n0,1\r\n0.001,2\r\n", "blank.csv");
            Check(blank != null && blank.Times.Length == 2, "列头前有空行仍能解析");

            Check(Parse("time_s,ch1_v\r\n0,1\r\n0.001\r\n", "trunc.csv") == null, "缺列行 → 整文件判损坏");
            Check(Parse("time_s,ch1_v\r\n0,1\r\n0.001,NaN\r\n", "nan.csv") == null, "NaN 值 → 判损坏");
            Check(Parse("time_s,ch1_v\r\n0,1\r\n0.001,Infinity\r\n", "inf.csv") == null, "Infinity 值 → 判损坏");
            Check(Parse("time_s,ch1_v\r\n0,1\r\n0.002,2\r\n0.001,3\r\n", "back.csv") == null, "时间回退 → 判损坏");
            Check(Parse("time_s,ch1_v\r\n0,1\r\n0.001,2\r\n0.001,3\r\n", "dup.csv") == null, "时间重复 → 判损坏");
            Check(Parse("time_s,ch1_v\r\n0,1\r\n0.001,-2.5e-3\r\n", "sci.csv") != null, "科学计数法可解析");
            Check(Parse("time_s,ch1_v\r\n", "headeronly.csv") == null, "只有列头 → 判损坏");
            Check(Parse("", "empty.csv") == null, "空文件 → 判损坏");
            Check(Parse("foo,bar\r\n0,1\r\n", "nohdr.csv") == null, "缺时间/通道列 → null");
            Check(WaveCsv.Parse(Path.Combine(dir, "no-such-file.csv")) == null, "文件不存在 → null");

            var csvPath = Path.Combine(dir, "meta.csv");
            File.WriteAllText(csvPath, "time_s,ch1_v\r\n0,1\r\n0.001,2\r\n");
            File.WriteAllText(Path.ChangeExtension(csvPath, ".json"),
                "{\"timebase_s_per_div\":\"0.05\",\"scale_v_per_div\":\"5E-06\"}");
            var meta = WaveCsv.Parse(csvPath);
            Check(meta != null && meta.SecPerDiv == 0.05 && meta.ScaleVPerDiv == 5e-6, "同名 json 读取时基/挡位");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    // ---------------- P1-2 CyclePeakAnalyzer ----------------

    private static void RunCyclePeakAnalyzer()
    {
        Console.WriteLine("=== CyclePeakAnalyzer 完整周期与输入校验（P1-2） ===");
        const double period = 0.001;   // f = 1000 Hz
        const int samplesPerPeriod = 100;

        static double[] Times(int n)
        {
            var t = new double[n];
            for (int i = 0; i < n; i++) t[i] = i * (period / samplesPerPeriod);
            return t;
        }
        static double[] Volts(int n)
        {
            var t = Times(n);
            var v = new double[n];
            for (int i = 0; i < n; i++) v[i] = 1.0 + 0.8 * Math.Sin(2 * Math.PI * 1000 * t[i]);
            return v;
        }

        // 3 个完整周期 + 0.4 周期尾巴：过零点在 0/100/200/300（索引），过零起点登记在 1/101/201/301，
        // 能配对的完整周期只有 [1,101) [101,201) [201,301) 共 3 段；[301, 末尾) 无下一个过零点，不得计入。
        const int n3 = 3 * samplesPerPeriod + 40;
        var r3 = CyclePeakAnalyzer.Analyze(Times(n3), Volts(n3), 90);
        Check(r3.Success, "3 周期+尾巴 分析成功", r3.Error);
        Check(r3.Peaks.Count == 3, $"末尾不完整周期不计入（期望 3，实际 {r3.Peaks.Count}）");
        Check(r3.Peaks.All(p => p.PeakTime < 0.003), "峰值只落在 3 个完整周期内");
        Check(Math.Abs(r3.FrequencyHz - 1000) < 10, $"频率≈1000Hz（实际 {r3.FrequencyHz:G6}）");

        // 5 个完整周期 + 尾巴 → 5 个峰值
        const int n5 = 5 * samplesPerPeriod + 40;
        var r5 = CyclePeakAnalyzer.Analyze(Times(n5), Volts(n5), 100);
        Check(r5.Success && r5.Peaks.Count == 5, $"5 周期+尾巴 → 5 个峰值（实际 {r5.Peaks.Count}）");
        bool ascending = true;
        for (int i = 1; i < r5.Peaks.Count; i++)
            if (r5.Peaks[i].PeakTime <= r5.Peaks[i - 1].PeakTime) ascending = false;
        Check(ascending, "峰值时刻严格递增");

        // 统计量与逐周期峰值自洽
        double mean = r5.Peaks.Average(p => p.PeakVolts);
        double min = r5.Peaks.Min(p => p.PeakVolts);
        double max = r5.Peaks.Max(p => p.PeakVolts);
        double std = Math.Sqrt(r5.Peaks.Sum(p => (p.PeakVolts - mean) * (p.PeakVolts - mean)) / r5.Peaks.Count);
        Check(Math.Abs(r5.Mean - mean) < 1e-12 && Math.Abs(r5.Min - min) < 1e-12
              && Math.Abs(r5.Max - max) < 1e-12 && Math.Abs(r5.Std - std) < 1e-12,
            "Mean/Min/Max/Std 与逐周期峰值自洽");

        // 输入校验
        var tDup = Times(n3);
        tDup[150] = tDup[149];
        Check(!CyclePeakAnalyzer.Analyze(tDup, Volts(n3), 90).Success, "时间重复 → 失败");
        var tBack = Times(n3);
        tBack[150] = tBack[149] - 1e-4;
        Check(!CyclePeakAnalyzer.Analyze(tBack, Volts(n3), 90).Success, "时间回退 → 失败");
        var vNan = Volts(n3);
        vNan[10] = double.NaN;
        Check(!CyclePeakAnalyzer.Analyze(Times(n3), vNan, 90).Success, "电压 NaN → 失败");
        var vInf = Volts(n3);
        vInf[10] = double.PositiveInfinity;
        Check(!CyclePeakAnalyzer.Analyze(Times(n3), vInf, 90).Success, "电压 Infinity → 失败");
        Check(!CyclePeakAnalyzer.Analyze(Times(10), Volts(10), 90).Success, "点数 <10 → 失败");
        Check(!CyclePeakAnalyzer.Analyze(new double[5], new double[4], 90).Success, "长度不一致 → 失败");
        Check(!CyclePeakAnalyzer.Analyze(null, Volts(20), 90).Success, "null 输入 → 失败");
        var flat = new double[50];
        for (int i = 0; i < flat.Length; i++) flat[i] = 2.0;
        Check(!CyclePeakAnalyzer.Analyze(Times(50), flat, 90).Success, "常数波形（无交流分量）→ 失败");
    }

    // ---------------- P0-6 / P1-6 SpdController ----------------

    private static void RunSpdController()
    {
        Console.WriteLine("=== SpdController 格式化/范围/解析（P0-6/P1-6） ===");

        Check(SpdController.FormatVoltageCommand(1, 1.5) == "CH1:VOLT 1.5", "de-DE 下电压命令仍用小数点");
        Check(SpdController.FormatCurrentCommand(2, 0.25) == "CH2:CURR 0.25", "de-DE 下电流命令仍用小数点");
        Check(SpdController.FormatVoltageCommand(3, 5) == "CH3:VOLT 5", "CH3 电压上限 5V 合法");
        Check(SpdController.FormatCurrentCommand(1, 6) == "CH1:CURR 6", "CH1 电流上限 6A 合法");
        Check(SpdController.FormatCurrentCommand(3, 3) == "CH3:CURR 3", "CH3 电流上限 3A 合法");

        Throws<ArgumentOutOfRangeException>(() => SpdController.FormatVoltageCommand(0, 1), "电压通道 0 拒绝");
        Throws<ArgumentOutOfRangeException>(() => SpdController.FormatVoltageCommand(4, 1), "电压通道 4 拒绝");
        Throws<ArgumentOutOfRangeException>(() => SpdController.FormatVoltageCommand(1, -0.1), "电压负数拒绝");
        Throws<ArgumentOutOfRangeException>(() => SpdController.FormatVoltageCommand(1, 64.001), "CH1/2 电压超 64V 拒绝");
        Throws<ArgumentOutOfRangeException>(() => SpdController.FormatVoltageCommand(3, 5.001), "CH3 电压超 5V 拒绝");
        Throws<ArgumentOutOfRangeException>(() => SpdController.FormatVoltageCommand(1, double.NaN), "电压 NaN 拒绝");
        Throws<ArgumentOutOfRangeException>(() => SpdController.FormatVoltageCommand(1, double.PositiveInfinity), "电压 +Inf 拒绝");
        Throws<ArgumentOutOfRangeException>(() => SpdController.FormatCurrentCommand(3, 3.01), "CH3 电流超 3A 拒绝");
        Throws<ArgumentOutOfRangeException>(() => SpdController.FormatCurrentCommand(1, 6.01), "CH1 电流超 6A 拒绝");
        Throws<ArgumentOutOfRangeException>(() => SpdController.FormatCurrentCommand(2, double.NaN), "电流 NaN 拒绝");

        using (var spd = new SpdController())
        {
            Throws<ArgumentOutOfRangeException>(() => spd.SetVoltage(4, 1), "SetVoltage 非法通道在写设备前拒绝");
            Throws<ArgumentOutOfRangeException>(() => spd.SetVoltage(1, 100), "SetVoltage 越界在写设备前拒绝");
            Throws<ArgumentOutOfRangeException>(() => spd.SetCurrent(3, 10), "SetCurrent CH3 越界在写设备前拒绝");
            Throws<ArgumentOutOfRangeException>(() => spd.QueryVoltageSetting(3 + 1), "QueryVoltageSetting 非法通道拒绝");
        }

        Check(SpdController.TryParseSetting("1.5", out var v1) && v1 == 1.5, "TryParseSetting 接受 1.5");
        Check(SpdController.TryParseSetting(" 2.25 ", out var v2) && v2 == 2.25, "TryParseSetting 容忍空白");
        Check(!SpdController.TryParseSetting("1,5", out _), "TryParseSetting 拒绝逗号小数 1,5");
        Check(!SpdController.TryParseSetting("NaN", out _), "TryParseSetting 拒绝 NaN");
        Check(!SpdController.TryParseSetting("INF", out _), "TryParseSetting 拒绝 INF");
        Check(!SpdController.TryParseSetting("", out _), "TryParseSetting 拒绝空串");
        Check(!SpdController.TryParseSetting(null, out _), "TryParseSetting 拒绝 null");

        // 真机实测：CH2 设定回读必须用前缀式 CH2:VOLT?（后缀式 VOLT? CH2 会忽略通道返回当前通道值）
        Check(SpdController.FormatVoltageQuery(1) == "CH1:VOLT?", "回读命令：CH1:VOLT?");
        Check(SpdController.FormatVoltageQuery(2) == "CH2:VOLT?", "回读命令：CH2:VOLT?（前缀式）");
        Check(SpdController.FormatCurrentQuery(2) == "CH2:CURR?", "回读命令：CH2:CURR?（前缀式）");
        Check(SpdController.FormatCurrentQuery(3) == "CH3:CURR?", "回读命令：CH3:CURR?");
        Throws<ArgumentOutOfRangeException>(() => SpdController.FormatVoltageQuery(0), "回读命令：非法通道拒绝");

        // 真机实测：本机固件 SYST:ERR? 返回 "0  No Error"（两个空格），手册示例是 "0,No error"
        Check(SpdController.TryParseErrorCode("0  No Error", out var ec0) && ec0 == 0, "错误码解析：真机格式 \"0  No Error\"");
        Check(SpdController.TryParseErrorCode("3  Command keywords were not recognized", out var ec3) && ec3 == 3,
            "错误码解析：真机格式 \"3  Command keywords...\"");
        Check(SpdController.TryParseErrorCode("0,No error", out var ecComma) && ecComma == 0, "错误码解析：手册格式 \"0,No error\"");
        Check(SpdController.TryParseErrorCode("-113,Undefined header", out var ecNeg) && ecNeg == -113, "错误码解析：负错误码");
        Check(!SpdController.TryParseErrorCode("0x10", out _), "错误码解析：拒绝 0x10 误判");
        Check(!SpdController.TryParseErrorCode("abc", out _), "错误码解析：拒绝非数字");
        Check(!SpdController.TryParseErrorCode("", out _) && !SpdController.TryParseErrorCode(null, out _), "错误码解析：拒绝空/null");
    }

    // ---------------- P2-3 (B2) PresetProfile 空值规范化 ----------------

    private static void RunPresetProfileNormalize()
    {
        Console.WriteLine("=== PresetProfile 空值规范化（P2-3 B2） ===");

        var p = JsonSerializer.Deserialize<PresetProfile>(
            "{\"Name\":\"n\",\"Channels\":null,\"MathRows\":null,\"Measures\":null}")!;
        Check(p.Channels == null && p.Measures == null && p.MathRows == null,
            "JSON 显式 null 反序列化后列表为 null（前提成立）");
        p.Normalize();
        Check(p.Channels != null && p.Channels.Count == 0
              && p.Measures != null && p.Measures.Count == 0
              && p.MathRows != null && p.MathRows.Count == 0,
            "Normalize() 把 null 列表归一为空列表");
        Check(p.NormalizedChannels().Count == 4, "Normalize 后 NormalizedChannels 仍补足 4 通道");

        var cloned = p.Clone();
        Check(cloned.Channels != null && cloned.Measures != null && cloned.MathRows != null,
            "Clone() 结果列表非 null");

        var mem = new PresetProfile { Channels = null!, Measures = null!, MathRows = null! };
        var clonedMem = mem.Clone();
        Check(clonedMem.Channels != null && clonedMem.Measures != null && clonedMem.MathRows != null
              && clonedMem.NormalizedMeasures().Count == 0,
            "Clone() 对内存中的 null 列表也做规范化");
    }

    // ---------------- 双通道耦合校准适配（12-19） ----------------

    private static void RunCalibrationCoupleAdapter()
    {
        Console.WriteLine("=== 双通道耦合校准适配（12-19） ===");
        Check(CalibrationAdapter.ModeToken(CalibrationMode.Couple) == "couple", "couple 模式记号");
        Check(CalibrationAdapter.ModeLabel(CalibrationMode.Couple) == "双通道耦合", "couple 模式名");
        Check(CalibrationAdapter.EffectiveArmRatio(CalibrationMode.Couple, 1.0) == CalibrationAdapter.CircuitPerArmRatio,
            "couple 每臂系数固定 0.5（差分对两臂各 0.5×标称）");
        Check(CalibrationAdapter.NormalizeTargetChannel(CalibrationMode.Couple, 2) == 2
              && CalibrationAdapter.NormalizeTargetChannel(CalibrationMode.Couple, 5) == 1,
            "couple 记录通道夹到 1/2（DG↔示波器直通对应）");
        Check(CalibrationAdapter.TryParseMode("couple", out var m1) && m1 == CalibrationMode.Couple, "解析 couple");
        Check(CalibrationAdapter.TryParseMode("耦合", out var m2) && m2 == CalibrationMode.Couple, "解析 耦合");
        Check(CalibrationAdapter.TryParseMode("diff", out var m3) && m3 == CalibrationMode.Differential, "解析 diff 不受影响");
        Check(CalibrationAdapter.TryParseMode("single", out var m4) && m4 == CalibrationMode.Single, "解析 single 不受影响");
    }

    // ---------------- 保存链：入口状态机 / 失败说明文件 / SCPI 黑名单（12-19 M1） ----------------

    private static void RunSaveStateMachine()
    {
        Console.WriteLine("=== 保存链入口状态机（12-19 M1） ===");
        Check(SaveEntryPlanner.Plan("STOP") == SaveEntryPlanner.ReadDirect, "STOP → 直接读取");
        Check(SaveEntryPlanner.Plan("TD") == SaveEntryPlanner.SingleThenStop,
            "TD → 单次归一（12-18 09:54 崩溃场景：TD 曾被放行直接进 RAW）");
        Check(SaveEntryPlanner.Plan("WAIT") == SaveEntryPlanner.SingleThenStop, "WAIT → 单次归一");
        Check(SaveEntryPlanner.Plan("AUTO") == SaveEntryPlanner.SingleThenStop, "AUTO → 单次归一");
        Check(SaveEntryPlanner.Plan("") == SaveEntryPlanner.SingleThenStop, "空/未知状态 → 单次归一");
        Check(SaveEntryPlanner.Plan("stop ") == SaveEntryPlanner.ReadDirect, "大小写/空白容错（:TRIG:STAT? 返回形式）");
    }

    private static void RunSaveErrorArtifacts()
    {
        Console.WriteLine("=== CSV 失败降级说明文件（12-19 M1） ===");
        var txt = SaveDiagnostics.BuildErrorText(
            new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Local),
            new InvalidOperationException("RAW 读取内存波形要求示波器处于 STOP 状态（当前触发状态 WAIT）"),
            123456);
        Check(txt.Contains("仅截图"), "说明文件标明已降级为仅截图");
        Check(txt.Contains("InvalidOperationException"), "说明文件含异常类型");
        Check(txt.Contains("STOP 状态（当前触发状态 WAIT）"), "说明文件含原始异常消息");
        Check(txt.Contains("2026-12-19 12:00:00.000"), "时间用 InvariantCulture（de-DE 区域下不漂移）");
        Check(txt.Contains("123456"), "说明文件含截图字节数");
    }

    private static void RunScpiBlocklist()
    {
        Console.WriteLine("=== /scpi 写命令黑名单（12-19 M1，手册 2-75 / 2-157） ===");
        Check(HookGuard.IsForbiddenScpi("*RST"), "*RST 恢复出厂 → 拦");
        Check(HookGuard.IsForbiddenScpi(":SYSTem:LOCKed ON"), ":SYSTem:LOCKed 全写 → 拦");
        Check(HookGuard.IsForbiddenScpi(":SYST:LOCK ON"), ":SYST:LOCK 缩写 → 拦");
        Check(HookGuard.IsForbiddenScpi(":syst:lock on"), "小写 → 拦");
        Check(!HookGuard.IsForbiddenScpi(":MEASure:SETup:MAX 99"), "测量门限写命令 → 放行");
        Check(!HookGuard.IsForbiddenScpi(":TRIG:STAT?"), "查询 → 放行");
        Check(!HookGuard.IsForbiddenScpi(":CHANnel1:SCALe 0.17"), "普通挡位写 → 放行");
        Check(!HookGuard.IsForbiddenScpi(""), "空命令 → 放行（调用方已另行校验）");
        // [12-19 审计修复] 组合/换行注入绕过：SCPI 允许 `;` 拼接多条命令，必须按子命令逐条判定。
        Check(HookGuard.IsForbiddenScpi(":CHAN1:SCAL 1;*RST"), "分号拼接 *RST → 拦");
        Check(HookGuard.IsForbiddenScpi(":CHAN1:SCAL 1;:SYST:LOCK ON"), "分号拼接 :SYST:LOCK → 拦");
        Check(HookGuard.IsForbiddenScpi(":CHAN1:SCAL 1 ; :syst:locked 1"), "分号拼接（带空格/小写）→ 拦");
        Check(HookGuard.IsForbiddenScpi(":CHAN1:SCAL 1\n*RST"), "换行注入 → 拦");
        Check(HookGuard.IsForbiddenScpi(":CHAN1:SCAL 1\r\n:SYST:LOCK ON"), "CRLF 注入 → 拦");
        Check(!HookGuard.IsForbiddenScpi(":CHAN1:SCAL 1;:CHAN2:SCAL 1"), "合法多条普通命令用分号拼接 → 放行");
        Check(!HookGuard.IsForbiddenScpi("*IDN?"), "*IDN? 查询 → 放行");
    }

    // ---------------- 连接失败路径：异常类型与资源回收 ----------------

    // ---------------- 自动校准核心（分析 / 规划 / 校准表 / 档位计算） ----------------

    private static (double[] times, double[] ch1, double[] ch2) SynthDiff(
        double freqHz, double vpp1, double vpp2, double mean1 = 0, double mean2 = 0,
        double phaseErrDeg = 0, double freqActual = double.NaN, int n = 1000, double cycles = 3.0)
    {
        if (double.IsNaN(freqActual)) freqActual = freqHz;
        var t = new double[n];
        var a = new double[n];
        var b = new double[n];
        double span = cycles / Math.Max(freqHz, 1e-9);
        double phase2 = Math.PI + phaseErrDeg * Math.PI / 180.0; // 理想反相 180°
        for (int i = 0; i < n; i++)
        {
            t[i] = span * i / n;
            double ph = 2 * Math.PI * freqActual * t[i];
            a[i] = mean1 + vpp1 / 2 * Math.Sin(ph);
            b[i] = mean2 + vpp2 / 2 * Math.Sin(ph + phase2);
        }
        return (t, a, b);
    }

    private static void RunCalibrationCore()
    {
        Console.WriteLine("=== 自动校准核心：分析器 / 规划器 / 校准表 / 档位计算 ===");

        // ---- 分析器：理想差分正弦 ----
        var (t, a, b) = SynthDiff(1000, 1.0, 1.0);
        var m = CalibrationAnalyzer.Analyze(t, a, b, 1.0, 1000);
        Check(m.Success && Math.Abs(m.Ch1Vpp - 1.0) < 0.005 && Math.Abs(m.Ch2Vpp - 1.0) < 0.005,
            "分析器：理想 CH1/CH2 Vpp ≈ 标称", $"ch1={m.Ch1Vpp:G6} ch2={m.Ch2Vpp:G6}");
        Check(Math.Abs(m.Ch1Mean) < 1e-6 && Math.Abs(m.Ch2Mean) < 1e-6, "分析器：理想直流均值为 0");
        Check(Math.Abs(m.PhaseDiffDeg - 180) < 0.1 && m.PhaseErrorDeg < 0.1,
            "分析器：理想反相 180°", $"phase={m.PhaseDiffDeg:G6} err={m.PhaseErrorDeg:G6}");
        Check(Math.Abs(m.MeasuredFrequencyHz - 1000) < 2, "分析器：过零法测得频率 ≈ 1000 Hz", $"f={m.MeasuredFrequencyHz:G6}");
        Check(m.Score < 0.25 && m.Pass, "分析器：理想波形评分接近 0 且达标", $"score={m.Score:G4}");

        // ---- 分析器：幅度误差 / 不平衡 ----
        var (t2, a2, b2) = SynthDiff(1000, 1.04, 0.98);
        var m2 = CalibrationAnalyzer.Analyze(t2, a2, b2, 1.0, 1000);
        Check(m2.Success && Math.Abs(m2.VppErrorCh1Rel - 0.04) < 0.004 && Math.Abs(m2.VppErrorCh2Rel + 0.02) < 0.004,
            "分析器：幅度相对误差 (Vpp−标称)/标称", $"e1={m2.VppErrorCh1Rel:G4} e2={m2.VppErrorCh2Rel:G4}");
        Check(Math.Abs(m2.ImbalanceRel - 0.06) < 0.005 && !m2.Pass && m2.NormVpp > 1,
            "分析器：不平衡与未达标判定", $"imb={m2.ImbalanceRel:G4} normVpp={m2.NormVpp:G4}");

        // ---- 分析器：直流偏置 / 相位 / 频率 ----
        var (t3, a3, b3) = SynthDiff(1000, 1.0, 1.0, mean1: 0.03, mean2: -0.03);
        var m3 = CalibrationAnalyzer.Analyze(t3, a3, b3, 1.0, 1000);
        Check(Math.Abs(m3.Ch1Mean - 0.03) < 0.002 && Math.Abs(m3.OffsetErrorV - 0.03) < 0.002,
            "分析器：直流均值与偏置误差", $"m1={m3.Ch1Mean:G5} rms={m3.OffsetErrorV:G5}");
        Check(m3.NormOffset > 2.5 && !m3.Pass, "分析器：偏置超容差判未达标", $"normOff={m3.NormOffset:G4}");

        var (t4, a4, b4) = SynthDiff(1000, 1.0, 1.0, phaseErrDeg: 20);
        var m4 = CalibrationAnalyzer.Analyze(t4, a4, b4, 1.0, 1000);
        Check(Math.Abs(m4.PhaseErrorDeg - 20) < 1.0, "分析器：相位偏差 20° 可测出", $"phaseErr={m4.PhaseErrorDeg:G4}");

        var (t5, a5, b5) = SynthDiff(1000, 1.0, 1.0, freqActual: 1050);
        var m5 = CalibrationAnalyzer.Analyze(t5, a5, b5, 1.0, 1000);
        Check(Math.Abs(m5.FrequencyErrorRel - 0.05) < 0.005 && m5.NormFrequency > 1,
            "分析器：实测频率 1050 vs 目标 1000 报 5% 误差", $"f={m5.MeasuredFrequencyHz:G6} rel={m5.FrequencyErrorRel:G4}");

        // ---- 分析器：输入健壮性 ----
        Check(!CalibrationAnalyzer.Analyze((double[]?)null, a, b, 1.0, 1000).Success, "分析器：空输入失败");
        Check(!CalibrationAnalyzer.Analyze(t, a, b, 0, 1000).Success, "分析器：标称 0 失败");
        var bad = (double[])a.Clone(); bad[10] = double.NaN;
        Check(!CalibrationAnalyzer.Analyze(t, bad, b, 1.0, 1000).Success, "分析器：NaN 样本失败");
        Check(!CalibrationAnalyzer.Analyze(t.Take(10).ToArray(), a.Take(10).ToArray(), b.Take(10).ToArray(), 1.0, 1000).Success,
            "分析器：样本不足失败");
        var flat = new double[100];
        Check(!CalibrationAnalyzer.Analyze(t, flat, flat, 1.0, 1000).Success, "分析器：无交流分量失败");

        // ---- 两份 CSV 融合（同一测量点前后至少两次一致） ----
        var (tf1, af1, bf1) = SynthDiff(1000, 1.008, 0.996);
        var mf1 = CalibrationAnalyzer.Analyze(tf1, af1, bf1, 1.0, 1000);
        var (tf2, af2, bf2) = SynthDiff(1000, 0.992, 1.004);
        var mf2 = CalibrationAnalyzer.Analyze(tf2, af2, bf2, 1.0, 1000);
        var fused = CalibrationAnalyzer.Fuse(new[] { mf1, mf2 }, 1.0, 1000);
        Check(fused.Success && Math.Abs(fused.Ch1Vpp - (mf1.Ch1Vpp + mf2.Ch1Vpp) / 2) < 1e-9
                && Math.Abs(fused.Ch2Vpp - (mf1.Ch2Vpp + mf2.Ch2Vpp) / 2) < 1e-9
                && Math.Abs(fused.PhaseDiffDeg - (mf1.PhaseDiffDeg + mf2.PhaseDiffDeg) / 2) < 1e-9
                && fused.Pass && !mf1.Pass && !mf2.Pass,
            "融合：两份 CSV 实测取平均并重算评分/达标",
            $"fused={fused.Score:G5} pass={fused.Pass} ch1={fused.Ch1Vpp:G6}");
        Check(!CalibrationAnalyzer.Fuse(new[] { mf1 }, 1.0, 1000).Success, "融合：少于两份 CSV 拒绝");
        Check(!CalibrationAnalyzer.Fuse(new[] { mf1, CalibrationMetrics.Fail("坏") }, 1.0, 1000).Success, "融合：含失败样本拒绝");
        Check(!CalibrationAnalyzer.Fuse(null, 1.0, 1000).Success && !CalibrationAnalyzer.Fuse(new[] { mf1, mf2 }, 0, 1000).Success,
            "融合：空列表/非法标称拒绝");

        // ---- 容差归一化 ----
        var tol = new CalibrationTolerances { VppRelative = 0, OffsetAbsV = -1, PhaseDeg = double.NaN, WeightVpp = 0, WeightOffset = 0, WeightImbalance = 0, WeightPhase = 0, WeightFrequency = 0 };
        tol.Normalize();
        Check(tol.VppRelative > 0 && tol.OffsetAbsV > 0 && double.IsFinite(tol.PhaseDeg) && tol.WeightVpp == 1,
            "容差：非法值/零权重被夹回安全范围");

        // ---- CSV 同链：WaveCsvWriter → 文件 → WaveCsv.Parse → 分析器 ----
        var dir = TempDir("calib");
        try
        {
            var csvPath = Path.Combine(dir, "wave.csv");
            WaveCsvWriter.WriteFile(csvPath, t2, a2, b2);
            var parsed = WaveCsv.Parse(csvPath);
            Check(parsed != null && parsed.Channels.Count == 2 && parsed.Channels[0].Name == "CH1" && parsed.Channels[1].Name == "CH2",
                "CSV 同链：写出 two-channel CSV 可被 WaveCsv.Parse 读回");
            var mCsv = CalibrationAnalyzer.Analyze(parsed, 1.0, 1000);
            Check(mCsv.Success && Math.Abs(mCsv.Ch1Vpp - m2.Ch1Vpp) < 1e-4 && Math.Abs(mCsv.Score - m2.Score) < 1e-3,
                "CSV 同链：CSV 路径与内存路径分析结果一致", $"csv={mCsv.Score:G6} mem={m2.Score:G6}");

            // ---- 规划器 ----
            // 链路：DG 2.0Vpp/0.1V 偏置 → 实测 ch1=0.9Vpp/mean+0.05、ch2=0.92Vpp/mean−0.05，标称 1.0
            var (tp, ap, bp) = SynthDiff(1000, 0.90, 0.92, mean1: 0.05, mean2: -0.05);
            var mp = CalibrationAnalyzer.Analyze(tp, ap, bp, 1.0, 1000);
            var step = CalibrationPlanner.NextStep(2.0, 0.1, mp, new CalibrationTolerances(), 1, 6);
            double expectGain = (mp.Ch1Vpp + mp.Ch2Vpp) / 2.0 / 2.0;
            double expectVpp = 2.0 + 0.9 * (1.0 / expectGain - 2.0);
            double expectOff = 0.1 + 0.9 * ((0.1 - 0.05 / 0.5) - 0.1);
            Check(!step.Done && Math.Abs(step.AmpGain - expectGain) < 1e-9 && Math.Abs(step.DgVpp - expectVpp) < 1e-6,
                "规划器：按实测增益 0.9 阻尼推算下一轮 Vpp", $"next={step.DgVpp:G6} expect={expectVpp:G6} gain={step.AmpGain:G6}");
            Check(Math.Abs(step.DgOffset - expectOff) < 1e-4, "规划器：差分直流驱动偏置归零", $"nextOff={step.DgOffset:G6} expect={expectOff:G6}");
            Check(step.DgOffset <= 5.0 - step.DgVpp / 2 + 1e-12, "规划器：偏置受 ±(5−Vpp/2) 约束");

            // 已达标 → Done
            var mIdeal = CalibrationAnalyzer.Analyze(SynthDiff(1000, 1.0, 1.0).times, SynthDiff(1000, 1.0, 1.0).ch1, SynthDiff(1000, 1.0, 1.0).ch2, 1.0, 1000);
            var stepDone = CalibrationPlanner.NextStep(2.04, 0, mIdeal, new CalibrationTolerances(), 1, 6);
            Check(stepDone.Done && stepDone.Reason.Contains("达到容差"), "规划器：达标即停止");

            // 达到最大迭代 → Done
            var stepMax = CalibrationPlanner.NextStep(2.0, 0.1, mp, new CalibrationTolerances(), 6, 6);
            Check(stepMax.Done && stepMax.Reason.Contains("最大迭代"), "规划器：达到最大迭代次数停止");

            // Vpp 上限夹取：标称 1.5 但增益只有 0.2 → 需要 7.5Vpp > 4 → 夹到 4Vpp
            var (tu, au, bu) = SynthDiff(1000, 0.3, 0.3);
            var mu = CalibrationAnalyzer.Analyze(tu, au, bu, 1.5, 1000);
            var stepClamp = CalibrationPlanner.NextStep(1.5, 0, mu, new CalibrationTolerances(), 1, 6);
            Check(Math.Abs(stepClamp.DgVpp - 4.0) < 1e-9, "规划器：下一步 Vpp 夹到 DG 上限 4Vpp", $"vpp={stepClamp.DgVpp}");

            // 测量失败 → Done
            var stepFail = CalibrationPlanner.NextStep(2.0, 0, CalibrationMetrics.Fail("坏了"), new CalibrationTolerances(), 1, 6);
            Check(stepFail.Done && stepFail.Reason.Contains("测量失败"), "规划器：测量失败停止");

            // 初始估计
            var g0 = CalibrationPlanner.InitialGuess(1.0);
            Check(g0.Offset == 0 && Math.Abs(g0.Vpp - 1.0 / 0.49) < 1e-9, "规划器：初始估计 = 标称/0.49");
            Check(Math.Abs(CalibrationPlanner.InitialGuess(100).Vpp - 4.0) < 1e-9, "规划器：初始估计夹到 4Vpp");

            // ---- 档位/时基纯计算（沿用主界面「跟随源 / 自动匹配」公式，见 ScopeRanging） ----
            Check(CalibrationRunner.Nice125(0.03) == 0.05 && CalibrationRunner.Nice125(0.2) == 0.2 && CalibrationRunner.Nice125(1e-7) == 1e-7 && CalibrationRunner.Nice125(0.0003) == 0.0005,
                "档位：Nice125 取到 1-2-5 序列");
            Check(Math.Abs(ScopeRanging.ScaleForVpp(1.0) - 0.17) < 1e-12 && Math.Abs(ScopeRanging.ScaleForVpp(0.12) - 0.02) < 1e-12
                    && Math.Abs(ScopeRanging.ScaleForVpp(0.5) - 0.09) < 1e-12,
                "挡位：整数 mV 步进向上取整（1Vpp→0.17、0.5Vpp→0.09、0.12Vpp→0.02 V/div），约占 6 格");
            Check(Math.Abs(CalibrationRunner.TimebaseForFrequency(10) - 0.05) < 1e-12
                    && Math.Abs(CalibrationRunner.TimebaseForFrequency(1000) - 5e-4) < 1e-12
                    && Math.Abs(CalibrationRunner.TimebaseForFrequency(2e6) - 2.5e-7) < 1e-12
                    && Math.Abs(CalibrationRunner.TimebaseForFrequency(0.001) - 50) < 1e-9,
                "时基：周期数(默认 5)/频率/10（10Hz→0.05、1kHz→0.5ms、2MHz→250ns、超低频夹 50s）");
            Check(Math.Abs(ScopeRanging.TimebaseForFrequency(1000, 2) - 2e-4) < 1e-12, "时基：周期数可配置（2 周期→0.2ms/div）");
            Check(Math.Abs(CalibrationRunner.VerticalScaleFor(1.0) - 0.17) < 1e-12 && Math.Abs(CalibrationRunner.VerticalScaleFor(0.5) - 0.09) < 1e-12,
                "垂直挡位：标称 1Vpp → 0.17 V/div、0.5Vpp → 0.09 V/div（与主界面跟随源一致）");
            Check(CalibrationRunner.VerticalScaleFor(1e-6) == 0.002 && CalibrationRunner.VerticalScaleFor(100) == 5.0, "垂直挡位：夹到 [2mV, 5V]");

            // ---- 校准页面参数持久化 ----
            var uiPath = Path.Combine(dir, "calibration-ui-test.json");
            var uiDefault = CalibrationUiSettings.Load(uiPath);
            Check(uiDefault.Channel == 1 && Math.Abs(uiDefault.NominalVpp - 1.0) < 1e-12 && uiDefault.MaxIterations == 6 && uiDefault.Points == 1000
                    && !uiDefault.LinkEnabled && uiDefault.FrequencyList.Contains("1M")
                    && Math.Abs(uiDefault.PerArmRatio - CalibrationAdapter.CircuitPerArmRatio) < 1e-12,
                "页面参数：文件缺失时取默认值（每臂系数默认 0.5）");
            var uiSaved = new CalibrationUiSettings
            {
                Channel = 2, NominalVpp = 0.5, PerArmRatio = 0.25, FrequencyList = "10, 1k", MaxIterations = 9, Points = 500,
                LinkEnabled = true, ManualVppThresholdPct = 8.0, ManualOffsetThresholdMv = 30.0
            };
            Check(uiSaved.Save(uiPath), "页面参数：保存成功");
            var uiLoaded = CalibrationUiSettings.Load(uiPath);
            Check(uiLoaded.Channel == 2 && Math.Abs(uiLoaded.NominalVpp - 0.5) < 1e-12 && uiLoaded.FrequencyList == "10, 1k"
                    && uiLoaded.MaxIterations == 9 && uiLoaded.Points == 500 && uiLoaded.LinkEnabled
                    && Math.Abs(uiLoaded.PerArmRatio - 0.25) < 1e-12
                    && Math.Abs(uiLoaded.ManualVppThresholdPct - 8.0) < 1e-12 && Math.Abs(uiLoaded.ManualOffsetThresholdMv - 30.0) < 1e-12
                    && uiLoaded.Tolerances != null && uiLoaded.Tolerances.VppRelative > 0,
                "页面参数：保存后可读回（含每臂系数）");
            var uiBadPath = Path.Combine(dir, "calibration-ui-bad.json");
            File.WriteAllText(uiBadPath, "{\"Channel\":7,\"FrequencyList\":\"  \",\"MaxIterations\":999,\"Points\":5,\"Tolerances\":null,\"PerArmRatio\":-2,\"ManualVppThresholdPct\":0,\"ManualOffsetThresholdMv\":-3}");
            var uiBad = CalibrationUiSettings.Load(uiBadPath);
            Check(uiBad.Channel == 1 && uiBad.MaxIterations == 30 && uiBad.Points == 100 && uiBad.Tolerances != null
                    && !string.IsNullOrWhiteSpace(uiBad.FrequencyList) && uiBad.ManualVppThresholdPct >= 0.1 && uiBad.ManualOffsetThresholdMv >= 0.1
                    && Math.Abs(uiBad.PerArmRatio - CalibrationAdapter.CircuitPerArmRatio) < 1e-12,
                "页面参数：越界值夹到合法范围且容差非空（非法每臂系数回退 0.5）");
            File.WriteAllText(uiBadPath, "not json");
            var uiCorrupt = CalibrationUiSettings.Load(uiBadPath);
            Check(uiCorrupt.Channel == 1 && uiCorrupt.MaxIterations == 6, "页面参数：损坏文件回退默认值");

            // ---- 电路适配：标称口径（差分输出峰峰值 → 每臂目标 = 标称 × 每臂系数） ----
            Check(Math.Abs(CalibrationAdapter.NormalizeRatio(double.NaN) - 0.5) < 1e-12
                    && Math.Abs(CalibrationAdapter.NormalizeRatio(0) - 0.5) < 1e-12
                    && Math.Abs(CalibrationAdapter.NormalizeRatio(-3) - 0.5) < 1e-12
                    && Math.Abs(CalibrationAdapter.NormalizeRatio(1e-6) - CalibrationAdapter.MinArmRatio) < 1e-12
                    && Math.Abs(CalibrationAdapter.NormalizeRatio(1e6) - CalibrationAdapter.MaxArmRatio) < 1e-12
                    && Math.Abs(CalibrationAdapter.NormalizeRatio(0.75) - 0.75) < 1e-12,
                "电路适配：每臂系数非法回退 0.5、合法夹到 [0.01, 100]");
            Check(Math.Abs(CalibrationAdapter.PerArmTarget(1.0, 0.5) - 0.5) < 1e-12
                    && Math.Abs(CalibrationAdapter.PerArmTarget(1.0, 1.0) - 1.0) < 1e-12
                    && Math.Abs(CalibrationAdapter.PerArmTarget(1.4, 0.5) - 0.7) < 1e-12
                    && CalibrationAdapter.PerArmTarget(0, 0.5) == 0
                    && CalibrationAdapter.PerArmTarget(double.NaN, 0.5) == 0,
                "电路适配：本电路 1 Vpp 标称 → 每臂 0.5 Vpp；通用 1 Vpp → 每臂 1 Vpp");
            Check(CalibrationAdapter.IsCircuitHalf(0.5) && !CalibrationAdapter.IsCircuitHalf(1.0)
                    && CalibrationAdapter.IsDirect(1.0) && CalibrationAdapter.IsCircuitHalf(double.NaN),
                "电路适配：模式判定（NaN→本电路 0.5，1.0→通用）");
            var prCircuit = new CalibrationPointResult(true, null, 1, 1.0, 0.5, 1000, null,
                Array.Empty<CalibrationIterationInfo>(), "", new[] { "a.csv", "b.csv" });
            var prDirect = new CalibrationPointResult(true, null, 1, 1.0, 1.0, 1000, null,
                Array.Empty<CalibrationIterationInfo>(), "", new[] { "a.csv", "b.csv" });
            Check(Math.Abs(prCircuit.PerArmTargetVpp - 0.5) < 1e-12 && Math.Abs(prDirect.PerArmTargetVpp - 1.0) < 1e-12
                    && prCircuit.CsvPath == "b.csv",
                "校准结果：每臂目标 = 标称 × ArmRatio（本电路 0.5 / 通用 1.0）");

            // ---- 校准表：键匹配 / Upsert / Remove ----
            var table = new CalibrationTable();
            var e1 = new CalibrationEntry { Channel = 1, NominalVpp = 1.0, FrequencyHz = 1000, DgVpp = 2.04, DgOffset = 0.001, Pass = true, UpdatedAt = "t1" };
            var e2 = new CalibrationEntry { Channel = 1, NominalVpp = 0.5, FrequencyHz = 1000, DgVpp = 1.02, DgOffset = 0 };
            var e3 = new CalibrationEntry { Channel = 2, NominalVpp = 1.0, FrequencyHz = 1000, DgVpp = 2.05, DgOffset = 0 };
            CalibrationStore.Upsert(table, e1);
            CalibrationStore.Upsert(table, e2);
            CalibrationStore.Upsert(table, e3);
            Check(table.Entries.Count == 3, "校准表：三键独立（幅度/通道为键维度）");
            Check(CalibrationStore.Find(table, 1, 1.0, 1000)?.DgVpp == 2.04, "校准表：按（通道,标称,频率）精确查表");
            Check(CalibrationStore.Find(table, 1, 0.5, 1000)?.DgVpp == 1.02, "校准表：不同标称幅度匹配不同记录");
            Check(CalibrationStore.Find(table, 2, 1.0, 1000)?.DgVpp == 2.05, "校准表：不同通道独立");
            Check(CalibrationStore.Find(table, 1, 1.0, 10000) == null, "校准表：不同频点不误配");
            var e1b = new CalibrationEntry { Channel = 1, NominalVpp = 1.0, FrequencyHz = 1000, DgVpp = 2.06, DgOffset = -0.002, Pass = false };
            CalibrationStore.Upsert(table, e1b);
            Check(table.Entries.Count == 3 && CalibrationStore.Find(table, 1, 1.0, 1000)?.DgVpp == 2.06, "校准表：同键 Upsert 覆盖");
            Check(CalibrationStore.Find(table, 1, 1.0005, 1000) != null, "校准表：0.1% 容差内视为同一键");
            Check(CalibrationStore.Remove(table, 1, 0.5, 1000) && table.Entries.Count == 2, "校准表：按键删除");
            Check(CalibrationStore.RemoveEntry(table, e3) && table.Entries.Count == 1, "校准表：按对象引用删除");

            // ---- 校准表 JSON 持久化 ----
            var storePath = Path.Combine(dir, "calibration.json");
            Check(CalibrationStore.Save(table, storePath), "校准表：JSON 保存成功");
            var loaded = CalibrationStore.Load(storePath);
            Check(loaded.Entries.Count == 1 && loaded.Entries[0].Channel == 1 && Math.Abs(loaded.Entries[0].DgVpp - 2.06) < 1e-12
                  && loaded.Entries[0].Score == 0 && loaded.Entries[0].Pass == false,
                "校准表：JSON 读回字段一致");
            Check(CalibrationStore.Load(Path.Combine(dir, "missing.json")).Entries.Count == 0, "校准表：文件不存在返回空表");

            // ---- 校准表版本迁移 + 每臂系数键 ----
            var v1Path = Path.Combine(dir, "calibration-v1.json");
            File.WriteAllText(v1Path,
                "{\"Version\":1,\"Entries\":[{\"Channel\":1,\"NominalVpp\":0.5,\"FrequencyHz\":1000,\"DgVpp\":1.02,\"DgOffset\":-0.005,\"Ch1Vpp\":0.5,\"Ch2Vpp\":0.5,\"Pass\":true,\"Iterations\":3,\"UpdatedAt\":\"t\",\"Source\":\"auto\"}]}");
            var migrated = CalibrationStore.Load(v1Path);
            var mv = migrated.Entries.Count == 1 ? migrated.Entries[0] : null;
            Check(migrated.Version == CalibrationStore.CurrentVersion && mv != null
                    && Math.Abs(mv.NominalVpp - 1.0) < 1e-12 && Math.Abs(mv.ArmRatio - 0.5) < 1e-12 && Math.Abs(mv.DgVpp - 1.02) < 1e-12
                    && CalibrationStore.Find(migrated, 1, 1.0, 1000, 0.5)?.DgVpp == 1.02
                    && CalibrationStore.Find(migrated, 1, 1.0, 1000, 1.0) == null,
                "校准表迁移：Version 1（旧标称=每臂目标）→ Version 2（标称差分×2=1.0、ArmRatio=0.5）",
                mv == null ? "无记录" : $"v={migrated.Version} nom={mv.NominalVpp} arm={mv.ArmRatio}");

            var tRatio = new CalibrationTable();
            CalibrationStore.Upsert(tRatio, new CalibrationEntry { Channel = 1, NominalVpp = 1.0, ArmRatio = 0.5, FrequencyHz = 1000, DgVpp = 2.04, DgOffset = 0, Pass = true });
            CalibrationStore.Upsert(tRatio, new CalibrationEntry { Channel = 1, NominalVpp = 1.0, ArmRatio = 1.0, FrequencyHz = 1000, DgVpp = 1.05, DgOffset = 0.001 });
            Check(tRatio.Entries.Count == 2 && CalibrationStore.Find(tRatio, 1, 1.0, 1000, 0.5)?.DgVpp == 2.04
                    && CalibrationStore.Find(tRatio, 1, 1.0, 1000, 1.0)?.DgVpp == 1.05
                    && CalibrationStore.Find(tRatio, 1, 1.0, 1000, 0.25) == null,
                "校准表：同标称/频率但每臂系数不同是不同记录（键含 ArmRatio）");
            CalibrationStore.Upsert(tRatio, new CalibrationEntry { Channel = 1, NominalVpp = 1.0, ArmRatio = 0.5, FrequencyHz = 1000, DgVpp = 2.07, DgOffset = 0 });
            Check(tRatio.Entries.Count == 2 && CalibrationStore.Find(tRatio, 1, 1.0, 1000, 0.5)?.DgVpp == 2.07
                    && CalibrationStore.Find(tRatio, 1, 1.0, 1000, 1.0)?.DgVpp == 1.05,
                "校准表：同每臂系数才覆盖（0.5 覆盖、1.0 不动）");
            Check(CalibrationStore.Remove(tRatio, 1, 1.0, 1000, 0.5) && tRatio.Entries.Count == 1
                    && CalibrationStore.Find(tRatio, 1, 1.0, 1000, 1.0)?.DgVpp == 1.05,
                "校准表：按键删除带每臂系数只删该口径");

            // ---- 校准表 CSV 导出/导入 ----
            CalibrationStore.Upsert(table, e2);
            CalibrationStore.Upsert(table, e3);
            var csvOut = Path.Combine(dir, "calibration.csv");
            CalibrationStore.ExportCsv(table, csvOut);
            var text = File.ReadAllText(csvOut);
            Check(text.StartsWith("channel,nominal_vpp,freq_hz,dg_vpp,dg_offset_v", StringComparison.Ordinal), "校准表 CSV：表头");
            var parsedEntries = CalibrationStore.ParseCsv(text);
            Check(parsedEntries.Count == 3 && parsedEntries.Any(x => x.Channel == 1 && x.NominalVpp == 0.5 && x.DgOffset == 0),
                "校准表 CSV：导出后可解析回 3 条");
            var table2 = new CalibrationTable();
            var (added, replaced, _) = CalibrationStore.ImportCsv(table2, csvOut);
            Check(added == 3 && replaced == 0 && CalibrationStore.Find(table2, 1, 1.0, 1000)?.DgVpp == 2.06, "校准表 CSV：导入新表");
            var (added2, replaced2, _) = CalibrationStore.ImportCsv(table2, csvOut);
            Check(added2 == 0 && replaced2 == 3 && table2.Entries.Count == 3, "校准表 CSV：重复导入按键覆盖不增行");
            bool badThrown = false;
            try { CalibrationStore.ParseCsv("foo,bar\n1,2\n"); } catch (FormatException) { badThrown = true; }
            Check(badThrown, "校准表 CSV：缺表头抛 FormatException");
            badThrown = false;
            try { CalibrationStore.ParseCsv("channel,nominal_vpp,freq_hz,dg_vpp,dg_offset_v\n1,1,1000,abc,0\n"); } catch (FormatException) { badThrown = true; }
            Check(badThrown, "校准表 CSV：坏数字抛 FormatException");
            var okText = "channel,nominal_vpp,freq_hz,dg_vpp,dg_offset_v\n1,0.2,100,0.41,0.0005\n2,1,10k,2.05,-0.001\n";
            var handParsed = CalibrationStore.ParseCsv(okText);
            Check(handParsed.Count == 2 && handParsed[1].FrequencyHz == 10000 && handParsed[1].Channel == 2
                    && Math.Abs(handParsed[0].ArmRatio - 1.0) < 1e-12 && Math.Abs(handParsed[1].ArmRatio - 1.0) < 1e-12,
                "校准表 CSV：手写最小列（含 10k 频点）可解析，缺 arm_ratio 默认 1.0");

            // ---- CSV 每臂系数列 ----
            var tCsvRatio = new CalibrationTable();
            CalibrationStore.Upsert(tCsvRatio, new CalibrationEntry { Channel = 1, NominalVpp = 1.0, ArmRatio = 0.5, FrequencyHz = 1000, DgVpp = 2.04 });
            CalibrationStore.Upsert(tCsvRatio, new CalibrationEntry { Channel = 1, NominalVpp = 1.0, ArmRatio = 1.0, FrequencyHz = 1000, DgVpp = 1.05 });
            var csvRatioPath = Path.Combine(dir, "calibration-armratio.csv");
            CalibrationStore.ExportCsv(tCsvRatio, csvRatioPath);
            var ratioText = File.ReadAllText(csvRatioPath);
            var ratioParsed = CalibrationStore.ParseCsv(ratioText);
            Check(ratioText.Split('\n')[0].TrimEnd('\r').EndsWith("source,arm_ratio,mode,target_ch", StringComparison.Ordinal) && ratioParsed.Count == 2
                    && ratioParsed.Any(x => Math.Abs(x.ArmRatio - 0.5) < 1e-12) && ratioParsed.Any(x => Math.Abs(x.ArmRatio - 1.0) < 1e-12),
                "校准表 CSV：导出含 arm_ratio/mode/target_ch 列并可解析");
            var reimported = new CalibrationTable();
            CalibrationStore.Merge(reimported, ratioParsed);
            Check(reimported.Entries.Count == 2 && CalibrationStore.Find(reimported, 1, 1.0, 1000, 0.5)?.DgVpp == 2.04
                    && CalibrationStore.Find(reimported, 1, 1.0, 1000, 1.0)?.DgVpp == 1.05,
                "校准表 CSV：按（通道,标称,频率,每臂系数）导入合并");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static (double[] times, double[] volts) SynthSingle(double freqActual, double vpp, double mean, int n = 1000)
    {
        double freq = freqActual > 0 ? freqActual : 1.0;
        double span = 3.0 / freq;
        var t = new double[n];
        var v = new double[n];
        for (int i = 0; i < n; i++)
        {
            t[i] = span * i / n;
            v[i] = mean + vpp / 2 * Math.Sin(2 * Math.PI * freqActual * t[i]);
        }
        return (t, v);
    }

    private static void RunSingleChannelCalibrationCore()
    {
        Console.WriteLine("=== 单通道校准：分析器 / 规划器 / 电路模式 / 校准表键与迁移 / CSV ===");

        // ---- 电路模式适配工具 ----
        Check(CalibrationAdapter.NormalizeMode(CalibrationMode.Single) == CalibrationMode.Single
                && CalibrationAdapter.NormalizeMode((CalibrationMode)99) == CalibrationMode.Differential
                && CalibrationAdapter.NormalizeTargetChannel(CalibrationMode.Single, 2) == 2
                && CalibrationAdapter.NormalizeTargetChannel(CalibrationMode.Single, 7) == 1
                && CalibrationAdapter.NormalizeTargetChannel(CalibrationMode.Differential, 2) == 0
                && Math.Abs(CalibrationAdapter.EffectiveArmRatio(CalibrationMode.Single, 0.5) - 1.0) < 1e-12
                && Math.Abs(CalibrationAdapter.EffectiveArmRatio(CalibrationMode.Differential, 0.5) - 0.5) < 1e-12,
            "电路模式：归一化 / 单通道目标通道夹 1-2 / 单通道有效系数恒 1.0");
        Check(CalibrationAdapter.TryParseMode("single", out var pm1) && pm1 == CalibrationMode.Single
                && CalibrationAdapter.TryParseMode("单通道", out var pm2) && pm2 == CalibrationMode.Single
                && CalibrationAdapter.TryParseMode("diff", out var pm3) && pm3 == CalibrationMode.Differential
                && CalibrationAdapter.TryParseMode("differential", out var pm4) && pm4 == CalibrationMode.Differential
                && !CalibrationAdapter.TryParseMode("bogus", out _)
                && CalibrationAdapter.ParseMode("bogus") == CalibrationMode.Differential
                && CalibrationAdapter.ParseMode(null, CalibrationMode.Single) == CalibrationMode.Single
                && CalibrationAdapter.ModeToken(CalibrationMode.Single) == "single"
                && CalibrationAdapter.ModeToken(CalibrationMode.Differential) == "diff"
                && CalibrationAdapter.ModeLabel(CalibrationMode.Single).Contains("单通道"),
            "电路模式：文本解析（single/diff/单通道）与记号/标签");
        var prSingle = new CalibrationPointResult(true, null, 1, 1.0, 1.0, 1000, null,
            Array.Empty<CalibrationIterationInfo>(), "", new[] { "a.csv", "b.csv" })
        { Mode = CalibrationMode.Single, TargetScopeChannel = 2 };
        Check(prSingle.IsSingle && prSingle.Mode == CalibrationMode.Single && prSingle.TargetScopeChannel == 2
                && Math.Abs(prSingle.PerArmTargetVpp - 1.0) < 1e-12,
            "校准结果：单通道模式字段与目标 Vpp = 标称（系数 1.0）");

        // ---- 单通道分析器 ----
        var (ts, vs) = SynthSingle(1000, 1.0, 0);
        var ms = CalibrationAnalyzer.AnalyzeSingle(ts, vs, 1.0, 1000);
        Check(ms.Success && ms.IsSingle && ms.Mode == CalibrationMode.Single && ms.TargetScopeChannel == 1
                && Math.Abs(ms.TargetVpp - 1.0) < 0.005 && Math.Abs(ms.Ch1Vpp - ms.TargetVpp) < 1e-12 && ms.Ch2Vpp == 0
                && Math.Abs(ms.TargetMean) < 1e-6 && ms.Ch1Mean == ms.TargetMean && ms.Ch2Mean == 0
                && ms.NormImbalance == 0 && ms.NormPhase == 0 && ms.PhaseDiffDeg == 0
                && ms.Score < 0.25 && ms.Pass,
            "单通道分析器：理想正弦 1Vpp → 目标 Vpp≈1、均值≈0、达标（不平衡/相位不计）",
            $"vpp={ms.TargetVpp:G6} mean={ms.TargetMean:G4} score={ms.Score:G4}");
        Check(Math.Abs(ms.MeasuredFrequencyHz - 1000) < 2 && ms.Describe().Contains("单通道"),
            "单通道分析器：测频 ≈ 1000 Hz 且描述带单通道字样");

        var (te, ve) = SynthSingle(1000, 1.04, 0);
        var me = CalibrationAnalyzer.AnalyzeSingle(te, ve, 1.0, 1000);
        Check(me.Success && Math.Abs(me.VppErrorCh1Rel - 0.04) < 0.004 && me.VppErrorCh2Rel == 0
                && me.NormVpp > 1 && !me.Pass && me.NormImbalance == 0,
            "单通道分析器：幅度 +4% → 幅度误差 4%、未达标", $"e={me.VppErrorCh1Rel:G4} nVpp={me.NormVpp:G4}");

        var (tm, vm) = SynthSingle(1000, 1.0, 0.03);
        var mm = CalibrationAnalyzer.AnalyzeSingle(tm, vm, 1.0, 1000);
        Check(mm.Success && Math.Abs(mm.TargetMean - 0.03) < 0.002 && Math.Abs(mm.OffsetErrorV - 0.03) < 0.002
                && mm.NormOffset > 2.5 && !mm.Pass,
            "单通道分析器：直流均值 30mV（目标 0V）→ 偏置误差 30mV、未达标", $"mean={mm.TargetMean:G5} nOff={mm.NormOffset:G4}");

        var (tf, vf) = SynthSingle(1050, 1.0, 0);
        var mf = CalibrationAnalyzer.AnalyzeSingle(tf, vf, 1.0, 1000);
        Check(mf.Success && Math.Abs(mf.FrequencyErrorRel - 0.05) < 0.005 && mf.NormFrequency > 1 && !mf.Pass,
            "单通道分析器：实测 1050 vs 目标 1000 报 5% 频率误差、未达标", $"f={mf.MeasuredFrequencyHz:G6}");

        var ms2 = CalibrationAnalyzer.AnalyzeSingle(ts, vs, 1.0, 1000, null, 2);
        Check(ms2.Success && ms2.TargetScopeChannel == 2 && ms2.Ch1Vpp == 0 && ms2.Ch2Vpp > 0
                && Math.Abs(ms2.TargetVpp - ms2.Ch2Vpp) < 1e-12 && Math.Abs(ms2.TargetMean - ms2.Ch2Mean) < 1e-12,
            "单通道分析器：CH2 目标 → 实测值落在 Ch2 槽位、Ch1 为 0");

        Check(!CalibrationAnalyzer.AnalyzeSingle(null, vs, 1.0, 1000).Success
                && !CalibrationAnalyzer.AnalyzeSingle(ts, vs, 0, 1000).Success
                && !CalibrationAnalyzer.AnalyzeSingle(ts, vs, 1.0, -1).Success
                && !CalibrationAnalyzer.AnalyzeSingle(ts.Take(10).ToArray(), vs.Take(10).ToArray(), 1.0, 1000).Success
                && !CalibrationAnalyzer.AnalyzeSingle(ts, new double[1000], 1.0, 1000).Success,
            "单通道分析器：空输入/标称 0/负频率/样本不足/无交流分量失败");
        var badS = (double[])vs.Clone(); badS[10] = double.NaN;
        Check(!CalibrationAnalyzer.AnalyzeSingle(ts, badS, 1.0, 1000).Success, "单通道分析器：NaN 样本失败");
        var badTs = (double[])ts.Clone(); badTs[50] = badTs[49];
        Check(!CalibrationAnalyzer.AnalyzeSingle(badTs, vs, 1.0, 1000).Success, "单通道分析器：时间轴非严格递增失败");

        // ---- 单通道两份 CSV 融合 ----
        var msF1 = CalibrationAnalyzer.AnalyzeSingle(SynthSingle(1000, 1.008, 0).times, SynthSingle(1000, 1.008, 0).volts, 1.0, 1000);
        var msF2 = CalibrationAnalyzer.AnalyzeSingle(SynthSingle(1000, 0.992, 0).times, SynthSingle(1000, 0.992, 0).volts, 1.0, 1000);
        var fusedS = CalibrationAnalyzer.Fuse(new[] { msF1, msF2 }, 1.0, 1000);
        Check(fusedS.Success && fusedS.IsSingle && fusedS.TargetScopeChannel == 1
                && Math.Abs(fusedS.TargetVpp - (msF1.TargetVpp + msF2.TargetVpp) / 2) < 1e-9
                && Math.Abs(fusedS.TargetMean - (msF1.TargetMean + msF2.TargetMean) / 2) < 1e-9
                && fusedS.Pass && !msF1.Pass && !msF2.Pass,
            "单通道融合：两份实测取平均并重算评分/达标",
            $"fusedVpp={fusedS.TargetVpp:G6} score={fusedS.Score:G5} pass={fusedS.Pass}");
        Check(!CalibrationAnalyzer.Fuse(new[] { msF1, ms2 }, 1.0, 1000).Success,
            "单通道融合：目标通道不一致（CH1 vs CH2）拒绝");
        var mDiffForMix = CalibrationAnalyzer.Analyze(SynthDiff(1000, 1.0, 1.0).times, SynthDiff(1000, 1.0, 1.0).ch1, SynthDiff(1000, 1.0, 1.0).ch2, 1.0, 1000);
        Check(!CalibrationAnalyzer.Fuse(new[] { msF1, mDiffForMix }, 1.0, 1000).Success
                && !CalibrationAnalyzer.Fuse(new[] { mDiffForMix, msF1 }, 1.0, 1000).Success,
            "融合：单通道与差分双通道结果不能混合融合");

        // ---- 单通道 CSV 同链（WaveCsvWriter 单列 → WaveCsv.Parse → Analyze） ----
        var sdir = TempDir("calib-single");
        try
        {
            var p1 = Path.Combine(sdir, "single-ch1.csv");
            WaveCsvWriter.WriteFile(p1, ts, "ch1_v", vs);
            var d1 = WaveCsv.Parse(p1);
            Check(d1 != null && d1.Channels.Count == 1 && d1.Channels[0].Name == "CH1", "单通道 CSV：ch1_v 单列写入后可解析为 CH1");
            var mc = CalibrationAnalyzer.Analyze(d1, 1.0, 1000, null, CalibrationMode.Single, 1);
            Check(mc.Success && mc.IsSingle && Math.Abs(mc.TargetVpp - ms.TargetVpp) < 1e-4,
                "单通道 CSV：ch1_v 单列 CSV 分析结果与内存路径一致", $"csv={mc.TargetVpp:G6} mem={ms.TargetVpp:G6}");
            Check(!CalibrationAnalyzer.Analyze(d1, 1.0, 1000, null, CalibrationMode.Differential).Success,
                "单列 CSV 不能当差分双通道分析（缺 CH2）");

            var p2 = Path.Combine(sdir, "single-ch2.csv");
            WaveCsvWriter.WriteFile(p2, tm, "ch2_v", vm);
            var d2 = WaveCsv.Parse(p2);
            var m2s = CalibrationAnalyzer.Analyze(d2, 1.0, 1000, null, CalibrationMode.Single, 2);
            Check(d2 != null && d2.Channels[0].Name == "CH2" && m2s.Success && m2s.TargetScopeChannel == 2
                    && Math.Abs(m2s.TargetVpp - 1.0) < 0.005 && Math.Abs(m2s.TargetMean - 0.03) < 0.002,
                "单通道 CSV：ch2_v 单列按目标 CH2 分析（Vpp≈1、均值≈30mV）");

            // 双列 CSV：单通道模式按目标通道只取对应列
            var pBoth = Path.Combine(sdir, "both.csv");
            var (tb, ab, bb) = SynthDiff(1000, 1.0, 0.5);
            WaveCsvWriter.WriteFile(pBoth, tb, ab, bb);
            var dB = WaveCsv.Parse(pBoth);
            var mSoloCh2 = CalibrationAnalyzer.Analyze(dB, 0.5, 1000, null, CalibrationMode.Single, 2);
            var mSoloCh1 = CalibrationAnalyzer.Analyze(dB, 1.0, 1000, null, CalibrationMode.Single, 1);
            Check(mSoloCh1.Success && mSoloCh2.Success && Math.Abs(mSoloCh1.TargetVpp - 1.0) < 0.005
                    && Math.Abs(mSoloCh2.TargetVpp - 0.5) < 0.005 && mSoloCh1.Ch2Vpp == 0 && mSoloCh2.Ch1Vpp == 0,
                "单通道分析（双列 CSV）：按目标示波器通道只取 CH1 或 CH2 那一列");

            var pOther = Path.Combine(sdir, "other.csv");
            File.WriteAllText(pOther, "time_s,foo,bar\n0,1,2\n1,3,4\n");
            var dOther = WaveCsv.Parse(pOther);
            Check(dOther != null && !CalibrationAnalyzer.Analyze(dOther, 1.0, 1000, null, CalibrationMode.Single, 1).Success,
                "单通道分析：多列 CSV 中找不到 CH1 列时失败（不误用其他列）");

            // ---- 单通道规划器 ----
            var (tp, vp) = SynthSingle(1000, 0.98, 0.02);
            var sp = CalibrationAnalyzer.AnalyzeSingle(tp, vp, 1.0, 1000);
            var stepP = CalibrationPlanner.NextStep(1.0, 0, sp, new CalibrationTolerances(), 1, 6);
            double gAmp = sp.TargetVpp / 1.0;
            double expVppP = 1.0 + 0.9 * (1.0 / gAmp - 1.0);
            double expOffP = 0.9 * (-sp.TargetMean / gAmp);
            Check(!stepP.Done && Math.Abs(stepP.AmpGain - gAmp) < 1e-9 && Math.Abs(stepP.DgVpp - expVppP) < 1e-9,
                "单通道规划器：按实测增益 0.98 阻尼 0.9 推下一步 Vpp",
                $"next={stepP.DgVpp:G6} expect={expVppP:G6} gain={stepP.AmpGain:G6}");
            Check(Math.Abs(stepP.DgOffset - expOffP) < 1e-9,
                "单通道规划器：首轮无斜率时按幅度增益推偏置使均值→0",
                $"nextOff={stepP.DgOffset:G6} expect={expOffP:G6} offGain={stepP.OffsetGain:G6}");

            // 第二轮：带上一轮（偏置 0、均值 0.12）与当前（偏置 0.1、均值 0.02）→ 斜率为负（反相链路）
            var stepSlope = CalibrationPlanner.NextStep(1.0, 0.1, sp, new CalibrationTolerances(), 2, 6,
                previousDgOffset: 0.0, previousMean: 0.12);
            double slope = (sp.TargetMean - 0.12) / (0.1 - 0.0);
            double expOffSlope = 0.1 + 0.9 * ((0.1 - sp.TargetMean / slope) - 0.1);
            Check(!stepSlope.Done && Math.Abs(stepSlope.OffsetGain - slope) < 1e-9
                    && Math.Abs(stepSlope.DgOffset - expOffSlope) < 1e-9,
                "单通道规划器：有上一轮实测时用差分斜率（允许反相负增益）做牛顿步",
                $"offGain={stepSlope.OffsetGain:G6} slope={slope:G6} nextOff={stepSlope.DgOffset:G6} expect={expOffSlope:G6}");

            var (ti, vi) = SynthSingle(1000, 1.0, 0);
            var mi = CalibrationAnalyzer.AnalyzeSingle(ti, vi, 1.0, 1000);
            var stepDoneS = CalibrationPlanner.NextStep(1.0, 0, mi, new CalibrationTolerances(), 1, 6);
            Check(stepDoneS.Done && stepDoneS.Reason.Contains("达到容差"), "单通道规划器：达标即停止");
            var stepMaxS = CalibrationPlanner.NextStep(1.0, 0, sp, new CalibrationTolerances(), 6, 6);
            Check(stepMaxS.Done && stepMaxS.Reason.Contains("最大迭代"), "单通道规划器：达到最大迭代次数停止");

            var (tc, vc) = SynthSingle(1000, 0.1, 0);
            var mClampS = CalibrationAnalyzer.AnalyzeSingle(tc, vc, 2.0, 1000);
            var stepClampS = CalibrationPlanner.NextStep(1.0, 0, mClampS, new CalibrationTolerances(), 1, 6);
            Check(Math.Abs(stepClampS.DgVpp - 4.0) < 1e-9, "单通道规划器：下一步 Vpp 夹到 DG 上限 4Vpp", $"vpp={stepClampS.DgVpp}");

            var (tceil, vceil) = SynthSingle(1000, 0.3, 0);
            var mCeil = CalibrationAnalyzer.AnalyzeSingle(tceil, vceil, 1.5, 1000);
            var stepCeil = CalibrationPlanner.NextStep(4.0, 0, mCeil, new CalibrationTolerances(), 1, 6);
            Check(stepCeil.Done && stepCeil.Reason.Contains("上限"), "单通道规划器：DG 到 4Vpp 上限且偏置无需调整 → 停止并说明",
                $"done={stepCeil.Done} reason={stepCeil.Reason}");

            var stepFailS = CalibrationPlanner.NextStep(1.0, 0, CalibrationMetrics.Fail("坏了", 1.0, 1000, CalibrationMode.Single, 1),
                new CalibrationTolerances(), 1, 6);
            Check(stepFailS.Done && stepFailS.Reason.Contains("测量失败"), "单通道规划器：测量失败停止");
            var gS = CalibrationPlanner.InitialGuess(1.0, CalibrationPlanner.DefaultSingleAmpGain);
            Check(gS.Offset == 0 && Math.Abs(gS.Vpp - 1.0) < 1e-12, "单通道规划器：初始估计按 1:1 增益（DG Vpp = 目标 Vpp）");

            // ---- 校准表：模式 / 单通道目标通道作为键 ----
            var tS = new CalibrationTable();
            CalibrationStore.Upsert(tS, new CalibrationEntry { Channel = 1, Mode = CalibrationMode.Single, TargetScopeChannel = 2, NominalVpp = 1.0, ArmRatio = 0.5, FrequencyHz = 1000, DgVpp = 1.03 });
            CalibrationStore.Upsert(tS, new CalibrationEntry { Channel = 1, NominalVpp = 1.0, ArmRatio = 1.0, FrequencyHz = 1000, DgVpp = 1.05 });
            CalibrationStore.Upsert(tS, new CalibrationEntry { Channel = 1, Mode = CalibrationMode.Single, TargetScopeChannel = 1, NominalVpp = 1.0, FrequencyHz = 1000, DgVpp = 1.02 });
            Check(tS.Entries.Count == 3, "校准表：差分 / 单通道 CH1 / 单通道 CH2 同标称同频率互不覆盖",
                $"count={tS.Entries.Count}");
            Check(Math.Abs(tS.Entries.First(e => e.Mode == CalibrationMode.Single && e.TargetScopeChannel == 2).ArmRatio - 1.0) < 1e-12
                    && tS.Entries.First(e => e.Mode == CalibrationMode.Differential).TargetScopeChannel == 0,
                "校准表：单通道记录系数强制 1.0、差分记录单通道目标字段归 0");
            Check(CalibrationStore.Find(tS, 1, 1.0, 1000, 0.5, CalibrationMode.Single, 2)?.DgVpp == 1.03
                    && CalibrationStore.Find(tS, 1, 1.0, 1000, 0.5, CalibrationMode.Single, 1)?.DgVpp == 1.02,
                "校准表：单通道按（模式 + 目标示波器通道）查表");
            Check(CalibrationStore.Find(tS, 1, 1.0, 1000, 1.0)?.DgVpp == 1.05
                    && CalibrationStore.Find(tS, 1, 1.0, 1000, 1.0)?.Mode == CalibrationMode.Differential
                    && CalibrationStore.Find(tS, 1, 1.0, 1000, 0.5, CalibrationMode.Single, 1) != null,
                "校准表：默认查表（未给模式）只命中差分记录，不误命中单通道");
            CalibrationStore.Upsert(tS, new CalibrationEntry { Channel = 1, Mode = CalibrationMode.Single, TargetScopeChannel = 2, NominalVpp = 1.0, FrequencyHz = 1000, DgVpp = 1.04 });
            Check(tS.Entries.Count == 3 && CalibrationStore.Find(tS, 1, 1.0, 1000, null, CalibrationMode.Single, 2)?.DgVpp == 1.04,
                "校准表：单通道同键 Upsert 覆盖（不新增行）");
            Check(CalibrationStore.Remove(tS, 1, 1.0, 1000, null, CalibrationMode.Single, 1) && tS.Entries.Count == 2
                    && CalibrationStore.Find(tS, 1, 1.0, 1000, null, CalibrationMode.Single, 1) == null
                    && CalibrationStore.Find(tS, 1, 1.0, 1000, null, CalibrationMode.Single, 2)?.DgVpp == 1.04,
                "校准表：单通道按键删除只删该目标通道");

            // ---- Version 2 → Version 3 迁移（不重复换算标称） ----
            var v2Path = Path.Combine(sdir, "calibration-v2.json");
            File.WriteAllText(v2Path,
                "{\"Version\":2,\"Entries\":[{\"Channel\":1,\"NominalVpp\":1.0,\"ArmRatio\":0.5,\"FrequencyHz\":1000,\"DgVpp\":2.04,\"DgOffset\":-0.005,\"Ch1Vpp\":0.5,\"Ch2Vpp\":0.5,\"Pass\":true,\"Iterations\":3,\"UpdatedAt\":\"t\",\"Source\":\"auto\"}]}");
            var m2 = CalibrationStore.Load(v2Path);
            var e2m = m2.Entries.Count == 1 ? m2.Entries[0] : null;
            Check(m2.Version == CalibrationStore.CurrentVersion && e2m != null
                    && Math.Abs(e2m.NominalVpp - 1.0) < 1e-12 && Math.Abs(e2m.ArmRatio - 0.5) < 1e-12
                    && e2m.Mode == CalibrationMode.Differential && e2m.TargetScopeChannel == 0
                    && CalibrationStore.Find(m2, 1, 1.0, 1000, 0.5)?.DgVpp == 2.04
                    && CalibrationStore.Find(m2, 1, 1.0, 1000, 0.5, CalibrationMode.Single, 1) == null,
                "校准表迁移：Version 2 → Version 3 只补模式字段（旧记录=差分，标称 1.0×0.5 不被重复换算）",
                e2m == null ? "无记录" : $"v={m2.Version} nom={e2m.NominalVpp} arm={e2m.ArmRatio} mode={e2m.Mode}");

            // ---- 校准表 CSV：mode / target_ch 列 ----
            var tCsvMode = new CalibrationTable();
            CalibrationStore.Upsert(tCsvMode, new CalibrationEntry { Channel = 1, Mode = CalibrationMode.Single, TargetScopeChannel = 2, NominalVpp = 1.0, FrequencyHz = 1000, DgVpp = 1.03, Ch2Vpp = 1.0, Ch2Mean = 0.001 });
            CalibrationStore.Upsert(tCsvMode, new CalibrationEntry { Channel = 1, Mode = CalibrationMode.Single, TargetScopeChannel = 1, NominalVpp = 1.0, FrequencyHz = 1000, DgVpp = 1.02, Ch1Vpp = 1.0 });
            CalibrationStore.Upsert(tCsvMode, new CalibrationEntry { Channel = 1, NominalVpp = 1.0, ArmRatio = 0.5, FrequencyHz = 1000, DgVpp = 2.04 });
            var csvModePath = Path.Combine(sdir, "calibration-mode.csv");
            CalibrationStore.ExportCsv(tCsvMode, csvModePath);
            var modeTextCsv = File.ReadAllText(csvModePath);
            var modeParsed = CalibrationStore.ParseCsv(modeTextCsv);
            var modeReimport = new CalibrationTable();
            CalibrationStore.Merge(modeReimport, modeParsed);
            Check(modeTextCsv.Split('\n')[0].TrimEnd('\r').EndsWith("source,arm_ratio,mode,target_ch", StringComparison.Ordinal)
                    && modeParsed.Count == 3
                    && modeParsed.Any(x => x.Mode == CalibrationMode.Single && x.TargetScopeChannel == 2 && x.DgVpp == 1.03)
                    && modeParsed.Any(x => x.Mode == CalibrationMode.Single && x.TargetScopeChannel == 1 && x.DgVpp == 1.02)
                    && modeParsed.Any(x => x.Mode == CalibrationMode.Differential && x.TargetScopeChannel == 0 && Math.Abs(x.ArmRatio - 0.5) < 1e-12),
                "校准表 CSV：导出含 mode/target_ch 列并可解析回差分与单通道记录");
            Check(modeReimport.Entries.Count == 3
                    && CalibrationStore.Find(modeReimport, 1, 1.0, 1000, 0.5)?.DgVpp == 2.04
                    && CalibrationStore.Find(modeReimport, 1, 1.0, 1000, null, CalibrationMode.Single, 2)?.DgVpp == 1.03
                    && CalibrationStore.Find(modeReimport, 1, 1.0, 1000, null, CalibrationMode.Single, 1)?.DgVpp == 1.02,
                "校准表 CSV：按（通道,模式,单通道通道,标称,系数,频率）导入合并");
            var oldMinCsv = "channel,nominal_vpp,freq_hz,dg_vpp,dg_offset_v\n1,0.2,100,0.41,0.0005\n";
            var oldParsed = CalibrationStore.ParseCsv(oldMinCsv);
            Check(oldParsed.Count == 1 && oldParsed[0].Mode == CalibrationMode.Differential && oldParsed[0].TargetScopeChannel == 0,
                "校准表 CSV：旧文件无 mode/target_ch 列 → 差分双通道、目标通道 0");

            // ---- 页面参数持久化：模式 / 单通道目标通道 ----
            var uiModePath = Path.Combine(sdir, "calibration-ui-mode.json");
            var uiSingle = new CalibrationUiSettings
            {
                Mode = CalibrationMode.Single, TargetScopeChannel = 2, NominalVpp = 0.8,
                PerArmRatio = 0.5, FrequencyList = "10, 1k"
            };
            Check(uiSingle.Save(uiModePath), "页面参数：单通道模式保存成功");
            var uiSingleLoaded = CalibrationUiSettings.Load(uiModePath);
            Check(uiSingleLoaded.Mode == CalibrationMode.Single && uiSingleLoaded.TargetScopeChannel == 2
                    && Math.Abs(uiSingleLoaded.NominalVpp - 0.8) < 1e-12,
                "页面参数：模式=单通道 / 目标通道 CH2 保存后可读回");
            var uiBadModePath = Path.Combine(sdir, "calibration-ui-badmode.json");
            File.WriteAllText(uiBadModePath, "{\"Mode\":99,\"TargetScopeChannel\":7}");
            var uiBadMode = CalibrationUiSettings.Load(uiBadModePath);
            Check(uiBadMode.Mode == CalibrationMode.Differential && uiBadMode.TargetScopeChannel == 0,
                "页面参数：非法模式回退差分、目标通道归一化为 0");
            File.WriteAllText(uiBadModePath, "{\"Mode\":1,\"TargetScopeChannel\":7}");
            var uiSingleBadCh = CalibrationUiSettings.Load(uiBadModePath);
            Check(uiSingleBadCh.Mode == CalibrationMode.Single && uiSingleBadCh.TargetScopeChannel == 1,
                "页面参数：单通道目标通道越界夹到 CH1");
        }
        finally
        {
            try { Directory.Delete(sdir, recursive: true); } catch { }
        }
    }

    private static void RunConnectionFailures()
    {
        Console.WriteLine("=== 连接失败路径：原始异常类型（P1-8/P1-12） ===");

        static int GetClosedPort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        int closed = GetClosedPort();

        using (var scope = new ScopeClient())
        {
            Exception? caught = null;
            try { scope.Connect("127.0.0.1", closed, 5000); }
            catch (Exception ex) { caught = ex; }
            Check(caught is SocketException,
                "ScopeClient 连接被拒抛原始 SocketException（不是 AggregateException）",
                caught == null ? "未抛异常" : caught.GetType().Name + ": " + caught.Message);
            Check(!scope.IsConnected, "ScopeClient 连接失败后 IsConnected=false");
        }

        using (var dg = new DgController())
        {
            Exception? caught = null;
            try { dg.Open($"TCPIP::127.0.0.1::{closed}::SOCKET"); }
            catch (Exception ex) { caught = ex; }
            Check(caught is SocketException,
                "DgController LAN 连接被拒抛原始 SocketException",
                caught == null ? "未抛异常" : caught.GetType().Name + ": " + caught.Message);
            Throws<InvalidOperationException>(() => dg.Query("*IDN?"), "DgController 连接失败后报未连接");
        }

        using (var spd = new SpdController())
        {
            Exception? caught = null;
            try { spd.Connect("127.0.0.1", 5000, closed); }
            catch (Exception ex) { caught = ex; }
            Check(caught is SocketException,
                "SpdController 连接被拒抛原始 SocketException",
                caught == null ? "未抛异常" : caught.GetType().Name + ": " + caught.Message);
            Check(!spd.IsConnected, "SpdController 连接失败后 IsConnected=false");
        }
    }

    // ---------------- P0-1 / P0-2 RemoteServer ----------------

    private static async Task RunRemoteServerAsync()
    {
        Console.WriteLine("=== RemoteServer HTTP 边界（P0-1/P0-2） ===");

        var calls = new List<string>();
        Func<JsonObject, CancellationToken, Task<JsonObject>> handler = (cmd, _) =>
        {
            var action = cmd["action"]?.ToString() ?? "";
            calls.Add(action);
            return Task.FromResult(new JsonObject { ["ok"] = true, ["action"] = action });
        };

        // 构造函数拒绝 Any 绑定与非法参数
        Throws<ArgumentException>(() => new RemoteServer(IPAddress.Any, 0, "mobile.html", handler),
            "构造函数拒绝绑定 0.0.0.0");
        Throws<ArgumentException>(() => new RemoteServer(IPAddress.IPv6Any, 0, "mobile.html", handler),
            "构造函数拒绝绑定 ::");
        Throws<ArgumentOutOfRangeException>(() => new RemoteServer(IPAddress.Loopback, 0, "mobile.html", handler, maxBodyBytes: 0),
            "maxBodyBytes<=0 拒绝");
        Throws<ArgumentOutOfRangeException>(() => new RemoteServer(IPAddress.Loopback, 0, "mobile.html", handler, maxConnections: 0),
            "maxConnections<=0 拒绝");

        using var server = new RemoteServer(IPAddress.Loopback, 0, "mobile.html", handler, fixedToken: "test-token-abc");
        server.Start();
        int port = server.Port;
        string origin = $"http://127.0.0.1:{port}";
        Check(server.IsRunning && port > 0 && server.BindAddress.Equals(IPAddress.Loopback),
            "只监听 loopback 的临时端口");

        string Get(string path, string extraHeaders = "") =>
            $"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n{extraHeaders}\r\n";

        string Post(string headers, string body = "{\"action\":\"ping\"}") =>
            $"POST /api/command HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n" +
            $"Authorization: Bearer test-token-abc\r\n{headers}" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";

        // 1) 认证
        var r = await SendRawAsync(port, Get("/api/status"));
        Check(Code(r) == 401 && r.Contains("WWW-Authenticate: Bearer", StringComparison.OrdinalIgnoreCase),
            "无 token 的 /api/status → 401 + WWW-Authenticate");
        r = await SendRawAsync(port, Get("/api/status", "Authorization: Bearer wrong-token\r\n"));
        Check(Code(r) == 401, "错误 token → 401");
        r = await SendRawAsync(port, Get("/api/status", "Authorization: Basic dGVzdA==\r\n"));
        Check(Code(r) == 401, "非 Bearer 认证 → 401");
        r = await SendRawAsync(port, Get("/api/status", "Authorization: Bearer test-token-abc\r\n"));
        Check(Code(r) == 200 && r.Contains("\"ok\":true", StringComparison.Ordinal), "正确 token 的 /api/status → 200 JSON");
        Check(calls.Contains("status"), "status 请求进入处理器");

        // 2) Origin / Content-Type
        r = await SendRawAsync(port, Post("Content-Type: application/json\r\n"));
        Check(Code(r) == 403, "POST 缺 Origin → 403");
        r = await SendRawAsync(port, Post("Origin: http://evil.example\r\nContent-Type: application/json\r\n"));
        Check(Code(r) == 403, "非法 Origin → 403");
        r = await SendRawAsync(port, Post("Origin: http://127.0.0.1:1\r\nContent-Type: application/json\r\n"));
        Check(Code(r) == 403, "端口不匹配的 Origin → 403");
        r = await SendRawAsync(port, Post($"Origin: {origin}\r\nContent-Type: text/plain\r\n"));
        Check(Code(r) == 415, "Content-Type 非 JSON → 415");
        r = await SendRawAsync(port, Post($"Origin: {origin}\r\n"));
        Check(Code(r) == 415, "缺 Content-Type → 415");
        r = await SendRawAsync(port, Post($"Origin: {origin}\r\nContent-Type: application/json; charset=utf-8\r\n"));
        Check(Code(r) == 200 && r.Contains("\"ok\":true", StringComparison.Ordinal),
            "带 charset 的 application/json 接受");
        Check(calls.Contains("ping"), "命令进入处理器");

        // 3) 长度/解析边界
        r = await SendRawAsync(port,
            $"POST /api/command HTTP/1.1\r\nHost: h\r\nAuthorization: Bearer test-token-abc\r\n" +
            $"Origin: {origin}\r\nContent-Type: application/json\r\n\r\n");
        Check(Code(r) == 411, "POST 缺 Content-Length → 411");
        r = await SendRawAsync(port,
            $"POST /api/command HTTP/1.1\r\nHost: h\r\nAuthorization: Bearer test-token-abc\r\n" +
            $"Origin: {origin}\r\nContent-Type: application/json\r\nContent-Length: 0\r\n\r\n");
        Check(Code(r) == 400, "空 body → 400");
        r = await SendRawAsync(port, Post($"Origin: {origin}\r\nContent-Type: application/json\r\n", "{bad-json"));
        Check(Code(r) == 400, "非法 JSON → 400");
        r = await SendRawAsync(port,
            $"POST /api/command HTTP/1.1\r\nHost: h\r\nAuthorization: Bearer test-token-abc\r\n" +
            $"Origin: {origin}\r\nContent-Type: application/json\r\n" +
            $"Content-Length: {RemoteServer.DefaultMaxBodyBytes + 1}\r\n\r\n");
        Check(Code(r) == 413, "Content-Length 超上限 → 413（未读 body 即拒绝）");
        r = await SendRawAsync(port,
            $"POST /api/command HTTP/1.1\r\nHost: h\r\nAuthorization: Bearer test-token-abc\r\n" +
            $"Origin: {origin}\r\nContent-Type: application/json\r\nContent-Length: 30\r\n\r\n{{\"a\":1}}",
            halfClose: true);
        Check(Code(r) == 400, "body 提前 EOF → 400（补零不算完整数据）");

        // 4) 头/协议边界
        r = await SendRawAsync(port, Get("/api/status",
            "Authorization: Bearer test-token-abc\r\nAuthorization: Bearer test-token-abc\r\n"));
        Check(Code(r) == 400, "重复 header → 400");
        r = await SendRawAsync(port,
            $"POST /api/command HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n" +
            $"Authorization: Bearer test-token-abc\r\nOrigin: {origin}\r\nContent-Type: application/json\r\n\r\n");
        Check(Code(r) == 400, "Transfer-Encoding: chunked → 400");
        r = await SendRawAsync(port, Get("/api/status", $"X-Pad: {new string('a', RemoteServer.MaxHeaderBytes + 16)}\r\n"));
        Check(Code(r) == 431, "请求头超上限 → 431");

        // 5) 路由边界
        r = await SendRawAsync(port, Get("/api/unknown"));
        Check(Code(r) == 401, "未知 /api/* 无 token 同样 401");
        r = await SendRawAsync(port, Get("/api/unknown", "Authorization: Bearer test-token-abc\r\n"));
        Check(Code(r) == 404, "未知 /api/* 带 token → 404");
        r = await SendRawAsync(port, Get("/"));
        Check(Code(r) == 302 && r.Contains("Location: /mobile", StringComparison.OrdinalIgnoreCase),
            "GET / → 302 /mobile");

        await server.StopAsync();
        Check(!server.IsRunning, "StopAsync 后不再监听");

        // 6) header 超时 → 408
        using (var slow = new RemoteServer(IPAddress.Loopback, 0, "mobile.html", handler,
                   fixedToken: "t", headerTimeout: TimeSpan.FromMilliseconds(300)))
        {
            slow.Start();
            var r408 = await SendRawAsync(slow.Port, "");
            Check(Code(r408) == 408, "慢 header 在超时内收到 408 并断开");
            await slow.StopAsync();
        }

        // 7) 不指定固定 token 时每次启动随机生成
        using (var fresh = new RemoteServer(IPAddress.Loopback, 0, "mobile.html", handler))
        {
            fresh.Start();
            Check(fresh.Token.Length == 64 && fresh.Token.All(Uri.IsHexDigit), "未指定固定 token 时生成 64 位随机十六进制");
            await fresh.StopAsync();
        }
    }

    private static async Task<string> SendRawAsync(int port, string request, bool halfClose = false)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var stream = client.GetStream();
        if (request.Length > 0)
        {
            var bytes = Encoding.UTF8.GetBytes(request);
            await stream.WriteAsync(bytes);
        }
        if (halfClose)
            client.Client.Shutdown(SocketShutdown.Send);

        using var ms = new MemoryStream();
        var buf = new byte[4096];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            while (true)
            {
                int n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), cts.Token);
                if (n <= 0) break;
                ms.Write(buf, 0, n);
            }
        }
        catch (OperationCanceledException)
        {
            // 超时：返回已收到的部分，由断言判失败。
        }
        catch (IOException)
        {
            // 服务端在未读完请求体时直接拒绝并关闭连接，客户端会收到 RST/连接被重置；
            // 已写入缓冲区的响应仍然保留，交给断言判断。
        }
        catch (SocketException)
        {
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static int Code(string response)
    {
        if (response.Length == 0) return -1;
        int sp1 = response.IndexOf(' ');
        if (sp1 < 0) return -1;
        int sp2 = response.IndexOf(' ', sp1 + 1);
        var num = sp2 < 0 ? response[(sp1 + 1)..].Trim() : response[(sp1 + 1)..sp2];
        return int.TryParse(num, NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? code : -1;
    }
}

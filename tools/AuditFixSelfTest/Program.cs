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
        RunWaveCsv();
        RunCyclePeakAnalyzer();
        RunSpdController();
        RunPresetProfileNormalize();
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

    // ---------------- 连接失败路径：异常类型与资源回收 ----------------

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

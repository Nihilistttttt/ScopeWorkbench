using System.Globalization;
using System.Text;
using ScopeWorkbench.Analysis;
using ScopeWorkbench.Services;

namespace CalibrationCli;

/// <summary>
/// 自动校准 CLI（用户与我共用的无界面入口）：
/// <list type="bullet">
///   <item><c>analyze &lt;csv&gt; --nominal 1.0 --freq 1000</c>：对一份示波器 CSV 做客观点评（离线）。</item>
///   <item><c>calibrate --scope &lt;host&gt; --dg &lt;host|resource&gt; --channel 1 --nominal 1.0 --freqs 10,100,1k,…</c>：实机闭环校准并写入校准表。</item>
///   <item><c>list / lookup / delete / export / import</c>：查看/管理校准表。</item>
///   <item><c>plan --dg-vpp … --dg-offset … --nominal … --ch1 … --ch2 …</c>：不接仪器，验证规划器下一步（调试用）。</item>
/// </list>
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0) { PrintHelp(); return 2; }
        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "analyze" => CmdAnalyze(args.Skip(1).ToArray()),
                "calibrate" => CmdCalibrate(args.Skip(1).ToArray()),
                "list" => CmdList(args.Skip(1).ToArray()),
                "lookup" => CmdLookup(args.Skip(1).ToArray()),
                "delete" => CmdDelete(args.Skip(1).ToArray()),
                "export" => CmdExport(args.Skip(1).ToArray()),
                "import" => CmdImport(args.Skip(1).ToArray()),
                "plan" => CmdPlan(args.Skip(1).ToArray()),
                "help" or "-h" or "--help" => Help(),
                _ => Unknown(args[0]),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("错误: " + ex.Message);
            return 1;
        }
    }

    private static int Help() { PrintHelp(); return 0; }

    private static int Unknown(string cmd)
    {
        Console.Error.WriteLine("未知命令: " + cmd);
        PrintHelp();
        return 2;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            CalibrationCli — ScopeWorkbench 自动校准（差分双通道 / 单通道）CLI
            用法:
              analyze <csv> --nominal <Vpp> [--mode diff|single] [--scope-ch 1|2] [--arm-ratio <系数>] [--freq <Hz>] [--tol-vpp 0.01] [--tol-offset 0.01] [--tol-imbalance 0.01] [--tol-phase 5] [--tol-freq 0.01] [--json]
                      （差分模式：默认 --nominal 为每臂目标；给了 --arm-ratio 则按 标称×系数 换算每臂目标，本电路默认 0.5。
                        单通道模式：--nominal 即被测示波器通道（--scope-ch，默认 CH1）的目标 Vpp，CSV 取 ch{scope-ch}_v 列）
              plan --dg-vpp <V> --dg-offset <V> --nominal <Vpp> [--mode diff|single] [--scope-ch 1|2] [--arm-ratio <系数>]
                   --ch1 <Vpp> --ch2 <Vpp> --mean1 <V> --mean2 <V> [--freq <Hz>] [--measured-freq <Hz>]
                   （单通道模式只需 --scope-ch 对应的 ch1 或 ch2 及对应 mean1/mean2；目标均值 0V）
              calibrate --scope <host> --dg <host|resource> --channel <1|2> --nominal <Vpp> --freqs <a,b,c 支持 1k/1M 后缀>
                        [--mode diff|single] [--scope-ch 1|2] [--arm-ratio 0.5] [--max-iter 6] [--points 1000] [--periods 5]
                        [--csv-dir <dir>] [--store <json 路径>] [--no-store]
                        [--tol-vpp ..] [--tol-offset ..] [--tol-imbalance ..] [--tol-phase ..] [--tol-freq ..]
                        （差分模式：--nominal = 差分输出峰峰值/单端输入幅度；每臂目标 = 标称 × --arm-ratio，本电路 0.5、通用 1.0。
                          单通道模式：--nominal = 示波器 CH1/CH2（--scope-ch，默认 CH1）目标峰峰值，均值目标 0V，系数恒 1.0）
              list [--store <json>]
              lookup --channel <1|2> --nominal <Vpp> --freq <Hz> [--mode diff|single] [--scope-ch 1|2] [--arm-ratio 0.5] [--store <json>]
              delete --channel <1|2> --nominal <Vpp> --freq <Hz> [--mode diff|single] [--scope-ch 1|2] [--arm-ratio 0.5] [--store <json>]
              export <csv> [--store <json>]
              import <csv> [--store <json>]
            """);
    }

    // ---------------- analyze / plan ----------------

    private static int CmdAnalyze(string[] a)
    {
        if (a.Length == 0) { Console.Error.WriteLine("analyze 需要 CSV 路径"); return 2; }
        var csv = a[0];
        var opt = ParseArgs(a.Skip(1).ToArray());
        var (mode, scopeCh, _) = ModeFromArgs(opt);
        bool single = mode == CalibrationMode.Single;
        double nominal = single ? ReqDouble(opt, "nominal") : PerArmNominal(opt);
        double freq = OptDouble(opt, "freq", 0);
        var tol = TolFromArgs(opt);
        var data = WaveCsv.Parse(csv);
        if (data == null) { Console.Error.WriteLine($"CSV 解析失败: {csv}"); return 1; }
        var m = CalibrationAnalyzer.Analyze(data, nominal, freq, tol, mode, scopeCh);
        if (opt.Flags.Contains("json"))
        {
            Console.WriteLine(ToJson(m));
        }
        else
        {
            Console.WriteLine(single
                ? string.Create(CultureInfo.InvariantCulture, $"单通道 CH{scopeCh} 标称 {nominal} Vpp @ {freq} Hz：{m.Describe()}")
                : string.Create(CultureInfo.InvariantCulture, $"标称 {nominal} Vpp @ {freq} Hz：{m.Describe()}"));
            PrintMetrics(m);
        }
        return m.Success ? 0 : 1;
    }

    private static int CmdPlan(string[] a)
    {
        var opt = ParseArgs(a);
        var (mode, scopeCh, _) = ModeFromArgs(opt);
        bool single = mode == CalibrationMode.Single;
        double nominal = single ? ReqDouble(opt, "nominal") : PerArmNominal(opt);
        double freq = OptDouble(opt, "freq", 1000);
        double dgVpp = ReqDouble(opt, "dg-vpp");
        double dgOffset = OptDouble(opt, "dg-offset", 0);
        double measFreq = OptDouble(opt, "measured-freq", freq);
        int n = 1000;
        double span = freq > 0 ? 3.0 / freq : 0.003;
        var times = new double[n];
        var toc = TolFromArgs(opt);
        CalibrationMetrics m;
        if (single)
        {
            // 单通道：合成一路被测正弦（按 --scope-ch 取 ch1/mean1 或 ch2/mean2）
            double chVpp = scopeCh == 2 ? ReqDouble(opt, "ch2") : ReqDouble(opt, "ch1");
            double mean = scopeCh == 2 ? OptDouble(opt, "mean2", 0) : OptDouble(opt, "mean1", 0);
            var volts = new double[n];
            for (int i = 0; i < n; i++)
            {
                times[i] = span * i / n;
                volts[i] = mean + chVpp / 2 * Math.Sin(2 * Math.PI * measFreq * times[i]);
            }
            m = CalibrationAnalyzer.AnalyzeSingle(times, volts, nominal, freq, toc, scopeCh);
        }
        else
        {
            // 差分：合成两路反相正弦交给正式分析器，再让规划器算下一步
            var ch1 = new double[n];
            var ch2 = new double[n];
            for (int i = 0; i < n; i++)
            {
                times[i] = span * i / n;
                double ph = 2 * Math.PI * measFreq * times[i];
                ch1[i] = OptDouble(opt, "mean1", 0) + ReqDouble(opt, "ch1") / 2 * Math.Sin(ph);
                ch2[i] = OptDouble(opt, "mean2", 0) - ReqDouble(opt, "ch2") / 2 * Math.Sin(ph);
            }
            m = CalibrationAnalyzer.Analyze(times, ch1, ch2, nominal, freq, toc);
        }
        int maxIter = (int)OptDouble(opt, "max-iter", 6);
        var step = CalibrationPlanner.NextStep(dgVpp, dgOffset, m, toc, 1, maxIter);
        Console.WriteLine(m.Describe());
        Console.WriteLine($"Done={step.Done} ({step.Reason}) → DG Vpp={step.DgVpp:G6} 偏置={step.DgOffset:G6} " +
                          $"增益估计 amp={step.AmpGain:G5} off={step.OffsetGain:G5}");
        return 0;
    }

    // ---------------- calibrate ----------------

    private static int CmdCalibrate(string[] a)
    {
        var opt = ParseArgs(a);
        var scopeHost = Req(opt, "scope");
        var dgArg = Req(opt, "dg");
        int channel = (int)ReqDouble(opt, "channel");
        double nominal = ReqDouble(opt, "nominal");
        var (mode, scopeCh, armRatio) = ModeFromArgs(opt);
        bool single = mode == CalibrationMode.Single;
        double perArmTarget = CalibrationAdapter.PerArmTarget(nominal, armRatio);
        var freqs = Req(opt, "freqs").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => ParseFrequency(s.Trim())).ToList();
        var tol = TolFromArgs(opt);
        var runOpt = new CalibrationRunOptions
        {
            Points = (int)OptDouble(opt, "points", 1000),
            MaxIterations = (int)OptDouble(opt, "max-iter", 6),
            SettleMs = (int)OptDouble(opt, "settle-ms", 400),
            Periods = OptDouble(opt, "periods", ScopeRanging.DefaultPeriods),
            Mode = mode,
            TargetScopeChannel = scopeCh,
            ArmRatio = armRatio,
            CsvDirectory = opt.GetValueOrDefault("csv-dir"),
            Tolerances = tol,
        };
        Console.WriteLine(single
            ? string.Create(CultureInfo.InvariantCulture, $"单通道 CH{scopeCh} 标称 {nominal:G6} Vpp（该路目标峰峰值，均值目标 0V）→ DG CH{channel} 输出校准（系数恒 1.0）")
            : string.Create(CultureInfo.InvariantCulture, $"标称差分 {nominal:G6} Vpp × 每臂系数 {armRatio:G6} → 每臂目标 {perArmTarget:G6} Vpp（DG CH{channel}）"));
        bool noStore = opt.Flags.Contains("no-store");
        var storePath = opt.GetValueOrDefault("store");
        var table = CalibrationStore.Load(storePath);

        using var scope = new ScopeClient();
        scope.Connect(scopeHost);
        using var dg = new DgController();
        dg.Open(dgArg);

        var runner = new CalibrationRunner(scope, dg);
        var results = runner.Run(channel, nominal, freqs, runOpt,
            seedLookup: f =>
            {
                var e = CalibrationStore.Find(table, channel, nominal, f, armRatio, mode, scopeCh);
                return e == null ? null : (e.DgVpp, e.DgOffset);
            },
            log: line => Console.WriteLine(line),
            progress: info =>
            {
                if (!info.Metrics.Success)
                    Console.WriteLine($"    · 迭代 {info.Index + 1}: {info.Metrics.Error}");
            });

        int ok = 0, pass = 0;
        foreach (var r in results)
        {
            if (r.Success && r.Entry != null)
            {
                ok++;
                if (r.Entry.Pass) pass++;
                if (!noStore)
                {
                    CalibrationStore.Upsert(table, r.Entry);
                    CalibrationStore.Save(table, storePath);
                }
                if (single)
                {
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"结果 [{r.FrequencyHz:G6} Hz] {(r.Entry.Pass ? "达标" : "未达标")}：单通道 CH{scopeCh} 目标 {r.PerArmTargetVpp:G6} Vpp（标称 {r.NominalVpp:G6}）→ " +
                        $"DG {r.Entry.DgVpp:G6} Vpp / 偏置 {r.Entry.DgOffset:G6} V → CH{scopeCh} {r.Entry.Ch1Vpp + r.Entry.Ch2Vpp:G5} Vpp（均 {r.Entry.Ch1Mean + r.Entry.Ch2Mean:G5} V），迭代 {r.Entry.Iterations} 次，评分 {r.Entry.Score:0.000}（{r.StopReason}，CSV×{r.CsvPaths.Count}）"));
                }
                else
                {
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"结果 [{r.FrequencyHz:G6} Hz] {(r.Entry.Pass ? "达标" : "未达标")}：每臂目标 {r.PerArmTargetVpp:G6} Vpp（标称 {r.NominalVpp:G6} × {r.ArmRatio:G6}）→ " +
                        $"DG {r.Entry.DgVpp:G6} Vpp / 偏置 {r.Entry.DgOffset:G6} V " +
                        $"→ CH1 {r.Entry.Ch1Vpp:G5} / CH2 {r.Entry.Ch2Vpp:G5} Vpp，迭代 {r.Entry.Iterations} 次，评分 {r.Entry.Score:0.000}（{r.StopReason}，CSV×{r.CsvPaths.Count}）"));
                }
            }
            else
            {
                Console.WriteLine($"结果 [{r.FrequencyHz:G6} Hz] 失败：{r.Error}");
            }
        }
        if (!noStore && ok > 0)
            Console.WriteLine($"校准表已保存：{(string.IsNullOrWhiteSpace(storePath) ? CalibrationStore.DefaultPath : storePath)}（{table.Entries.Count} 条）");
        return ok == results.Count ? 0 : 1;
    }

    // ---------------- 校准表 ----------------

    private static int CmdList(string[] a)
    {
        var opt = ParseArgs(a);
        var table = CalibrationStore.Load(opt.GetValueOrDefault("store"));
        var list = CalibrationStore.Sorted(table);
        var storeDisplay = opt.GetValueOrDefault("store");
        Console.WriteLine($"校准表：{(string.IsNullOrWhiteSpace(storeDisplay) ? CalibrationStore.DefaultPath : storeDisplay)}（{list.Count} 条）");
        Console.WriteLine("CH  Mode   Nominal    Arm   FreqHz      DgVpp     DgOffset   CH1Vpp    CH2Vpp    Phase°   Score   Pass  Iter  UpdatedAt");
        foreach (var e in list)
        {
            var mode = CalibrationAdapter.NormalizeMode(e.Mode);
            string modeText = mode == CalibrationMode.Single
                ? "单CH" + CalibrationAdapter.NormalizeTargetChannel(mode, e.TargetScopeChannel).ToString(CultureInfo.InvariantCulture)
                : "差分";
            string ch1 = mode == CalibrationMode.Single && e.TargetScopeChannel != 1 ? "-" : e.Ch1Vpp.ToString("G5", CultureInfo.InvariantCulture);
            string ch2 = mode == CalibrationMode.Single && e.TargetScopeChannel != 2 ? "-" : e.Ch2Vpp.ToString("G5", CultureInfo.InvariantCulture);
            string phase = mode == CalibrationMode.Single ? "-" : e.PhaseDiffDeg.ToString("0.0", CultureInfo.InvariantCulture);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{e.Channel,-3} {modeText,-5} {e.NominalVpp,-10:G6} {CalibrationAdapter.EffectiveArmRatio(mode, e.ArmRatio),-5:G4} {e.FrequencyHz,-11:G6} {e.DgVpp,-9:G6} {e.DgOffset,-10:G6} {ch1,-9} {ch2,-9} {phase,-8} {e.Score,-7:0.000} {(e.Pass ? "1" : "0"),-5} {e.Iterations,-5} {e.UpdatedAt}"));
        }
        return 0;
    }

    private static int CmdLookup(string[] a)
    {
        var opt = ParseArgs(a);
        int channel = (int)ReqDouble(opt, "channel");
        double nominal = ReqDouble(opt, "nominal");
        double freq = ParseFrequency(Req(opt, "freq"));
        var (mode, scopeCh, armRatio) = ModeFromArgs(opt);
        var table = CalibrationStore.Load(opt.GetValueOrDefault("store"));
        var e = CalibrationStore.Find(table, channel, nominal, freq, armRatio, mode, scopeCh);
        if (e == null)
        {
            Console.WriteLine(mode == CalibrationMode.Single
                ? string.Create(CultureInfo.InvariantCulture, $"未找到校准记录：DG CH{channel} 单通道 CH{scopeCh} 标称 {nominal:G6} Vpp @ {freq:G6} Hz")
                : string.Create(CultureInfo.InvariantCulture, $"未找到校准记录：DG CH{channel} 标称差分 {nominal:G6} Vpp × {armRatio:G6} @ {freq:G6} Hz"));
            return 3;
        }
        Console.WriteLine(ToJson(e));
        return 0;
    }

    private static int CmdDelete(string[] a)
    {
        var opt = ParseArgs(a);
        int channel = (int)ReqDouble(opt, "channel");
        double nominal = ReqDouble(opt, "nominal");
        double freq = ParseFrequency(Req(opt, "freq"));
        var (mode, scopeCh, armRatio) = ModeFromArgs(opt);
        var path = opt.GetValueOrDefault("store");
        var table = CalibrationStore.Load(path);
        bool removed = CalibrationStore.Remove(table, channel, nominal, freq, armRatio, mode, scopeCh);
        if (removed) CalibrationStore.Save(table, path);
        Console.WriteLine(removed ? "已删除" : "未找到匹配记录");
        return removed ? 0 : 3;
    }

    private static int CmdExport(string[] a)
    {
        if (a.Length == 0) { Console.Error.WriteLine("export 需要输出 CSV 路径"); return 2; }
        var opt = ParseArgs(a.Skip(1).ToArray());
        var table = CalibrationStore.Load(opt.GetValueOrDefault("store"));
        CalibrationStore.ExportCsv(table, a[0]);
        Console.WriteLine($"已导出 {CalibrationStore.Sorted(table).Count} 条 → {a[0]}");
        return 0;
    }

    private static int CmdImport(string[] a)
    {
        if (a.Length == 0) { Console.Error.WriteLine("import 需要 CSV 路径"); return 2; }
        var opt = ParseArgs(a.Skip(1).ToArray());
        var path = opt.GetValueOrDefault("store");
        var table = CalibrationStore.Load(path);
        var (added, replaced, entries) = CalibrationStore.ImportCsv(table, a[0]);
        CalibrationStore.Save(table, path);
        Console.WriteLine($"导入 {entries.Count} 条：新增 {added}，覆盖 {replaced}；校准表现有 {table.Entries.Count} 条");
        return 0;
    }

    // ---------------- 公共 ----------------

    private sealed class Opt
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? GetValueOrDefault(string key) => Values.TryGetValue(key, out var v) ? v : null;
    }

    private static Opt ParseArgs(string[] args)
    {
        var opt = new Opt();
        for (int i = 0; i < args.Length; i++)
        {
            var s = args[i];
            if (!s.StartsWith("--", StringComparison.Ordinal)) continue;
            var key = s[2..];
            if (key is "json" or "no-store")
            {
                opt.Flags.Add(key);
                continue;
            }
            if (i + 1 < args.Length)
            {
                opt.Values[key] = args[++i];
            }
            else
            {
                opt.Flags.Add(key);
            }
        }
        return opt;
    }

    private static string Req(Opt opt, string key)
        => opt.Values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)
            ? v
            : throw new ArgumentException("缺少参数 --" + key);

    private static double ReqDouble(Opt opt, string key) => ParseNumber(Req(opt, key), key);

    private static double OptDouble(Opt opt, string key, double fallback)
        => opt.Values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? ParseNumber(v, key) : fallback;

    private static double ParseNumber(string raw, string name)
        => double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)
            ? v : throw new ArgumentException($"--{name} 不是有效数字: {raw}");

    /// <summary>
    /// 从 --mode / --scope-ch / --arm-ratio 解析模式、单通道目标通道与实际生效的每臂系数：
    /// 单通道（--mode single）恒 armRatio = 1.0、scopeCh 默认 CH1；差分模式 armRatio 默认本电路 0.5、scopeCh = 0。
    /// </summary>
    private static (CalibrationMode mode, int scopeCh, double armRatio) ModeFromArgs(Opt opt)
    {
        var token = opt.GetValueOrDefault("mode") ?? "diff";
        if (!CalibrationAdapter.TryParseMode(token, out var mode))
            throw new ArgumentException("--mode 只能是 diff（差分双通道）或 single（单通道）: " + token);
        mode = CalibrationAdapter.NormalizeMode(mode);
        int scopeCh = CalibrationAdapter.NormalizeTargetChannel(mode, (int)OptDouble(opt, "scope-ch", 1));
        double armRatio = CalibrationAdapter.EffectiveArmRatio(mode, OptDouble(opt, "arm-ratio", CalibrationAdapter.CircuitPerArmRatio));
        return (mode, scopeCh, armRatio);
    }

    /// <summary>analyze/plan 的每臂目标（差分）：默认 --nominal 即每臂目标（旧行为）；若给 --arm-ratio 则按 标称×系数 换算。</summary>
    private static double PerArmNominal(Opt opt)
    {
        double nominal = ReqDouble(opt, "nominal");
        if (opt.Values.ContainsKey("arm-ratio"))
            return CalibrationAdapter.PerArmTarget(nominal, OptDouble(opt, "arm-ratio", CalibrationAdapter.CircuitPerArmRatio));
        return nominal;
    }

    private static double ParseFrequency(string raw)
    {
        var s = raw.Trim();
        double mul = 1;
        if (s.EndsWith("MHz", StringComparison.OrdinalIgnoreCase)) { mul = 1e6; s = s[..^3]; }
        else if (s.EndsWith("kHz", StringComparison.OrdinalIgnoreCase)) { mul = 1e3; s = s[..^3]; }
        else if (s.EndsWith("Hz", StringComparison.OrdinalIgnoreCase)) { s = s[..^2]; }
        else if (s.EndsWith("M", StringComparison.OrdinalIgnoreCase)) { mul = 1e6; s = s[..^1]; }
        else if (s.EndsWith("k", StringComparison.OrdinalIgnoreCase)) { mul = 1e3; s = s[..^1]; }
        if (!double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !(v > 0))
            throw new ArgumentException("频率无效: " + raw);
        return v * mul;
    }

    private static CalibrationTolerances TolFromArgs(Opt opt)
    {
        var tol = new CalibrationTolerances();
        if (opt.Values.ContainsKey("tol-vpp")) tol.VppRelative = OptDouble(opt, "tol-vpp", tol.VppRelative);
        if (opt.Values.ContainsKey("tol-offset")) tol.OffsetAbsV = OptDouble(opt, "tol-offset", tol.OffsetAbsV);
        if (opt.Values.ContainsKey("tol-imbalance")) tol.ImbalanceRelative = OptDouble(opt, "tol-imbalance", tol.ImbalanceRelative);
        if (opt.Values.ContainsKey("tol-phase")) tol.PhaseDeg = OptDouble(opt, "tol-phase", tol.PhaseDeg);
        if (opt.Values.ContainsKey("tol-freq")) tol.FrequencyRelative = OptDouble(opt, "tol-freq", tol.FrequencyRelative);
        tol.Normalize();
        return tol;
    }

    private static void PrintMetrics(CalibrationMetrics m)
    {
        if (m.IsSingle)
        {
            int ch = m.TargetScopeChannel == 2 ? 2 : 1;
            double e = ch == 2 ? m.VppErrorCh2Rel : m.VppErrorCh1Rel;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  CH{ch} Vpp={m.TargetVpp:G6}（误差 {e:P2}，目标 {m.NominalVpp:G6}） 均值={m.TargetMean:G6} V（目标 0V，偏置误差 {m.OffsetErrorV:G4} V）\n" +
                $"  单通道模式：不评估不平衡/相位；实测频率={m.MeasuredFrequencyHz:G6} Hz（误差 {m.FrequencyErrorRel:P2}）\n" +
                $"  归一化：Vpp={m.NormVpp:0.000} 偏置={m.NormOffset:0.000} 频率={m.NormFrequency:0.000}\n" +
                $"  评分={m.Score:0.000}（≤1 且每项≤1 为达标） → {(m.Pass ? "达标" : "未达标")}"));
            return;
        }
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  CH1 Vpp={m.Ch1Vpp:G6}（误差 {m.VppErrorCh1Rel:P2}） 均值={m.Ch1Mean:G6} V\n" +
            $"  CH2 Vpp={m.Ch2Vpp:G6}（误差 {m.VppErrorCh2Rel:P2}） 均值={m.Ch2Mean:G6} V\n" +
            $"  不平衡={m.ImbalanceRel:P2}  差模偏置={m.OffsetErrorV:G4} V（共模 {m.CommonOffsetV:G4} V，不可调仅诊断）\n" +
            $"  相位差={m.PhaseDiffDeg:0.00}°（偏差 {m.PhaseErrorDeg:0.00}°）  实测频率={m.MeasuredFrequencyHz:G6} Hz（误差 {m.FrequencyErrorRel:P2}）\n" +
            $"  归一化：Vpp={m.NormVpp:0.000} 不平衡={m.NormImbalance:0.000} 偏置={m.NormOffset:0.000} 相位={m.NormPhase:0.000} 频率={m.NormFrequency:0.000}\n" +
            $"  评分={m.Score:0.000}（≤1 且每项≤1 为达标） → {(m.Pass ? "达标" : "未达标")}"));
    }

    private static string ToJson(CalibrationMetrics m) => System.Text.Json.JsonSerializer.Serialize(m,
        new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static string ToJson(CalibrationEntry e) => System.Text.Json.JsonSerializer.Serialize(e,
        new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}

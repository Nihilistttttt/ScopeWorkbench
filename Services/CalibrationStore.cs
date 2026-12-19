using System.Globalization;
using System.IO;
using System.Text;
using ScopeWorkbench.Analysis;

namespace ScopeWorkbench.Services;

/// <summary>
/// 一条自动校准记录：键 =（DG 通道 × 电路模式 × [单通道: 示波器通道] × 标称幅度 × 每臂系数 × 频率）
/// → 达到该目标所需的 DG 实际 Vpp/偏置 + 实测结果 + 时间。
/// <b>标称幅度口径</b>：默认适配本电路（差分双通道、单端转差分，<see cref="ArmRatio"/> = 0.5）时，
/// <see cref="NominalVpp"/> 是用户输入的<b>差分信号峰峰值（= 单端输入幅度）</b>，每臂目标 = NominalVpp × ArmRatio；
/// 通用适配（ArmRatio = 1）时 NominalVpp 是每臂峰峰值；单通道模式（<see cref="Mode"/> = Single）时
/// NominalVpp 是<b>被测示波器通道（<see cref="TargetScopeChannel"/>）的目标峰峰值</b>，系数恒为 1.0。
/// 旧版（Version 1）记录标称曾是每臂目标，<see cref="CalibrationStore.Load"/> 会按本电路 0.5 系数迁移新口径
/// （标称×2、ArmRatio=0.5）；Version 2（无模式字段）按差分双通道读取。
/// </summary>
public sealed class CalibrationEntry
{
    /// <summary>DG 通道（1 = CH1，2 = CH2）。</summary>
    public int Channel { get; set; } = 1;
    /// <summary>电路模式：Differential = 差分双通道（默认，CH1/CH2 两臂）；Single = 单通道（只校准示波器一路）。</summary>
    public CalibrationMode Mode { get; set; } = CalibrationMode.Differential;
    /// <summary>单通道模式下被测的示波器通道（1 = CH1，2 = CH2）；差分模式固定 0（不适用）。</summary>
    public int TargetScopeChannel { get; set; }
    /// <summary>标称幅度（Vpp，口径由 <see cref="Mode"/> 与 <see cref="ArmRatio"/> 决定：差分模式=差分输出峰峰值/单端输入幅度；单通道模式=该路目标峰峰值）。</summary>
    public double NominalVpp { get; set; }
    /// <summary>每臂系数：每臂目标 Vpp = NominalVpp × ArmRatio（本电路 0.5；通用 1；单通道恒 1；旧版缺失按 1）。</summary>
    public double ArmRatio { get; set; } = 1.0;
    /// <summary>频点（Hz）。</summary>
    public double FrequencyHz { get; set; }
    /// <summary>最佳 DG 实际 Vpp。</summary>
    public double DgVpp { get; set; }
    /// <summary>最佳 DG 实际偏置（V）。</summary>
    public double DgOffset { get; set; }
    public double Ch1Vpp { get; set; }
    public double Ch2Vpp { get; set; }
    public double Ch1Mean { get; set; }
    public double Ch2Mean { get; set; }
    public double MeasuredFrequencyHz { get; set; }
    public double PhaseDiffDeg { get; set; }
    public double Score { get; set; }
    public bool Pass { get; set; }
    public int Iterations { get; set; }
    /// <summary>ISO 8601 时间戳（本地时间 "O"）。</summary>
    public string UpdatedAt { get; set; } = "";
    /// <summary>来源：auto / manual / import。</summary>
    public string Source { get; set; } = "auto";

    /// <summary>[12-19 couple] 双通道耦合的耦合相位差（°）；非 couple 模式为 0（JSON 兼容，旧记录无此字段）。</summary>
    public double CoupleDevDeg { get; set; }
}

/// <summary>校准表文件内容（calibration.json）。</summary>
public sealed class CalibrationTable
{
    public int Version { get; set; } = CalibrationStore.CurrentVersion;
    public List<CalibrationEntry> Entries { get; set; } = new();
}

/// <summary>
/// 校准表持久化 + 查表/编辑 + CSV 导入导出（纯 BCL，无界面/无仪器）。
/// 落盘走 <see cref="JsonFileStore"/>（原子替换 + .bak 备份 + 损坏隔离），默认路径
/// <c>%APPDATA%\ScopeWorkbench\calibration.json</c>；测试/CLI 可通过 path 参数指定其他文件。
/// </summary>
public static class CalibrationStore
{
    /// <summary>键匹配的相对容差（0.1%）：1000 与 1000.0 视为同一频点；不同档位不会误配。</summary>
    public const double KeyRelativeTolerance = 1e-3;

    /// <summary>当前校准表文件版本（2 = 标称口径带每臂系数 ArmRatio；3 = 增加电路模式 Mode / 单通道 TargetScopeChannel）。</summary>
    public const int CurrentVersion = 3;

    /// <summary>默认校准表路径。</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScopeWorkbench", "calibration.json");

    /// <summary>读取校准表；不存在/损坏时返回空表（JsonFileStore 会把损坏归档并发出告警）。
    /// Version 1 旧表按本电路 0.5 每臂系数迁移到新口径（旧 Nominal 是每臂目标 → 新 Nominal=旧/0.5、ArmRatio=0.5）。</summary>
    public static CalibrationTable Load(string? path = null)
    {
        var file = string.IsNullOrWhiteSpace(path) ? DefaultPath : path!;
        var result = JsonFileStore.Load<CalibrationTable>(file);
        if (result.Status == JsonLoadStatus.Loaded && result.Value != null)
        {
            var table = result.Value;
            table.Entries ??= new List<CalibrationEntry>();
            table.Entries.RemoveAll(e => e == null);
            if (table.Version < 2)
            {
                foreach (var e in table.Entries)
                {
                    if (!(e.NominalVpp > 0) || !double.IsFinite(e.NominalVpp))
                    {
                        e.ArmRatio = 1.0;
                        continue;
                    }
                    // 旧口径：NominalVpp 是每臂目标；换成新口径的差分标称（本电路每臂=标称×0.5）
                    e.NominalVpp = e.NominalVpp / CalibrationAdapter.CircuitPerArmRatio;
                    e.ArmRatio = CalibrationAdapter.CircuitPerArmRatio;
                }
                table.Version = 2;
            }
            if (table.Version < 3)
            {
                // v2 → v3：新增电路模式（旧记录一律按差分双通道、无单通道目标通道），标称/系数口径不变
                foreach (var e in table.Entries)
                {
                    e.Mode = CalibrationMode.Differential;
                    e.TargetScopeChannel = 0;
                }
                table.Version = 3;
            }
            foreach (var e in table.Entries)
                NormalizeEntry(e);
            return table;
        }
        return new CalibrationTable();
    }

    private static double NormalizeEntryRatio(CalibrationEntry e)
    {
        // 旧版/手写缺字段是 0（或非有限）→ 视为通用每臂口径 1.0；否则夹到合法正数
        if (!double.IsFinite(e.ArmRatio) || e.ArmRatio <= 0) return 1.0;
        return Math.Clamp(e.ArmRatio, CalibrationAdapter.MinArmRatio, CalibrationAdapter.MaxArmRatio);
    }

    /// <summary>归一化记录的模式/单通道目标通道/每臂系数（单通道系数恒 1.0，目标通道夹到 1/2）。</summary>
    private static CalibrationEntry NormalizeEntry(CalibrationEntry e)
    {
        e.Mode = CalibrationAdapter.NormalizeMode(e.Mode);
        e.TargetScopeChannel = CalibrationAdapter.NormalizeTargetChannel(e.Mode, e.TargetScopeChannel);
        e.ArmRatio = e.Mode == CalibrationMode.Single ? CalibrationAdapter.DirectPerArmRatio : NormalizeEntryRatio(e);
        return e;
    }

    /// <summary>原子保存校准表。</summary>
    public static bool Save(CalibrationTable table, string? path = null)
    {
        var file = string.IsNullOrWhiteSpace(path) ? DefaultPath : path!;
        table.Entries ??= new List<CalibrationEntry>();
        return JsonFileStore.Save(file, table);
    }

    /// <summary>
    /// 键相等判定：同 DG 通道、同电路模式、同标称幅度与频率（相对容差内）；
    /// 单通道模式还须同目标示波器通道（<paramref name="targetScopeChannel"/>，默认 CH1），每臂系数恒 1；
    /// 差分双通道模式在给了每臂系数时也须一致。未给 <paramref name="mode"/> 视为差分双通道（旧口径）。
    /// </summary>
    public static bool SameKey(CalibrationEntry e, int channel, double nominalVpp, double frequencyHz,
        double? armRatio = null, CalibrationMode? mode = null, int? targetScopeChannel = null)
    {
        if (e == null || e.Channel != channel || !NearlyEqual(e.NominalVpp, nominalVpp) || !NearlyEqual(e.FrequencyHz, frequencyHz))
            return false;
        var wantMode = CalibrationAdapter.NormalizeMode(mode ?? CalibrationMode.Differential);
        var entryMode = CalibrationAdapter.NormalizeMode(e.Mode);
        if (entryMode != wantMode) return false;
        if (wantMode == CalibrationMode.Single)
        {
            int wantCh = CalibrationAdapter.NormalizeTargetChannel(wantMode, targetScopeChannel ?? 1);
            return CalibrationAdapter.NormalizeTargetChannel(entryMode, e.TargetScopeChannel) == wantCh;
        }
        if (armRatio.HasValue)
        {
            double a = NormalizeEntryRatio(e);
            double b = CalibrationAdapter.NormalizeRatio(armRatio.Value);
            return Math.Abs(a - b) <= 1e-6 * Math.Max(1.0, Math.Max(a, b));
        }
        return true;
    }

    private static bool NearlyEqual(double a, double b)
    {
        if (!double.IsFinite(a) || !double.IsFinite(b)) return false;
        double scale = Math.Max(Math.Abs(a), Math.Abs(b));
        return Math.Abs(a - b) <= Math.Max(1e-9, KeyRelativeTolerance * scale);
    }

    /// <summary>
    /// 查表：找到键匹配的最近一条；没有返回 null。armRatio 给定时差分模式只匹配该每臂系数口径；
    /// mode = Single 时按（DG 通道, 单通道, 目标示波器通道, 标称, 频率）匹配。
    /// </summary>
    public static CalibrationEntry? Find(CalibrationTable? table, int channel, double nominalVpp, double frequencyHz,
        double? armRatio = null, CalibrationMode? mode = null, int? targetScopeChannel = null)
    {
        if (table == null || table.Entries == null) return null;
        CalibrationEntry? best = null;
        double bestDist = double.MaxValue;
        foreach (var e in table.Entries)
        {
            if (e == null || !SameKey(e, channel, nominalVpp, frequencyHz, armRatio, mode, targetScopeChannel)) continue;
            double dNom = Math.Abs(e.NominalVpp - nominalVpp) / Math.Max(Math.Abs(nominalVpp), 1e-9);
            double dFreq = Math.Abs(e.FrequencyHz - frequencyHz) / Math.Max(Math.Abs(frequencyHz), 1e-9);
            double dist = dNom + dFreq;
            if (dist < bestDist) { bestDist = dist; best = e; }
        }
        return best;
    }

    /// <summary>插入或覆盖（按含模式/单通道目标/每臂系数的键匹配）；返回实际写入表中的对象。</summary>
    public static CalibrationEntry Upsert(CalibrationTable table, CalibrationEntry entry)
    {
        if (table.Entries == null) table.Entries = new List<CalibrationEntry>();
        NormalizeEntry(entry);
        int idx = table.Entries.FindIndex(e => e != null
            && SameKey(e, entry.Channel, entry.NominalVpp, entry.FrequencyHz, entry.ArmRatio, entry.Mode, entry.TargetScopeChannel));
        if (idx >= 0)
        {
            table.Entries[idx] = entry;
        }
        else
        {
            table.Entries.Add(entry);
        }
        return entry;
    }

    /// <summary>按键删除；返回是否删除了记录。armRatio / mode / targetScopeChannel 给定时只删对应口径。</summary>
    public static bool Remove(CalibrationTable table, int channel, double nominalVpp, double frequencyHz,
        double? armRatio = null, CalibrationMode? mode = null, int? targetScopeChannel = null)
    {
        if (table?.Entries == null) return false;
        int n = table.Entries.RemoveAll(e => e != null && SameKey(e, channel, nominalVpp, frequencyHz, armRatio, mode, targetScopeChannel));
        return n > 0;
    }

    /// <summary>按对象引用删除（页面表格选中行用）；返回是否删除。</summary>
    public static bool RemoveEntry(CalibrationTable table, CalibrationEntry? entry)
    {
        if (table?.Entries == null || entry == null) return false;
        return table.Entries.Remove(entry);
    }

    /// <summary>排序视图：先通道，再电路模式/单通道目标通道，再标称幅度，再每臂系数，再频率。</summary>
    public static List<CalibrationEntry> Sorted(CalibrationTable? table)
    {
        if (table?.Entries == null) return new List<CalibrationEntry>();
        return table.Entries
            .Where(e => e != null)
            .OrderBy(e => e.Channel)
            .ThenBy(e => (int)CalibrationAdapter.NormalizeMode(e.Mode))
            .ThenBy(e => CalibrationAdapter.NormalizeTargetChannel(e.Mode, e.TargetScopeChannel))
            .ThenBy(e => e.NominalVpp)
            .ThenBy(e => e.ArmRatio)
            .ThenBy(e => e.FrequencyHz)
            .ToList();
    }

    // ---------------- CSV 导入导出 ----------------

    private static readonly string[] CsvHeader =
    {
        "channel", "nominal_vpp", "freq_hz", "dg_vpp", "dg_offset_v",
        "ch1_vpp", "ch2_vpp", "ch1_mean_v", "ch2_mean_v",
        "phase_diff_deg", "measured_freq_hz", "score", "pass", "iterations", "updated_at", "source", "arm_ratio",
        "mode", "target_ch"
    };

    /// <summary>导出为 CSV 文本（UTF-8 无 BOM、换行 \n，数值 InvariantCulture）。</summary>
    public static string ToCsv(CalibrationTable? table)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(",", CsvHeader)).Append('\n');
        foreach (var e in Sorted(table))
        {
            sb.Append(e.Channel.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(G(e.NominalVpp)).Append(',');
            sb.Append(G(e.FrequencyHz)).Append(',');
            sb.Append(G(e.DgVpp)).Append(',');
            sb.Append(G(e.DgOffset)).Append(',');
            sb.Append(G(e.Ch1Vpp)).Append(',');
            sb.Append(G(e.Ch2Vpp)).Append(',');
            sb.Append(G(e.Ch1Mean)).Append(',');
            sb.Append(G(e.Ch2Mean)).Append(',');
            sb.Append(G(e.PhaseDiffDeg)).Append(',');
            sb.Append(G(e.MeasuredFrequencyHz)).Append(',');
            sb.Append(G(e.Score)).Append(',');
            sb.Append(e.Pass ? "1" : "0").Append(',');
            sb.Append(e.Iterations.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(CsvQuote(e.UpdatedAt)).Append(',');
            sb.Append(CsvQuote(e.Source)).Append(',');
            sb.Append(G(NormalizeEntryRatio(e))).Append(',');
            sb.Append(CalibrationAdapter.ModeToken(e.Mode)).Append(',');
            sb.Append(CalibrationAdapter.NormalizeTargetChannel(e.Mode, e.TargetScopeChannel).ToString(CultureInfo.InvariantCulture));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string G(double v) => double.IsFinite(v) ? v.ToString("G9", CultureInfo.InvariantCulture) : "";

    private static string CsvQuote(string? s)
    {
        s ??= "";
        if (s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0) return s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>解析 CSV 文本为记录列表。表头必须含 channel/nominal_vpp/freq_hz/dg_vpp/dg_offset_v，
    /// 其余列可缺省（用默认值）；非法行抛 <see cref="FormatException"/>（带行号）。</summary>
    public static List<CalibrationEntry> ParseCsv(string text)
    {
        var result = new List<CalibrationEntry>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int headerLine = -1;
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) continue;
            var cols = SplitCsvLine(lines[i]);
            if (cols.Count > 0 && cols[0].Trim().TrimStart('\uFEFF').Equals("channel", StringComparison.OrdinalIgnoreCase))
            {
                headerLine = i;
                for (int c = 0; c < cols.Count; c++)
                    index[cols[c].Trim().TrimStart('\uFEFF')] = c;
                break;
            }
        }
        if (headerLine < 0) throw new FormatException("CSV 缺少表头（首列应为 channel）");
        foreach (var req in new[] { "channel", "nominal_vpp", "freq_hz", "dg_vpp", "dg_offset_v" })
            if (!index.ContainsKey(req)) throw new FormatException("CSV 表头缺少必需列: " + req);

        for (int i = headerLine + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            var cols = SplitCsvLine(line);
            string? Cell(string name) => index.TryGetValue(name, out var c) && c < cols.Count ? cols[c].Trim() : null;
            double Req(string name)
            {
                var raw = Cell(name);
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v))
                    throw new FormatException($"CSV 第 {i + 1} 行 {name} 不是有效数字: \"{raw}\"");
                return v;
            }
            double Opt(string name, double fallback)
            {
                var raw = Cell(name);
                if (string.IsNullOrWhiteSpace(raw)) return fallback;
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v))
                    throw new FormatException($"CSV 第 {i + 1} 行 {name} 不是有效数字: \"{raw}\"");
                return v;
            }
            int channel = (int)Math.Round(Req("channel"));
            if (channel != 1 && channel != 2) throw new FormatException($"CSV 第 {i + 1} 行 channel 只能是 1 或 2: {channel}");
            var nominal = Req("nominal_vpp");
            var freq = ParseFreqCell(Cell("freq_hz"), i + 1);
            if (!(nominal > 0)) throw new FormatException($"CSV 第 {i + 1} 行 nominal_vpp 必须大于 0");
            if (!(freq > 0)) throw new FormatException($"CSV 第 {i + 1} 行 freq_hz 必须大于 0");
            int iterations = 0;
            var itRaw = Cell("iterations");
            if (!string.IsNullOrWhiteSpace(itRaw)) int.TryParse(itRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out iterations);
            var passRaw = (Cell("pass") ?? "").Trim().ToLowerInvariant();
            bool pass = passRaw is "1" or "true" or "yes" or "y" or "是" or "达标";
            // 旧 CSV 无 mode 列 → 差分双通道；无 target_ch 列 → CH1（仅单通道模式有意义）
            var mode = CalibrationAdapter.ParseMode(Cell("mode"), CalibrationMode.Differential);
            int targetScope = CalibrationAdapter.NormalizeTargetChannel(mode, (int)Math.Round(Opt("target_ch", 1)));
            result.Add(new CalibrationEntry
            {
                Channel = channel,
                Mode = mode,
                TargetScopeChannel = targetScope,
                NominalVpp = nominal,
                FrequencyHz = freq,
                DgVpp = Req("dg_vpp"),
                DgOffset = Req("dg_offset_v"),
                Ch1Vpp = Opt("ch1_vpp", 0),
                Ch2Vpp = Opt("ch2_vpp", 0),
                Ch1Mean = Opt("ch1_mean_v", 0),
                Ch2Mean = Opt("ch2_mean_v", 0),
                PhaseDiffDeg = Opt("phase_diff_deg", 0),
                MeasuredFrequencyHz = Opt("measured_freq_hz", 0),
                Score = Opt("score", 0),
                Pass = pass,
                Iterations = iterations,
                UpdatedAt = Cell("updated_at") ?? "",
                Source = string.IsNullOrWhiteSpace(Cell("source")) ? "import" : Cell("source")!,
                // 旧 CSV 无 arm_ratio 列 → 1.0（每臂=标称口径，兼容旧导出）；新导出带 arm_ratio；单通道恒 1.0
                ArmRatio = mode == CalibrationMode.Single ? CalibrationAdapter.DirectPerArmRatio : Opt("arm_ratio", 1.0),
            });
        }
        return result;
    }

    /// <summary>freq_hz 单元格：支持纯数字与带 k/M（1k=1000，1M=1e6）的手写习惯。</summary>
    private static double ParseFreqCell(string? raw, int lineNo)
    {
        var s = (raw ?? "").Trim();
        double mul = 1;
        if (s.EndsWith("MHz", StringComparison.OrdinalIgnoreCase)) { mul = 1e6; s = s[..^3]; }
        else if (s.EndsWith("kHz", StringComparison.OrdinalIgnoreCase)) { mul = 1e3; s = s[..^3]; }
        else if (s.EndsWith("Hz", StringComparison.OrdinalIgnoreCase)) { s = s[..^2]; }
        else if (s.EndsWith("M", StringComparison.OrdinalIgnoreCase)) { mul = 1e6; s = s[..^1]; }
        else if (s.EndsWith("k", StringComparison.OrdinalIgnoreCase)) { mul = 1e3; s = s[..^1]; }
        if (!double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v))
            throw new FormatException($"CSV 第 {lineNo} 行 freq_hz 不是有效数字: \"{raw}\"");
        return v * mul;
    }

    /// <summary>简易 CSV 行拆分（支持双引号包裹与 "" 转义）。</summary>
    private static List<string> SplitCsvLine(string line)
    {
        var cols = new List<string>();
        var sb = new StringBuilder();
        bool inQuote = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (inQuote)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuote = false;
                }
                else sb.Append(ch);
            }
            else if (ch == '"') inQuote = true;
            else if (ch == ',') { cols.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        cols.Add(sb.ToString());
        return cols;
    }

    /// <summary>导出 CSV 文件（先写 .tmp 再换入，避免半截文件）。</summary>
    public static void ExportCsv(CalibrationTable? table, string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp, ToCsv(table), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>导入 CSV 文件并合并进表（同键覆盖）；返回 (新增数, 覆盖数, 解析出的记录)。</summary>
    public static (int added, int replaced, List<CalibrationEntry> entries) ImportCsv(CalibrationTable table, string path)
    {
        var entries = ParseCsv(File.ReadAllText(path));
        return Merge(table, entries);
    }

    /// <summary>把记录合并进表（同键覆盖）。</summary>
    public static (int added, int replaced, List<CalibrationEntry> entries) Merge(CalibrationTable table, IEnumerable<CalibrationEntry> entries)
    {
        if (table.Entries == null) table.Entries = new List<CalibrationEntry>();
        int added = 0, replaced = 0;
        var list = new List<CalibrationEntry>();
        foreach (var e in entries)
        {
            if (e == null) continue;
            NormalizeEntry(e);
            int idx = table.Entries.FindIndex(x => x != null
                && SameKey(x, e.Channel, e.NominalVpp, e.FrequencyHz, e.ArmRatio, e.Mode, e.TargetScopeChannel));
            if (idx >= 0) { table.Entries[idx] = e; replaced++; }
            else { table.Entries.Add(e); added++; }
            list.Add(e);
        }
        return (added, replaced, list);
    }
}

/// <summary>
/// 自动校准页面参数（标称/F 列表/容差/联动阈值）的持久化，文件 &lt;APPDATA&gt;\ScopeWorkbench\calibration-ui.json。
/// </summary>
public sealed class CalibrationUiSettings
{
    public int Channel { get; set; } = 1;
    /// <summary>电路模式：Differential = 差分双通道（默认，CH1/CH2 两臂）；Single = 单通道（只校准示波器一路）。</summary>
    public CalibrationMode Mode { get; set; } = CalibrationMode.Differential;
    /// <summary>单通道模式下被测的示波器通道（1 = CH1，2 = CH2）；差分模式忽略。</summary>
    public int TargetScopeChannel { get; set; } = 1;
    public double NominalVpp { get; set; } = 1.0;
    /// <summary>true = 多幅度校准：按 AmplitudeList 逐档 × 频率列表逐点；false = 只校准 NominalVpp 单档。</summary>
    public bool MultiAmplitude { get; set; }
    /// <summary>多幅度校准的幅度列表文本（Vpp；逗号/空格分隔，或 起:步:止 区间，如 0.1:0.1:3.8；上限 200 档）。</summary>
    public string AmplitudeList { get; set; } = "0.1:0.1:3.8";
    /// <summary>电路适配每臂系数：每臂目标 = 标称 × 该系数；默认 0.5 = 本电路单端转差分（两臂各减半）；单通道恒 1。</summary>
    public double PerArmRatio { get; set; } = CalibrationAdapter.CircuitPerArmRatio;
    public string FrequencyList { get; set; } = "10, 100, 1k, 10k, 100k, 1M";
    public int MaxIterations { get; set; } = 6;
    public int Points { get; set; } = 1000;
    public CalibrationTolerances Tolerances { get; set; } = new();
    /// <summary>对应页面「联动」勾选：开启后输入 Vpp 视为标称幅度，按校准表自动换成 DG 实际值。</summary>
    public bool LinkEnabled { get; set; }
    /// <summary>手动大幅修改判定阈值：Vpp 偏离最近联动值的百分比（超过即视为手动修改，本次不覆盖）。</summary>
    public double ManualVppThresholdPct { get; set; } = 5.0;
    /// <summary>手动大幅修改判定阈值：偏置偏离最近联动值的毫伏数。</summary>
    public double ManualOffsetThresholdMv { get; set; } = 20.0;

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScopeWorkbench", "calibration-ui.json");

    public static CalibrationUiSettings Load(string? path = null)
    {
        var file = string.IsNullOrWhiteSpace(path) ? DefaultPath : path!;
        var result = JsonFileStore.Load<CalibrationUiSettings>(file);
        var s = result.Status == JsonLoadStatus.Loaded && result.Value != null ? result.Value : new CalibrationUiSettings();
        s.Tolerances ??= new CalibrationTolerances();
        s.Tolerances.Normalize();
        s.Channel = s.Channel == 2 ? 2 : 1;
        if (string.IsNullOrWhiteSpace(s.FrequencyList)) s.FrequencyList = "10, 100, 1k, 10k, 100k, 1M";
        if (string.IsNullOrWhiteSpace(s.AmplitudeList)) s.AmplitudeList = "0.1:0.1:3.8";
        s.MaxIterations = Math.Clamp(s.MaxIterations, 1, 30);
        s.Points = Math.Clamp(s.Points, 100, 1000);
        s.Mode = CalibrationAdapter.NormalizeMode(s.Mode);
        s.TargetScopeChannel = CalibrationAdapter.NormalizeTargetChannel(s.Mode, s.TargetScopeChannel);
        s.PerArmRatio = CalibrationAdapter.NormalizeRatio(s.PerArmRatio);
        s.ManualVppThresholdPct = double.IsFinite(s.ManualVppThresholdPct) ? Math.Clamp(s.ManualVppThresholdPct, 0.1, 100) : 5.0;
        s.ManualOffsetThresholdMv = double.IsFinite(s.ManualOffsetThresholdMv) ? Math.Clamp(s.ManualOffsetThresholdMv, 0.1, 1000) : 20.0;
        return s;
    }

    public bool Save(string? path = null)
    {
        var file = string.IsNullOrWhiteSpace(path) ? DefaultPath : path!;
        return JsonFileStore.Save(file, this);
    }
}

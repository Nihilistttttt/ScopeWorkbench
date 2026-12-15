using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace ScopeWorkbench.Analysis;

/// <summary>
/// CSV 波形文件的解析结果。<see cref="Times"/> 与每个通道的 <c>Volts</c> 等长；
/// 任一行缺列/坏值/时间非递增都会使整个文件按损坏返回 null（不再静默跳行）。
/// <see cref="SecPerDiv"/> / <see cref="ScaleVPerDiv"/> 来自同名 .json（读取失败不影响 CSV 本身，置 null）。
/// </summary>
public sealed record WaveCsvData(
    double[] Times,
    List<(string Name, double[] Volts)> Channels,
    double? SecPerDiv,
    double? ScaleVPerDiv);

/// <summary>
/// ScopeWorkbench 保存的 CSV 波形文件解析器（离线查看 / 波形预览窗「打开CSV」共用）。
/// 文件格式：首行列头（<c>time_s,ch1_v,ch2_v,ch3_v,ch4_v</c>，通道列数动态识别，可少于 4），
/// 之后每行逗号分隔浮点（秒、伏）。P1-2：任一行缺列/数字非法/非有限值、时间列非严格递增
/// （与 <see cref="CyclePeakAnalyzer"/> 口径一致）、或行数超上限都视为损坏文件返回 null，
/// 不再静默跳行（避免把截断当完整数据）。
/// </summary>
public static class WaveCsv
{
    /// <summary>行数防呆上限：超过视为坏文件返回 null（1 ~ 1000 万行以内合法）。</summary>
    private const long MaxRows = 10_000_000;

    private static readonly Regex ChColRegex =
        new(@"^ch(\d+)_v$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TimeColRegex =
        new(@"^time", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 同名 json 里的字段是**字符串形式**的科学计数/十进制数（"0.05"、"5E-06"），
    // 也容忍不带引号的数字写法：取冒号后到下一个逗号/换行/右花括号之间的内容，再去引号。
    private static readonly Regex TimebaseRegex =
        new(@"""timebase_s_per_div""\s*:\s*""?([^"",\r\n}]+)""?", RegexOptions.Compiled);

    private static readonly Regex ScaleRegex =
        new(@"""scale_v_per_div""\s*:\s*""?([^"",\r\n}]+)""?", RegexOptions.Compiled);

    /// <summary>
    /// 解析 CSV 波形文件。空文件 / 无有效数据行 / 超过行数上限 / IO 失败一律返回 null，
    /// 由调用方弹窗提示；同名 .json 解析失败不影响 CSV 数据本身。
    /// </summary>
    public static WaveCsvData? Parse(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;

            // ---- 列头：识别时间列 + 通道列（动态列数） ----
            string? headerLine = null;
            using (var sr = OpenText(path))
            {
                while ((headerLine = sr.ReadLine()) != null)
                {
                    if (headerLine.Trim().Length > 0) break;
                }
            }
            if (string.IsNullOrWhiteSpace(headerLine)) return null;

            var header = headerLine.Split(',').Select(h => h.Trim()).ToArray();
            int timeCol = -1;
            var channelCols = new List<(int Col, string Name)>();
            for (int i = 0; i < header.Length; i++)
            {
                if (TimeColRegex.IsMatch(header[i])) { timeCol = i; continue; }
                var m = ChColRegex.Match(header[i]);
                // ch{n}_v → CH{n}；其余非时间列按原列名保留（宽容对待手改过的文件）
                channelCols.Add((i, m.Success ? "CH" + m.Groups[1].Value : header[i]));
            }
            if (timeCol < 0 || channelCols.Count == 0) return null;

            // ---- 数据行：逐行解析，任何缺行/坏值/时间回退都按损坏拒绝 ----
            var times = new List<double>();
            var volts = channelCols.Select(_ => new List<double>()).ToList();
            long rowCount = 0;
            using (var sr = OpenText(path))
            {
                string? line;
                bool headerSkipped = false;
                while ((line = sr.ReadLine()) != null)
                {
                    // 跳过列头之前的空行与列头行（与第一遍定位 headerLine 的口径一致）。
                    if (!headerSkipped)
                    {
                        if (line.Trim().Length == 0) continue;
                        headerSkipped = true;
                        continue;
                    }
                    if (line.Trim().Length == 0) continue;
                    if (++rowCount > MaxRows) return null;    // 防呆：超上限视为坏文件

                    var cells = line.Split(',');
                    if (cells.Length <= Math.Max(timeCol, channelCols[^1].Col)) return null;
                    if (TryNum(cells[timeCol]) is not { } t || !double.IsFinite(t)) return null;
                    // 时间列必须严格递增（无回退、无重复）；与 CyclePeakAnalyzer 的分析前提一致。
                    if (times.Count > 0 && t <= times[^1]) return null;

                    var rowVolts = new double[channelCols.Count];
                    for (int i = 0; i < channelCols.Count; i++)
                    {
                        if (TryNum(cells[channelCols[i].Col]) is not { } v || !double.IsFinite(v))
                            return null;
                        rowVolts[i] = v;
                    }

                    times.Add(t);
                    for (int i = 0; i < channelCols.Count; i++) volts[i].Add(rowVolts[i]);
                }
            }
            if (times.Count == 0) return null;

            var channels = new List<(string Name, double[] Volts)>();
            for (int i = 0; i < channelCols.Count; i++)
                channels.Add((channelCols[i].Name, volts[i].ToArray()));

            // ---- 同名 json：时基 / 垂直挡位（可选，读取失败不影响 CSV 解析） ----
            double? secPerDiv = null, scaleVPerDiv = null;
            var jsonPath = Path.ChangeExtension(path, ".json");
            if (File.Exists(jsonPath))
            {
                try
                {
                    var json = File.ReadAllText(jsonPath);
                    secPerDiv = TryNum(TimebaseRegex.Match(json).Groups[1].Value);
                    scaleVPerDiv = TryNum(ScaleRegex.Match(json).Groups[1].Value);
                }
                catch { /* json 坏了就当没有 */ }
            }

            return new WaveCsvData(times.ToArray(), channels, secPerDiv, scaleVPerDiv);
        }
        catch
        {
            return null;   // IO / 意外格式问题统一按"解析失败"处理
        }
    }

    private static StreamReader OpenText(string path) =>
        new(path, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

    /// <summary>
    /// 与 MainWindow.TryNum 同款容错的数字解析：Trim、去引号、InvariantCulture Float
    /// （吃下科学计数 "5E-06" 与十进制 "0.05"）。解析失败返回 null。
    /// </summary>
    internal static double? TryNum(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().Trim('"', '\'');
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v
            : null;
    }
}

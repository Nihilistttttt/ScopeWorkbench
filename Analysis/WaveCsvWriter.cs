using System.Globalization;
using System.IO;
using System.Text;

namespace ScopeWorkbench.Analysis;

/// <summary>
/// 写 ScopeWorkbench 约定的 CSV 波形文本（与 MainWindow.SaveWaveformCsvAsync 同格式：
/// <c>time_s,ch1_v,ch2_v,...</c>，逐行逗号分隔，数字 G9 + InvariantCulture）。
/// 自动校准把它作为"示波器导出的 CSV"落盘，再交给 <see cref="WaveCsv.Parse"/> 走同一条解析链。
/// </summary>
public static class WaveCsvWriter
{
    /// <summary>
    /// 生成 CSV 文本。时间列取 <paramref name="times"/>；某通道样本不足时留空单元格（与保存功能一致）。
    /// </summary>
    public static string Build(double[] times, IReadOnlyList<(string Name, double[] Volts)> channels)
    {
        if (times == null || times.Length == 0) throw new ArgumentException("时间数组为空", nameof(times));
        if (channels == null || channels.Count == 0) throw new ArgumentException("至少需要一个通道", nameof(channels));

        var sb = new StringBuilder(times.Length * (12 + 14 * channels.Count));
        sb.Append("time_s");
        foreach (var c in channels)
        {
            sb.Append(',');
            sb.Append(SafeName(c.Name));
        }
        sb.Append('\n');

        for (int i = 0; i < times.Length; i++)
        {
            sb.Append(times[i].ToString("G9", CultureInfo.InvariantCulture));
            foreach (var c in channels)
            {
                sb.Append(',');
                if (c.Volts != null && i < c.Volts.Length)
                    sb.Append(c.Volts[i].ToString("G9", CultureInfo.InvariantCulture));
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>把两个通道写进临时/目标 CSV 文件（UTF-8 无 BOM，与保存功能一致）。</summary>
    public static void WriteFile(string path, double[] times, double[] ch1, double[] ch2)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var csv = Build(times, new[] { ("ch1_v", ch1), ("ch2_v", ch2) });
        File.WriteAllText(path, csv, new UTF8Encoding(false));
    }

    /// <summary>
    /// 单通道写 CSV（列名如 <c>ch1_v</c> / <c>ch2_v</c>，由 <see cref="WaveCsv.Parse"/> 识别为 CH1 / CH2），
    /// 供单通道校准只采一路时使用。
    /// </summary>
    public static void WriteFile(string path, double[] times, string channelName, double[] volts)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var csv = Build(times, new[] { (channelName, volts) });
        File.WriteAllText(path, csv, new UTF8Encoding(false));
    }

    /// <summary>列名只允许简单标识符（与 <see cref="WaveCsv"/> 的 ch{n}_v / time 识别规则兼容）。</summary>
    private static string SafeName(string? name)
    {
        var s = (name ?? "").Trim();
        if (s.Length == 0) return "ch_v";
        foreach (var ch in s)
            if (ch == ',' || ch == '\n' || ch == '\r') return "ch_v";
        return s;
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ScopeWorkbench.Services;

/// <summary>
/// 自动测试单个频点的汇总数据（一行 = 一个频点，一般由多帧 <c>PeakDetFrameResult</c> 平均/统计而来）。
/// <para>
/// 口径约定（与 <c>PeakDetAnalysis</c> 一致）：<b>正峰值 = 直流 + 幅度</b>；后缀 Mv 的字段单位一律为 mV。
/// <b>系统误差只看 UO 均值 对 差分正峰（SysMv = UoMean − DiffPeak），S1/S2 不计入系统误差、仅单列</b>；
/// 带 vsMax 的字段是“对采样最大值”的保守对照口径。
/// </para>
/// </summary>
public sealed class AutoTestReportPoint
{
    /// <summary>标称频率（Hz）。</summary>
    public double FrequencyHz { get; set; }
    /// <summary>标称差分峰峰值（Vpp）。</summary>
    public double NominalVpp { get; set; }
    /// <summary>信号源实际设定峰峰值（Vpp，校准后的 DG 值）。</summary>
    public double DgVpp { get; set; }
    /// <summary>信号源实际设定直流偏置（V）。</summary>
    public double DgOffsetV { get; set; }
    /// <summary>参与统计的帧数。</summary>
    public int Frames { get; set; }
    /// <summary>状态文字（如“通过”“失败：超预算”）。</summary>
    public string Status { get; set; } = "";
    /// <summary>UO 均值（mV）——峰值保持输出的直流电平。</summary>
    public double UoMeanMv { get; set; }
    /// <summary>UO 纹波峰峰值（mV，max−min）。</summary>
    public double UoRippleMv { get; set; }
    /// <summary>XI_SE 拟合正峰值（mV）。</summary>
    public double XiPeakMv { get; set; }
    /// <summary>XI_SE 采样最大值（mV）。</summary>
    public double XiMaxMv { get; set; }
    /// <summary>XI_SE 最高 1% 分位均值（mV，排序分位口径）。</summary>
    public double XiTop1Mv { get; set; }
    /// <summary>差分（XI_P−XI_N）拟合正峰值（mV）。</summary>
    public double DiffPeakMv { get; set; }
    /// <summary>差分拟合幅度（mV，峰值而非峰峰值）。</summary>
    public double DiffAmpMv { get; set; }
    /// <summary>差分拟合直流（mV）。</summary>
    public double DiffOffsetMv { get; set; }
    /// <summary>DG 单端理想正峰值（mV，= Vpp/2 + 偏置）。</summary>
    public double DgPeakMv { get; set; }
    /// <summary>S1（转接板 单端→差分）峰值误差（mV）。</summary>
    public double S1Mv { get; set; }
    /// <summary>S1 增益（差分拟合幅度 / DG 单端理想幅度）。</summary>
    public double S1Gain { get; set; }
    /// <summary>S2（差分→单端）峰值误差（mV）。</summary>
    public double S2Mv { get; set; }
    /// <summary>S2 直流误差（mV）。</summary>
    public double S2DcMv { get; set; }
    /// <summary>S2 幅度误差（mV）。</summary>
    public double S2AmpMv { get; set; }
    /// <summary>S2 增益（XI_SE 拟合幅度 / 差分拟合幅度）。</summary>
    public double S2Gain { get; set; }
    /// <summary>S3（峰值检测 XI_SE→UO）误差（mV，UO 均值 − XI_SE 拟合正峰值）。</summary>
    public double S3Mv { get; set; }
    /// <summary>S3 对采样最大值口径（mV，UO 均值 − XI_SE 采样最大值）。</summary>
    public double S3VsMaxMv { get; set; }
    /// <summary>系统误差（mV）：只看 UO 均值 对 差分正峰值，S1/S2 不计入。</summary>
    public double SysMv { get; set; }
    /// <summary>系统误差对差分采样最大值口径（mV，保守上界）。</summary>
    public double SysVsMaxMv { get; set; }
    /// <summary>帧间散差（mV，同一频点多帧 UO 均值的极差）。</summary>
    public double FrameSpreadMv { get; set; }
    /// <summary>相邻帧之间的最小间隔（以信号周期为单位）。</summary>
    public double MinGapPeriods { get; set; }
}

/// <summary>
/// 自动测试报告输出：
/// <list type="bullet">
/// <item><description><see cref="WriteXlsx"/>：纯 BCL（<see cref="ZipArchive"/> 手写 OOXML，无第三方依赖）输出 .xlsx，
/// 两个工作表「误差汇总」「说明」，Excel / WPS 可直接打开。</description></item>
/// <item><description><see cref="WriteErrorChartPng"/>：WPF <c>DrawingVisual</c> + <c>RenderTargetBitmap</c> + <c>PngBitmapEncoder</c>
/// 绘制误差-频率曲线（log10 横轴、对称 mV 纵轴），可在任意线程调用（非 STA 线程自动切到 STA 线程执行）。</description></item>
/// </list>
/// 两种输出都自动建目录，并采用“先写 .tmp-&lt;guid&gt; 再 <see cref="File.Move(string, string, bool)"/> 覆盖”的原子替换。
/// </summary>
public static class TestReportWriter
{
    // ============================================================================================
    //  一、xlsx（OOXML 手写）
    // ============================================================================================

    private const string XmlHeader = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n";
    private const string NsMain = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string NsRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string NsPkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <summary>「误差汇总」表头（顺序即列顺序 A..AA，共 27 列）。</summary>
    private static readonly string[] SummaryHeaders =
    {
        "频率Hz", "标称Vpp", "DG_Vpp", "DG偏置V", "帧数", "状态",
        "UO均值mV", "UO纹波mV", "XI峰mV", "XI最大mV", "XI前1%mV",
        "差分峰mV", "差分幅mV", "差分直流mV", "DG单端峰mV",
        "S1_板SE→差分mV", "S1增益", "S2_差分→SE mV", "S2直流mV", "S2幅度mV", "S2增益",
        "S3_峰检mV", "S3_vsMax mV", "系统误差mV", "系统_vsMax mV", "帧间散差mV", "最小间隔周期",
    };

    /// <summary>各列宽度（字符数），与 <see cref="SummaryHeaders"/> 一一对应。</summary>
    private static readonly double[] SummaryWidths =
    {
        11, 10, 10, 10, 7, 12,
        11, 11, 11, 11, 11,
        11, 11, 12, 13,
        19, 9, 18, 11, 11, 9,
        11, 13, 12, 13, 12, 12,
    };

    private const string ContentTypesXml = XmlHeader +
        "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
        "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
        "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
        "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
        "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
        "<Override PartName=\"/xl/worksheets/sheet2.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
        "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
        "</Types>";

    private const string RootRelsXml = XmlHeader +
        "<Relationships xmlns=\"" + NsPkgRel + "\">" +
        "<Relationship Id=\"rId1\" Type=\"" + NsRel + "/officeDocument\" Target=\"xl/workbook.xml\"/>" +
        "</Relationships>";

    private const string WorkbookXml = XmlHeader +
        "<workbook xmlns=\"" + NsMain + "\" xmlns:r=\"" + NsRel + "\">" +
        "<bookViews><workbookView/></bookViews>" +
        "<sheets>" +
        "<sheet name=\"误差汇总\" sheetId=\"1\" r:id=\"rId1\"/>" +
        "<sheet name=\"说明\" sheetId=\"2\" r:id=\"rId2\"/>" +
        "</sheets>" +
        "</workbook>";

    private const string WorkbookRelsXml = XmlHeader +
        "<Relationships xmlns=\"" + NsPkgRel + "\">" +
        "<Relationship Id=\"rId1\" Type=\"" + NsRel + "/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
        "<Relationship Id=\"rId2\" Type=\"" + NsRel + "/worksheet\" Target=\"worksheets/sheet2.xml\"/>" +
        "<Relationship Id=\"rId3\" Type=\"" + NsRel + "/styles\" Target=\"styles.xml\"/>" +
        "</Relationships>";

    /// <summary>最小合法样式表：cellXfs[0]=普通默认，cellXfs[1]=加粗（表头用）。</summary>
    private const string StylesXml = XmlHeader +
        "<styleSheet xmlns=\"" + NsMain + "\">" +
        "<fonts count=\"2\">" +
        "<font><sz val=\"11\"/><color theme=\"1\"/><name val=\"等线\"/><family val=\"2\"/><charset val=\"134\"/></font>" +
        "<font><b/><sz val=\"11\"/><color theme=\"1\"/><name val=\"等线\"/><family val=\"2\"/><charset val=\"134\"/></font>" +
        "</fonts>" +
        "<fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills>" +
        "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
        "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
        "<cellXfs count=\"2\">" +
        "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
        "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/>" +
        "</cellXfs>" +
        "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>" +
        "</styleSheet>";

    /// <summary>
    /// 写 .xlsx 自动测试报告。两个工作表：
    /// <list type="bullet">
    /// <item><description>「误差汇总」：第 1 行表头（加粗），其后每行一个 <see cref="AutoTestReportPoint"/>，顺序与入参一致；
    /// 数字为数值单元格（InvariantCulture <c>G9</c>；NaN/Infinity 写空字符串），状态为 inlineStr。</description></item>
    /// <item><description>「说明」：A 列字段名、B 列值，逐行写入 <paramref name="meta"/>；meta 为空时写一行“生成时间”。</description></item>
    /// </list>
    /// 自动建目录；先写 <c>path + ".tmp-&lt;guid&gt;"</c>，成功后 <see cref="File.Move(string, string, bool)"/> 覆盖到目标路径。
    /// </summary>
    /// <param name="path">目标 .xlsx 路径。</param>
    /// <param name="points">各频点数据（按给定顺序写入）。</param>
    /// <param name="meta">说明页键值对（可为 null）。</param>
    public static void WriteXlsx(string path, IReadOnlyList<AutoTestReportPoint> points,
        IReadOnlyDictionary<string, string>? meta = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("xlsx 输出路径为空", nameof(path));
        if (points is null) points = Array.Empty<AutoTestReportPoint>();

        string fullPath = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");

        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                // 条目名用正斜杠、无前导斜杠。
                AddTextEntry(zip, "[Content_Types].xml", ContentTypesXml);
                AddTextEntry(zip, "_rels/.rels", RootRelsXml);
                AddTextEntry(zip, "xl/workbook.xml", WorkbookXml);
                AddTextEntry(zip, "xl/_rels/workbook.xml.rels", WorkbookRelsXml);
                AddTextEntry(zip, "xl/styles.xml", StylesXml);
                AddTextEntry(zip, "xl/worksheets/sheet1.xml", BuildSummarySheetXml(points));
                AddTextEntry(zip, "xl/worksheets/sheet2.xml", BuildNotesSheetXml(meta));
            }
            File.Move(tmp, fullPath, overwrite: true);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    private static void AddTextEntry(ZipArchive zip, string entryName, string text)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var s = entry.Open();
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
        s.Write(bytes, 0, bytes.Length);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理临时文件失败不应掩盖原始异常。
        }
    }

    /// <summary>「误差汇总」工作表：表头加粗 + 冻结首行 + 各列宽度 + 数据行。</summary>
    private static string BuildSummarySheetXml(IReadOnlyList<AutoTestReportPoint> points)
    {
        const int colCount = 27;
        int rowCount = 1 + points.Count;
        var sb = new StringBuilder(8192 + points.Count * 1024);
        sb.Append(XmlHeader);
        sb.Append("<worksheet xmlns=\"").Append(NsMain).Append("\">");
        sb.Append("<dimension ref=\"A1:").Append(ColumnName(colCount - 1)).Append(rowCount.ToString(CultureInfo.InvariantCulture)).Append("\"/>");
        sb.Append("<sheetViews><sheetView workbookViewId=\"0\">");
        sb.Append("<pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/>");
        sb.Append("<selection pane=\"bottomLeft\" activeCell=\"A2\" sqref=\"A2\"/>");
        sb.Append("</sheetView></sheetViews>");
        sb.Append("<sheetFormatPr defaultRowHeight=\"15\"/>");

        sb.Append("<cols>");
        for (int c = 0; c < colCount; c++)
        {
            sb.Append("<col min=\"").Append(c + 1).Append("\" max=\"").Append(c + 1).Append("\" width=\"")
              .Append(SummaryWidths[c].ToString("0.##", CultureInfo.InvariantCulture)).Append("\" customWidth=\"1\"/>");
        }
        sb.Append("</cols>");

        sb.Append("<sheetData>");
        // 第 1 行：表头（inlineStr + 加粗样式 s="1"）
        sb.Append("<row r=\"1\">");
        for (int c = 0; c < colCount; c++)
            AppendInlineStrCell(sb, ColumnName(c) + "1", SummaryHeaders[c], bold: true);
        sb.Append("</row>");

        // 数据行：数字为数值单元格；状态为 inlineStr；NaN/Infinity 写空字符串。
        for (int i = 0; i < points.Count; i++)
        {
            int r = i + 2;
            string rn = r.ToString(CultureInfo.InvariantCulture);
            sb.Append("<row r=\"").Append(rn).Append("\">");
            var p = points[i];
            if (p is not null)
            {
                AppendNumberCell(sb, "A" + rn, p.FrequencyHz);
                AppendNumberCell(sb, "B" + rn, p.NominalVpp);
                AppendNumberCell(sb, "C" + rn, p.DgVpp);
                AppendNumberCell(sb, "D" + rn, p.DgOffsetV);
                AppendIntCell(sb, "E" + rn, p.Frames);
                AppendInlineStrCell(sb, "F" + rn, p.Status ?? "", bold: false);
                AppendNumberCell(sb, "G" + rn, p.UoMeanMv);
                AppendNumberCell(sb, "H" + rn, p.UoRippleMv);
                AppendNumberCell(sb, "I" + rn, p.XiPeakMv);
                AppendNumberCell(sb, "J" + rn, p.XiMaxMv);
                AppendNumberCell(sb, "K" + rn, p.XiTop1Mv);
                AppendNumberCell(sb, "L" + rn, p.DiffPeakMv);
                AppendNumberCell(sb, "M" + rn, p.DiffAmpMv);
                AppendNumberCell(sb, "N" + rn, p.DiffOffsetMv);
                AppendNumberCell(sb, "O" + rn, p.DgPeakMv);
                AppendNumberCell(sb, "P" + rn, p.S1Mv);
                AppendNumberCell(sb, "Q" + rn, p.S1Gain);
                AppendNumberCell(sb, "R" + rn, p.S2Mv);
                AppendNumberCell(sb, "S" + rn, p.S2DcMv);
                AppendNumberCell(sb, "T" + rn, p.S2AmpMv);
                AppendNumberCell(sb, "U" + rn, p.S2Gain);
                AppendNumberCell(sb, "V" + rn, p.S3Mv);
                AppendNumberCell(sb, "W" + rn, p.S3VsMaxMv);
                AppendNumberCell(sb, "X" + rn, p.SysMv);
                AppendNumberCell(sb, "Y" + rn, p.SysVsMaxMv);
                AppendNumberCell(sb, "Z" + rn, p.FrameSpreadMv);
                AppendNumberCell(sb, "AA" + rn, p.MinGapPeriods);
            }
            sb.Append("</row>");
        }
        sb.Append("</sheetData>");
        sb.Append("</worksheet>");
        return sb.ToString();
    }

    /// <summary>「说明」工作表：A 列字段名（加粗）、B 列值，全部 inlineStr；meta 为空时写一行“生成时间”。</summary>
    private static string BuildNotesSheetXml(IReadOnlyDictionary<string, string>? meta)
    {
        var rows = new List<KeyValuePair<string, string>>();
        if (meta is not null)
        {
            foreach (var kv in meta) rows.Add(kv);
        }
        if (rows.Count == 0)
        {
            rows.Add(new KeyValuePair<string, string>("生成时间",
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
        }

        var sb = new StringBuilder(1024 + rows.Count * 160);
        sb.Append(XmlHeader);
        sb.Append("<worksheet xmlns=\"").Append(NsMain).Append("\">");
        sb.Append("<dimension ref=\"A1:B").Append(rows.Count.ToString(CultureInfo.InvariantCulture)).Append("\"/>");
        sb.Append("<sheetViews><sheetView workbookViewId=\"0\"/></sheetViews>");
        sb.Append("<sheetFormatPr defaultRowHeight=\"15\"/>");
        sb.Append("<cols>");
        sb.Append("<col min=\"1\" max=\"1\" width=\"24\" customWidth=\"1\"/>");
        sb.Append("<col min=\"2\" max=\"2\" width=\"72\" customWidth=\"1\"/>");
        sb.Append("</cols>");
        sb.Append("<sheetData>");
        for (int i = 0; i < rows.Count; i++)
        {
            string rn = (i + 1).ToString(CultureInfo.InvariantCulture);
            sb.Append("<row r=\"").Append(rn).Append("\">");
            AppendInlineStrCell(sb, "A" + rn, rows[i].Key ?? "", bold: true);
            AppendInlineStrCell(sb, "B" + rn, rows[i].Value ?? "", bold: false);
            sb.Append("</row>");
        }
        sb.Append("</sheetData>");
        sb.Append("</worksheet>");
        return sb.ToString();
    }

    /// <summary>0 基列号 → Excel 列名（0→A，25→Z，26→AA）。</summary>
    private static string ColumnName(int index)
    {
        var sb = new StringBuilder(4);
        int n = index + 1;
        while (n > 0)
        {
            int rem = (n - 1) % 26;
            sb.Insert(0, (char)('A' + rem));
            n = (n - 1) / 26;
        }
        return sb.ToString();
    }

    /// <summary>数值单元格：有限值写 <c>&lt;c r=".."&gt;&lt;v&gt;…&lt;/v&gt;&lt;/c&gt;</c>；NaN/Infinity 写空字符串（inlineStr 空文本），避免 Excel 报错。</summary>
    private static void AppendNumberCell(StringBuilder sb, string cellRef, double value)
    {
        if (!double.IsFinite(value))
        {
            AppendInlineStrCell(sb, cellRef, "", bold: false);
            return;
        }
        string text = value == 0 ? "0" : value.ToString("G9", CultureInfo.InvariantCulture);
        sb.Append("<c r=\"").Append(cellRef).Append("\"><v>").Append(text).Append("</v></c>");
    }

    /// <summary>整数数值单元格（帧数）。</summary>
    private static void AppendIntCell(StringBuilder sb, string cellRef, int value)
    {
        sb.Append("<c r=\"").Append(cellRef).Append("\"><v>").Append(value.ToString(CultureInfo.InvariantCulture)).Append("</v></c>");
    }

    /// <summary>内联字符串单元格（<c>t="inlineStr"</c> + <c>&lt;is&gt;&lt;t&gt;…&lt;/t&gt;&lt;/is&gt;</c>，不依赖 sharedStrings.xml）。</summary>
    private static void AppendInlineStrCell(StringBuilder sb, string cellRef, string text, bool bold)
    {
        sb.Append("<c r=\"").Append(cellRef).Append("\"");
        if (bold) sb.Append(" s=\"1\"");
        sb.Append(" t=\"inlineStr\"><is><t xml:space=\"preserve\">").Append(EscapeXml(text)).Append("</t></is></c>");
    }

    /// <summary>XML 文本转义，并把 XML 1.0 不允许的控制字符/孤立代理项替换为空格，保证工作簿始终良构。</summary>
    private static string EscapeXml(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length + 16);
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&apos;"); break;
                case '\t': sb.Append('\t'); break;
                case '\n': sb.Append('\n'); break;
                case '\r': sb.Append('\r'); break;
                default:
                    if (char.IsHighSurrogate(ch))
                    {
                        if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                        {
                            sb.Append(ch).Append(s[i + 1]);
                            i++;
                        }
                        else
                        {
                            sb.Append(' ');
                        }
                    }
                    else if (char.IsLowSurrogate(ch) || ch < 0x20 || ch == '\uFFFE' || ch == '\uFFFF')
                    {
                        sb.Append(' ');
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                    break;
            }
        }
        return sb.ToString();
    }

    // ============================================================================================
    //  二、误差曲线 PNG（WPF 渲染）
    // ============================================================================================

    /// <summary>图例里线型样例的长度（像素）。</summary>
    private const double LegendLineWidth = 28;
    /// <summary>图例项之间的水平间距（像素）。</summary>
    private const double LegendItemGap = 22;

    private static readonly SeriesDef[] ChartSeries = CreateSeries();

    /// <summary>
    /// 画误差曲线 PNG：白底；横轴频率（Hz，log10 刻度，按数据所在十倍程自然铺开，单点/同频点也能画）；
    /// 纵轴误差（mV，自动对称范围、至少 ±5 mV，带网格与刻度文字）；含标题、轴标签、中文图例与 y=0 参考线。
    /// <para>
    /// 曲线（按 points 给定顺序连线，遇 NaN/Inf 断线并跳过）：
    /// ① 系统误差 SysMv（UO−差分峰，蓝色粗线+圆点，最醒目）；
    /// ② S3 峰检 S3Mv（橙红线）；③ S2 差分→SE S2Mv（绿虚线）；④ S1 板SE→差分 S1Mv（灰点划线）。
    /// </para>
    /// <para>
    /// 原子写（tmp→move）并自动建目录；当前线程不是 STA 时自动起一个 STA 线程渲染并 <c>Join</c>，异常原样上抛。
    /// </para>
    /// </summary>
    /// <param name="path">目标 .png 路径。</param>
    /// <param name="points">各频点数据；为空或全部无效时画“无数据”。</param>
    /// <param name="width">图像宽（像素，默认 1200）。</param>
    /// <param name="height">图像高（像素，默认 560）。</param>
    /// <param name="title">标题（默认“自动测试误差曲线”）。</param>
    public static void WriteErrorChartPng(string path, IReadOnlyList<AutoTestReportPoint> points,
        int width = 1200, int height = 560, string title = "自动测试误差曲线")
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("PNG 输出路径为空", nameof(path));
        if (points is null) points = Array.Empty<AutoTestReportPoint>();
        if (width <= 0) width = 1200;
        if (height <= 0) height = 560;
        // 下限保护，避免极小画布导致布局计算退化；正常调用（≥ 数百像素）不受影响。
        if (width < 200) width = 200;
        if (height < 160) height = 160;
        if (title is null) title = "自动测试误差曲线";

        string fullPath = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            RenderErrorChartPng(fullPath, points, width, height, title);
            return;
        }

        // WPF 渲染组件要求 STA：非 STA 线程（如控制台后台线程）起专用 STA 线程执行并等待完成。
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                RenderErrorChartPng(fullPath, points, width, height, title);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.Name = "TestReportWriter.ChartPng";
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    /// <summary>渲染到 RenderTargetBitmap → PNG 编码 → 临时文件 → 原子替换。</summary>
    private static void RenderErrorChartPng(string fullPath, IReadOnlyList<AutoTestReportPoint> points,
        int width, int height, string title)
    {
        string tmp = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                DrawChart(dc, points, width, height, title);
            }

            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoder.Save(fs);
            }
            File.Move(tmp, fullPath, overwrite: true);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    /// <summary>一条曲线的定义（颜色、画笔、圆点半径、取值器）。全部 Freezable 已冻结，可跨线程复用。</summary>
    private sealed class SeriesDef
    {
        public string Name = "";
        public SolidColorBrush Brush = (SolidColorBrush)Brushes.Black;
        public Pen Pen = new Pen(Brushes.Black, 1);
        public double MarkerRadius = 2.5;
        public Func<AutoTestReportPoint, double> Value = _ => double.NaN;
    }

    private sealed class LegendItem
    {
        public SeriesDef Series = null!;
        public FormattedText Text = null!;
        public double Width;
    }

    private sealed class DataRow
    {
        public DataRow(double freq, double[] values) { Freq = freq; Values = values; }
        public double Freq;
        public double[] Values;
    }

    /// <summary>曲线顺序 = 图例顺序：Sys（主曲线）、S3、S2、S1；绘制时逆序，保证 Sys 画在最上层。</summary>
    private static SeriesDef[] CreateSeries()
    {
        return new[]
        {
            NewSeries("系统误差 (UO−差分峰)", 0x1D, 0x4E, 0xD8, 2.8, null, 4.2, p => p.SysMv),
            NewSeries("S3 峰检 (S3)", 0xEA, 0x58, 0x0C, 2.0, null, 2.8, p => p.S3Mv),
            NewSeries("S2 差分→SE", 0x16, 0xA3, 0x4A, 1.8, new DashStyle(new double[] { 4, 2.5 }, 0), 2.5, p => p.S2Mv),
            NewSeries("S1 板SE→差分", 0x6B, 0x72, 0x80, 1.6, new DashStyle(new double[] { 5, 2, 1.5, 2 }, 0), 2.5, p => p.S1Mv),
        };
    }

    private static SeriesDef NewSeries(string name, byte r, byte g, byte b, double thickness, DashStyle? dash,
        double markerRadius, Func<AutoTestReportPoint, double> value)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return new SeriesDef
        {
            Name = name,
            Brush = brush,
            Pen = MakePen(brush, thickness, dash),
            MarkerRadius = markerRadius,
            Value = value,
        };
    }

    private static SolidColorBrush MakeFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Pen MakePen(Brush brush, double thickness, DashStyle? dash)
    {
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        if (dash is not null)
        {
            if (dash.CanFreeze) dash.Freeze();
            pen.DashStyle = dash;
        }
        pen.Freeze();
        return pen;
    }

    /// <summary>把误差数据画进 DrawingContext（全部坐标按 width/height 自适应，不依赖固定像素假设）。</summary>
    private static void DrawChart(DrawingContext dc, IReadOnlyList<AutoTestReportPoint>? points, int width, int height, string title)
    {
        // 字体：优先 微软雅黑 UI，回退 Segoe UI（FontFamily 逗号列表即回退链）。
        var family = new FontFamily("Microsoft YaHei UI, Segoe UI");
        var tfNormal = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var tfBold = new Typeface(family, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        const double ppd = 1.0; // 96 DPI 下 pixelsPerDip = 1.0

        FormattedText MakeText(string s, double size, Brush brush, bool bold = false)
            => new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                bold ? tfBold : tfNormal, size, brush, ppd);

        var titleBrush = MakeFrozenBrush(0x1F, 0x29, 0x37);
        var axisTextBrush = MakeFrozenBrush(0x37, 0x41, 0x51);
        var axisTitleBrush = MakeFrozenBrush(0x11, 0x18, 0x27);
        var gridBrush = MakeFrozenBrush(0xE5, 0xE7, 0xEB);
        var borderBrush = MakeFrozenBrush(0x9C, 0xA3, 0xAF);
        var zeroBrush = MakeFrozenBrush(0x6B, 0x72, 0x80);
        var blankBrush = MakeFrozenBrush(0x9C, 0xA3, 0xAF);

        var gridPen = MakePen(gridBrush, 1.0, null);
        var borderPen = MakePen(borderBrush, 1.0, null);
        var zeroPen = MakePen(zeroBrush, 1.3, new DashStyle(new double[] { 5, 3 }, 0));

        // 白底
        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));

        // 标题（顶部居中；过窄时贴左，不越界）
        var titleFt = MakeText(title, 20, titleBrush, bold: true);
        dc.DrawText(titleFt, new Point(Math.Max(4, (width - titleFt.Width) / 2.0), 10));

        // ---- 图例（标题下方，按可用宽度自适应居中/换行）----
        var legendItems = new List<LegendItem>(ChartSeries.Length);
        foreach (var sdef in ChartSeries)
        {
            var ft = MakeText(sdef.Name, 12.5, axisTextBrush);
            legendItems.Add(new LegendItem { Series = sdef, Text = ft, Width = LegendLineWidth + 6 + ft.Width });
        }
        var legendRows = LayoutLegend(legendItems, Math.Max(60, width - 16));
        int legendRowCount = Math.Max(1, legendRows.Count);
        double legendTop = 46;
        const double legendRowHeight = 20;

        // 绘图区（上边距随图例行数自适应）
        const double marginLeft = 84, marginRight = 30, marginBottom = 62;
        double plotTop = 84 + (legendRowCount - 1) * legendRowHeight;
        double plotW = Math.Max(10, width - marginLeft - marginRight);
        double plotH = Math.Max(10, height - plotTop - marginBottom);
        var plot = new Rect(marginLeft, plotTop, plotW, plotH);

        // 绘制图例各行（每行水平居中）
        for (int ri = 0; ri < legendRows.Count; ri++)
        {
            var row = legendRows[ri];
            double total = 0;
            for (int i = 0; i < row.Count; i++)
            {
                total += row[i].Width;
                if (i > 0) total += LegendItemGap;
            }
            double x = Math.Max(8, (width - total) / 2.0);
            double rowCenterY = legendTop + ri * legendRowHeight + legendRowHeight / 2.0;
            foreach (var it in row)
            {
                dc.DrawLine(it.Series.Pen, new Point(x, rowCenterY), new Point(x + LegendLineWidth, rowCenterY));
                dc.DrawEllipse(it.Series.Brush, null, new Point(x + LegendLineWidth / 2.0, rowCenterY), it.Series.MarkerRadius, it.Series.MarkerRadius);
                dc.DrawText(it.Text, new Point(x + LegendLineWidth + 6, rowCenterY - it.Text.Height / 2.0));
                x += it.Width + LegendItemGap;
            }
        }

        // ---- 数据收集：只保留频率为有限正数的点；各系列 NaN/Inf 跳过；同时求最大绝对误差 ----
        int seriesCount = ChartSeries.Length;
        var rows = new List<DataRow>();
        double maxAbs = 0;
        if (points is not null)
        {
            foreach (var p in points)
            {
                if (p is null) continue;
                double f = p.FrequencyHz;
                if (!double.IsFinite(f) || f <= 0) continue;
                var vals = new double[seriesCount];
                bool any = false;
                for (int s = 0; s < seriesCount; s++)
                {
                    double v = ChartSeries[s].Value(p);
                    vals[s] = v;
                    if (double.IsFinite(v))
                    {
                        any = true;
                        double a = Math.Abs(v);
                        if (a > maxAbs) maxAbs = a;
                    }
                }
                if (!any) continue;
                rows.Add(new DataRow(f, vals));
            }
        }

        if (rows.Count == 0)
        {
            // 无数据：画空绘图框 + “无数据”
            dc.DrawRectangle(null, borderPen, plot);
            var nt = MakeText("无数据", 22, blankBrush, bold: true);
            dc.DrawText(nt, new Point(plot.Left + (plot.Width - nt.Width) / 2.0, plot.Top + (plot.Height - nt.Height) / 2.0));
            return;
        }

        // ---- 横轴：log10 频率。覆盖数据所在十倍程，若不足一个十倍程（单点/同频点/同一数量级）则扩成 2 个十倍程 ----
        double fmin = rows[0].Freq, fmax = rows[0].Freq;
        foreach (var row in rows)
        {
            if (row.Freq < fmin) fmin = row.Freq;
            if (row.Freq > fmax) fmax = row.Freq;
        }
        double loExp = Math.Floor(Math.Log10(fmin));
        double hiExp = Math.Ceiling(Math.Log10(fmax));
        if (hiExp - loExp < 1)
        {
            loExp -= 1;
            hiExp += 1;
        }
        const double padDecade = 0.12; // 两侧各留 0.12 个十倍程，避免边界圆点被裁掉一半
        double xLo = loExp - padDecade;
        double xHi = hiExp + padDecade;
        double xSpan = xHi - xLo;

        // ---- 纵轴：对称范围，至少 ±5 mV；刻度步长取 1/2/2.5/5×10^k ----
        double rawRange = Math.Max(5.0, maxAbs * 1.15);
        double yStep = NiceStep(rawRange / 3.0);
        double yRange = Math.Ceiling(rawRange / yStep - 1e-9) * yStep;
        if (!double.IsFinite(yRange) || !(yRange >= 5.0) || !(yStep > 0) || !double.IsFinite(yStep))
        {
            // 极端幅值（接近 double 上限）兜底，避免坐标映射产生非有限像素
            yStep = 2.0;
            yRange = 6.0;
        }

        double XOf(double f) => plot.Left + (Math.Log10(f) - xLo) / xSpan * plot.Width;
        double YOf(double v) => plot.Top + (yRange - v) / (2.0 * yRange) * plot.Height;

        // ---- 网格：纵向每个十倍程一条（跨度极大时抽稀）；横向按刻度 ----
        int firstExp = (int)Math.Ceiling(xLo - 1e-9);
        int lastExp = (int)Math.Floor(xHi + 1e-9);
        int expCount = Math.Max(1, lastExp - firstExp + 1);
        int gridStep = Math.Max(1, (int)Math.Ceiling(expCount / 48.0));
        for (int e = firstExp; e <= lastExp; e += gridStep)
        {
            double x = plot.Left + (e - xLo) / xSpan * plot.Width;
            dc.DrawLine(gridPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
        }

        // 横向刻度：i = 0..2k → v = −yRange + i·yStep（用整数循环避免浮点累加漂移）
        int tickSteps = Math.Max(1, (int)Math.Round(2.0 * yRange / yStep));
        for (int i = 0; i <= tickSteps; i++)
        {
            double v = -yRange + i * yStep;
            if (Math.Abs(v) < yStep * 1e-9) v = 0;
            double y = YOf(v);
            dc.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
        }
        // y = 0 参考线（比网格更醒目）
        dc.DrawLine(zeroPen, new Point(plot.Left, YOf(0)), new Point(plot.Right, YOf(0)));

        // ---- 曲线（裁剪到绘图区；逆序绘制使 Sys 在最上层）----
        dc.PushClip(new RectangleGeometry(plot));
        for (int si = seriesCount - 1; si >= 0; si--)
        {
            var sdef = ChartSeries[si];
            Point? prev = null;
            var markers = new List<Point>(rows.Count);
            foreach (var row in rows)
            {
                double v = row.Values[si];
                if (!double.IsFinite(v))
                {
                    prev = null; // 跳过 NaN/Inf，并在此断开折线（不跨缺口连线）
                    continue;
                }
                double px = XOf(row.Freq);
                double py = YOf(v);
                if (!double.IsFinite(px) || !double.IsFinite(py))
                {
                    prev = null;
                    continue;
                }
                var pt = new Point(px, py);
                if (prev.HasValue) dc.DrawLine(sdef.Pen, prev.Value, pt);
                markers.Add(pt);
                prev = pt;
            }
            foreach (var pt in markers)
                dc.DrawEllipse(sdef.Brush, null, pt, sdef.MarkerRadius, sdef.MarkerRadius);
        }
        dc.Pop();

        // 绘图区边框
        dc.DrawRectangle(null, borderPen, plot);

        // ---- 纵轴刻度文字（右对齐于绘图区左侧；绘图区过矮时自动抽稀，保证相邻标注 ≥15 px，且 0 一定标出）----
        double zeroY = YOf(0);
        double lastLabelY = double.NaN;
        for (int i = 0; i <= tickSteps; i++)
        {
            double v = -yRange + i * yStep;
            if (Math.Abs(v) < yStep * 1e-9) continue; // 0 单独在最后标出
            double y = YOf(v);
            if (Math.Abs(y - zeroY) < 14) continue; // 离 0 太近，让位给 0
            if (!double.IsNaN(lastLabelY) && Math.Abs(lastLabelY - y) < 15) continue;
            var ft = MakeText(FormatYTick(v), 11.5, axisTextBrush);
            dc.DrawText(ft, new Point(Math.Max(2, plot.Left - 8 - ft.Width), y - ft.Height / 2.0));
            lastLabelY = y;
        }
        {
            var zeroFt = MakeText("0", 11.5, axisTextBrush);
            dc.DrawText(zeroFt, new Point(Math.Max(2, plot.Left - 8 - zeroFt.Width), zeroY - zeroFt.Height / 2.0));
        }

        // ---- 横轴刻度文字（每个（抽稀后的）十倍程一个；太密时按网格步长的整数倍再抽稀）----
        double decadePx = plot.Width / xSpan;
        int labelStep = gridStep;
        while (labelStep * decadePx < 36.0 && labelStep < 1_000_000) labelStep += gridStep;
        for (int e = firstExp; e <= lastExp; e += labelStep)
        {
            double x = plot.Left + (e - xLo) / xSpan * plot.Width;
            var ft = MakeText(FormatHzTick(e), 11.5, axisTextBrush);
            double tx = x - ft.Width / 2.0;
            tx = Math.Max(2, Math.Min(width - ft.Width - 2, tx));
            dc.DrawText(ft, new Point(tx, plot.Bottom + 7));
        }

        // ---- 轴标签 ----
        var xTitle = MakeText("频率 (Hz)", 13, axisTitleBrush, bold: true);
        double xTitleY = plot.Bottom + 30;
        if (xTitleY + xTitle.Height > height - 2) xTitleY = Math.Max(plot.Bottom + 2, height - 2 - xTitle.Height);
        dc.DrawText(xTitle, new Point(plot.Left + (plot.Width - xTitle.Width) / 2.0, xTitleY));

        var yTitle = MakeText("误差 (mV)", 13, axisTitleBrush, bold: true);
        double yc = plot.Top + plot.Height / 2.0;
        dc.PushTransform(new RotateTransform(-90, 22, yc));
        dc.DrawText(yTitle, new Point(22 - yTitle.Width / 2.0, yc - yTitle.Height / 2.0));
        dc.Pop();
    }

    /// <summary>图例贪心换行：每行不超过 <paramref name="maxWidth"/>，放不下的项另起一行。</summary>
    private static List<List<LegendItem>> LayoutLegend(List<LegendItem> items, double maxWidth)
    {
        var rows = new List<List<LegendItem>>();
        var cur = new List<LegendItem>();
        double curW = 0;
        foreach (var it in items)
        {
            if (cur.Count > 0 && curW + LegendItemGap + it.Width > maxWidth)
            {
                rows.Add(cur);
                cur = new List<LegendItem>();
                curW = 0;
            }
            curW = cur.Count == 0 ? it.Width : curW + LegendItemGap + it.Width;
            cur.Add(it);
        }
        if (cur.Count > 0) rows.Add(cur);
        return rows;
    }

    /// <summary>把期望步长向上取整到 1/2/2.5/5/10 × 10^k（“好看”的刻度步长）。</summary>
    private static double NiceStep(double x)
    {
        if (!(x > 0) || double.IsInfinity(x)) return 1.0;
        double exp = Math.Floor(Math.Log10(x));
        double p = Math.Pow(10.0, exp);
        double f = x / p;
        double m = f <= 1 ? 1 : f <= 2 ? 2 : f <= 2.5 ? 2.5 : f <= 5 ? 5 : 10;
        return m * p;
    }

    /// <summary>纵轴刻度文字（纯数字，单位 mV 见轴标签；极大值用科学计数避免超长字符串）。</summary>
    private static string FormatYTick(double v)
    {
        if (v == 0) return "0";
        if (Math.Abs(v) >= 1e9) return v.ToString("0.###E+0", CultureInfo.InvariantCulture);
        string s = v.ToString("0.##", CultureInfo.InvariantCulture);
        return s == "-0" ? "0" : s;
    }

    /// <summary>十倍程指数 → 频率刻度文字：1、10、100、1k、10k、100k、1M … 0.1、0.01、0.001；其余用 1e±n。</summary>
    private static string FormatHzTick(int exp)
    {
        if (exp >= 0 && exp <= 2)
            return exp == 0 ? "1" : exp == 1 ? "10" : "100";
        if (exp >= 3 && exp <= 11)
        {
            int g = exp / 3;
            int r = exp % 3;
            string mant = r == 0 ? "1" : r == 1 ? "10" : "100";
            string prefix = g == 1 ? "k" : g == 2 ? "M" : "G";
            return mant + prefix;
        }
        if (exp < 0 && exp >= -3)
            return "0." + new string('0', -exp - 1) + "1";
        return "1e" + exp.ToString(CultureInfo.InvariantCulture);
    }
}

using System.IO;
using System.Text.Json;

namespace ScopeWorkbench.Services;

/// <summary>一套方案中单个通道的设定。</summary>
public sealed class ChannelPreset
{
    public bool Enabled { get; set; } = true;
    public string Bandwidth { get; set; } = "100M"; // OFF / 20M / 100M / 200M
    public double Scale { get; set; } = 0.2;        // V/div（基准单位 V）
    public double Offset { get; set; } = 0;         // V
    public string Coupling { get; set; } = "DC";    // DC / AC / GND
    public string Probe { get; set; } = "1X";       // 1X / 10X / 100X
    public bool Invert { get; set; } = false;       // 反相
}

/// <summary>一套方案中的单个测量项（打开到示波器自动测量槽位 ITEM1..10）。</summary>
public sealed class MeasurePreset
{
    public string Item { get; set; } = "VPP";       // 41 种参数之一（SCPI token）
    public string Source { get; set; } = "CHAN1";   // CHAN1..CHAN4 / MATH1
    public string SourceB { get; set; } = "";       // 仅双信源参数（延迟/相位）用
}

/// <summary>一套方案中的一条数学通道（MATH1..MATH4）。</summary>
public sealed class MathPreset
{
    public int Index { get; set; } = 1;              // 1..4 → MATH1..MATH4
    public bool Enabled { get; set; } = true;
    public string Oper { get; set; } = "SUBT";       // ADD / SUBT / MULT / DIV
    public string SourceA { get; set; } = "CHAN1";
    public string SourceB { get; set; } = "CHAN2";
    public double Scale { get; set; } = 0.2;         // V/div
    public double Offset { get; set; } = 0;          // V
    public bool Invert { get; set; } = false;
}

/// <summary>一套「方案组」：通道 + 数学通道 + 时基 + 采样 + 触发 + 信号发生器 + 测量项(≤10)。</summary>
public sealed class PresetProfile
{
    public string Name { get; set; } = "新方案";
    public List<ChannelPreset> Channels { get; set; } = new();
    /// <summary>数学通道。旧版 presets.json 没有这一项，反序列化为空列表，向后兼容。</summary>
    public List<MathPreset> MathRows { get; set; } = new();
    public double Timebase { get; set; } = 0.05;     // s/div
    public string AcqMode { get; set; } = "NORM";
    public string MemoryDepth { get; set; } = "AUTO";
    public string TrigSource { get; set; } = "CH4";  // CH1..CH4
    public string TrigEdge { get; set; } = "POS";    // POS / NEG
    public double TrigLevel { get; set; } = 0;       // V
    // [12-18 用户要求] 方案组把「单次源」这一行（SINGLE / 自动捕获复位专用）也存进来：
    // 之前只有默认源一行，每次换方案都得手动重调单次源。旧 presets.json 没这些字段 → 用默认值。
    public string TrigSingleSource { get; set; } = "CH4";  // CH1..CH4
    public string TrigSingleEdge { get; set; } = "NEG";    // POS / NEG
    public double TrigSingleLevel { get; set; } = 0.25;    // V
    public bool TrigSingleFollow { get; set; } = false;     // 跟随源：电平 = 信号源 Vpp/4
    /// <summary>[12-19] 时基跟随源：应用方案时勾选 FollowDgFreqCheck（时基按周期数/频率自动对齐）。
    /// 旧 presets.json 无此字段 → false，行为不变。</summary>
    public bool TimebaseFollow { get; set; } = false;
    public bool HasDg { get; set; } = true;          // 是否包含信号发生器参数
    public double DgFreq { get; set; } = 10;         // Hz
    public double DgPhase { get; set; } = 0;         // deg
    public double DgVpp { get; set; } = 1;           // Vpp（硬限 4）
    public double DgOffset { get; set; } = 0;        // V

    /// <summary>电源配置（2026-12-14 用户要求纳入方案组）。</summary>
    public bool HasPower { get; set; } = true;
    /// <summary>跟踪模式：0=分开 1=串联 2=并联（与电源卡 PowerTrackBox 同口径）。</summary>
    public int PowerTrack { get; set; } = 0;
    public double PowerV1 { get; set; } = 3.3;       // V
    public double PowerI1 { get; set; } = 0.2;       // A
    public double PowerV2 { get; set; } = 3.3;       // V
    public double PowerI2 { get; set; } = 0.2;       // A
    // 注意：电源输出开关不入方案（与 DG「仅设参数不改输出开关」同一安全口径；
    // 且串联/并联切换时设备联动，带输出切换不安全——应用方案时若模式变化会先关输出并提示）。

    public List<MeasurePreset> Measures { get; set; } = new();

    public PresetProfile Clone()
    {
        var json = JsonSerializer.Serialize(this);
        return (JsonSerializer.Deserialize<PresetProfile>(json) ?? new PresetProfile()).Normalize();
    }

    /// <summary>
    /// P2-3 (B2)：JSON 里显式写成 <c>"Channels": null</c> / <c>"Measures": null</c> / <c>"MathRows": null</c>
    /// 时反序列化会覆盖属性初始值，让下面这些列表变成 null，后续 <c>.Count</c> 直接空引用。
    /// 加载与克隆时统一归一为空列表（通道数仍由 <see cref="NormalizedChannels"/> 补足 4 个）。
    /// </summary>
    public PresetProfile Normalize()
    {
        Channels ??= new();
        MathRows ??= new();
        Measures ??= new();
        return this;
    }

    /// <summary>保证恰好 4 个通道项（不足补默认）。</summary>
    public List<ChannelPreset> NormalizedChannels()
    {
        Channels ??= new();
        while (Channels.Count < 4) Channels.Add(new ChannelPreset());
        return Channels;
    }

    /// <summary>测量项列表为 null 时归一为空列表。</summary>
    public List<MeasurePreset> NormalizedMeasures()
    {
        Measures ??= new();
        return Measures;
    }
}

/// <summary>方案组持久化到 %APPDATA%\ScopeWorkbench\presets.json。</summary>
public static class PresetStore
{
    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ScopeWorkbench", "presets.json");

    public static List<PresetProfile> Load()
    {
        // SW-06 / P0-4: 文件不存在→空列表；读取失败/损坏→空列表但路径进入只读保护
        // （JsonFileStore 保留原文件或归档为 .bad-*，绝不让空列表再写回去）。
        var result = JsonFileStore.Load<List<PresetProfile>>(FilePath);
        if (result.Status != JsonLoadStatus.Loaded || result.Value == null)
            return new List<PresetProfile>();
        // P2-3 (B2)：旧文件/手改文件里的 null 列表统一归一为空列表，null 元素直接丢弃。
        return result.Value.Where(p => p != null).Select(p => p.Normalize()).ToList();
    }

    public static void Save(List<PresetProfile> presets)
    {
        // SW-06: 原子写（tmp → File.Replace → .bak），避免半截 JSON 覆盖整套方案。
        JsonFileStore.Save(FilePath, presets);
    }
}

/// <summary>MSO5000 测量参数目录（手册 2-110 全量 41 种），含中文名与是否双信源。</summary>
public static class MeasureCatalog
{
    public sealed record Entry(string Token, string Label, bool DualSource);

    // Label = 界面显示（纯中文，用户第 11 条：测量项选项名全改成中文）；
    // Token = 下发给示波器的 SCPI 令牌（:MEASure:ITEM，大小写不敏感）。
    // 两者通过序号一一对应：界面下拉显示 Label，存方案/发命令一律取 SelectedIndex → Token，
    // 所以改 Label 文案不会影响任何已存方案或 SCPI 行为。
    public static readonly IReadOnlyList<Entry> All = new List<Entry>
    {
        new("VMAX", "最大值", false), new("VMIN", "最小值", false),
        new("VPP", "峰峰值", false), new("VTOP", "顶部值", false),
        new("VBASe", "底部值", false), new("VAMP", "幅度", false),
        new("VAVG", "平均值", false), new("VRMS", "有效值", false),
        new("OVERshoot", "过冲", false), new("PREShoot", "预冲", false),
        new("MARea", "面积", false), new("MPARea", "周期面积", false),
        new("PERiod", "周期", false), new("FREQuency", "频率", false),
        new("RTIMe", "上升时间", false), new("FTIMe", "下降时间", false),
        new("PWIDth", "正脉宽", false), new("NWIDth", "负脉宽", false),
        new("PDUTy", "正占空比", false), new("NDUTy", "负占空比", false),
        new("TVMAX", "最大时间", false), new("TVMIN", "最小时间", false),
        new("PSLewrate", "正斜率", false), new("NSLewrate", "负斜率", false),
        new("VUPPer", "上沿值", false), new("VMID", "中间值", false),
        new("VLOWer", "下沿值", false), new("VARiance", "方差", false),
        new("PVRMs", "周期有效值", false), new("PPULses", "正脉冲数", false),
        new("NPULses", "负脉冲数", false), new("PEDGes", "正沿数", false),
        new("NEDGes", "负沿数", false),
        new("RRDelay", "上升-上升延迟", true), new("RFDelay", "上升-下降延迟", true),
        new("FRDelay", "下降-上升延迟", true), new("FFDelay", "下降-下降延迟", true),
        new("RRPHase", "上升-上升相位", true), new("RFPHase", "上升-下降相位", true),
        new("FRPHase", "下降-上升相位", true), new("FFPHase", "下降-下降相位", true),
    };

    public static Entry? Find(string token)
    {
        foreach (var e in All)
            if (string.Equals(e.Token, token, StringComparison.OrdinalIgnoreCase)) return e;
        return null;
    }

    public static bool IsDual(string token) => Find(token)?.DualSource == true;
}

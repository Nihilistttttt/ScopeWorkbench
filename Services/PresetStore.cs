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
    public bool HasDg { get; set; } = true;          // 是否包含信号发生器参数
    public double DgFreq { get; set; } = 10;         // Hz
    public double DgPhase { get; set; } = 0;         // deg
    public double DgVpp { get; set; } = 1;           // Vpp（硬限 4）
    public double DgOffset { get; set; } = 0;        // V
    public List<MeasurePreset> Measures { get; set; } = new();

    public PresetProfile Clone()
    {
        var json = JsonSerializer.Serialize(this);
        return JsonSerializer.Deserialize<PresetProfile>(json) ?? new PresetProfile();
    }

    /// <summary>保证恰好 4 个通道项（不足补默认）。</summary>
    public List<ChannelPreset> NormalizedChannels()
    {
        while (Channels.Count < 4) Channels.Add(new ChannelPreset());
        return Channels;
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
        try
        {
            if (File.Exists(FilePath))
            {
                var list = JsonSerializer.Deserialize<List<PresetProfile>>(File.ReadAllText(FilePath));
                if (list != null) return list;
            }
        }
        catch
        {
            // 文件损坏时回退为空列表，不阻断界面。
        }
        return new List<PresetProfile>();
    }

    public static void Save(List<PresetProfile> presets)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(presets, StorageJson.Options));
        }
        catch
        {
            // 保存失败静默，避免打断操作。
        }
    }
}

/// <summary>MSO5000 测量参数目录（手册 2-110 全量 41 种），含中文名与是否双信源。</summary>
public static class MeasureCatalog
{
    public sealed record Entry(string Token, string Label, bool DualSource);

    public static readonly IReadOnlyList<Entry> All = new List<Entry>
    {
        new("VMAX", "VMAX 最大值", false), new("VMIN", "VMIN 最小值", false),
        new("VPP", "VPP 峰峰值", false), new("VTOP", "VTOP 顶部值", false),
        new("VBASe", "VBASE 底部值", false), new("VAMP", "VAMP 幅度", false),
        new("VAVG", "VAVG 平均值", false), new("VRMS", "VRMS 有效值", false),
        new("OVERshoot", "OVERshoot 过冲", false), new("PREShoot", "PREShoot 预冲", false),
        new("MARea", "MARea 面积", false), new("MPARea", "MPARea 周期面积", false),
        new("PERiod", "PERiod 周期", false), new("FREQuency", "FREQuency 频率", false),
        new("RTIMe", "RTIMe 上升时间", false), new("FTIMe", "FTIMe 下降时间", false),
        new("PWIDth", "PWIDth 正脉宽", false), new("NWIDth", "NWIDth 负脉宽", false),
        new("PDUTy", "PDUTy 正占空比", false), new("NDUTy", "NDUTy 负占空比", false),
        new("TVMAX", "TVMAX 最大时间", false), new("TVMIN", "TVMIN 最小时间", false),
        new("PSLewrate", "PSLewrate 正斜率", false), new("NSLewrate", "NSLewrate 负斜率", false),
        new("VUPPer", "VUPPer 上沿值", false), new("VMID", "VMID 中间值", false),
        new("VLOWer", "VLOWer 下沿值", false), new("VARiance", "VARiance 方差", false),
        new("PVRMs", "PVRMs 周期有效值", false), new("PPULses", "PPULses 正脉冲数", false),
        new("NPULses", "NPULses 负脉冲数", false), new("PEDGes", "PEDGes 正沿数", false),
        new("NEDGes", "NEDGes 负沿数", false),
        new("RRDelay", "RRDelay 上升-上升延迟", true), new("RFDelay", "RFDelay 上升-下降延迟", true),
        new("FRDelay", "FRDelay 下降-上升延迟", true), new("FFDelay", "FFDelay 下降-下降延迟", true),
        new("RRPHase", "RRPHase 上升-上升相位", true), new("RFPHase", "RFPHase 上升-下降相位", true),
        new("FRPHase", "FRPHase 下降-上升相位", true), new("FFPHase", "FFPHase 下降-下降相位", true),
    };

    public static Entry? Find(string token)
    {
        foreach (var e in All)
            if (string.Equals(e.Token, token, StringComparison.OrdinalIgnoreCase)) return e;
        return null;
    }

    public static bool IsDual(string token) => Find(token)?.DualSource == true;
}
using System.IO;

namespace ScopeWorkbench.Services;

/// <summary>一套「测量方案」：一组命名测量项（≤10），独立于通道/DG 方案组。</summary>
public sealed class MeasureSet
{
    public string Name { get; set; } = "测量方案";
    public List<MeasurePreset> Items { get; set; } = new();
}

/// <summary>测量方案持久化到 %APPDATA%\ScopeWorkbench\measure-presets.json。</summary>
public static class MeasurePresetStore
{
    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ScopeWorkbench", "measure-presets.json");

    public static List<MeasureSet> Load()
    {
        // SW-06: 原子读；文件损坏时由 JsonFileStore 归档成 .bad-* 留证，再回退空列表。
        return JsonFileStore.Load<List<MeasureSet>>(FilePath) ?? new List<MeasureSet>();
    }

    public static void Save(List<MeasureSet> sets)
    {
        // SW-06: 原子写（tmp → File.Replace → .bak），避免半截 JSON 覆盖测量方案。
        JsonFileStore.Save(FilePath, sets);
    }
}
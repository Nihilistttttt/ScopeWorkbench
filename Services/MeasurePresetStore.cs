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
        // SW-06 / P0-4: 文件损坏或读取失败时回退空列表并进入只读保护，不再覆盖原文件。
        var result = JsonFileStore.Load<List<MeasureSet>>(FilePath);
        return result.Status == JsonLoadStatus.Loaded && result.Value != null
            ? result.Value
            : new List<MeasureSet>();
    }

    public static void Save(List<MeasureSet> sets)
    {
        // SW-06: 原子写（tmp → File.Replace → .bak），避免半截 JSON 覆盖测量方案。
        JsonFileStore.Save(FilePath, sets);
    }
}

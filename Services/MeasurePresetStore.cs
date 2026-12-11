using System.IO;
using System.Text.Json;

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
        try
        {
            if (File.Exists(FilePath))
            {
                var list = JsonSerializer.Deserialize<List<MeasureSet>>(File.ReadAllText(FilePath));
                if (list != null) return list;
            }
        }
        catch
        {
            // 文件损坏时回退为空。
        }
        return new List<MeasureSet>();
    }

    public static void Save(List<MeasureSet> sets)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(sets, StorageJson.Options));
        }
        catch
        {
            // 保存失败静默。
        }
    }
}
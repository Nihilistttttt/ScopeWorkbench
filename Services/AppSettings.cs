using System.IO;
using System.Text.Json;

namespace ScopeWorkbench.Services;

public sealed class AppSettings
{
    public string ScopeHost { get; set; } = "169.254.10.201";
    public string DgResource { get; set; } = DgController.DefaultResource;
    public string EspHost { get; set; } = "192.168.137.129";
    public string SaveDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ScopeWorkbench");
    public int SelfCalWaitSeconds { get; set; } = 60;
    public int RemotePort { get; set; } = 8765;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ScopeWorkbench", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch
        {
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, StorageJson.Options));
        }
        catch
        {
        }
    }
}

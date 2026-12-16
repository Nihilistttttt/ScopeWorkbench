using System.Diagnostics;
using System.IO;

namespace ScopeWorkbench.Services;

/// <summary>
/// 电脑热点自动开启（2026-12-16 用户要求：自动连接时若热点未开，自动打开；复用用户 Misc 目录的现成脚本，
/// 方式最安全：只启动用户脚本、不阻塞 UI、不杀进程、不修改脚本内容）。
/// 脚本位置：D:\Libraries\Misc\热点启动\startCheckMobileHotspot.vbs（隐藏窗口跑同目录 checkMobileHotspot.ps1）。
/// 注意：该 ps1 会先等系统联网（InternetAccess）再开热点——离线时它会一直等；所以这里只轮询热点网段
/// 最多 <see cref="WaitSeconds"/> 秒，超时只记日志继续扫描现有连接，不等待也不终止脚本。
/// </summary>
public static class HotspotLauncher
{
    public const string ScriptDirectory = @"D:\Libraries\Misc\热点启动";
    public const string VbsFileName = "startCheckMobileHotspot.vbs";
    public const string Ps1FileName = "checkMobileHotspot.ps1";
    public static string VbsPath => Path.Combine(ScriptDirectory, VbsFileName);

    public static bool ScriptExists => File.Exists(VbsPath);
    public static bool HotspotPresent => DeviceDiscovery.GetHotspotAddress() != null;

    /// <summary>启动热点脚本（隐藏窗口，不等待结束）。返回是否成功拉起进程。</summary>
    public static bool TryLaunch(Action<string>? log = null)
    {
        if (!ScriptExists)
        {
            log?.Invoke($"热点脚本不存在：{VbsPath}");
            return false;
        }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "wscript.exe",
                Arguments = "\"" + VbsPath + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            var p = Process.Start(psi);
            log?.Invoke($"已启动热点脚本 {VbsFileName}（隐藏窗口，后台等联网后开启热点）");
            return p != null;
        }
        catch (Exception ex)
        {
            log?.Invoke($"启动热点脚本失败：{ex.Message}");
            return false;
        }
    }
}

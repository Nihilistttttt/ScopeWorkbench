using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScopeWorkbench.Services;

public sealed class AppSettings
{
    public string ScopeHost { get; set; } = "169.254.10.201";
    public string DgResource { get; set; } = DgController.DefaultResource;
    // [12-13] ESP 固件已改 STA 静态 IP（ESP.ino: STA_IP 192.168.137.13），此默认值与之对齐；
    // 若再漂移，复位捕获流程会自动重扫网段更新（EspCommandWithRediscoveryAsync）。
    public string EspHost { get; set; } = "192.168.137.13";
    /// <summary>
    /// SPD3303X-E 电源的 IP（2026-12-14 电源控制卡新增）。
    /// 默认取实测 AutoIP 地址；设备断电重连后 AutoIP 可能漂移，连不上时在电源卡改地址重连。
    /// </summary>
    public string PowerHost { get; set; } = "169.254.102.100";
    public string SaveDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ScopeWorkbench");

    /// <summary>
    /// 自校正最长等待（分钟）。SW-14：单位只认分钟——与界面控件
    /// <c>SelfCalWaitBox</c>（<c>Units="min" BaseUnit="min"</c>）一致；需要秒/TimeSpan 时在调用点显式换算。
    /// 实测一次自校正约 17 分钟，默认 30 分钟留出余量。
    /// </summary>
    public int SelfCalTimeoutMinutes { get; set; } = 30;

    /// <summary>
    /// SW-14: 旧版字段（秒）的兼容读写口。标记 <see cref="JsonIgnoreAttribute"/>，
    /// 因此新文件只写 <see cref="SelfCalTimeoutMinutes"/>，不会再出现"同一超时两种单位"。
    /// 读到旧 settings.json 里的 <c>SelfCalWaitSeconds</c> 时由 <see cref="Load"/> 手动迁移；
    /// 若仍有旧调用方按秒读写，这里按"向上取整、最小 1 分钟"换算（60 秒 → 1 分钟，30 分钟 → 1800 秒）。
    /// </summary>
    [JsonIgnore]
    public int SelfCalWaitSeconds
    {
        get => SelfCalTimeoutMinutes * 60;
        set => SelfCalTimeoutMinutes = Math.Max(1, (int)Math.Ceiling(value / 60.0));
    }

    public int RemotePort { get; set; } = 8765;

    /// <summary>
    /// 信号源实机同步（2026-12-15 用户要求：实机上手动调节信号发生器时软件自动跟上读数）：
    /// 勾选后状态轮询（1.5 s）同时回读 DG CH1/CH2，实机面板改频率/幅度/偏置/输出/波形时卡片读数自动跟上，
    /// 开了「跟随源」时同步更新时基/挡位/ESP 频率并（必要时）重新下发示波器。默认开启。
    /// </summary>
    public bool DgLiveSync { get; set; } = true;

    /// <summary>
    /// 电源实机同步（2026-12-16 用户要求：电源状态也实时回读实机状态，和信号发生器一样）：
    /// 勾选后状态轮询（1.5 s）同时回读电源设定/输出/跟踪模式与六项实测值，面板手动改动时卡片自动跟上。默认开启。
    /// </summary>
    public bool PowerLiveSync { get; set; } = true;

    /// <summary>
    /// 本地测试后门（AI/自动化测试用，2026-12-16 用户要求）：在 127.0.0.1:TestHookPort 上开一个
    /// 只监听本机回环的 HTTP JSON 接口（GET /state /logs /health，POST /click /set），
    /// 用于代替 UIA 读界面状态/点按钮/写数值。仅回环、不对外网开放，默认开启。
    /// </summary>
    public bool TestHookEnabled { get; set; } = true;

    /// <summary>测试后门端口（仅 127.0.0.1 回环，默认 18765）。</summary>
    public int TestHookPort { get; set; } = 18765;

    /// <summary>
    /// [12-19 M2] 界面运行模式：normal = 完整页面（默认）；tray = AI 自动化托盘模式
    /// （不打开完整页面，仅系统托盘小图标 + 测试后门）。启动参数 --tray/--normal 优先于此配置。
    /// </summary>
    public string UiMode { get; set; } = "normal";

    /// <summary>
    /// [12-19 M3] 测试后门可选鉴权令牌：空 = 不鉴权（保持既有 AI 流程兼容）；
    /// 非空时所有请求必须带 <c>X-Hook-Token</c> 头或 <c>Authorization: Bearer …</c>（恒时比较），/health 免鉴权。
    /// </summary>
    public string TestHookToken { get; set; } = "";

    /// <summary>
    /// 手机控制的监听接口：hotspot = Windows 热点网卡（192.168.137.x），loopback = 仅本机 127.0.0.1。
    /// 远程服务默认关闭，不会在启动时自动监听；该字段只保存用户显式启动时选择的接口。
    /// </summary>
    public string RemoteBindMode { get; set; } = "hotspot";

    /// <summary>
    /// 默认方案名（2026-12-14 用户要求）：开软件后（以及自动连接完成后）自动应用这套测量方案。
    /// 空 = 未设置默认方案。方案在方案组编辑窗勾选「设为默认」时写入。
    /// </summary>
    public string DefaultPreset { get; set; } = "";

    /// <summary>配置文件加载失败时本次会话进入只读，不再把默认值写回。</summary>
    [JsonIgnore]
    public bool IsReadOnly { get; private set; }

    [JsonIgnore]
    public string? LoadError { get; private set; }

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ScopeWorkbench", "settings.json");

    public static AppSettings Load()
    {
        // SW-06 / P0-4: 缺失、损坏、IO 错误必须区分。读取失败或损坏时只回退默认对象，
        // 同时把路径标记为只读保护，关闭时不会再覆盖原文件。
        var result = JsonFileStore.Load<AppSettings>(FilePath);
        if (result.Status != JsonLoadStatus.Loaded)
        {
            var fresh = new AppSettings();
            fresh.SelfCalTimeoutMinutes = Math.Max(1, fresh.SelfCalTimeoutMinutes);
            fresh.IsReadOnly = result.IsFailure;
            fresh.LoadError = result.Message;
            return fresh;
        }

        var loaded = result.Value ?? new AppSettings();

        // P2-F4: 迁移判定要看"原始键名"（旧键带 JsonIgnore，反序列化进不了对象），
        // 所以这里读一次原文并把字符串交给迁移方法，迁移内部不再二次读盘。
        var rawJson = TryReadRawJson();
        var migrated = MigrateLegacyTimeout(loaded, rawJson);
        if (loaded.SelfCalTimeoutMinutes < 1)
            loaded.SelfCalTimeoutMinutes = 30; // 手改过的文件写了 0/负数时兜底

        // SW-14: 迁移必须落盘。实测过：只改内存时文件永远停在旧键（写一个只有
        // "SelfCalWaitSeconds": 600 的文件，启动后磁盘原样未变），下次启动还得再迁移一遍。
        // Save 写的是**已加载并已迁移的这个实例**，不会拿磁盘旧内容覆盖刚算出来的分钟值。
        if (migrated)
            loaded.Save();

        return loaded;
    }

    /// <summary>读一次原始 JSON 文本（迁移判键用）；读不到就返回 null，迁移会安全跳过。</summary>
    private static string? TryReadRawJson()
    {
        try
        {
            return File.Exists(FilePath) ? File.ReadAllText(FilePath) : null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[AppSettings] 读取原始 JSON 失败，跳过旧字段迁移: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// SW-14: 旧文件只有 <c>SelfCalWaitSeconds</c>（秒）。用调用方读到的原始 <paramref name="json"/>
    /// 判断是否还需要迁移（JsonFileStore 只返回对象、拿不到键名），有旧键就按秒换算成分钟（向上取整，最小 1）。
    /// P2-F4: 本方法**不再自己读盘**，避免"注释说不读、代码又读一次"。
    /// </summary>
    /// <param name="settings">已反序列化的设置对象（原地修改）。</param>
    /// <param name="json">原始 JSON 文本（null/空表示读不到，直接跳过迁移）。</param>
    /// <returns>true 表示确实发生了迁移，调用方需要立刻落盘。</returns>
    private static bool MigrateLegacyTimeout(AppSettings settings, string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            // 已经有新字段就以新字段为准，不再看旧字段。
            if (doc.RootElement.TryGetProperty(nameof(SelfCalTimeoutMinutes), out _))
                return false;

            if (doc.RootElement.TryGetProperty("SelfCalWaitSeconds", out var legacy) &&
                legacy.ValueKind == JsonValueKind.Number &&
                legacy.TryGetInt32(out var seconds))
            {
                // 走兼容 setter：秒 → 分钟（向上取整，最小 1）。
                settings.SelfCalWaitSeconds = seconds;
                Debug.WriteLine($"[AppSettings] SW-14 迁移旧超时字段: {seconds} 秒 → {settings.SelfCalTimeoutMinutes} 分钟");
                return true;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[AppSettings] 旧超时字段迁移跳过: " + ex.Message);
        }
        return false;
    }

    public void Save()
    {
        // SW-06: 原子写（tmp → File.Replace → .bak）；失败只留调试痕迹，不打断"关窗保存"流程。
        JsonFileStore.Save(FilePath, this);
    }
}

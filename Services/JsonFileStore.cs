using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace ScopeWorkbench.Services;

/// <summary>
/// 本地 JSON 文件的原子读写（settings / presets / measure-presets / ui-settings 共用）。
///
/// 为什么需要它（SW-06）：原来四个 Store 都是 `File.WriteAllText` 直接覆盖 +
/// `catch { }` 静默丢弃，一旦写入被打断（断电/强杀/磁盘满）就留下半截 JSON，
/// 下次启动反序列化失败被当成"没有方案"，用户再保存一次就永久覆盖整套方案。
/// 这里做两件事：
/// 1) 写：先写 <c>.tmp</c>，再用 <see cref="File.Replace(string, string, string)"/>
///    一次性换到目标文件，并把上一版留成 <c>.bak</c>（异常时旧文件始终是完整的）；
/// 2) 读：解析失败不静默丢弃，而是把坏文件改名成 <c>.bad-yyyyMMddHHmmss</c> 留证，
///    然后返回 default（调用方回退到默认值，界面照常打开）。
/// </summary>
public static class JsonFileStore
{
    /// <summary>备份文件后缀（保留上一版完整内容）。</summary>
    public const string BackupSuffix = ".bak";

    /// <summary>坏文件归档后缀，后接 yyyyMMddHHmmss 时间戳。</summary>
    public const string BadSuffix = ".bad-";

    // P2-F3: 持久化层的告警（损坏归档 / 读取失败 / 保存失败）以前只写 Debug，用户完全看不到。
    // 这里提供一条订阅通道；UI 还没订阅时消息先排队（AppSettings/UiSettings.Load 发生在字段初始化，
    // 早于 MainWindow 构造函数里的订阅），订阅那一刻一次性 flush。
    private static readonly object NoticeSync = new();
    private static readonly List<string> PendingNotices = new();
    private static Action<string>? _notice;

    /// <summary>提示通道（供 UI 订阅，通常接到运行日志）。订阅前的消息会排队并在订阅时补发。</summary>
    public static Action<string>? Notice
    {
        get
        {
            lock (NoticeSync)
                return _notice;
        }
        set
        {
            List<string> backlog;
            lock (NoticeSync)
            {
                _notice = value;
                backlog = new List<string>(PendingNotices);
                PendingNotices.Clear();
            }
            if (value == null)
                return;
            foreach (var message in backlog)
                InvokeSafely(value, message);
        }
    }

    /// <summary>发出告警：有订阅者直接回调，没有就排队（上限 50 条，避免异常场景堆积）。</summary>
    private static void RaiseNotice(string message)
    {
        Trace(message);
        Action<string>? handler;
        lock (NoticeSync)
        {
            handler = _notice;
            if (handler == null)
            {
                if (PendingNotices.Count < 50)
                    PendingNotices.Add(message);
                return;
            }
        }
        InvokeSafely(handler, message);
    }

    /// <summary>订阅方抛异常不能影响持久化本身（保存/加载必须继续）。</summary>
    private static void InvokeSafely(Action<string> handler, string message)
    {
        try
        {
            handler(message);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[JsonFileStore] 提示回调异常: " + ex.Message);
        }
    }

    /// <summary>
    /// 读取并反序列化。文件不存在 → 返回 default；解析失败 → 坏文件改名成
    /// <c>&lt;name&gt;.bad-yyyyMMddHHmmss</c> 后返回 default（并写调试日志留痕）。
    /// </summary>
    /// <typeparam name="T">反序列化目标（必须是引用类型，才能用 null 表示 default）。</typeparam>
    /// <param name="path">文件绝对路径。</param>
    public static T? Load<T>(string path) where T : class
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Trace("Load 收到空路径，返回默认值");
            return null;
        }

        if (!File.Exists(path))
            return null; // 首次启动：没有文件就是没有数据，不是错误

        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            // 读不出来（占用/权限）不算文件损坏：不要改名，否则会把好文件锁死成 .bad。
            RaiseNotice($"读取失败，保留原文件 {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }

        try
        {
            var value = JsonSerializer.Deserialize<T>(json, StorageJson.Options);
            if (value != null)
                return value;

            // 内容字面是 "null"：等价于文件已损坏，走归档分支。
            throw new JsonException("反序列化结果为 null（文件内容可能是 \"null\"）");
        }
        catch (Exception ex)
        {
            var quarantined = QuarantineCorruptFile(path, ex);
            RaiseNotice($"配置文件损坏：{Path.GetFileName(path)} 已备份为 {Path.GetFileName(quarantined)}，本次回退默认值（{ex.Message}）");
            return null;
        }
    }

    /// <summary>
    /// 原子写入：写 <c>&lt;path&gt;.tmp</c> → <see cref="File.Replace(string, string, string)"/>
    /// 换入目标并保留 <c>&lt;path&gt;.bak</c>；目标不存在时改用 <see cref="File.Move(string, string)"/>。
    /// 保存失败不抛给调用方（保持原有"保存静默"的行为），但一定留调试痕迹，便于排查"改了没保存"。
    /// </summary>
    /// <typeparam name="T">被写入的对象（必须是引用类型，与 Load 对称）。</typeparam>
    /// <param name="path">文件绝对路径。</param>
    /// <param name="value">要写入的对象。</param>
    public static void Save<T>(string path, T value) where T : class
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Trace("Save 收到空路径，已跳过");
            return;
        }

        if (value == null)
        {
            Trace($"Save 收到 null，已跳过: {path}");
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(value, StorageJson.Options);
            var tmp = path + ".tmp";

            // 先落到 .tmp：这一步被打断，正式文件仍是上一版（不会出现半截 JSON）。
            File.WriteAllText(tmp, json);

            if (File.Exists(path))
            {
                // File.Replace 在同一卷内是原子的：旧文件进 .bak，新文件进正式名。
                File.Replace(tmp, path, path + BackupSuffix, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(tmp, path);
            }
        }
        catch (Exception ex)
        {
            // QA 提醒：写失败会遗留 .tmp（不影响正确性，但会越积越多），这里顺手清掉。
            try
            {
                var tmp = path + ".tmp";
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch
            {
                // 清理失败无关紧要：下次 Save 会直接覆盖同名 .tmp。
            }
            RaiseNotice($"保存失败（操作未被中断，但本次改动可能未落盘）：{Path.GetFileName(path)} — {ex.Message}");
        }
    }

    /// <summary>
    /// 把损坏文件改名为 <c>&lt;name&gt;.bad-yyyyMMddHHmmss</c>，返回归档后的路径。
    /// 改名失败（被占用）时返回原路径，调用方仍需回退默认值。
    /// </summary>
    private static string QuarantineCorruptFile(string path, Exception reason)
    {
        var stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
        var target = path + BadSuffix + stamp;
        try
        {
            // 同一秒内多次损坏：追加序号，避免 File.Move 抛异常把证据丢掉。
            int n = 1;
            var candidate = target;
            while (File.Exists(candidate))
                candidate = target + "-" + n++;

            File.Move(path, candidate);
            return candidate;
        }
        catch (Exception ex)
        {
            Trace($"坏文件改名失败（原文件保持不动）: {path} — {ex.Message}（原因: {reason.Message}）");
            return path;
        }
    }

    /// <summary>统一留痕：Debug 输出给调试器，stderr 给从控制台启动的用户/脚本。</summary>
    private static void Trace(string message)
    {
        var line = "[JsonFileStore] " + message;
        Debug.WriteLine(line);
        try
        {
            Console.Error.WriteLine(line);
        }
        catch
        {
            // 无控制台（WPF 常驻进程）时 Console.Error 可能不可写，忽略。
        }
    }
}

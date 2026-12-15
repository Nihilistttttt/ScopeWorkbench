using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace ScopeWorkbench.Services;

/// <summary>配置文件读取结果：必须区分“没文件”和“读失败”，否则 IO 错误会被当成首次启动。</summary>
public enum JsonLoadStatus
{
    Loaded,
    Missing,
    Corrupt,
    IoError,
}

/// <summary>带状态的读取结果。Value 只在 Loaded 时非空。</summary>
public sealed class JsonLoadResult<T> where T : class
{
    public JsonLoadStatus Status { get; init; }
    public T? Value { get; init; }
    public string? Message { get; init; }
    public string? QuarantinePath { get; init; }

    /// <summary>P0-4：损坏文件的同目录 <c>.bak</c> 可解析并已自动恢复（此时 Status=Loaded，原损坏文件归档为 .bad-*）。</summary>
    public bool RecoveredFromBackup { get; init; }

    /// <summary>是否因为损坏/读取失败而进入只读保护。</summary>
    public bool IsFailure => Status is JsonLoadStatus.Corrupt or JsonLoadStatus.IoError;
}

/// <summary>
/// 本地 JSON 文件的原子读写（settings / presets / measure-presets / ui-settings 共用）。
///
/// 为什么需要它（SW-06）：原来四个 Store 都是 `File.WriteAllText` 直接覆盖 +
/// `catch { }` 静默丢弃，一旦写入被打断（断电/强杀/磁盘满）就留下半截 JSON，
/// 下次启动反序列化失败被当成"没有方案"，用户再保存一次就永久覆盖整套方案。
/// 这里做两件事：
/// 1) 写：先写 <c>.tmp</c>，再用 <see cref="File.Replace(string, string, string)"/>
///    一次性换到目标文件，并把上一版留成 <c>.bak</c>（异常时旧文件始终是完整的）；
/// 2) 读：解析失败不静默丢弃，而是把坏文件改名成 <c>.bad-yyyyMMddHHmmss</c> 留证；
///    读取失败（被占用/权限）和损坏都会把该路径标记为“本次会话只读”，后续 Save 拒绝覆盖。
/// </summary>
public static class JsonFileStore
{
    /// <summary>备份文件后缀（保留上一版完整内容）。</summary>
    public const string BackupSuffix = ".bak";

    /// <summary>坏文件归档后缀，后接 yyyyMMddHHmmss 时间戳。</summary>
    public const string BadSuffix = ".bad-";

    // 本次进程内加载失败的文件路径 -> 原因。即使损坏文件已被改名成 .bad-*，原路径仍受保护，
    // 防止关闭时把“全是默认值”的内存对象写回，看起来像是恢复成功。
    private static readonly ConcurrentDictionary<string, string> WriteProtection =
        new(StringComparer.OrdinalIgnoreCase);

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
    /// 读取并反序列化。文件不存在 → Missing；读取异常 → IoError；
    /// 解析失败 → 先尝试用同目录 <c>.bak</c> 自动恢复（成功则返回 Loaded + <see cref="JsonLoadResult{T}.RecoveredFromBackup"/>，
    /// 坏文件归档成 <c>&lt;name&gt;.bad-yyyyMMddHHmmss</c>）；备份也不可用才返回 Corrupt。
    /// 非 Loaded 结果都会把路径标记为本次会话只读保护，调用方不得再将默认对象写回。
    /// </summary>
    /// <typeparam name="T">反序列化目标（必须是引用类型）。</typeparam>
    /// <param name="path">文件绝对路径。</param>
    public static JsonLoadResult<T> Load<T>(string path) where T : class
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Trace("Load 收到空路径");
            return new JsonLoadResult<T> { Status = JsonLoadStatus.IoError, Message = "路径为空" };
        }

        if (!File.Exists(path))
            return new JsonLoadResult<T> { Status = JsonLoadStatus.Missing }; // 首次启动：没有文件不是错误

        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            // 读不出来（占用/权限）不算文件损坏：不要改名，否则会把好文件锁死成 .bad。
            var message = $"读取失败，保留原文件 {Path.GetFileName(path)}；本次会话保持只读: {ex.Message}";
            MarkProtected(path, message);
            RaiseNotice(message);
            return new JsonLoadResult<T> { Status = JsonLoadStatus.IoError, Message = message };
        }

        try
        {
            var value = JsonSerializer.Deserialize<T>(json, StorageJson.Options);
            if (value != null)
            {
                ClearProtection(path);
                return new JsonLoadResult<T> { Status = JsonLoadStatus.Loaded, Value = value };
            }

            // 内容字面是 "null"：等价于文件已损坏，走归档分支。
            throw new JsonException("反序列化结果为 null（文件内容可能是 \"null\"）");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // P0-4 收尾：先尝试从同目录 .bak 自动恢复。.bak 是上一次成功保存时由 File.Replace 换下的整份旧版，
            // 只要它还能完整解析就用它，而不是把整套配置退回默认值。
            // 只对“损坏”走恢复：IoError（文件被占用/无权限）时 .bak 可能是更旧的内容，不能悄悄回退。
            var backupPath = path + BackupSuffix;
            if (TryReadBackup<T>(backupPath, out var backupValue, out var backupError))
            {
                var quarantined = QuarantineCorruptFile(path, ex);
                if (TryRestoreFromBackup(backupPath, path, out var restoreError))
                {
                    ClearProtection(path);
                    var okMessage = $"配置文件损坏：{Path.GetFileName(path)} 已归档为 {Path.GetFileName(quarantined)}，" +
                                    $"并已从备份 {Path.GetFileName(backupPath)} 自动恢复（{ex.Message}）";
                    RaiseNotice(okMessage);
                    return new JsonLoadResult<T>
                    {
                        Status = JsonLoadStatus.Loaded,
                        Value = backupValue,
                        Message = okMessage,
                        QuarantinePath = quarantined,
                        RecoveredFromBackup = true,
                    };
                }

                // 备份内容可用但写不回原路径（例如原文件被别的进程占着）：仍用备份内容，但保持只读保护，
                // 避免关闭时把这份内存值/默认值覆盖回去。
                var partialMessage = $"配置文件损坏且无法写回：{Path.GetFileName(path)} 已归档为 {Path.GetFileName(quarantined)}，" +
                                     $"本次使用备份 {Path.GetFileName(backupPath)} 的内容但保持只读保护（{restoreError}）";
                MarkProtected(path, partialMessage);
                RaiseNotice(partialMessage);
                return new JsonLoadResult<T>
                {
                    Status = JsonLoadStatus.Loaded,
                    Value = backupValue,
                    Message = partialMessage,
                    QuarantinePath = quarantined,
                    RecoveredFromBackup = true,
                };
            }

            var quarantinedDefault = QuarantineCorruptFile(path, ex);
            var backupHint = File.Exists(backupPath)
                ? $"备份 {Path.GetFileName(backupPath)} 也无法解析（{backupError}）"
                : $"未找到可用备份 {Path.GetFileName(backupPath)}";
            var message = $"配置文件损坏：{Path.GetFileName(path)} 已备份为 {Path.GetFileName(quarantinedDefault)}；" +
                          $"{backupHint}；本次回退默认值并保持只读保护（{ex.Message}）。" +
                          $"如需人工恢复：关闭程序后用旧备份覆盖 {Path.GetFileName(path)} 再启动";
            MarkProtected(path, message);
            RaiseNotice(message);
            return new JsonLoadResult<T>
            {
                Status = JsonLoadStatus.Corrupt,
                Message = message,
                QuarantinePath = quarantinedDefault,
            };
        }
    }

    /// <summary>尝试把 .bak 读成对象；不存在/读失败/不是合法 JSON/字面量 null 都算失败。</summary>
    private static bool TryReadBackup<T>(string backupPath, out T? value, out string? error) where T : class
    {
        value = null;
        error = null;
        if (!File.Exists(backupPath))
        {
            error = "备份不存在";
            return false;
        }
        try
        {
            var json = File.ReadAllText(backupPath);
            var parsed = JsonSerializer.Deserialize<T>(json, StorageJson.Options);
            if (parsed == null)
            {
                error = "备份内容是 null";
                return false;
            }
            value = parsed;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException
                                      or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>把 .bak 内容原子地放回原路径：先复制成 .restore.tmp 再 Move(overwrite)。</summary>
    private static bool TryRestoreFromBackup(string backupPath, string path, out string? error)
    {
        error = null;
        var tmp = path + ".restore.tmp";
        try
        {
            File.Copy(backupPath, tmp, overwrite: true);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            try
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch
            {
                // 清理临时文件失败不影响结论。
            }
            return false;
        }
    }

    /// <summary>
    /// 原子写入：写 <c>&lt;path&gt;.tmp</c> → <see cref="File.Replace(string, string, string)"/>
    /// 换入目标并保留 <c>&lt;path&gt;.bak</c>；目标不存在时改用 <see cref="File.Move(string, string)"/>。
    /// 保存失败不抛给调用方，但会发 Notice；路径若处于只读保护则直接拒绝。
    /// </summary>
    /// <typeparam name="T">被写入的对象（必须是引用类型，与 Load 对称）。</typeparam>
    /// <param name="path">文件绝对路径。</param>
    /// <param name="value">要写入的对象。</param>
    public static bool Save<T>(string path, T value) where T : class
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Trace("Save 收到空路径，已跳过");
            return false;
        }

        if (value == null)
        {
            Trace($"Save 收到 null，已跳过: {path}");
            return false;
        }

        if (IsWriteProtected(path))
        {
            RaiseNotice($"拒绝保存 {Path.GetFileName(path)}：该文件本次会话处于只读保护（加载失败，不覆盖原文件）");
            return false;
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
            return true;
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
            return false;
        }
    }

    /// <summary>该路径本次会话是否因加载失败而被禁止写回。</summary>
    public static bool IsWriteProtected(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            return WriteProtection.ContainsKey(Path.GetFullPath(path));
        }
        catch
        {
            return false;
        }
    }

    private static void MarkProtected(string path, string message)
    {
        try
        {
            WriteProtection[Path.GetFullPath(path)] = message;
        }
        catch
        {
            // 无合法路径（理论上只在编程错误时出现）时无法保护，但 Notice 仍会发出。
        }
    }

    private static void ClearProtection(string path)
    {
        try
        {
            WriteProtection.TryRemove(Path.GetFullPath(path), out _);
        }
        catch
        {
            // 同上。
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

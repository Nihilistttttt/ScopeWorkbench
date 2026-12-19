using System;
using System.Globalization;
using System.Linq;

namespace ScopeWorkbench.Services;

/// <summary>
/// [12-19 M1] 保存链入口状态机的纯函数判定（v1.1 审计拍板：把 12-18 09:54 事故的处置口径显式化 + 可测化）。
/// 事故根因之一：before=TD/WAIT 被放行直接进 RAW 读取，而 RAW 读取硬性要求 STOP。
/// 处置表：STOP → 直接读取；其余（TD/WAIT/AUTO/未知）→ 一律「单次归一（:SINGle 等 STOP），
/// 失败 fallback :STOP + 按深度停稳」，绝不在非 STOP 状态进入 :WAV:DATA?。
/// </summary>
public static class SaveEntryPlanner
{
    public const string ReadDirect = "read-direct";
    public const string SingleThenStop = "single-then-stop-fallback";

    public static string Plan(string trigStat)
    {
        return string.Equals(trigStat?.Trim(), "STOP", StringComparison.OrdinalIgnoreCase)
            ? ReadDirect
            : SingleThenStop;
    }
}

/// <summary>
/// [12-19 M1] 测试后门 /scpi 写命令黑名单（v1.1 审计拍板：只拦本地手册核实过、实际存在且破坏现场的命令）：
/// *RST（MSO5000 编程手册 2-75，恢复出厂）、:SYSTem:LOCKed（2-157，锁前面板；解锁也一律拦——
/// 前面板锁/解锁都应走界面与手册确认，钩子不碰）。
/// 本地手册中不存在 :SYSTem:PRESet / :SYSTem:POWer，不虚列；DG 侧命令不经过示波器钩子，无需处理。
/// 注意 SCPI 缩写规则是每个关键字取前 4 字符（:SYSTem:LOCKed → :SYST:LOCK），
/// 所以必须按冒号分段逐段匹配，不能把整条命令拼成一个前缀。
/// </summary>
public static class HookGuard
{
    public static bool IsForbiddenScpi(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return false;
        // [12-19 审计修复] SCPI 允许 `;` 拼接多条命令、换行也能把第二条命令写到新行：
        // 只看整串开头会被 `:CHAN1:SCAL 1;*RST` 或 `...\n*RST` 绕过——按子命令逐条判定。
        if (cmd.IndexOfAny(new[] { '\r', '\n' }) >= 0) return true;
        foreach (var part in cmd.Split(';'))
        {
            if (IsForbiddenSingle(part)) return true;
        }
        return false;
    }

    private static bool IsForbiddenSingle(string part)
    {
        var trimmed = part.Trim();
        if (trimmed.Length == 0) return false;
        if (trimmed.StartsWith("*", StringComparison.Ordinal))
        {
            // 公共前缀命令（*RST / *RCL / *IDN? …）：只拦 *RST（恢复出厂）。
            return trimmed.Replace(" ", "").ToUpperInvariant().StartsWith("*RST", StringComparison.Ordinal);
        }
        var segs = trimmed.Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim().ToUpperInvariant())
            .ToArray();
        // 头段匹配用 StartsWith("SYST")：SCPI 头关键字全写(:SYSTem=SYSTEM)与缩写(:SYST=SYST)都以 SYST 开头，
        // 但全写 ≠ 缩写本身，所以不能做相等比较（这正是 369/370 那一次自检抓出来的）。
        if (segs.Length >= 2 && segs[0].StartsWith("SYST", StringComparison.Ordinal)
            && segs[1].StartsWith("LOCK", StringComparison.Ordinal))
        {
            return true;
        }
        return false;
    }
}

/// <summary>
/// [12-19 M1] CSV 读取失败时的降级说明文本（v1.1 拍板：截图 + 错误说明文件，不做三件套原子 rename——
/// 原子 rename 会让失败时连截图都看不到）。纯函数便于自检；时间用 InvariantCulture，
/// 自检套件在 de-DE（逗号小数）区域下运行，任何漏用 InvariantCulture 的格式化都会在那里暴露。
/// </summary>
public static class SaveDiagnostics
{
    public static string BuildErrorText(DateTime now, Exception error, int screenshotBytes)
    {
        return string.Join(Environment.NewLine,
            "CSV 波形保存失败说明（本次保存已降级为「仅截图」）",
            "时间: " + now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
            "阶段: 波形读取（SaveWaveformCsvAsync，重试 2 次均失败）",
            "异常: " + error.GetType().FullName + ": " + error.Message,
            "截图: 已保存（" + screenshotBytes.ToString(CultureInfo.InvariantCulture) + " 字节）",
            "处置: 重试请直接再保存一次；若反复失败，先查示波器连接与 :TRIG:STAT?（应为 STOP）。",
            "");
    }
}
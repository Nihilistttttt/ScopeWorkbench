using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ScopeWorkbench.Services;

public static class DeviceDiscovery
{
    public sealed record ScopeCandidate(string Host, string Idn);

    public static async Task<IReadOnlyList<ScopeCandidate>> FindScopesAsync(
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var candidates = BuildScopeCandidates();
        var found = new List<string>();
        var gate = new SemaphoreSlim(192);
        int done = 0;
        var tasks = candidates.Select(async ip =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (await ProbeAsync(ip, 5555, 120, ct))
                {
                    lock (found) found.Add(ip);
                }
            }
            finally
            {
                gate.Release();
                int n = Interlocked.Increment(ref done);
                if (n % 2000 == 0)
                    progress?.Report($"已扫描 {n}/{candidates.Count}，发现 {found.Count} 台");
            }
        });
        await Task.WhenAll(tasks);

        var result = new List<ScopeCandidate>();
        foreach (var ip in found.Distinct())
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                using var scope = new ScopeClient();
                scope.Connect(ip, 5555, 1200);
                var idn = scope.Query("*IDN?");
                // P2-3 (D8)：5555 网段上信号发生器（DG 开头）与示波器会同时应答，必须按型号过滤，
                // 否则同一网段上的 DG 会被当成示波器候选（然后被示波器流程当示波器用）。
                if (IsScopeIdn(idn))
                    result.Add(new ScopeCandidate(ip, idn));
            }
            catch
            {
            }
        }
        progress?.Report($"扫描完成，找到 {result.Count} 台示波器");
        return result;
    }

    /// <summary>RIGOL 示波器 *IDN? 型号前缀（MSO/DS/DHO/HDO）；DG 信号源等其它 5555 设备返回 false。</summary>
    private static bool IsScopeIdn(string idn)
    {
        var parts = idn.Split(',');
        var model = parts.Length >= 2 ? parts[1].Trim() : "";
        return model.StartsWith("MSO", StringComparison.OrdinalIgnoreCase)
               || model.StartsWith("DS", StringComparison.OrdinalIgnoreCase)
               || model.StartsWith("DHO", StringComparison.OrdinalIgnoreCase)
               || model.StartsWith("HDO", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 扫描网线接入的 RIGOL DG 信号发生器（2026-12-14 用户要求：信号源加网线连接支持）。
    /// 与示波器同走 5555 端口，按 *IDN? 型号（DG 开头）区分——同一网段上示波器和 DG 都会应答，
    /// 靠型号过滤避免把示波器当成信号源。
    /// </summary>
    public static async Task<IReadOnlyList<ScopeCandidate>> FindDgLanAsync(
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var candidates = BuildScopeCandidates();
        var found = new List<string>();
        var gate = new SemaphoreSlim(192);
        var tasks = candidates.Select(async ip =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (await ProbeAsync(ip, 5555, 120, ct))
                    lock (found) found.Add(ip);
            }
            finally { gate.Release(); }
        });
        await Task.WhenAll(tasks);

        var result = new List<ScopeCandidate>();
        foreach (var ip in found.Distinct())
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                using var probe = new ScopeClient();
                probe.Connect(ip, 5555, 1200);
                var idn = probe.Query("*IDN?");
                var model = idn.Split(',').Length >= 2 ? idn.Split(',')[1].Trim() : "";
                if (model.StartsWith("DG", StringComparison.OrdinalIgnoreCase))
                    result.Add(new ScopeCandidate(ip, idn));
            }
            catch
            {
            }
        }
        progress?.Report($"网线扫描完成，找到 {result.Count} 台 DG 信号发生器");
        return result;
    }

    /// <summary>
    /// 扫描热点网段 192.168.137.2~254 的 ESP（8080 端口）。probeTimeoutMs 为每个 IP 的 TCP 探测超时
    /// （默认 350 ms；ESP 忙/回执慢时调用方可放宽，12-17 自动测试自愈用 800 ms）。
    /// </summary>
    public static async Task<IReadOnlyList<string>> FindEspAsync(
        IProgress<string>? progress = null, CancellationToken ct = default, int probeTimeoutMs = 350)
    {
        int probeMs = Math.Clamp(probeTimeoutMs, 100, 5000);
        var hosts = Enumerable.Range(2, 253).Select(i => "192.168.137." + i).ToList();
        var found = new List<string>();
        var gate = new SemaphoreSlim(96);
        var tasks = hosts.Select(async ip =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (await ProbeAsync(ip, 8080, probeMs, ct))
                    lock (found) found.Add(ip);
            }
            finally { gate.Release(); }
        });
        await Task.WhenAll(tasks);
        progress?.Report($"ESP 扫描完成，找到 {found.Count} 个");
        return found.Distinct().ToList();
    }

    private static List<string> BuildScopeCandidates()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "169.254.10.201",
            "169.254.94.201",
        };

        // The direct scope link is APIPA. Scan 169.254.0.0/16 plus local /24s.
        for (int a = 1; a <= 254; a++)
            for (int b = 1; b <= 254; b++)
                set.Add($"169.254.{a}.{b}");

        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up)
                continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                    continue;
                var bytes = ua.Address.GetAddressBytes();
                if (bytes[0] == 169 && bytes[1] == 254)
                    continue;
                if (ua.PrefixLength >= 24)
                {
                    for (int host = 1; host <= 254; host++)
                        set.Add($"{bytes[0]}.{bytes[1]}.{bytes[2]}.{host}");
                }
                else if (ua.PrefixLength >= 16)
                {
                    for (int host = 1; host <= 254; host++)
                    {
                        set.Add($"{bytes[0]}.{bytes[1]}.{bytes[2]}.{host}");
                        set.Add($"{bytes[0]}.{bytes[1]}.{(bytes[2] + 1) & 0xFF}.{host}");
                    }
                }
            }
        }
        return set.ToList();
    }

    private static async Task<bool> ProbeAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        try
        {
            await client.ConnectAsync(host, port, timeout.Token);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    public static string? GetHotspotAddress()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up)
                continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                    ua.Address.ToString().StartsWith("192.168.137.", StringComparison.Ordinal))
                    return ua.Address.ToString();
            }
        }
        return null;
    }
}

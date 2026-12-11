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
            try
            {
                using var scope = new ScopeClient();
                scope.Connect(ip, 5555, 1200);
                result.Add(new ScopeCandidate(ip, scope.Query("*IDN?")));
            }
            catch
            {
            }
        }
        progress?.Report($"扫描完成，找到 {result.Count} 台示波器");
        return result;
    }

    public static async Task<IReadOnlyList<string>> FindEspAsync(
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var hosts = Enumerable.Range(2, 253).Select(i => "192.168.137." + i).ToList();
        var found = new List<string>();
        var gate = new SemaphoreSlim(96);
        var tasks = hosts.Select(async ip =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (await ProbeAsync(ip, 8080, 350, ct))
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

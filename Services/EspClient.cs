using System.IO;
using System.Net.Sockets;
using System.Text;

namespace ScopeWorkbench.Services;

public sealed class EspClient
{
    public string Host { get; }
    public int Port { get; }

    public EspClient(string host, int port = 8080)
    {
        Host = host;
        Port = port;
    }

    public string Command(string command, bool waitForPulse = false, int timeoutMs = 5000)
    {
        using var client = new TcpClient();
        var connect = client.ConnectAsync(Host, Port);
        if (!connect.Wait(timeoutMs))
            throw new TimeoutException($"ESP {Host}:{Port} 连接超时");
        using var stream = client.GetStream();
        stream.ReadTimeout = timeoutMs;
        stream.WriteTimeout = timeoutMs;
        var bytes = Encoding.ASCII.GetBytes(command.Trim() + "\n");
        stream.Write(bytes, 0, bytes.Length);
        var lines = new List<string>();
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
        while (true)
        {
            var line = reader.ReadLine();
            if (line == null) break;
            lines.Add(line.Trim());
            if (!waitForPulse || line.Contains("PULSE DONE", StringComparison.OrdinalIgnoreCase))
                break;
        }
        return string.Join(" | ", lines);
    }

    /// <summary>
    /// 只发不收：写入一行命令后立即断开。用于 P 脉冲「触发即走」——
    /// 等 PULSE DONE 会错过 1 ms 级的复位窗口；固件收到即开始动作。
    /// </summary>
    public void Fire(string command, int timeoutMs = 5000)
    {
        using var client = new TcpClient();
        var connect = client.ConnectAsync(Host, Port);
        if (!connect.Wait(timeoutMs))
            throw new TimeoutException($"ESP {Host}:{Port} 连接超时");
        using var stream = client.GetStream();
        stream.WriteTimeout = timeoutMs;
        var bytes = Encoding.ASCII.GetBytes(command.Trim() + "\n");
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    /// <summary>
    /// 方案A顺序事务用的单命令请求（带应答校验）：发一行命令，读首行应答后断开。
    /// 固件（ESP.ino）："1" = GPIO0 HIGH（保持复位）回 "GPIO0 -> HIGH"；
    /// "2" = GPIO0 LOW（释放复位）回 "GPIO0 -> LOW"；"S" = 状态查询回 "GPIO0 STATE HIGH/LOW"。
    /// 用于「保持复位 → 写 DG → 回读 → 释放复位」的顺序保证，以及测试运行中的在线握手。
    /// </summary>
    public string Query(string command, int timeoutMs = 900) => Command(command, waitForPulse: false, timeoutMs: timeoutMs);

    /// <summary>在线握手：发 "S" 并期望回包含 "GPIO0 STATE"（300~500ms 超时，失败不抛异常返回 false）。</summary>
    public bool TryHandshake(int timeoutMs = 400)
    {
        try
        {
            var reply = Command("S", waitForPulse: false, timeoutMs: timeoutMs);
            return reply.Contains("GPIO0 STATE", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}

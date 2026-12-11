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
}

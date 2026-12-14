using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ScopeWorkbench.Services;

/// <summary>Small dependency-free HTTP/JSON server for the phone UI.</summary>
public sealed class RemoteServer : IDisposable
{
    private readonly Func<JsonObject, Task<JsonObject>> _handler;
    private readonly string _mobileHtmlPath;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public int Port { get; }
    public bool IsRunning => _listener != null;
    public string Url => $"http://{DeviceDiscovery.GetHotspotAddress() ?? "192.168.137.1"}:{Port}";

    public RemoteServer(int port, string mobileHtmlPath, Func<JsonObject, Task<JsonObject>> handler)
    {
        Port = port;
        _mobileHtmlPath = mobileHtmlPath;
        _handler = handler;
    }

    public void Start()
    {
        if (_listener != null)
            return;
        _listener = new TcpListener(IPAddress.Any, Port);
        _listener.Start();
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        // accept 循环整体兜底：任何异常都不能让远程服务/主进程退出。
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener!.AcceptTcpClientAsync(ct);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await HandleClientAsync(client, ct);
                    }
                    catch (Exception ex)
                    {
                        Report(ex, "RemoteServer client task");
                    }
                }, CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Report(ex, "RemoteServer accept loop");
                if (ct.IsCancellationRequested)
                    break;
                // 防止持续失败时形成紧凑死循环。
                try { await Task.Delay(200, ct); } catch { break; }
            }
        }
    }

    private static void Report(Exception ex, string context)
    {
        try { App.WriteDiagnostic(ex.Message, context); } catch { }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            try
            {
                var headerBytes = await ReadHeadersAsync(stream, ct);
                var headerText = Encoding.ASCII.GetString(headerBytes);
                var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                    return;
                var request = lines[0].Split(' ');
                if (request.Length < 2)
                    return;
                var method = request[0];
                var path = request[1].Split('?')[0];
                int contentLength = 0;
                foreach (var line in lines.Skip(1))
                {
                    int idx = line.IndexOf(':');
                    if (idx > 0 && line[..idx].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(line[(idx + 1)..].Trim(), out contentLength);
                }
                var body = contentLength > 0 ? await ReadExactAsync(stream, contentLength, ct) : Array.Empty<byte>();

                if (method == "GET" && (path == "/" || path == "/index.html"))
                {
                    await WriteResponseAsync(stream, 302, "text/plain", "Found", "/mobile", ct);
                    return;
                }
                if (method == "GET" && (path == "/mobile" || path == "/mobile.html"))
                {
                    var html = File.Exists(_mobileHtmlPath) ? await File.ReadAllTextAsync(_mobileHtmlPath, ct) : "<h1>mobile.html missing</h1>";
                    await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", html, null, ct);
                    return;
                }
                if (method == "GET" && path == "/api/status")
                {
                    try
                    {
                        var result = await _handler(new JsonObject { ["action"] = "status" });
                        await WriteJsonAsync(stream, 200, result, ct);
                    }
                    catch (Exception ex)
                    {
                        Report(ex, "RemoteServer /api/status");
                        try
                        {
                            await WriteJsonAsync(stream, 500, new JsonObject { ["ok"] = false, ["error"] = ex.Message }, ct);
                        }
                        catch { }
                    }
                    return;
                }
                if (method == "POST" && path == "/api/command")
                {
                    JsonObject? cmd;
                    try
                    {
                        cmd = JsonNode.Parse(Encoding.UTF8.GetString(body)) as JsonObject;
                    }
                    catch
                    {
                        await WriteJsonAsync(stream, 400, new JsonObject { ["ok"] = false, ["error"] = "invalid json" }, ct);
                        return;
                    }
                    if (cmd == null)
                    {
                        await WriteJsonAsync(stream, 400, new JsonObject { ["ok"] = false, ["error"] = "empty command" }, ct);
                        return;
                    }
                    try
                    {
                        var result = await _handler(cmd);
                        // 处理器内部 catch 已回 ok=false + error 时不能覆盖（12-13：save 失败却回 ok=true 误导脚本）
                        if (result["ok"] == null || result["ok"]!.GetValue<bool>() == true)
                            result["ok"] = true;
                        await WriteJsonAsync(stream, 200, result, ct);
                    }
                    catch (Exception ex)
                    {
                        Report(ex, "RemoteServer /api/command");
                        try
                        {
                            await WriteJsonAsync(stream, 500, new JsonObject { ["ok"] = false, ["error"] = ex.Message }, ct);
                        }
                        catch { }
                    }
                    return;
                }
                await WriteResponseAsync(stream, 404, "text/plain", "not found", null, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 服务停止，正常退出。
            }
            catch (Exception ex)
            {
                // 畸形请求、客户端断连、读写失败都只影响本次连接。
                Report(ex, "RemoteServer HandleClientAsync");
            }
        }
    }

    private static async Task<byte[]> ReadHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new List<byte>(1024);
        var one = new byte[1];
        while (buffer.Count < 16384)
        {
            int n = await stream.ReadAsync(one, ct);
            if (n <= 0) break;
            buffer.Add(one[0]);
            int c = buffer.Count;
            if (c >= 4 && buffer[c - 4] == '\r' && buffer[c - 3] == '\n' &&
                buffer[c - 2] == '\r' && buffer[c - 1] == '\n')
                break;
        }
        return buffer.ToArray();
    }

    private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int length, CancellationToken ct)
    {
        var data = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int n = await stream.ReadAsync(data.AsMemory(offset, length - offset), ct);
            if (n <= 0) break;
            offset += n;
        }
        return data;
    }

    private static async Task WriteJsonAsync(NetworkStream stream, int status, JsonObject obj, CancellationToken ct)
    {
        var json = obj.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        await WriteResponseAsync(stream, status, "application/json; charset=utf-8", json, null, ct);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string contentType,
        string body, string? location, CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append(status == 302 ? " Found" : " OK").Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        if (location != null)
            sb.Append("Location: ").Append(location).Append("\r\n");
        sb.Append("\r\n");
        var head = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(head, ct);
        await stream.WriteAsync(bodyBytes, ct);
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
    }
}

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ScopeWorkbench.Services;

/// <summary>
/// Small dependency-free HTTP/JSON server for the phone UI.
/// P0-1/P0-2: explicit bind interface, per-start bearer token, strict request checks,
/// bounded bodies/timeouts/connections, and tracked client tasks for clean shutdown.
/// </summary>
public sealed class RemoteServer : IDisposable
{
    public const int MaxHeaderBytes = 16 * 1024;
    public const int DefaultMaxBodyBytes = 256 * 1024;
    public const int DefaultMaxConnections = 16;

    private static readonly TimeSpan DefaultHeaderTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultBodyTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(2);

    private readonly IPAddress _bindAddress;
    private readonly string _mobileHtmlPath;
    private readonly Func<JsonObject, CancellationToken, Task<JsonObject>> _handler;
    private readonly Action<string>? _log;
    private readonly Action<string, string>? _report;
    private readonly string? _fixedToken;
    private readonly int _maxBodyBytes;
    private readonly TimeSpan _headerTimeout;
    private readonly TimeSpan _bodyTimeout;
    private readonly SemaphoreSlim _connectionSlots;
    private readonly Dictionary<long, TcpClient> _clients = new();
    private readonly HashSet<Task> _clientTasks = new();
    private readonly object _clientsLock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private long _nextClientId;
    private string _token = "";

    public int Port { get; private set; }
    public IPAddress BindAddress => _bindAddress;
    public bool IsRunning => _listener != null;
    public string Token => _token;
    public string Url => $"http://{(_bindAddress.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{_bindAddress}]" : _bindAddress.ToString())}:{Port}";

    public RemoteServer(
        IPAddress bindAddress,
        int port,
        string mobileHtmlPath,
        Func<JsonObject, CancellationToken, Task<JsonObject>> handler,
        Action<string>? log = null,
        Action<string, string>? report = null,
        string? fixedToken = null,
        int maxBodyBytes = DefaultMaxBodyBytes,
        int maxConnections = DefaultMaxConnections,
        TimeSpan? headerTimeout = null,
        TimeSpan? bodyTimeout = null)
    {
        if (bindAddress == null)
            throw new ArgumentNullException(nameof(bindAddress));
        // Deliberately refuse 0.0.0.0/:: so the remote boundary cannot silently expose
        // every adapter. Callers must select loopback or the hotspot address explicitly.
        if (bindAddress.Equals(IPAddress.Any) || bindAddress.Equals(IPAddress.IPv6Any))
            throw new ArgumentException("远程服务必须绑定明确接口，不能绑定 Any/0.0.0.0。", nameof(bindAddress));
        if (port < 0 || port > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "端口必须在 0-65535 范围内。");
        if (maxBodyBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBodyBytes), "请求体上限必须大于 0。");
        if (maxConnections <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxConnections), "连接数上限必须大于 0。");

        _headerTimeout = headerTimeout ?? DefaultHeaderTimeout;
        _bodyTimeout = bodyTimeout ?? DefaultBodyTimeout;
        if (_headerTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(headerTimeout), "请求头超时必须大于 0。");
        if (_bodyTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(bodyTimeout), "请求体超时必须大于 0。");

        Port = port;
        _bindAddress = bindAddress;
        _mobileHtmlPath = mobileHtmlPath;
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _log = log;
        _report = report;
        _fixedToken = string.IsNullOrWhiteSpace(fixedToken) ? null : fixedToken.Trim();
        _maxBodyBytes = maxBodyBytes;
        _connectionSlots = new SemaphoreSlim(maxConnections, maxConnections);
    }

    public void Start()
    {
        if (_listener != null)
            return;

        var listener = new TcpListener(_bindAddress, Port);
        listener.Start();
        try
        {
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _token = _fixedToken ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            _cts = new CancellationTokenSource();
            _listener = listener;
            var token = _cts.Token;
            _loop = Task.Run(() => AcceptLoopAsync(listener, token));
        }
        catch
        {
            try { listener.Stop(); } catch { }
            _listener = null;
            _cts?.Dispose();
            _cts = null;
            throw;
        }

        Log($"远程服务已启动: {Url}");
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        // accept 循环整体兜底：任何异常都不能让远程服务/主进程退出。
        while (true)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                    break;
                Report(ex, "RemoteServer accept loop");
                // 防止持续失败时形成紧凑死循环。
                try { await Task.Delay(200, ct).ConfigureAwait(false); } catch { break; }
                continue;
            }

            if (!_connectionSlots.Wait(0))
            {
                Log("远程连接被拒绝：并发连接数已达上限");
                await RejectOverCapacityAsync(client, ct).ConfigureAwait(false);
                continue;
            }

            var id = Interlocked.Increment(ref _nextClientId);
            client.NoDelay = true;
            lock (_clientsLock)
                _clients[id] = client;
            var task = Task.Run(() => HandleClientTrackedAsync(id, client, ct), CancellationToken.None);
            lock (_clientsLock)
                _clientTasks.Add(task);
            _ = task.ContinueWith(t =>
            {
                lock (_clientsLock)
                {
                    _clients.Remove(id);
                    _clientTasks.Remove(t);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task RejectOverCapacityAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                using var stream = client.GetStream();
                await WriteErrorAsync(stream, 503, "too many connections", timeout.Token).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private async Task HandleClientTrackedAsync(long id, TcpClient client, CancellationToken ct)
    {
        try
        {
            await HandleClientAsync(client, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_clientsLock)
                _clients.Remove(id);
            _connectionSlots.Release();
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        var remoteIp = "?";
        try { remoteIp = client.Client.RemoteEndPoint?.ToString() ?? "?"; } catch { }
        using (client)
        {
            NetworkStream? stream = null;
            try
            {
                stream = client.GetStream();
                var request = await ReadRequestHeadAsync(stream, ct).ConfigureAwait(false);
                await HandleRequestAsync(stream, request, remoteIp, ct).ConfigureAwait(false);
            }
            catch (RequestFailure ex)
            {
                Log($"远程请求被拒绝（{remoteIp}）: {ex.Message}");
                if (stream != null)
                    await TryWriteErrorAsync(stream, ex.StatusCode, ex.Message, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 服务停止，正常退出。
            }
            catch (IOException) when (ct.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Report(ex, "RemoteServer HandleClientAsync");
            }
            finally
            {
                stream?.Dispose();
            }
        }
    }

    private async Task<RequestHead> ReadRequestHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_headerTimeout);
        byte[] headerBytes;
        try
        {
            headerBytes = await ReadHeadersAsync(stream, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new RequestFailure(408, "request header timeout");
        }

        var headerText = Encoding.ASCII.GetString(headerBytes);
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
            throw new RequestFailure(400, "empty request");
        var request = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (request.Length != 3)
            throw new RequestFailure(400, "invalid request line");
        var method = request[0];
        var target = request[1];
        if (request[2] != "HTTP/1.1" && request[2] != "HTTP/1.0")
            throw new RequestFailure(400, "unsupported HTTP version");
        if (!target.StartsWith('/'))
            throw new RequestFailure(400, "invalid request target");
        var path = target.Split('?', 2)[0];

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int idx = line.IndexOf(':');
            if (idx <= 0)
                throw new RequestFailure(400, "invalid header");
            var name = line[..idx].Trim();
            var value = line[(idx + 1)..].Trim();
            if (name.Length == 0)
                throw new RequestFailure(400, "invalid header");
            if (headers.ContainsKey(name))
                throw new RequestFailure(400, "duplicate header: " + name);
            headers[name] = value;
        }
        if (headers.TryGetValue("Transfer-Encoding", out var transferEncoding) && transferEncoding.Length > 0)
            throw new RequestFailure(400, "Transfer-Encoding not supported");

        bool hasContentLength = headers.TryGetValue("Content-Length", out var lengthText);
        int contentLength = 0;
        if (hasContentLength)
        {
            if (!int.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out contentLength) || contentLength < 0)
                throw new RequestFailure(400, "invalid content length");
            if (contentLength > _maxBodyBytes)
                throw new RequestFailure(413, "request body too large");
        }

        return new RequestHead(method, path, headers, hasContentLength, contentLength);
    }

    private async Task HandleRequestAsync(NetworkStream stream, RequestHead request, string remoteIp, CancellationToken ct)
    {
        // Static page / redirect (no token needed for the shell; the page then asks for one).
        if (request.Method == "GET" && (request.Path == "/" || request.Path == "/index.html"))
        {
            await WriteResponseAsync(stream, 302, "text/plain", "Found", "/mobile", ct).ConfigureAwait(false);
            return;
        }
        if (request.Method == "GET" && (request.Path == "/mobile" || request.Path == "/mobile.html"))
        {
            var html = File.Exists(_mobileHtmlPath)
                ? await File.ReadAllTextAsync(_mobileHtmlPath, ct).ConfigureAwait(false)
                : "<h1>mobile.html missing</h1>";
            await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", html, null, ct).ConfigureAwait(false);
            return;
        }

        if (!request.Path.StartsWith("/api/", StringComparison.Ordinal))
        {
            await WriteResponseAsync(stream, 404, "text/plain", "not found", null, ct).ConfigureAwait(false);
            return;
        }

        // Every API endpoint is token-protected, including unknown /api/ paths.
        if (!IsAuthorized(request.Headers))
        {
            Log($"远程请求已拒绝（{remoteIp}）: 缺少或无效访问令牌");
            await WriteErrorAsync(stream, 401, "未授权：需要访问令牌", ct).ConfigureAwait(false);
            return;
        }
        if (!ValidateOrigin(request, requireHeader: request.Method == "POST", remoteIp, out var originError))
        {
            await WriteErrorAsync(stream, 403, originError ?? "非法 Origin", ct).ConfigureAwait(false);
            return;
        }

        if (request.Path == "/api/status")
        {
            if (request.Method != "GET")
            {
                await WriteErrorAsync(stream, 405, "method not allowed", ct).ConfigureAwait(false);
                return;
            }
            try
            {
                var result = await _handler(new JsonObject { ["action"] = "status" }, ct).ConfigureAwait(false);
                await WriteJsonAsync(stream, 200, result, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Report(ex, "RemoteServer /api/status");
                await WriteErrorAsync(stream, 500, "internal server error", ct).ConfigureAwait(false);
            }
            return;
        }

        if (request.Path == "/api/command")
        {
            if (request.Method != "POST")
            {
                await WriteErrorAsync(stream, 405, "method not allowed", ct).ConfigureAwait(false);
                return;
            }
            if (!request.Headers.TryGetValue("Content-Type", out var contentType) || !IsJsonContentType(contentType))
            {
                await WriteErrorAsync(stream, 415, "Content-Type 必须为 application/json", ct).ConfigureAwait(false);
                return;
            }
            if (!request.HasContentLength)
            {
                await WriteErrorAsync(stream, 411, "Content-Length required", ct).ConfigureAwait(false);
                return;
            }
            if (request.ContentLength == 0)
            {
                await WriteErrorAsync(stream, 400, "empty command", ct).ConfigureAwait(false);
                return;
            }

            byte[] body;
            try
            {
                body = await ReadBodyAsync(stream, request.ContentLength, ct).ConfigureAwait(false);
            }
            catch (RequestFailure ex)
            {
                await WriteErrorAsync(stream, ex.StatusCode, ex.Message, ct).ConfigureAwait(false);
                return;
            }

            JsonObject? cmd;
            try
            {
                cmd = JsonNode.Parse(Encoding.UTF8.GetString(body)) as JsonObject;
            }
            catch
            {
                await WriteErrorAsync(stream, 400, "invalid json", ct).ConfigureAwait(false);
                return;
            }
            if (cmd == null)
            {
                await WriteErrorAsync(stream, 400, "empty command", ct).ConfigureAwait(false);
                return;
            }

            var actionName = SanitizeActionForLog(cmd["action"]?.ToString());
            try
            {
                var result = await _handler(cmd, ct).ConfigureAwait(false);
                // 处理器内部 catch 已回 ok=false + error 时不能覆盖（12-13：save 失败却回 ok=true 误导脚本）
                var succeeded = result["ok"] is JsonValue okValue
                    && okValue.TryGetValue<bool>(out var reportedOk)
                    ? reportedOk
                    : true;
                result["ok"] = succeeded;
                Log($"远程命令（{remoteIp}）: {actionName} → {(succeeded ? "成功" : "失败")}");
                await WriteJsonAsync(stream, 200, result, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Report(ex, "RemoteServer /api/command");
                Log($"远程命令（{remoteIp}）: {actionName} → 内部错误");
                await WriteErrorAsync(stream, 500, "internal server error", ct).ConfigureAwait(false);
            }
            return;
        }

        await WriteErrorAsync(stream, 404, "not found", ct).ConfigureAwait(false);
    }

    private bool ValidateOrigin(RequestHead request, bool requireHeader, string remoteIp, out string? error)
    {
        error = null;
        if (!request.Headers.TryGetValue("Origin", out var origin))
        {
            if (!requireHeader)
                return true;
            error = "缺少 Origin";
            Log($"远程请求已拒绝（{remoteIp}）: 缺少 Origin");
            return false;
        }
        if (IsOriginAllowed(origin))
            return true;
        error = "非法 Origin";
        Log($"远程请求已拒绝（{remoteIp}）: 非法 Origin");
        return false;
    }

    private bool IsOriginAllowed(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return false;
        if (uri.Port != Port || uri.UserInfo.Length > 0)
            return false;
        if (uri.Host.Equals(_bindAddress.ToString(), StringComparison.OrdinalIgnoreCase))
            return true;
        if (_bindAddress.Equals(IPAddress.Loopback) || _bindAddress.Equals(IPAddress.IPv6Loopback))
        {
            return uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("::1", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private bool IsAuthorized(Dictionary<string, string> headers)
    {
        if (_token.Length == 0)
            return false;
        if (!headers.TryGetValue("Authorization", out var authorization))
            return false;
        const string prefix = "Bearer ";
        if (!authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var provided = authorization[prefix.Length..].Trim();
        if (provided.Length == 0)
            return false;
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(_token);
        return providedBytes.Length == expectedBytes.Length
            && CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }

    private static bool IsJsonContentType(string value)
    {
        var mediaType = value.Split(';', 2)[0].Trim();
        return mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeActionForLog(string? action)
    {
        if (string.IsNullOrWhiteSpace(action))
            return "status";
        var cleaned = new string(action.Where(c => c >= ' ' && c != '\u007f').ToArray());
        return cleaned.Length <= 48 ? cleaned : cleaned[..48] + "…";
    }

    private async Task<byte[]> ReadBodyAsync(NetworkStream stream, int length, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_bodyTimeout);
        try
        {
            return await ReadExactAsync(stream, length, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new RequestFailure(408, "request body timeout");
        }
    }

    private static async Task<byte[]> ReadHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream(1024);
        var one = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n <= 0)
                throw new RequestFailure(400, "incomplete request headers");
            buffer.WriteByte(one[0]);
            if (buffer.Length > MaxHeaderBytes)
                throw new RequestFailure(431, "request headers too large");
            int c = (int)buffer.Length;
            if (c >= 4 && buffer.GetBuffer()[c - 4] == '\r' && buffer.GetBuffer()[c - 3] == '\n'
                && buffer.GetBuffer()[c - 2] == '\r' && buffer.GetBuffer()[c - 1] == '\n')
                return buffer.ToArray();
        }
    }

    private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int length, CancellationToken ct)
    {
        var data = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int n = await stream.ReadAsync(data.AsMemory(offset, length - offset), ct).ConfigureAwait(false);
            if (n <= 0)
                throw new RequestFailure(400, "incomplete request body");
            offset += n;
        }
        return data;
    }

    private static async Task WriteErrorAsync(NetworkStream stream, int status, string message, CancellationToken ct)
    {
        await WriteJsonAsync(stream, status, new JsonObject { ["ok"] = false, ["error"] = message }, ct).ConfigureAwait(false);
    }

    private static async Task TryWriteErrorAsync(NetworkStream stream, int status, string message, CancellationToken ct)
    {
        try { await WriteErrorAsync(stream, status, message, ct).ConfigureAwait(false); } catch { }
    }

    private static async Task WriteJsonAsync(NetworkStream stream, int status, JsonObject obj, CancellationToken ct)
    {
        var json = obj.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        await WriteResponseAsync(stream, status, "application/json; charset=utf-8", json, null, ct).ConfigureAwait(false);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string contentType,
        string body, string? location, CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(ReasonPhrase(status)).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
        if (status == 401)
            sb.Append("WWW-Authenticate: Bearer\r\n");
        if (location != null)
            sb.Append("Location: ").Append(location).Append("\r\n");
        sb.Append("\r\n");
        var head = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        if (bodyBytes.Length > 0)
            await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        302 => "Found",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        411 => "Length Required",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "OK",
    };

    public async Task StopAsync(TimeSpan? timeout = null)
    {
        var loop = Interlocked.Exchange(ref _loop, null);
        var cts = Interlocked.Exchange(ref _cts, null);
        var listener = Interlocked.Exchange(ref _listener, null);
        if (loop == null && cts == null && listener == null)
        {
            _token = "";
            return;
        }

        _token = "";
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }

        var stopTimeout = timeout ?? DefaultStopTimeout;
        var elapsed = Stopwatch.StartNew();
        var loopDone = loop == null;
        if (loop != null)
        {
            try
            {
                await loop.WaitAsync(stopTimeout).ConfigureAwait(false);
                loopDone = true;
            }
            catch { }
        }

        Task[] tasks;
        lock (_clientsLock)
        {
            foreach (var client in _clients.Values)
            {
                try { client.Close(); } catch { }
            }
            tasks = _clientTasks.ToArray();
        }

        if (tasks.Length > 0)
        {
            var remaining = stopTimeout - elapsed.Elapsed;
            if (remaining < TimeSpan.Zero)
                remaining = TimeSpan.Zero;
            try { await Task.WhenAll(tasks).WaitAsync(remaining).ConfigureAwait(false); } catch { }
        }

        if (loopDone && tasks.All(t => t.IsCompleted))
            cts?.Dispose();
        Log("远程服务已停止");
    }

    /// <summary>Non-blocking cancellation used by UI shutdown; StopAsync/Dispose still clean up.</summary>
    public void Cancel()
    {
        _token = "";
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        lock (_clientsLock)
        {
            foreach (var client in _clients.Values)
            {
                try { client.Close(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
    }

    private void Log(string message)
    {
        try { _log?.Invoke(message); } catch { }
    }

    private void Report(Exception ex, string context)
    {
        try { _report?.Invoke(ex.Message, context); } catch { }
    }

    private sealed record RequestHead(
        string Method,
        string Path,
        Dictionary<string, string> Headers,
        bool HasContentLength,
        int ContentLength);

    private sealed class RequestFailure : Exception
    {
        public int StatusCode { get; }

        public RequestFailure(int statusCode, string message) : base(message)
        {
            StatusCode = statusCode;
        }
    }
}

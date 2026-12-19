using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using ScopeWorkbench.Controls;
using ScopeWorkbench.Services;

namespace ScopeWorkbench;

/// <summary>
/// 本地测试后门（2026-12-16 用户要求：软件要留方便 AI 测试的后门）。
/// 只监听 127.0.0.1:TestHookPort（默认 18765）的极简 HTTP/1.1 JSON 接口，不对外网开放：
/// <list type="bullet">
/// <item>GET  /health            → {"ok":true}</item>
/// <item>GET  /state             → 设备连接状态 + 信号源/电源关键字段 + 可视化树全部命名控件的当前值</item>
/// <item>GET  /logs?since=N      → 编号大于 N 的运行日志行（环形缓冲最近 4000 行）</item>
/// <item>POST /click  {"target":"PowerOut1Button"} → 按 x:Name / AutomationId / AutomationProperties.Name 找控件并触发（按钮/复选框）</item>
/// <item>POST /set    {"target":"PowerV1Box","value":15,"unit":"V"} → 给 NumberUnitBox / TextBox / ComboBox / CheckBox 设值</item>
/// </list>
/// 全部操作经 Dispatcher 在 UI 线程执行，与用户点击等价（会真实触发事件处理、下发设备）。
/// </summary>
public partial class MainWindow
{
    private TcpListener? _testHookListener;
    private readonly object _testLogLock = new();
    private readonly Queue<(long Seq, string Line)> _testLogRing = new();
    private long _testLogSeq;
    // [12-19 M3] 可选鉴权令牌（StartTestHook 时快照自 settings.TestHookToken；空 = 不鉴权）与 /click 防抖表。
    private string _testHookToken = "";
    private readonly Dictionary<string, long> _lastClickTicks = new();

    private void TestLogAppend(string line)
    {
        lock (_testLogLock)
        {
            _testLogRing.Enqueue((++_testLogSeq, line));
            while (_testLogRing.Count > 4000) _testLogRing.Dequeue();
        }
    }

    private void StartTestHook()
    {
        if (_settings == null || !_settings.TestHookEnabled) return;
        // [12-19 M3] 令牌快照（settings 变化不影响本次会话）。
        _testHookToken = _settings.TestHookToken ?? "";
        int port = _settings.TestHookPort;
        if (port < 1024 || port > 65535) port = 18765;
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            _testHookListener = listener;
            var token = _appLifetimeCts.Token;
            Log($"测试后门已启动: http://127.0.0.1:{port}/ （GET /state /logs /health；POST /click /set；仅本机回环）");
            _ = Task.Run(() => TestHookAcceptLoopAsync(listener, token));
            Closing += (_, _) =>
            {
                try { listener.Stop(); } catch { }
                _testHookListener = null;
            };
        }
        catch (Exception ex)
        {
            Log($"测试后门启动失败（端口 {port}，可在 settings.json 改 TestHookPort/TestHookEnabled）: {ex.Message}");
        }
    }

    private async Task TestHookAcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = Task.Run(() => TestHookHandleAsync(client, ct));
        }
    }

    private async Task TestHookHandleAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using var c = client;
            using var ns = c.GetStream();
            ns.ReadTimeout = 5000;
            ns.WriteTimeout = 5000;

            // 读到 \r\n\r\n 为止（请求头很小，逐字节读够用）
            var head = new List<byte>(512);
            var one = new byte[1];
            while (head.Count < 65536)
            {
                int n = await ns.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (n <= 0) return;
                head.Add(one[0]);
                if (head.Count >= 4 && head[^4] == (byte)'\r' && head[^3] == (byte)'\n' && head[^2] == (byte)'\r' && head[^1] == (byte)'\n')
                    break;
            }
            var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 2) return;
            string method = first[0].ToUpperInvariant();
            string target = first[1];
            // [12-19 M3] 可选鉴权：settings.TestHookToken 非空时必须带 X-Hook-Token 头或
            // Authorization: Bearer …（恒时比较）；GET /health 免鉴权（探测用）。
            // 失败回 401 JSON（状态行保持 200，AI 按 ok/code 判定，与 busy 409 口径一致）。
            string? headerToken = null;
            for (int i = 1; i < lines.Length; i++)
            {
                int k = lines[i].IndexOf(':');
                if (k <= 0) continue;
                var name = lines[i][..k].Trim();
                var val = lines[i][(k + 1)..].Trim();
                if (name.Equals("X-Hook-Token", StringComparison.OrdinalIgnoreCase))
                    headerToken = val;
                else if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                         && val.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    headerToken = val[7..].Trim();
            }
            bool isHealthProbe = first[1].StartsWith("/health", StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(_testHookToken) && !isHealthProbe
                && !FixedTimeEquals(headerToken ?? "", _testHookToken))
            {
                await WriteHookResponseAsync(ns, ct, JsonSerializer.Serialize(new Dictionary<string, object?>
                { ["ok"] = false, ["code"] = 401, ["error"] = "缺少或错误的 X-Hook-Token（settings.json TestHookToken）" })).ConfigureAwait(false);
                return;
            }
            int contentLength = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                int k = lines[i].IndexOf(':');
                if (k > 0 && lines[i][..k].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(lines[i][(k + 1)..].Trim(), out contentLength);
            }
            contentLength = Math.Clamp(contentLength, 0, 1 << 20);
            var body = new byte[contentLength];
            int got = 0;
            while (got < contentLength)
            {
                int n = await ns.ReadAsync(body.AsMemory(got, contentLength - got), ct).ConfigureAwait(false);
                if (n <= 0) break;
                got += n;
            }
            string bodyText = Encoding.UTF8.GetString(body, 0, got);

            string json = await DispatchTestHookAsync(method, target, bodyText).ConfigureAwait(false);
            await WriteHookResponseAsync(ns, ct, json).ConfigureAwait(false);
        }
        catch
        {
            // 测试后门：任何请求异常都不能影响主程序
        }
    }

    /// <summary>[12-19 M3] 统一响应写出（200 状态行 + JSON；401/409/403 语义在 JSON 的 ok/code 里表达）。</summary>
    private static async Task WriteHookResponseAsync(NetworkStream ns, CancellationToken ct, string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var header = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {payload.Length}\r\n" +
            "Connection: close\r\n\r\n");
        await ns.WriteAsync(header, ct).ConfigureAwait(false);
        await ns.WriteAsync(payload, ct).ConfigureAwait(false);
        await ns.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task<string> DispatchTestHookAsync(string method, string rawTarget, string bodyText)
    {
        try
        {
            string path = rawTarget;
            string query = "";
            int q = rawTarget.IndexOf('?');
            if (q >= 0) { path = rawTarget[..q]; query = rawTarget[(q + 1)..]; }
            path = path.TrimEnd('/').ToLowerInvariant();

            if (method == "GET" && path == "/health")
                return "{\"ok\":true}";

            if (method == "GET" && path == "/state")
                return await Dispatcher.InvokeAsync(BuildTestState);

            if (method == "GET" && path == "/logs")
            {
                long since = 0;
                foreach (var kv in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var p = kv.Split('=', 2);
                    if (p.Length == 2 && p[0].Equals("since", StringComparison.OrdinalIgnoreCase))
                        long.TryParse(p[1], out since);
                }
                lock (_testLogLock)
                {
                    var list = _testLogRing.Where(x => x.Seq > since).Select(x => new Dictionary<string, object?>
                    {
                        ["seq"] = x.Seq,
                        ["line"] = x.Line,
                    }).ToList();
                    return JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["ok"] = true,
                        ["last"] = _testLogSeq,
                        ["lines"] = list,
                    });
                }
            }

            if (method == "POST" && (path == "/click" || path == "/set"))
            {
                // [12-19 M1] 保存独占期间拒绝控件操作（busy 409）：/click 会真实触发事件下发设备，
                // 插进 RAW 分段读取会把帧改掉（这正是独占要防的）；/state /logs 不受影响。
                if (_saveGate.CurrentCount == 0)
                    return JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["ok"] = false,
                        ["code"] = 409,
                        ["error"] = "保存正在进行中（仪器被保存任务独占），请稍候再操作；GET /state 的 busy.save 可查询进度",
                    });
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
                var root = doc.RootElement;
                string target = root.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(target))
                    return "{\"ok\":false,\"error\":\"缺少 target\"}";
                if (path == "/click")
                    return await Dispatcher.InvokeAsync(() => TestClick(target));
                bool hasValue = root.TryGetProperty("value", out var val);
                string unit = root.TryGetProperty("unit", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? "" : "";
                JsonElement valueCopy = hasValue ? val.Clone() : default;
                return await Dispatcher.InvokeAsync(() => TestSet(target, valueCopy, hasValue, unit));
            }

            // 自动测试（第三页）：GET /autotest → 状态/结果/校准预检；POST {"action":"start|stop|export|calibrate","missingCalib":"stop|continue"}
            // 实现见 MainWindow.AutoTest.cs：start 后立即返回，进度与结果用 GET /autotest 轮询（或看 run.log / 自动测试页）。
            if (path == "/autotest")
                return await HandleAutoTestHookAsync(method, bodyText);

            // AI 测试用保存接口（2026-12-16 用户要求：软件自身要给 AI 留好可用接口，
            // 不要绕「手机服务」远程 API，也不要弹 SaveFileDialog）。与界面「保存」同一条
            // SaveToPrefixCoreAsync 路径：截图 BMP + 波形 CSV + 元数据 JSON 原子落盘。
            // body: {"prefix":"可选，空=BuilPrefix","directory":"可选，SaveDirectory 下子目录/绝对路径","waveform":true}
            if (method == "POST" && path == "/save")
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
                var root = doc.RootElement;
                string prefix = root.TryGetProperty("prefix", out var pEl) && pEl.ValueKind == JsonValueKind.String
                    ? pEl.GetString() ?? "" : "";
                string directory = root.TryGetProperty("directory", out var dEl) && dEl.ValueKind == JsonValueKind.String
                    ? dEl.GetString() ?? "" : "";
                bool waveform = !root.TryGetProperty("waveform", out var wEl) || wEl.ValueKind != JsonValueKind.False;
                // [12-19] RAW/屏幕模式：请求显式带 rawMemory 时以请求为准（true=完整深度 / false=屏幕 1000 点）；
                // 否则跟随保存卡「RAW 深度」开关（SaveRawModeCheck），与界面「截图 + CSV」按钮同一口径。
                bool? rawMemoryOverride = null;
                if (root.TryGetProperty("rawMemory", out var rEl))
                {
                    // [12-19 审计修复] 兼容 bool / "true" 字符串 / 1/0 数字；缺省才跟随界面开关。
                    rawMemoryOverride = rEl.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.String when bool.TryParse(rEl.GetString(), out var rb) => rb,
                        JsonValueKind.Number when rEl.TryGetInt32(out var ri) => ri != 0,
                        _ => null,
                    };
                }
                return await TestSaveAsync(prefix, directory, waveform, rawMemoryOverride);
            }

            // [12-18] AI 测试用 SCPI 透传（只走本机回环、只经本进程的 ScopeClient，不另开仪器连接）：
            // body: {"cmd":":MEASure:SETup:MAX 99"} 写；{"cmd":":MEASure:SETup:MAX?","query":true}（或 cmd 以 ? 结尾）读。
            // 用于临时设测量门限 99%/1%、读 :CURSor 等尚无界面选项的参数。
            if (method == "POST" && path == "/scpi")
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
                var root = doc.RootElement;
                string cmd = root.TryGetProperty("cmd", out var cEl) && cEl.ValueKind == JsonValueKind.String
                    ? (cEl.GetString() ?? "").Trim() : "";
                if (cmd.Length == 0)
                    return "{\"ok\":false,\"error\":\"缺少 cmd\"}";
                bool isQuery = cmd.EndsWith("?") || (root.TryGetProperty("query", out var qEl) && qEl.ValueKind == JsonValueKind.True);
                // [12-19 M1] 写命令双重防护：黑名单（只拦手册里实际存在的破坏性命令，见 HookGuard）+ busy（保存独占期间拒绝插队）。
                // 查询命令一律放行（AI 需要随时读 :TRIG:STAT? / :MEASure:ITEM? 等判断现场）。
                if (!isQuery)
                {
                    if (HookGuard.IsForbiddenScpi(cmd))
                        return JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["ok"] = false,
                            ["code"] = 403,
                            ["error"] = "命令被测试后门黑名单拒绝（会破坏现场）: " + cmd,
                        });
                    if (_saveGate.CurrentCount == 0)
                        return JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["ok"] = false,
                            ["code"] = 409,
                            ["error"] = "保存正在进行中，写命令被拒绝（查询不受影响）；GET /state 的 busy.save 可查询进度",
                        });
                }
                try
                {
                    var scope = RequireScope();
                    var r = await Task.Run(() =>
                    {
                        if (isQuery) return scope.Query(cmd, 4000);
                        scope.Write(cmd);
                        return "";
                    }).ConfigureAwait(false);
                    Log($"[后门 SCPI] {cmd}" + (isQuery ? $" → {r.Trim()}" : ""));
                    return JsonSerializer.Serialize(new Dictionary<string, object?>
                    {
                        ["ok"] = true,
                        ["cmd"] = cmd,
                        ["resp"] = r.Trim(),
                    });
                }
                catch (Exception ex)
                {
                    return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = ex.Message });
                }
            }

            // [12-19] 信号发生器（DG）后门：排查耦合/回读等 DG 命令用。查询/写均走 DgController 的锁，
            // 写命令同样过 HookGuard 黑名单与保存 busy 闸门。
            if (method == "POST" && path == "/dgscpi")
            {
                using var dgDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
                var dgRoot = dgDoc.RootElement;
                string dgCmd = dgRoot.TryGetProperty("cmd", out var dcEl) && dcEl.ValueKind == JsonValueKind.String
                    ? (dcEl.GetString() ?? "").Trim() : "";
                if (dgCmd.Length == 0)
                    return "{\"ok\":false,\"error\":\"缺少 cmd\"}";
                bool dgIsQuery = dgCmd.EndsWith("?");
                if (!dgIsQuery)
                {
                    if (HookGuard.IsForbiddenScpi(dgCmd))
                        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["code"] = 403, ["error"] = "命令被测试后门黑名单拒绝: " + dgCmd });
                    if (_saveGate.CurrentCount == 0)
                        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["code"] = 409, ["error"] = "保存正在进行中，写命令被拒绝" });
                }
                try
                {
                    var dgDev = _dg;
                    if (dgDev?.IsOpen != true)
                        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "信号发生器未连接" });
                    var dgResp = await Task.Run(() =>
                    {
                        if (dgIsQuery) return dgDev.Query(dgCmd);
                        dgDev.Write(dgCmd);
                        return "";
                    }).ConfigureAwait(false);
                    Log($"[后门 DG SCPI] {dgCmd}" + (dgIsQuery ? $" → {dgResp.Trim()}" : ""));
                    return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = true, ["cmd"] = dgCmd, ["resp"] = dgResp.Trim() });
                }
                catch (Exception ex)
                {
                    return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = ex.Message });
                }
            }

            // [12-19 用户要求] 只读电源状态寄存器：SYST:STAT? → {track,out1,out2,raw}（脚本"先读后动"专用，不碰开关）。
            if (path == "/powerstat")
            {
                var spd = _spd;
                if (spd?.IsConnected != true)
                    return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "电源未连接" });
                var stat = await Task.Run(() => spd.QueryStatus());
                if (stat is null)
                    return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "SYST:STAT? 无返回" });
                return JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["raw"] = string.Create(CultureInfo.InvariantCulture, $"0x{stat.Value:X2}"),
                    ["track"] = (stat.Value & 0x0C) switch { 0x04 => "separate", 0x0C => "series", 0x08 => "parallel", _ => "?" },
                    ["out1"] = (stat.Value & 0x10) != 0,
                    ["out2"] = (stat.Value & 0x20) != 0,
                });
            }

            // [12-19 M2] 运行模式与窗口控制：POST /uimode {"mode":"tray"|"normal"}、POST /show（恢复完整界面）、
            // POST /quit（busy 时拒绝；置 TrayQuitRequested 后 Shutdown，绕过托盘模式的隐藏式 Closing）。
            if (method == "POST" && path == "/uimode")
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
                string mode = doc.RootElement.TryGetProperty("mode", out var mEl) && mEl.ValueKind == JsonValueKind.String
                    ? mEl.GetString() ?? "" : "";
                if (mode != "tray" && mode != "normal")
                    return JsonSerializer.Serialize(new Dictionary<string, object?>
                    { ["ok"] = false, ["error"] = "mode 必须是 tray 或 normal" });
                bool tray = mode == "tray";
                if (App.TrayMode != tray)
                {
                    App.SetTrayMode(tray);
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (tray)
                        {
                            // [12-19 审计修复] 正常模式启动时没有托盘图标：切托盘前先装好，否则窗口隐藏后无图标可恢复。
                            // 退出方式同步为显式：托盘模式下点 X 只隐藏，不自动退出进程。
                            EnsureTrayIcon();
                            Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                            ShowInTaskbar = false;
                            Hide();
                        }
                        else
                        {
                            Application.Current.ShutdownMode = ShutdownMode.OnLastWindowClose;
                            Show();
                            ShowInTaskbar = true;
                            WindowState = WindowState.Normal;
                            Activate();
                        }
                    });
                }
                return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = true, ["uiMode"] = mode });
            }
            if (path == "/show")
            {
                App.SetTrayMode(false);
                await Dispatcher.InvokeAsync(() =>
                {
                    // [12-19 审计修复] --tray 启动时设的 OnExplicitShutdown 切回正常后要复原，否则点 X 关窗进程不退出。
                    Application.Current.ShutdownMode = ShutdownMode.OnLastWindowClose;
                    Show();
                    ShowInTaskbar = true;
                    WindowState = WindowState.Normal;
                    Activate();
                });
                return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = true, ["uiMode"] = "normal" });
            }
            if (method == "POST" && path == "/quit")
            {
                if (_saveGate.CurrentCount == 0)
                    return JsonSerializer.Serialize(new Dictionary<string, object?>
                    { ["ok"] = false, ["code"] = 409, ["error"] = "保存正在进行中，禁止退出；稍后再试" });
                await Dispatcher.InvokeAsync(() =>
                {
                    App.TrayQuitRequested = true;
                    Application.Current.Shutdown();
                });
                return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = true });
            }

            // [12-16 晚] 只下发单个 CH 行（供把 CH4 的 UO 读数细调挡位/偏置：先 /set CH4.ScaleBox、CH4.OffsetBox，
            // 再 POST /applych {"ch":4}；不走 ChannelApplyButton，避免连带重写 MATH 行与弹数学菜单）。
            if (method == "POST" && path == "/applych")
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(bodyText) ? "{}" : bodyText);
                var root = doc.RootElement;
                int ch = root.TryGetProperty("ch", out var cEl) && cEl.TryGetInt32(out var cInt) ? cInt : 0;
                var op = Dispatcher.InvokeAsync(async () =>
                {
                    var row = _chanRows.FirstOrDefault(r => !r.IsMath && r.Index == ch);
                    if (row == null)
                        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"没有 CH{ch} 行" });
                    try
                    {
                        await ApplyChannelCoreAsync(row.Index, row.En.IsChecked == true, ComboText(row.Bw),
                            row.Scale.Value, row.Offset.Value, ComboText(row.Coup), ComboText(row.Probe), row.Inv.IsChecked == true);
                        return JsonSerializer.Serialize(new Dictionary<string, object?>
                        {
                            ["ok"] = true,
                            ["ch"] = ch,
                            ["scale"] = row.Scale.Value,
                            ["offset"] = row.Offset.Value,
                        });
                    }
                    catch (Exception ex)
                    {
                        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = ex.Message });
                    }
                });
                return await await op;
            }

            return "{\"ok\":false,\"error\":\"unknown endpoint\"}";
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = ex.Message });
        }
    }

    /// <summary>测试后门 /save 实现：不弹对话框，复用界面保存核心（含 STOP→截图→逐通道 CSV→恢复 RUN）。
    /// rawMemoryOverride：显式指定 RAW/屏幕模式；null = 跟随保存卡「RAW 深度」开关。</summary>
    private async Task<string> TestSaveAsync(string prefix, string directory, bool waveform, bool? rawMemoryOverride = null)
    {
        try
        {
            // [12-18] 保存进行中再收到 /save 直接拒绝，不排队第二遍（防止同一帧被保存两次/互相覆盖）
            if (_saveGate.CurrentCount == 0)
                return JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["ok"] = false,
                    ["error"] = "保存正在进行中，请等待本次保存完成后再调用 /save",
                });
            string dir = string.IsNullOrWhiteSpace(directory)
                ? await OnUiAsync(() => string.IsNullOrWhiteSpace(SaveDirBox.Text) ? _settings.SaveDirectory : SaveDirBox.Text.Trim())
                : ResolveRemoteSaveDirectory(directory, _settings.SaveDirectory);
            if (string.IsNullOrWhiteSpace(prefix))
                prefix = await OnUiAsync(BuildPrefix);
            await OnUiAsync(() => SavePrefixBox.Text = Path.GetFileName(prefix));
            // [12-19] RAW/屏幕：请求显式参数优先，否则跟随界面「RAW 深度」开关。
            bool rawMemory = rawMemoryOverride ?? await OnUiAsync(() => SaveRawModeCheck.IsChecked == true);
            await SaveToPrefixCoreAsync(prefix, waveform, dir, rawMemory);
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["prefix"] = Path.GetFileName(prefix),
                ["directory"] = dir,
                ["rawMemory"] = rawMemory,
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = ex.Message });
        }
    }

    // ---------------- /state ----------------

    private string BuildTestState()
    {
        var controls = new Dictionary<string, object?>();
        CollectTestControls(this, controls);
        var state = new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["ts"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
            // [12-19 M2] 运行模式（tray = AI 托盘模式；/uimode、/show 可切换）。
            ["uiMode"] = App.TrayMode ? "tray" : "normal",
            ["devices"] = new Dictionary<string, object?>
            {
                ["scopeConnected"] = _scope?.IsConnected == true,
                ["scopeInfo"] = SafeText(ScopeInfoText),
                ["dgOpen"] = _dg?.IsOpen == true,
                ["dgInfo"] = _dg?.Idn,
                ["dgResource"] = _dg?.Resource,
                ["powerConnected"] = _spd?.IsConnected == true,
                ["powerInfo"] = _spd?.Idn,
                ["powerHost"] = _spd?.Host,
                ["espOnline"] = _espOnline,
            },
            ["gen"] = new Dictionary<string, object?>
            {
                ["activeChannel"] = _genChActive,
                ["freq"] = GenFreqBox.BaseValue(),
                ["freqDisplay"] = GenFreqBox.Display,
                ["vpp"] = GenVppBox.BaseValue(),
                ["offset"] = GenOffsetBox.BaseValue(),
                ["phase"] = GenPhaseBox.BaseValue(),
                ["outputOn"] = _dgOutputOn,
                ["status"] = SafeText(GenStatusText),
                ["liveSync"] = GenLiveSyncCheck.IsChecked == true,
                ["hwCh1"] = _dgLastHw[0]?.ToString(),
                ["hwCh2"] = _dgLastHw[1]?.ToString(),
            },
            ["power"] = new Dictionary<string, object?>
            {
                ["v1"] = PowerCard.PowerV1Box.BaseValue(),
                ["i1"] = PowerCard.PowerI1Box.BaseValue(),
                ["v2"] = PowerCard.PowerV2Box.BaseValue(),
                ["i2"] = PowerCard.PowerI2Box.BaseValue(),
                ["track"] = _powerTrack,
                ["out1"] = _powerOut[0] == true,
                ["out2"] = _powerOut[1] == true,
                ["meas"] = SafeText(PowerCard.PowerMeasText),
                ["liveSync"] = PowerLiveSyncCheck.IsChecked == true,
                ["hwLast"] = _powerLastHw?.ToString(),
            },
            ["scope"] = new Dictionary<string, object?>
            {
                ["triggerStatus"] = SafeText(TriggerStatusText),
            },
            ["autotest"] = new Dictionary<string, object?>
            {
                ["running"] = _autoTestRunning,
                ["status"] = _autoTestStatus,
                ["dir"] = _autoTestDir,
                ["pointsDone"] = _autoTestPoints.Count,
                ["pointsValid"] = _autoTestPoints.Count(p => p.Frames > 0),
                ["exportXlsx"] = _autoTestExportXlsx,
                ["exportPng"] = _autoTestExportPng,
            },
            // [12-19 M1] 忙标志：save=true 时 /click /set /save /scpi(写) 一律 409 拒绝；/state /logs 永远可用。
            ["busy"] = new Dictionary<string, object?>
            {
                ["save"] = _saveGate.CurrentCount == 0,
                ["autoTest"] = _autoTestRunning,
            },
            ["controls"] = controls,
        };
        return JsonSerializer.Serialize(state);
    }

    private static string SafeText(TextBlock? tb) => tb?.Text ?? "";

    /// <summary>把控件值序列化成简单可读结构（NumberUnitBox 给基准值与显示串，其余给文本/选中项/勾选态）。</summary>
    private static object? TestControlValue(FrameworkElement fe)
    {
        switch (fe)
        {
            case NumberUnitBox nb:
                return new Dictionary<string, object?>
                {
                    ["type"] = "NumberUnitBox",
                    ["value"] = nb.BaseValue(),
                    ["text"] = nb.Text,
                    ["unit"] = nb.Unit,
                    ["display"] = nb.Display,
                    ["enabled"] = nb.IsEnabled,
                    ["valid"] = nb.IsValid,
                };
            case TextBox tb:
                return new Dictionary<string, object?> { ["type"] = "TextBox", ["text"] = tb.Text, ["enabled"] = tb.IsEnabled };
            case TextBlock tbk:
                return new Dictionary<string, object?> { ["type"] = "TextBlock", ["text"] = tbk.Text };
            case ComboBox cb:
                string sel = cb.SelectedItem is ComboBoxItem cbi ? (cbi.Content?.ToString() ?? "") : (cb.SelectedItem?.ToString() ?? cb.Text);
                return new Dictionary<string, object?>
                {
                    ["type"] = "ComboBox",
                    ["selected"] = sel,
                    ["index"] = cb.SelectedIndex,
                    ["enabled"] = cb.IsEnabled,
                };
            case ToggleButton toggle:
                return new Dictionary<string, object?>
                {
                    ["type"] = toggle is CheckBox ? "CheckBox" : "ToggleButton",
                    ["checked"] = toggle.IsChecked == true,
                    ["enabled"] = toggle.IsEnabled,
                };
            case ButtonBase btn:
                return new Dictionary<string, object?> { ["type"] = btn.GetType().Name, ["enabled"] = btn.IsEnabled };
            default:
                return null;
        }
    }

    private void CollectTestControls(DependencyObject root, Dictionary<string, object?> acc)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe)
            {
                string name = fe.Name;
                if (string.IsNullOrEmpty(name))
                    name = AutomationProperties.GetAutomationId(fe);
                if (!string.IsNullOrEmpty(name) && !acc.ContainsKey(name))
                {
                    var v = TestControlValue(fe);
                    if (v != null) acc[name] = v;
                }
            }
            CollectTestControls(child, acc);
        }
    }

    // ---------------- /click /set 目标查找与操作 ----------------

    private FrameworkElement? FindTestElement(string target)
    {
        FrameworkElement? byAutoName = null;
        var stack = new Stack<DependencyObject>();
        stack.Push(this);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur is FrameworkElement fe)
            {
                if (string.Equals(fe.Name, target, StringComparison.Ordinal) ||
                    string.Equals(AutomationProperties.GetAutomationId(fe), target, StringComparison.Ordinal))
                    return fe;
                if (byAutoName == null &&
                    string.Equals(AutomationProperties.GetName(fe), target, StringComparison.Ordinal))
                    byAutoName = fe;
            }
            int n = VisualTreeHelper.GetChildrenCount(cur);
            for (int i = 0; i < n; i++) stack.Push(VisualTreeHelper.GetChild(cur, i));
        }
        return byAutoName;
    }

    private string TestClick(string target)
    {
        var el = FindTestElement(target);
        if (el == null)
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"找不到控件 {target}" });
        if (el is UIElement ui && !ui.IsEnabled)
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"控件 {target} 当前不可用（IsEnabled=false）" });
        var peer = UIElementAutomationPeer.CreatePeerForElement(el);
        IInvokeProvider? inv = peer?.GetPattern(PatternInterface.Invoke) as IInvokeProvider;
        IToggleProvider? tog = inv == null ? peer?.GetPattern(PatternInterface.Toggle) as IToggleProvider : null;
        bool buttonFallback = inv == null && tog == null && el is ButtonBase;
        if (!buttonFallback && inv == null && tog == null)
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"控件 {target} 不支持点击（{el.GetType().Name}）" });

        // [12-19 审计修复] 防抖放到校验之后：先前找不到/不可用也记时间，100ms 内重试会被 429 掩盖真实错误。
        long now = Environment.TickCount64;
        lock (_testLogLock)
        {
            if (_lastClickTicks.TryGetValue(target, out var last) && now - last < 100)
                return JsonSerializer.Serialize(new Dictionary<string, object?>
                { ["ok"] = false, ["code"] = 429, ["error"] = $"目标 {target} 在 100ms 内已点击过，本次防抖忽略" });
            _lastClickTicks[target] = now;
        }
        if (inv != null)
            inv.Invoke();
        else if (tog != null)
            tog.Toggle();
        else
            ((ButtonBase)el).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["target"] = target,
            ["type"] = el.GetType().Name,
        });
    }

    private string TestSet(string target, JsonElement value, bool hasValue, string unit)
    {
        // [12-16 晚] 每行通道的 ScaleBox/OffsetBox 重名（都在 ChannelRow 模板里，FindTestElement 只能命中最先那个）。
        // 支持 "CHn.ScaleBox" / "CHn.OffsetBox"（n=1..4）按行定位，供后门单独细调某通道的挡位/偏置
        // （如把 CH4 的 UO 读数放到 20 mV/div + 0.5 V 偏置，LSB 从 8.67 mV 降到 ~1 mV）。
        FrameworkElement? el = null;
        var cm = System.Text.RegularExpressions.Regex.Match(target ?? "",
            @"^CH([1-4])\.(ScaleBox|OffsetBox)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (cm.Success)
        {
            int cch = cm.Groups[1].Value[0] - '0';
            var crow = _chanRows.FirstOrDefault(r => !r.IsMath && r.Index == cch);
            if (crow != null)
                el = string.Equals(cm.Groups[2].Value, "ScaleBox", StringComparison.OrdinalIgnoreCase) ? crow.Scale : crow.Offset;
        }
        if (el == null) el = FindTestElement(target ?? string.Empty);
        if (el == null)
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"找不到控件 {target}" });
        // [12-19 审计修复] 与界面一致：禁用/灰显（生效条件未满足）的控件不允许后门强设值。
        if (el is UIElement elUi && !elUi.IsEnabled)
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"控件 {target} 当前不可用（IsEnabled=false）" });
        if (!hasValue)
            return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "缺少 value" });

        switch (el)
        {
            case NumberUnitBox nb:
            {
                double v;
                if (value.ValueKind == JsonValueKind.Number) v = value.GetDouble();
                else if (!double.TryParse(value.ToString(), System.Globalization.NumberStyles.Float,
                             System.Globalization.CultureInfo.InvariantCulture, out v))
                    return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "value 不是数字" });
                nb.SetBaseValue(v, silent: true, preferredUnit: string.IsNullOrEmpty(unit) ? null : unit);
                // [12-16] 后门设值也要触发提交钩子：信号源卡「校准联动」只挂在 LostFocus / Enter / UnitChanged 上，
                // SetBaseValue(silent:true) 不触发 → AI 改 GenFreqBox/GenVppBox 时联动不会按校准表换算 DG 实际值。
                // 这里补发一次 NumberBox 的 Enter KeyDown，与用户输入后按回车等价。
                try
                {
                    var src = PresentationSource.FromVisual(nb);
                    if (src != null)
                    {
                        nb.NumberBox.RaiseEvent(new System.Windows.Input.KeyEventArgs(
                            System.Windows.Input.Keyboard.PrimaryDevice, src, 0, System.Windows.Input.Key.Enter)
                        {
                            RoutedEvent = UIElement.KeyDownEvent
                        });
                    }
                }
                catch { /* 提交钩子异常不影响设值本身 */ }
                return JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["ok"] = true,
                    ["target"] = target,
                    ["value"] = nb.BaseValue(),
                    ["display"] = nb.Display,
                });
            }
            case TextBox tb:
            {
                tb.Text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString();
                return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = true, ["target"] = target, ["text"] = tb.Text });
            }
            case ComboBox cb:
            {
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var idx))
                {
                    cb.SelectedIndex = Math.Clamp(idx, -1, cb.Items.Count - 1);
                }
                else
                {
                    string want = value.ToString();
                    bool found = false;
                    for (int i = 0; i < cb.Items.Count; i++)
                    {
                        string text = cb.Items[i] is ComboBoxItem cbi ? (cbi.Content?.ToString() ?? "") : (cb.Items[i]?.ToString() ?? "");
                        if (string.Equals(text, want, StringComparison.OrdinalIgnoreCase) ||
                            (int.TryParse(want, out var n) && n == i))
                        {
                            cb.SelectedIndex = i;
                            found = true;
                            break;
                        }
                    }
                    if (!found)
                        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"下拉框 {target} 没有选项 {want}" });
                }
                string sel = cb.SelectedItem is ComboBoxItem cbi2 ? (cbi2.Content?.ToString() ?? "") : (cb.SelectedItem?.ToString() ?? "");
                return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = true, ["target"] = target, ["index"] = cb.SelectedIndex, ["selected"] = sel });
            }
            case ToggleButton toggle:
            {
                bool on = value.ValueKind == JsonValueKind.True ||
                          (value.ValueKind != JsonValueKind.False && bool.TryParse(value.ToString(), out var b) && b);
                if (toggle.IsChecked != on)
                {
                    var peer = UIElementAutomationPeer.CreatePeerForElement(toggle);
                    if (peer?.GetPattern(PatternInterface.Toggle) is IToggleProvider tp) tp.Toggle();
                    else toggle.IsChecked = on;
                }
                return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = true, ["target"] = target, ["checked"] = toggle.IsChecked == true });
            }
            default:
                return JsonSerializer.Serialize(new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"控件 {target} 不支持设值（{el.GetType().Name}）" });
        }
    }

    /// <summary>[12-19 M3] 恒时字符串比较（防时序侧信道；长度不等直接 false 无侧信道风险）。</summary>
    private static bool FixedTimeEquals(string a, string b)
    {
        var ab = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        if (ab.Length != bb.Length) return false;
        int diff = 0;
        for (int i = 0; i < ab.Length; i++) diff |= ab[i] ^ bb[i];
        return diff == 0;
    }
}

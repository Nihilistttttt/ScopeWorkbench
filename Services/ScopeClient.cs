using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace ScopeWorkbench.Services;

/// <summary>RIGOL MSO5000 raw SCPI client (TCP port 5555).</summary>
public sealed class ScopeClient : IDisposable
{
    private TcpClient? _client;
    private NetworkStream? _stream;
    private int _pending = -1;
    // SINGLE 监视线程与 UI 操作共用 socket，所有 IO 必须串行
    private readonly object _sync = new object();

    // SW-07: 心跳计。Ping 成功清零，失败累加；累计 5 次才判离线（1.5 s 轮询 ≈ 7.5 s 容忍），
    // 阈值取 5 是因为长采集/单次触发时设备可能几秒答不上状态查询，3 次（≈4.5 s）太容易假离线。
    // P2: Ping 在 Task.Run 线程累加、UI 线程同步读 IsConnected，故必须 volatile。
    private volatile int _failCount;
    // 最近一次成功 IO 的时间（UTC），供调试/后续判据使用。
    private DateTime _lastIoOkUtc = DateTime.MinValue;

    // [12-18] 长任务独占（保存期间）：SaveToPrefixCoreAsync 进入时占独占，同一异步上下文（AsyncLocal=true）
    // 内的 IO 放行；其它线程/界面/后门的仪器操作立即抛中文异常，不再插到两段 :WAV:DATA? 之间把帧改掉。
    // 用 AsyncLocal 而不是线程号：保存链路 await 后会换线程，Task.Run 也会继承执行上下文。
    private readonly AsyncLocal<bool> _exclusiveScope = new();
    private volatile bool _exclusiveActive;
    private volatile string _exclusiveReason = "";

    public string Host { get; private set; } = "";
    /// <summary>
    /// SW-07: 原来只看 TcpClient.Connected（拔线后内核仍报 true）→ 界面长期"假在线"，
    /// 之后每次操作都要卡满 4 s 超时。现在加上心跳失败阈值：连续 5 次 Ping 失败即视为离线
    /// （≈7.5 s，给长采集留余量；阈值和 Ping 超时是配套的，改一个要一起看）。
    /// </summary>
    public bool IsConnected => _client?.Connected == true && _stream != null && _failCount < 5;

    /// <summary>最近一次成功 IO 的 UTC 时间（诊断用；从未成功过则为 <see cref="DateTime.MinValue"/>）。</summary>
    public DateTime LastIoOkUtc => _lastIoOkUtc;

    public void Connect(string host, int port = 5555, int timeoutMs = 4000)
    {
        Dispose();
        Host = host.Trim();
        TcpClient client = new TcpClient();
        try
        {
            var task = client.ConnectAsync(Host, port);
            try
            {
                // 超时抛 TimeoutException；连接被拒绝/不可达直接抛原始 SocketException。
                // 原来用 task.Wait(timeoutMs) 会把“目标计算机积极拒绝”包成 AggregateException，
                // 界面只显示“发生一个或多个错误”，排查时看不出是线、IP 还是端口的问题。
                task.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(0, timeoutMs))).GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                // 超时后 connect 任务仍在跑，必须挂个观察者，否则它最终以
                // SocketException 故障时会变成 UnobservedTaskException（crash.log 噪声）
                _ = task.ContinueWith(t => _ = t.Exception,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                try { client.Close(); } catch { } // 关掉局部 client，终止内核里还在重试的 SYN
                throw new TimeoutException($"连接示波器 {Host}:{port} 超时");
            }
            _client = client;
            _stream = client.GetStream();
            _stream.ReadTimeout = timeoutMs;
            _stream.WriteTimeout = timeoutMs;
            _pending = -1;
            _failCount = 0; // SW-07: 新连接的失败计数从零开始
            var idn = Query("*IDN?");
            if (string.IsNullOrWhiteSpace(idn))
                throw new IOException("示波器未返回 *IDN?");
        }
        catch
        {
            // P2: 连接失败必须回滚。原来失败后 _client/_stream 仍指向"半条连接"，
            // IsConnected 会在这瞬间返回 true，界面闪一下"在线"再跳回未连接。
            // 超时分支尚未把局部 client 交给字段，这里必须自己关掉（否则每次失败的候选连接都泄漏一个半开 socket）。
            if (!ReferenceEquals(_client, client))
            {
                try { client.Close(); } catch { }
            }
            Dispose();
            throw;
        }
    }

    public void Write(string command)
    {
        lock (_sync)
        {
            EnsureIoAllowed();
            // P2: 判空必须在锁内。放在锁外时，Ensure() 通过之后、进锁之前
            // 另一线程 Dispose 会把 _stream 置空 → NullReferenceException（不是预期的异常类型）
            Ensure();
            // 12-13 用户报告：LXI 瞬态抖动（socket 10060/10054）直接以英文原文弹到 UI 是误报。
            // 在传输层自动重连一次并重发：设置命令幂等（重复下发无害），不会产生误操作。
            try
            {
                WriteCore(command);
            }
            catch (Exception ex) when (IsTransient(ex) && CanReconnect())
            {
                Reconnect();
                WriteCore(command);
            }
        }
    }

    private void WriteCore(string command)
    {
        var data = Encoding.ASCII.GetBytes(command.Trim() + "\n");
        _stream!.Write(data, 0, data.Length);
        _stream.Flush();
    }

    public string Query(string command, int timeoutMs = 4000)
    {
        lock (_sync)
        {
            EnsureIoAllowed();
            // P1-5：只对无副作用的查询自动重试；:SYST:ERR? / *OPC? 这类会消费错误队列或阻塞等待的
            // 查询若被重发，第一次的真实错误会被第二次的 "0,No error" 掩盖。
            bool retryable = IsRetryableQuery(command);
            PreDrain();
            try
            {
                return QueryCore(command, timeoutMs);
            }
            catch (Exception ex) when (retryable && IsTransient(ex))
            {
                // 读超时/断线后迟到的回复会污染下一次读取：清掉残留字节再重试一次
                DrainStale();
            }
            try
            {
                return QueryCore(command, timeoutMs);
            }
            catch (Exception ex) when (retryable && IsTransient(ex) && CanReconnect())
            {
                // 第二次仍失败 = socket 真的抖断了：静默重连一次再问，恢复对 UI 透明
                Reconnect();
                return QueryCore(command, timeoutMs);
            }
        }
    }

    /// <summary>可自动重试的查询：读类查询幂等；清错误队列/同步等待类查询重发会掩盖真实结果。</summary>
    private static bool IsRetryableQuery(string command)
    {
        var c = (command ?? string.Empty).Trim().ToUpperInvariant();
        if (c.Contains(":SYST:ERR?", StringComparison.Ordinal)) return false;
        if (c.StartsWith("*OPC", StringComparison.Ordinal)) return false;
        return true;
    }

    // P1-5：单行/二进制块读取上限，避免设备异常或串包时无界分配/挂死。
    private const int MaxLineChars = 1 << 20;                 // 1 M 字符
    private const int MaxBinaryBlockBytes = 64 * 1024 * 1024; // 64 MB

    /// <summary>瞬态传输类异常（读/写超时、连接被复位、socket 已废弃），可通过重连恢复。</summary>
    private static bool IsTransient(Exception ex)
        => ex is SocketException or IOException or ObjectDisposedException;

    private bool _reconnecting;   // 防递归：重连过程中的 *IDN? 校验失败直接上抛，不再套重连

    private bool CanReconnect() => !_reconnecting && Host.Length > 0;

    /// <summary>静默重连（复用 <see cref="Connect"/> 的完整握手 + *IDN? 校验）。失败时抛中文提示。</summary>
    private void Reconnect()
    {
        _reconnecting = true;
        try
        {
            Connect(Host);
        }
        catch (Exception ex)
        {
            throw new IOException($"与示波器（{Host}）的连接中断，自动重连失败，请点【连示波器】重连。({ex.Message})", ex);
        }
        finally
        {
            _reconnecting = false;
        }
    }

    /// <summary>
    /// SW-03 / P1-F2: 独占 socket 的租约，用于"排空错误队列 → 下发 → 写后校验"这种**不能被打断**的序列。
    ///
    /// 为什么需要它（QA 实测复现）：<see cref="Write"/> / <see cref="Query"/> 各自进出锁，
    /// 7 条下发命令之间锁是释放的（QA 在同条件实测被插队 28 次）；轮询线程此时若发
    /// <c>:SYST:ERR?</c> 之类会"弹队列"的命令，就会把设备刚入队的 -113 吃掉，
    /// 随后写后校验读到 <c>0,"No error"</c> → 界面又谎报"已同步"。
    /// 持有本租约期间：<see cref="TryQuery"/> 与 <see cref="Ping"/> 的 <c>Monitor.TryEnter(...,0)</c>
    /// 必然失败 → 自动跳过本轮；只有租约持有者能碰 socket 与错误队列。
    ///
    /// 约束：<see cref="Monitor"/> 是**线程亲和**的，所以 <c>using</c> 块内**不能有 await**
    /// （await 后可能换线程，Dispose 里的 Monitor.Exit 会抛 SynchronizationLockException）。
    /// 同线程内继续调 <see cref="Write"/>/<see cref="Query"/> 是安全的（可重入）。
    /// </summary>
    /// <param name="timeout">等锁上限；拿不到抛 <see cref="TimeoutException"/>，调用方自行降级。</param>
    public IDisposable LockExclusive(TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero)
            timeout = TimeSpan.Zero;
        if (!Monitor.TryEnter(_sync, timeout))
            throw new TimeoutException("示波器忙（等锁超时）");
        return new ExclusiveLease(_sync);
    }

    /// <summary>独占租约：Dispose 时释放 <see cref="Monitor"/>（必须与 Enter 同线程）。</summary>
    private sealed class ExclusiveLease : IDisposable
    {
        private object? _gate;

        public ExclusiveLease(object gate) => _gate = gate;

        public void Dispose()
        {
            var gate = _gate;
            if (gate == null)
                return;
            _gate = null;
            Monitor.Exit(gate);
        }
    }

    /// <summary>
    /// [12-18] 长任务独占（保存专用）：进入后只有本异步上下文（含其 Task.Run / await 后续）能读写示波器，
    /// 其它线程（界面按钮、状态轮询、测试后门 /scpi 等）的写/查询立即抛中文异常或直接跳过。
    /// 目的：保存 25M×4 通道约 1 分钟，期间用户点“运行/改时基/改挡位”不会插进读取过程把帧改掉，
    /// 也就不会触发“重来一遍 + 重拍截图覆盖旧图”。Dispose 可在任意线程（无 Monitor 线程亲和）。
    /// </summary>
    public IDisposable BeginExclusive(string reason)
    {
        if (_exclusiveActive && !_exclusiveScope.Value)
            throw new InvalidOperationException($"示波器正在{_exclusiveReason}，请稍候再操作");
        _exclusiveActive = true;
        _exclusiveReason = reason;
        _exclusiveScope.Value = true;
        return new ExclusiveHandle(this);
    }

    private void EnsureIoAllowed()
    {
        if (_exclusiveActive && !_exclusiveScope.Value)
            throw new InvalidOperationException($"示波器正在{_exclusiveReason}，请稍候再操作");
    }

    private sealed class ExclusiveHandle : IDisposable
    {
        private ScopeClient? _owner;
        public ExclusiveHandle(ScopeClient owner) => _owner = owner;
        public void Dispose()
        {
            var o = Interlocked.Exchange(ref _owner, null);
            if (o == null) return;
            o._exclusiveScope.Value = false;
            o._exclusiveActive = false;
            o._exclusiveReason = "";
        }
    }

    /// <summary>记录一次成功 IO：刷新时间戳并清零心跳失败计数（SW-07 自愈用）。</summary>
    private void MarkIoOk()
    {
        _lastIoOkUtc = DateTime.UtcNow;
        _failCount = 0;
    }

    private string QueryCore(string command, int timeoutMs)
    {
        Write(command);
        var reply = ReadLine(timeoutMs);
        // SW-07: 只有"写+读都完成"才算设备活着。**不能**在 Write 里清零——Ping 自己就是
        // Write→Read，若写成功就把计数清零，读超时后只加到 1，阈值永远到不了（自测踩到过）。
        MarkIoOk();
        return reply;
    }

    /// <summary>
    /// SW-03: 非排队版查询。拿不到 IO 锁（有长任务正在下发/回读，例如 MATH 收敛循环要占约 6 s）
    /// 立刻返回 false，让调用方跳过本轮，而不是排 4 s 队把状态轮询拖成"隔几十秒才动一次"。
    /// </summary>
    /// <param name="command">带 ? 的查询命令。</param>
    /// <param name="timeoutMs">读超时（毫秒）。</param>
    /// <param name="result">成功时的回包；失败为 null。</param>
    /// <returns>true=拿到锁并成功读到回包；false=锁被占用或 IO 失败。</returns>
    public bool TryQuery(string command, int timeoutMs, out string? result)
    {
        result = null;
        if (_stream == null)
            return false;
        if (_exclusiveActive && !_exclusiveScope.Value)
            return false; // 保存等长任务独占中：不插队，也不计心跳失败

        if (!Monitor.TryEnter(_sync, 0))
            return false; // 有长任务在跑：不排队，直接放弃本轮

        try
        {
            if (_stream == null)
                return false;
            PreDrain();
            try
            {
                result = QueryCore(command, timeoutMs);
            }
            catch (IOException) when (IsRetryableQuery(command))
            {
                // 与 Query 一致：读超时后迟到的回包会污染下一次读取，清残字节再重试一次。
                DrainStale();
                result = QueryCore(command, timeoutMs);
            }
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ScopeClient] TryQuery('{command}') 失败: {ex.Message}");
            result = null;
            return false;
        }
        finally
        {
            Monitor.Exit(_sync);
        }
    }

    /// <summary>
    /// SW-07 / P1-F2: 心跳。用 300 ms 短超时查 <c>:TRIG:STAT?</c>：成功则刷新 <see cref="_lastIoOkUtc"/>
    /// 并把失败计数清零；失败累计一次（累计 5 次 <see cref="IsConnected"/> 变 false）。
    ///
    /// <para>为什么查 <c>:TRIG:STAT?</c> 而不是 <c>:SYST:ERR?</c>（P1-F2）：错误队列是**有状态**的，
    /// 一旦被心跳读走，正在等它做"写后校验"的那一批命令就再也看不到自己的 -113，界面就会谎报成功。
    /// <c>:TRIG:STAT?</c> 纯粹读状态、无副作用，而且本来就是轮询要查的东西。</para>
    ///
    /// <para>300 ms 而不是 200 ms：长采集时设备可能几十~几百毫秒才答得上，200 ms 会误判；
    /// 代价是真正掉线时的判定延迟从 ≈4.5 s 变成 ≈7.5 s，可接受。
    /// 锁被本地长任务（或 <see cref="LockExclusive"/> 租约）占用时不计失败——那是"本地忙"，不是"设备掉线"。</para>
    /// </summary>
    /// <returns>回包（通常是 TRIG:STAT 的值如 <c>WAIT</c>/<c>TRIG'D</c>）；失败或跳过时返回空串。</returns>
    public string Ping()
    {
        if (_stream == null)
        {
            _failCount++;
            return "";
        }
        if (_exclusiveActive && !_exclusiveScope.Value)
            return ""; // 本地保存独占中：本轮跳过，不计失败

        if (!Monitor.TryEnter(_sync, 0))
            return ""; // 本地正忙，本轮跳过，不计失败

        try
        {
            try
            {
                PreDrain();
                var reply = QueryCore(":TRIG:STAT?", 300);
                _lastIoOkUtc = DateTime.UtcNow;
                _failCount = 0;
                return reply;
            }
            catch (Exception ex)
            {
                _failCount++;
                Debug.WriteLine($"[ScopeClient] Ping 失败（连续第 {_failCount} 次）: {ex.Message}");
                return "";
            }
        }
        finally
        {
            Monitor.Exit(_sync);
        }
    }

    private void DrainStale()
    {
        try
        {
            _stream!.ReadTimeout = 300;
            while (_stream.ReadByte() >= 0) { }
            // P1-5：迟到的应答可能比首次超时晚一点到达；再等一个短窗口补排一次，
            // 降低"残留回包被下一次查询误当成自己的应答"的概率。
            Thread.Sleep(150);
            if (_stream.DataAvailable)
            {
                _stream.ReadTimeout = 150;
                while (_stream.ReadByte() >= 0) { }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
        }
        finally
        {
            if (_stream != null)
                _stream.ReadTimeout = 4000;
            _pending = -1;
        }
    }

    private void PreDrain()
    {
        try
        {
            if (_stream == null || !_stream.DataAvailable)
                return;
            _stream.ReadTimeout = 100;
            while (_stream.ReadByte() >= 0) { }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
        }
        finally
        {
            if (_stream != null)
                _stream.ReadTimeout = 4000;
        }
    }

    public byte[] QueryBinary(string command)
    {
        lock (_sync)
        {
            EnsureIoAllowed();
            PreDrain();
            try
            {
                return QueryBinaryCore(command);
            }
            catch (Exception ex) when (IsTransient(ex) && CanReconnect())
            {
                // 大块波形下载中断线：重连后整块重下（:WAV:BEGIN/END 是绝对坐标，重发幂等）
                Reconnect();
                return QueryBinaryCore(command);
            }
        }
    }

    private byte[] QueryBinaryCore(string command)
    {
        Write(command);
            int ch = ReadByte();
            while (ch == '\r' || ch == '\n' || ch == ' ')
                ch = ReadByte();
            if (ch != '#')
                throw new IOException("响应不是 IEEE 二进制块: " + (char)ch);
            int nd = ReadByte() - '0';
            if (nd < 1 || nd > 9)
                throw new IOException("IEEE 块长度位数非法");
            var lenText = new StringBuilder();
            for (int i = 0; i < nd; i++)
                lenText.Append((char)ReadByte());
            // P1-5：长度用 InvariantCulture 解析并做范围检查，拒绝畸形长度/超大分配。
            if (!int.TryParse(lenText.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out int length)
                || length < 0 || length > MaxBinaryBlockBytes)
                throw new IOException($"IEEE 块长度非法: \"{lenText}\"");
            var data = ReadExact(length);
            // Consume the trailing newline without blocking the next command.
            try
            {
                _stream!.ReadTimeout = 250;
                int extra = _stream.ReadByte();
                if (extra >= 0 && extra != '\r' && extra != '\n')
                    _pending = extra;
            }
            catch (IOException)
            {
            }
            finally
            {
                _stream!.ReadTimeout = 4000;
            }
            MarkIoOk(); // SW-07: 二进制块读完整 → 链路正常
            return data;
    }

    public string ReadLine(int timeoutMs = 4000)
    {
        var sb = new StringBuilder();
        while (true)
        {
            int b = ReadByte(timeoutMs);
            if (b < 0)
                break;
            if (b == '\n')
                break;
            if (b != '\r')
            {
                // P1-5：无上限行读取在串包/设备异常时会无限增长；超过上限视为链路异常。
                if (sb.Length >= MaxLineChars)
                    throw new IOException($"示波器应答行过长（>{MaxLineChars} 字符），疑似回包错位");
                sb.Append((char)b);
            }
        }
        return sb.ToString().Trim();
    }

    private int ReadByte(int timeoutMs)
    {
        if (_pending >= 0)
        {
            int b = _pending;
            _pending = -1;
            return b;
        }
        _stream!.ReadTimeout = timeoutMs;
        return _stream.ReadByte();
    }

    private int ReadByte() => ReadByte(4000);

    private byte[] ReadExact(int count)
    {
        var buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int n = _stream!.Read(buffer, offset, count - offset);
            if (n <= 0)
                throw new IOException("TCP 连接提前关闭");
            offset += n;
        }
        return buffer;
    }

    private void Ensure()
    {
        if (_stream == null)
            throw new InvalidOperationException("示波器未连接");
    }

    public void Dispose()
    {
        // P2: 与并发 IO 串行化。用 TryEnter 带短超时不无限等：万一有长任务（MATH 收敛约 6 s）占着锁，
        // P1-5：抢不到锁时**不能**把 _stream/_client 置空——在途线程随后会拿到 NullReferenceException；
        // 改为先关闭底层连接让在途 IO 尽快返回，字段清理交给等锁的后台任务，并仅在仍是同一会话时清空
        //（期间可能已重连出新会话）。
        if (!Monitor.TryEnter(_sync, 800))
        {
            var client = _client;
            var stream = _stream;
            try { stream?.Dispose(); } catch { }
            try { client?.Close(); } catch { }
            _ = Task.Run(() =>
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_client, client) && ReferenceEquals(_stream, stream))
                        ClearConnectionFields();
                }
            });
            return;
        }
        try
        {
            DisposeCore();
        }
        finally
        {
            Monitor.Exit(_sync);
        }
    }

    private void DisposeCore()
    {
        try { _stream?.Dispose(); } catch { }
        try { _client?.Dispose(); } catch { }
        ClearConnectionFields();
    }

    private void ClearConnectionFields()
    {
        _stream = null;
        _client = null;
        _pending = -1;
        _failCount = 0; // SW-07: 断开后计数归零，下次 Connect 不会一上来就被判离线
    }
}

using System.IO;
using System.Net.Sockets;
using System.Text;

namespace ScopeWorkbench.Services;

/// <summary>
/// Siglent SPD3303X-E 的 VXI-11 SCPI 客户端（纯 TCP 实现，无外部依赖）。
/// </summary>
/// <remarks>
/// <para>
/// <b>背景（2026-12-14 实测，SN SPD3XHB2160798，固件 1.01.01.02.01R3）</b>：
/// SPD3000X/XE 系列电源没有开放的 SCPI socket（TCP 5025/5024/80/22 全关），
/// 唯一远程通道是 VXI-11（ONC-RPC over TCP）：portmap(111) → DEVICE_CORE
/// prog=0x0607AF(395183) vers=1，本机实测注册在 9009 端口。
/// </para>
/// <list type="bullet">
/// <item>该固件的 portmap 实现残缺：GETPORT 对任何程序号都返回 9009（恰好就是 CORE 端口），
///       DUMP 注册表为空。这里仍走一次 GETPORT，任何异常直接回落 9009。</item>
/// <item>设备服务端是单线程：频繁建/断连接会把它卡死（后续请求无应答挂起）。
///       所以本客户端与 <see cref="ScopeClient"/> 一样<b>单连接长持有</b>、
///       Dispose 时 destroy_link 收尾，并显式设置 Socket 超时防挂死。</item>
/// <item>SCPI 语法坑：开关输出必须用逗号形式 <c>OUTP CH1,ON</c>；
///       <c>CH1:OUTP ON</c> 会被静默接受但<b>不生效</b>（无错误、无动作）。</item>
/// <item>无回读项：输出状态（OUTP?）、跟踪模式（OUTP:TRACK?）、CH3 电压（CH3:VOLT?）
///       官方 QuickStart 均未记载且实测返回空（*LRN? 也不支持）。
///       但<b>未文档化的 <c>SYST:STAT?</c> 状态寄存器可回读大部分状态</b>（2026-12-14 实测位图）：
///       bit2-3 = 跟踪模式（0x04=分开 / 0x0C=串联 / 0x08=并联）、
///       bit4 (0x10) = CH1 输出、bit5 (0x20) = CH2 输出；
///       CH3 输出状态在寄存器中无对应位（只能由界面记录最后一次写入值）。
///       见 <see cref="QueryStatus"/> / <see cref="QueryTrack"/> / <see cref="GetOutputState"/>。</item>
/// <item>可用回读：*IDN?、SYST:ERR?、SYST:STAT?（见上）、SYST:VERS?、MEAS:VOLT/CURR/POWEr? CH1|CH2、
///       CH1|CH2:VOLT?/CURR?、VOLT?/CURR? CH{n}、INST?（当前操作通道）。</item>
/// <item>CH3 远程开关（OUTP CH3,x）是固件 1.01.01.02.03（2016-12-02 修订历史）才加入的功能；
///       更早固件（如本机 1.01.01.02.01R3）发送后设备静默拒绝（错误队列记
///       "3 Command keywords were not recognized"），传输层无异常。见 <see cref="SupportsCh3Output"/>。</item>
/// </list>
/// </remarks>
public sealed class SpdController : IDisposable
{
    // VXI-11 常量（RFC / VXI-11 规范；实测与本机探测一致）
    private const int DeviceCoreProg = 0x0607AF; // 395183 DEVICE_CORE
    private const int DeviceCoreVers = 1;
    private const int ProcCreateLink = 10;
    private const int ProcDeviceWrite = 11;
    private const int ProcDeviceRead = 12;
    private const int ProcDestroyLink = 23;
    private const int PortmapProg = 100000;
    private const int PortmapVers = 2;
    private const int PortmapGetPort = 3;
    private const int IPPROTO_TCP = 6;
    private const int DefaultCorePort = 9009;

    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private int _linkId = -1;
    private int _xid = Environment.TickCount;
    // 设备单线程：所有 IO 串行（与 ScopeClient._sync 同一纪律）
    private readonly object _sync = new();

    private int _ioTimeoutMs = 4000;

    public string Host { get; private set; } = "";
    public string Idn { get; private set; } = "";
    public bool IsConnected => _tcp?.Connected == true && _stream != null && _linkId >= 0;

    // ---------------- 连接 ----------------

    /// <summary>
    /// 连接电源并建立 VXI-11 link。<paramref name="port"/> 传 0（默认）时先走 portmap 探测，
    /// 失败回落 9009（实测该固件 CORE 固定注册在 9009）。
    /// </summary>
    public void Connect(string host, int timeoutMs = 4000, int port = 0)
    {
        Dispose();
        Host = host.Trim();
        _ioTimeoutMs = timeoutMs;

        int corePort = port > 0 ? port : ResolveCorePort(Host);
        var tcp = new TcpClient();
        try
        {
            var task = tcp.ConnectAsync(Host, corePort);
            if (!task.Wait(timeoutMs))
            {
                // 观察者防 UnobservedTaskException（同 ScopeClient.Connect 的做法）
                _ = task.ContinueWith(t => _ = t.Exception,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                throw new TimeoutException($"连接电源 {Host}:{corePort} 超时");
            }
            _tcp = tcp;
            _stream = tcp.GetStream();
            _stream.ReadTimeout = timeoutMs;
            _stream.WriteTimeout = timeoutMs;

            // create_link(clientId=0, lockDevice=false, lockTimeout=0, "inst0")
            var args = new Xdr();
            args.Int(0);
            args.Bool(false);
            args.Uint(0);
            args.String("inst0");
            var resp = Call(ProcCreateLink, args);
            int error = resp.Int();
            int lid = resp.Int();
            if (error != 0 || lid < 0)
                throw new IOException($"电源 create_link 失败: error={error}");
            _linkId = lid;

            Idn = Query("*IDN?").Trim();
            if (string.IsNullOrWhiteSpace(Idn))
                throw new IOException("电源未返回 *IDN?");
        }
        catch
        {
            // 连接失败必须回滚（同 ScopeClient：不留"半条连接"让 IsConnected 瞬间假在线）
            Dispose();
            throw;
        }
    }

    /// <summary>portmap GETPORT 探测 DEVICE_CORE 端口；失败/超时回落 9009。</summary>
    private static int ResolveCorePort(string host)
    {
        try
        {
            using var pm = new TcpClient();
            var task = pm.ConnectAsync(host, 111);
            if (!task.Wait(2000)) return DefaultCorePort;
            var s = pm.GetStream();
            s.ReadTimeout = 2000;
            s.WriteTimeout = 2000;
            var args = new Xdr();
            args.Uint(DeviceCoreProg);
            args.Uint(DeviceCoreVers);
            args.Uint(IPPROTO_TCP);
            args.Uint(0);
            var resp = RawRpcCall(s, PortmapProg, PortmapVers, PortmapGetPort, args);
            int p = resp.Int();
            return p > 0 ? p : DefaultCorePort;
        }
        catch
        {
            return DefaultCorePort;
        }
    }

    // ---------------- SCPI ----------------

    /// <summary>下发设置命令（不带 '?'）。失败抛异常。</summary>
    public void Write(string command)
    {
        lock (_sync)
        {
            Ensure();
            WriteCore(command);
        }
    }

    /// <summary>查询并返回应答文本（已 trim）。空应答返回空串（该固件对不支持/无回读的命令返回空而非报错）。</summary>
    public string Query(string command)
    {
        lock (_sync)
        {
            Ensure();
            WriteCore(command);
            return ReadCore();
        }
    }

    // ---- 语义化封装：把实测语法坑固化在传输层，调用方不再有机会踩 ----

    /// <summary>开关输出。注意必须用逗号形式 <c>OUTP CH{n},ON|OFF</c>（CH{n}:OUTP 是静默无效命令）。
    /// CH3 在不支持该命令的固件（&lt;1.01.01.02.03）上会被设备静默拒绝，这里直接抛出防呆。</summary>
    public void SetOutput(int channel, bool on)
    {
        if (channel == 3 && !SupportsCh3Output)
            throw new NotSupportedException(
                "本机固件不支持 CH3 远程开关（固件 1.01.01.02.03 起才支持），CH3 请用面板 On/Off 键");
        Write($"OUTP CH{channel},{(on ? "ON" : "OFF")}");
    }

    /// <summary>跟踪模式：0=独立(分开) 1=串联 2=并联（设备无回读，调用方自行维护界面状态）。</summary>
    public void SetTrack(int mode)
    {
        if (mode is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(mode));
        Write($"OUTP:TRACK {mode}");
    }

    /// <summary>设定输出电压（0~32V，串联模式在 UI 层放宽）。</summary>
    public void SetVoltage(int channel, double volts) => Write($"CH{channel}:VOLT {volts:0.###}");

    /// <summary>设定恒流值。</summary>
    public void SetCurrent(int channel, double amps) => Write($"CH{channel}:CURR {amps:0.###}");

    /// <summary>回读设定电压（VOLT? CH{n}，实测可用）。</summary>
    public string QueryVoltageSetting(int channel) => Query($"VOLT? CH{channel}");

    /// <summary>回读设定电流（CURR? CH{n}）。</summary>
    public string QueryCurrentSetting(int channel) => Query($"CURR? CH{channel}");

    /// <summary>实测回读：kind 取 'V'/'I'/'P' → MEAS:VOLT|CURR|POWEr? CH{n}。</summary>
    public string Measure(char kind, int channel)
    {
        var token = kind switch
        {
            'V' => "VOLT",
            'I' => "CURR",
            'P' => "POWE",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return Query($"MEAS:{token}? CH{channel}");
    }

    /// <summary>当前操作通道（INST?，实测返回 CH1/CH2）。</summary>
    public string QueryInstant() => Query("INST?");

    /// <summary>
    /// 读 SYST:ERR? 错误队列。Write 不校验设备侧解析结果——不识别的命令设备会收下但
    /// 不执行，只在错误队列留一条记录（如 "3 Command keywords were not recognized"），
    /// 所以"命令是否被接受"必须查这里确认。
    /// </summary>
    public string QueryError() => Query("SYST:ERR?");

    /// <summary>
    /// 本机固件是否支持 CH3 远程开关。
    /// 官方修订历史：固件 1.01.01.02.03（2016-12-02）加入 "Add CH3's on/off control by SCPI command"；
    /// 更早版本（本机 1.01.01.02.01R3）对 OUTP CH3,x 一律拒绝。
    /// 从 *IDN? 末段版本号（如 "1.01.01.02.01R3"）解析前 5 段数值比较；解析失败按不支持处理（宁禁勿错）。
    /// </summary>
    public bool SupportsCh3Output
    {
        get
        {
            try
            {
                // IDN 形如 "SIGLENT,SPD3303X-E,SPD3XHB2160798,1.01.01.02.01R3" → 末段为版本
                var fields = Idn.Split(',');
                var ver = fields[^1].Trim();
                var segs = ver.Split('.');
                int[] v = new int[5];
                for (int i = 0; i < 5 && i < segs.Length; i++)
                {
                    // 末段可能带 "R3" 之类后缀，取前缀数字
                    var s = segs[i].TrimEnd();
                    int end = 0;
                    while (end < s.Length && char.IsDigit(s[end])) end++;
                    v[i] = end > 0 && int.TryParse(s[..end], out var n) ? n : 0;
                }
                // 最低要求版本 1.01.01.02.03
                int[] min = { 1, 1, 1, 2, 3 };
                for (int i = 0; i < 5; i++)
                {
                    if (v[i] != min[i]) return v[i] > min[i];
                }
                return true; // 完全相等 → 支持
            }
            catch
            {
                return false;
            }
        }
    }

    // ---- 状态寄存器回读（SYST:STAT?，未文档化，2026-12-14 实测位图） ----
    //
    //   bit2-3：跟踪模式   0x04=分开   0x0C=串联   0x08=并联
    //   bit4 (0x10)：CH1 输出 ON
    //   bit5 (0x20)：CH2 输出 ON
    //   CH3 输出状态在寄存器中无对应位（实测 CH3 ON/OFF 寄存器不变）。
    //
    // 官方 QuickStart 未记载此命令；OUTP?/OUTPut:STATe?/*LRN? 等全部返回空，
    // 设备对不识别的命令返回空应答并在 SYST:ERR? 队列记 "3 Command keywords were not recognized"。

    /// <summary>
    /// 读状态寄存器 SYST:STAT?（16 进制文本，如 "0x14"）。
    /// 设备不识别/应答为空时返回 null（调用方保持界面现状，不误判）。
    /// </summary>
    public int? QueryStatus()
    {
        var s = Query("SYST:STAT?");
        if (string.IsNullOrWhiteSpace(s)) return null;
        var hex = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s;
        return int.TryParse(hex, System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>
    /// 跟踪模式回读：0=分开(0x04) 1=串联(0x0C) 2=并联(0x08)；读不到/无法解析返回 null。
    /// </summary>
    public int? QueryTrack()
    {
        if (QueryStatus() is not int v) return null;
        return (v & 0x0C) switch { 0x04 => 0, 0x0C => 1, 0x08 => 2, _ => (int?)null };
    }

    /// <summary>
    /// 输出状态回读：CH1=bit4、CH2=bit5；CH3 在寄存器中无对应位，恒返回 null
    /// （调用方只能维护"最后一次写入值"）。
    /// </summary>
    public bool? GetOutputState(int channel)
    {
        if (QueryStatus() is not int v) return null;
        return channel switch
        {
            1 => (v & 0x10) != 0,
            2 => (v & 0x20) != 0,
            _ => (bool?)null,
        };
    }

    // ---------------- 核心 IO ----------------

    private void Ensure()
    {
        if (_stream == null || _tcp == null || _linkId < 0)
            throw new InvalidOperationException("电源未连接，请先在电源卡点「连接」");
    }

    private void WriteCore(string command)
    {
        var data = Encoding.ASCII.GetBytes(command.Trim() + "\n");
        var args = new Xdr();
        args.Int(_linkId);
        args.Uint(5000);            // io_timeout（设备侧，ms）
        args.Uint(0);               // lock_timeout
        args.Int(0);                // flags: 0 = 写完即返回
        args.Opaque(data);
        var resp = Call(ProcDeviceWrite, args);
        int error = resp.Int();
        if (error != 0)
            throw new IOException($"电源 device_write 错误: error={error}");
    }

    private string ReadCore()
    {
        var args = new Xdr();
        args.Int(_linkId);
        args.Uint(4096);            // request_size（实测设备 maxRecvSize=4096）
        args.Uint(5000);            // io_timeout
        args.Uint(0);               // lock_timeout
        args.Int(0);                // flags: 0 = 等 EOI
        args.Int(0);                // termChar
        var resp = Call(ProcDeviceRead, args);
        int error = resp.Int();
        int reason = resp.Int();    // 位0=请求过字节 位1=收到EOI 位2=收到termChar 位3=超时
        var data = resp.Opaque();
        if (error != 0)
            throw new IOException($"电源 device_read 错误: error={error}");
        return Encoding.ASCII.GetString(data).Trim();
    }

    /// <summary>RPC 调用（核心通道）。返回结果 Xdr 读取器；xid 不匹配/拒绝/失败时抛异常。</summary>
    private Xdr Call(int proc, Xdr args)
    {
        if (_stream == null) throw new InvalidOperationException("未连接");
        var reply = RawRpcCall(_stream, DeviceCoreProg, DeviceCoreVers, proc, args);
        return reply;
    }

    /// <summary>
    /// 在给定流上执行一次 ONC-RPC 调用：打包调用头 + 参数，按记录标记收发，解包应答头。
    /// </summary>
    private static Xdr RawRpcCall(NetworkStream stream, int prog, int vers, int proc, Xdr args)
    {
        // xid：本进程内递增（起始随机，避免与残留会话撞车）
        int xid = ++_xidCounter;

        var call = new Xdr();
        call.Int(xid);
        call.Int(0);        // msg_type = CALL
        call.Int(2);        // rpcvers
        call.Int(prog);
        call.Int(vers);
        call.Int(proc);
        call.Int(0); call.Int(0);   // cred: AUTH_NULL
        call.Int(0); call.Int(0);   // verf: AUTH_NULL
        call.Append(args);

        SendRecord(stream, call.Bytes());

        var body = RecvRecord(stream);
        var r = new Xdr(body);
        int rxid = r.Int();
        if (rxid != xid)
            throw new IOException($"RPC xid 不匹配: 期望 {xid} 收到 {rxid}");
        int msgType = r.Int();
        if (msgType != 1)
            throw new IOException($"RPC 应答类型异常: {msgType}");
        int replyStat = r.Int();
        if (replyStat != 0)
            throw new IOException($"RPC 被拒绝: reply_stat={replyStat}");
        // 应答验证器：跳过 flavor + body
        r.SkipAuth();
        int acceptStat = r.Int();
        if (acceptStat != 0)
            throw new IOException($"RPC 调用失败: accept_stat={acceptStat}");
        return r;
    }

    private static int _xidCounter = Environment.TickCount;

    private static void SendRecord(NetworkStream stream, byte[] data)
    {
        // RFC 1831 记录标记：最高位=末段标志，低 31 位=长度。本实现一次发完整段。
        var head = new byte[4];
        head[0] = 0x80; // last fragment
        head[1] = (byte)((data.Length >> 16) & 0xFF);
        head[2] = (byte)((data.Length >> 8) & 0xFF);
        head[3] = (byte)(data.Length & 0xFF);
        stream.Write(head, 0, 4);
        stream.Write(data, 0, data.Length);
        stream.Flush();
    }

    private static byte[] RecvRecord(NetworkStream stream)
    {
        // 设备可能把一个大应答拆成多个片段：循环读取直到"末段标志"
        using var ms = new MemoryStream();
        while (true)
        {
            var head = ReadExact(stream, 4);
            int mark = (head[0] << 24) | (head[1] << 16) | (head[2] << 8) | head[3];
            int len = mark & 0x7FFF_FFFF;
            bool last = (mark & 0x8000_0000) != 0;
            if (len > 0)
            {
                var chunk = ReadExact(stream, len);
                ms.Write(chunk, 0, chunk.Length);
            }
            if (last) break;
        }
        return ms.ToArray();
    }

    private static byte[] ReadExact(NetworkStream stream, int count)
    {
        var buf = new byte[count];
        int got = 0;
        while (got < count)
        {
            int n = stream.Read(buf, got, count - got);
            if (n <= 0) throw new IOException("电源连接已断开");
            got += n;
        }
        return buf;
    }

    // ---------------- 释放 ----------------

    public void Dispose()
    {
        lock (_sync)
        {
            // destroy_link 尽力而为：设备单线程，卡死时不能让关闭流程挂起
            if (_stream != null && _linkId >= 0)
            {
                try
                {
                    var s = _stream;
                    s.ReadTimeout = 1000;
                    s.WriteTimeout = 1000;
                    var args = new Xdr();
                    args.Int(_linkId);
                    _ = RawRpcCall(s, DeviceCoreProg, DeviceCoreVers, ProcDestroyLink, args);
                }
                catch { /* 尽力而为 */ }
            }
            _linkId = -1;
            try { _stream?.Close(); } catch { }
            try { _tcp?.Close(); } catch { }
            _stream = null;
            _tcp = null;
            Idn = "";
        }
    }

    // ---------------- XDR 编解码（RFC 1014，仅本客户端用到的子集） ----------------

    /// <summary>XDR 编码器/解码器。大端序；string/opaque = 4 字节长度 + 数据 + 补零到 4 字节对齐。</summary>
    private sealed class Xdr
    {
        private readonly List<byte> _buf = new();
        private byte[]? _ro;
        private int _pos;

        public Xdr() { }

        /// <summary>以只读模式从已有应答字节初始化。</summary>
        public Xdr(byte[] data) { _ro = data; }

        public byte[] Bytes() => _buf.ToArray();

        public void Append(Xdr other)
        {
            foreach (var b in other.Bytes()) _buf.Add(b);
        }

        // ---- 编码 ----

        public void Int(int v) => _buf.AddRange(BitConverter.IsLittleEndian
            ? [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]
            : BitConverter.GetBytes(v));

        public void Uint(uint v) => Int(unchecked((int)v));

        public void Bool(bool b) => Int(b ? 1 : 0);

        public void Opaque(byte[] data)
        {
            Int(data.Length);
            _buf.AddRange(data);
            // 补零到 4 字节对齐
            int pad = (4 - data.Length % 4) % 4;
            for (int i = 0; i < pad; i++) _buf.Add(0);
        }

        public void String(string s) => Opaque(Encoding.ASCII.GetBytes(s));

        // ---- 解码 ----

        private void Need(int n)
        {
            if (_ro == null) throw new InvalidOperationException("Xdr 不是只读模式");
            if (_pos + n > _ro.Length) throw new IOException("RPC 应答截断");
        }

        public int Int()
        {
            Need(4);
            int v = (_ro![_pos] << 24) | (_ro[_pos + 1] << 16) | (_ro[_pos + 2] << 8) | _ro[_pos + 3];
            _pos += 4;
            return v;
        }

        public void SkipAuth()
        {
            int flavor = Int();
            int len = Int();
            if (len < 0 || len > 1024) throw new IOException("RPC 验证器长度异常");
            _pos += len;
        }

        public byte[] Opaque()
        {
            int len = Int();
            if (len < 0 || len > 1 << 20) throw new IOException("RPC 应答数据长度异常");
            Need(len);
            var data = new byte[len];
            Array.Copy(_ro!, _pos, data, 0, len);
            int pad = (4 - len % 4) % 4;
            _pos += len + pad;
            return data;
        }
    }
}

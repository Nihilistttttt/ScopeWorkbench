using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace ScopeWorkbench.Services;

/// <summary>[12-19] 通道耦合真实状态（顺序：频率开/差、相位开/差、幅度开/差；差值单位 Hz / deg / Vpp）。</summary>
public readonly record struct DgCouplingState(
    bool FreqOn, double FreqDev,
    bool PhasOn, double PhasDev,
    bool AmplOn, double AmplDev);

/// <summary>RIGOL DG4102 control through NI-VISA visa32.dll (USB) or raw TCP 5555 (LAN).</summary>
/// <remarks>
/// 2026-12-14 用户要求：信号源加上网线连接支持。
/// - 资源串为纯 IPv4（如 169.254.102.87）或 TCPIP::host[:port]::SOCKET 形式时走<b>裸 TCP 5555</b>
///   （DG4000 系列 LAN 与示波器同一套 SCPI-raw 协议，实测 DG4102@169.254.102.87:5555 可控）；
/// - 其余（USB0::…::INSTR）仍走 NI-VISA。两种传输共用同一把 _sync 锁与同一套 SCPI 方法。
/// - 连接成功后 LAN 资源串统一规范化为 TCPIP::host::5555::SOCKET 存盘/显示。
/// </remarks>
public sealed class DgController : IDisposable
{
    public const double MaxVpp = 4.0;
    public const string DefaultResource = "USB0::0x1AB1::0x0641::DG4E184350235::INSTR";
    public const int LanPort = 5555;

    private uint _rm;
    private uint _session;
    private bool _open;

    // 网线（LAN）传输状态；_isLan=true 时 VISA 字段全部无效
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private bool _isLan;

    // SW-10: 同一 VISA 会话被 UI 线程、Task.Run、信号源窗口、远程命令同时使用，
    // 不串行就会"读到别人的回包"（实测表现是幅度/相位值串台）。与 ScopeClient 对齐，
    // **所有会话内 IO**（Write/Query/ReadAll/Open 的 *IDN?/Dispose）都在下面这把锁里；
    // FindResources/FindDgResources 用的是方法内局部 rm 句柄，无共享状态，故意不进锁。
    private readonly object _sync = new();

    public string Resource { get; private set; } = "";
    public string Idn { get; private set; } = "";
    public bool IsOpen => _open;

    public static string? FindVisaDll()
    {
        string[] candidates =
        {
            @"C:\Windows\System32\visa32.dll",
            @"C:\Windows\SysWOW64\visa32.dll",
            @"C:\Program Files\IVI Foundation\VISA\Win64\Bin\visa32.dll",
            @"C:\Program Files (x86)\IVI Foundation\VISA\Win32\Bin\visa32.dll",
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public static IReadOnlyList<string> FindResources(string expression = "USB?*INSTR")
    {
        var dll = FindVisaDll();
        if (dll == null)
            return Array.Empty<string>();
        var visa = new NativeVisa(dll);
        uint rm = 0;
        if (visa.OpenDefaultRM(out rm) != 0)
            return Array.Empty<string>();
        var result = new List<string>();
        try
        {
            uint findList = 0;
            uint count = 0;
            var desc = new StringBuilder(512);
            if (visa.FindRsrc(rm, expression, out findList, out count, desc) == 0)
            {
                try
                {
                    result.Add(desc.ToString());
                    for (uint i = 1; i < count; i++)
                    {
                        var next = new StringBuilder(512);
                        if (visa.FindNext(findList, next) != 0)
                            break;
                        result.Add(next.ToString());
                    }
                }
                finally
                {
                    visa.Close(findList);
                }
            }
        }
        finally
        {
            visa.Close(rm);
        }
        return result.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
    }

    /// <summary>
    /// 判断资源串是否为网线（LAN）形式并解析出主机与端口。
    /// 接受：纯 IPv4（169.254.102.87）、TCPIP[0]::host[::port][::SOCKET/INSTR]。
    /// </summary>
    public static bool TryParseLan(string? resource, out string host, out int port)
    {
        host = "";
        port = LanPort;
        var r = (resource ?? "").Trim();
        if (r.Length == 0) return false;
        if (r.StartsWith("TCPIP", StringComparison.OrdinalIgnoreCase))
        {
            var parts = r.Split("::");
            if (parts.Length < 2) return false;
            host = parts[1].Trim();
            if (parts.Length >= 3 && int.TryParse(parts[2], out var p) && p > 0) port = p;
            return host.Length > 0;
        }
        if (System.Net.IPAddress.TryParse(r, out var ip) &&
            ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            host = r;
            return true;
        }
        return false;
    }

    public void Open(string? resource = null)
    {
        // SW-10: 打开/校验/首次 *IDN? 整段进锁，避免与其它线程的旧会话 IO 交叠。
        lock (_sync)
        {
            Dispose();
            Resource = string.IsNullOrWhiteSpace(resource) ? DefaultResource : resource.Trim();

            if (TryParseLan(Resource, out var host, out var port))
            {
                // ---- 网线（裸 TCP SCPI，与示波器同协议）----
                var tcp = new TcpClient();
                try
                {
                    var task = tcp.ConnectAsync(host, port);
                    try
                    {
                        // 超时抛 TimeoutException；连接被拒绝直接抛原始 SocketException（不再包成 AggregateException）。
                        task.WaitAsync(TimeSpan.FromMilliseconds(4000)).GetAwaiter().GetResult();
                    }
                    catch (TimeoutException)
                    {
                        _ = task.ContinueWith(t => _ = t.Exception,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                        try { tcp.Close(); } catch { } // 超时分支尚未把局部 tcp 交给字段，必须自己关掉
                        throw new TimeoutException($"连接信号发生器 {host}:{port} 超时");
                    }
                    _tcp = tcp;
                    _stream = tcp.GetStream();
                    _stream.ReadTimeout = 4000;
                    _stream.WriteTimeout = 4000;
                    _isLan = true;
                    _open = true;
                    Resource = $"TCPIP::{host}::{port}::SOCKET"; // 规范化存盘/显示
                    Idn = Query("*IDN?");
                    ValidateDgModel();
                    return;
                }
                catch
                {
                    // 超时分支尚未把局部 tcp 交给字段，必须自己关掉（否则每次失败的候选连接都泄漏一个半开 socket，
                    // 内核还会替它继续重试 SYN 约 20 秒）。
                    if (!ReferenceEquals(_tcp, tcp))
                    {
                        try { tcp.Close(); } catch { }
                    }
                    Dispose();
                    throw;
                }
            }

            // ---- USB（NI-VISA）----
            var dll = FindVisaDll() ?? throw new InvalidOperationException("未找到 visa32.dll，请安装 NI-VISA 或 RIGOL UltraSigma");
            var visa = new NativeVisa(dll);
            if (visa.OpenDefaultRM(out _rm) != 0)
                throw new InvalidOperationException("viOpenDefaultRM 失败");
            int openStatus = visa.Open(_rm, Resource, out _session);
            if (openStatus != 0)
                throw new InvalidOperationException(
                    $"无法打开 VISA 资源: {Resource}（VISA 状态 0x{openStatus & 0xFFFFFFFF:X8}）。\n" +
                    "USB 仪器常见于断电重启后 VISA 会话未恢复：请先尝试【重启信号发生器】，" +
                    "仍不行再拔插 USB 线；若信号发生器改用网线接入，可直接在资源串填 IP（如 169.254.102.87）。" +
                    "0xBFFF0000=系统错误，0xBFFF0011=资源未找到。");
            visa.SetTimeout(_session, 3000);
            _visa = visa;
            _open = true;
            Idn = Query("*IDN?");
            ValidateDgModel();
        }
    }

    /// <summary>校验 *IDN? 是 DG 系列信号发生器（同厂 USB 设备/网段上的示波器会被误匹配）。</summary>
    private void ValidateDgModel()
    {
        var parts = Idn.Split(',');
        var model = parts.Length >= 2 ? parts[1].Trim() : "";
        if (!model.StartsWith("DG", StringComparison.OrdinalIgnoreCase))
        {
            Dispose();
            throw new InvalidOperationException(
                $"该资源不是信号发生器（读到 \"{Idn}\"）。信号发生器型号通常为 DG 开头，MSO/DS 示波器会被误匹配。");
        }
    }

    /// <summary>只返回 DG4000 系列（USB PID 0x0641）的资源，避开同厂示波器。</summary>
    public static IReadOnlyList<string> FindDgResources()
    {
        return FindResources()
            .Where(r => r.Contains("::0x0641::", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private NativeVisa? _visa;

    /// <summary>
    /// LAN：排空接收缓冲里的残留应答（2026-12-14 实测坑）。
    /// DG4102 固件 00.01.12 的 5555 SCPI 引擎对写入命令的应答有迟滞/合并现象：
    /// 上一条查询的应答可能迟到，污染下一条查询的按行读取——实测两次「读取」分别把
    /// OUTP1:STAT? 的 ON/OFF 当成了 FUNC? 的应答（波形显示 OFF/ON），甚至读到残留
    /// 换行返回空串 → 解析为 0 静默回填输入框 → 之后「应用」被"频率必须为正"拒绝。
    /// USB/VISA 下 viRead 是原子事务无此问题，LAN 裸 socket 必须在读前清残留。
    /// </summary>
    private void DrainLanBuffer()
    {
        var s = _tcp?.Client;
        if (s == null) return;
        try
        {
            while (s.Poll(0, System.Net.Sockets.SelectMode.SelectRead) && s.Available > 0)
            {
                var junk = new byte[s.Available];
                s.Receive(junk);
            }
        }
        catch
        {
            // 连接已死等场景由后续 Write/ReadByte 的常规异常路径处理
        }
    }

    public void Write(string command)
    {
        // SW-10: 单条下发也进锁；Monitor 可重入，所以 Query/SetSine 内部再调 Write 不会死锁。
        lock (_sync)
        {
            WriteCore(command);
        }
    }

    /// <summary>
    /// [12-19 复核] 通道耦合全量设置（DG4000 编程手册 COUPling 子系统）：三个耦合开关（频率/相位/幅度）
    /// 与三个差值（:COUP:FREQ/PHAS/AMPL:DEViation）。差值先发、开关后发；基准通道不在此处碰
    /// （:COUPling:CHANnel:BASE 仅耦合全关时可改）。真机复核：f2=f1+FREQ:DEV、p2=p1+PHAS:DEV、V2=V1+AMPL:DEV。
    /// </summary>
    public void SetCoupling(bool freqOn, double freqDev, bool phasOn, double phasDev, bool amplOn, double amplDev)
        => WriteSequence(DgCommandBuilder.BuildCouplingCommands(freqOn, freqDev, phasOn, phasDev, amplOn, amplDev));

    /// <summary>[12-19 复核] 回读通道耦合真实状态（:COUP? + 三个差值，同一把会话锁内完成避免与下发交错）。</summary>
    public DgCouplingState ReadCoupling()
    {
        lock (_sync)
        {
            string summary = Query(":COUP?").Trim();
            if (!DgCommandBuilder.TryParseCouplingSummary(summary, out bool freqOn, out bool phasOn, out bool amplOn))
                throw new InvalidDataException($"信号发生器耦合状态回读无法解析: \"{summary}\"");
            double fd = Parse(Query(":COUP:FREQ:DEV?"), "COUP:FREQ:DEV");
            double pd = Parse(Query(":COUP:PHAS:DEV?"), "COUP:PHAS:DEV");
            double ad = Parse(Query(":COUP:AMPL:DEV?"), "COUP:AMPL:DEV");
            return new DgCouplingState(freqOn, fd, phasOn, pd, amplOn, ad);
        }
    }

    /// <summary>
    /// [12-19] 通道耦合（旧三参重载，保持兼容）：频率/相位耦合开关 + 相位差，幅度耦合 OFF。
    /// </summary>
    public void SetCoupling(bool freqCoupled, bool phaseCoupled, double phaseDeviationDeg)
        => SetCoupling(freqCoupled, 0.0, phaseCoupled, phaseDeviationDeg, false, 0.0);

    /// <summary>
    /// P1-4：会话级序列事务——整组命令在同一把会话锁内依次写出，不会被其它调用者（信号源窗口 /
    /// 主窗口读取 / 状态采样 / 远程命令）插进中间。中途失败即抛出，后面的命令不再下发。
    /// </summary>
    public void WriteSequence(IReadOnlyList<string> commands)
    {
        if (commands == null) throw new ArgumentNullException(nameof(commands));
        lock (_sync)
        {
            foreach (var command in commands)
                WriteCore(command);
        }
    }

    private void WriteCore(string command)
    {
        if (!_open)
            throw new InvalidOperationException("信号发生器未连接");
        var line = command.Trim() + "\n";
        if (_isLan)
        {
            var data = Encoding.ASCII.GetBytes(line);
            _stream!.Write(data, 0, data.Length);
            _stream.Flush();
        }
        else
        {
            _visa!.Write(_session, line);
        }
    }

    public string Query(string command)
    {
        // SW-10: 写+读必须在同一段临界区内完成，否则别的线程的下发会插进来把回包错位。
        lock (_sync)
        {
            if (!_open)
                throw new InvalidOperationException("信号发生器未连接");
            if (_isLan)
                DrainLanBuffer(); // 写之前清掉上一条命令的迟到应答，防止读到旧应答/残留换行
            Write(command);
            if (!_isLan)
                return _visa!.Read(_session);
            // LAN：按行读到 '\n'（与 ScopeClient 相同口径；ReadByte 受 ReadTimeout 保护不会挂死）
            var buf = new List<byte>(64);
            while (true)
            {
                int b = _stream!.ReadByte();
                if (b < 0)
                    throw new IOException("信号发生器连接已断开");
                if (b == '\n')
                    break;
                buf.Add((byte)b);
            }
            var text = Encoding.ASCII.GetString(buf.ToArray());
            // 空应答 = 读到残留换行或设备未应答：宁可报错也不能把空串当数据
            // 解析成 0 静默回填界面（2026-12-14 实测会造成"频率变 0 → 应用被拒"的连锁假象）
            if (buf.Count == 0)
                throw new IOException($"信号发生器应答为空（{command.Trim()}）——请重试或重连");
            return text;
        }
    }

    public void SetSine(double frequencyHz, double vpp, double offsetV, double phaseDeg = 0)
    {
        if (!double.IsFinite(frequencyHz) || !double.IsFinite(vpp) || !double.IsFinite(offsetV) || !double.IsFinite(phaseDeg))
            throw new ArgumentException("信号源参数必须是有限数（拒绝 NaN/Infinity）");
        if (vpp < 0.001 || vpp > MaxVpp)
            throw new ArgumentOutOfRangeException(nameof(vpp), $"幅度必须在 0.001~{MaxVpp} Vpp 内");
        // SW-10: 一条"设正弦"是一组 6 条命令，整组进锁，别让别的线程插进中间。
        lock (_sync)
        {
            WriteCore(":SOUR1:APPL:SIN");
            // SW-28: 用 InvariantCulture。默认 ToString 在逗号小数区域（如 de-DE）会发出 "1,5"，
            // 设备按 "1" 解析并报错，表现为"设了 1.5 V 实际是 1 V 或直接失败"。
            WriteCore(":SOUR1:FREQ " + DgCommandBuilder.Inv(frequencyHz));
            WriteCore(":SOUR1:VOLT:UNIT VPP");
            WriteCore(":SOUR1:VOLT " + DgCommandBuilder.Inv(vpp));
            WriteCore(":SOUR1:VOLT:OFFS " + DgCommandBuilder.Inv(offsetV));
            WriteCore(":SOUR1:PHAS " + DgCommandBuilder.Inv(phaseDeg));
        }
    }

    public void SetHighLow(double highV, double lowV, double phaseDeg = 0)
    {
        if (!double.IsFinite(highV) || !double.IsFinite(lowV) || !double.IsFinite(phaseDeg))
            throw new ArgumentException("信号源电平/相位必须是有限数（拒绝 NaN/Infinity）");
        if (highV <= lowV)
            throw new ArgumentException("高电平必须大于低电平");
        if (highV - lowV > MaxVpp)
            throw new ArgumentOutOfRangeException(nameof(highV), $"高低电平差不能超过 {MaxVpp} V");
        // SW-10: 整组进锁（HIGH/LOW 是成对语义，中间被插入别的命令会短暂给出错误电平）。
        lock (_sync)
        {
            WriteCore(":SOUR1:APPL:SIN");
            WriteCore(":SOUR1:PHAS " + DgCommandBuilder.Inv(phaseDeg));
            // SW-28: 同上，数值必须按 InvariantCulture 格式化。
            WriteCore(":SOUR1:VOLT:HIGH " + DgCommandBuilder.Inv(highV));
            WriteCore(":SOUR1:VOLT:LOW " + DgCommandBuilder.Inv(lowV));
        }
    }

    /// <summary>切换指定通道的输出（2026-12-15 通道化；:OUTP2:STAT 已真机验证与 CH1 同构）。</summary>
    public void SetOutput(bool on, int ch = 1)
    {
        ValidateChannel(ch);
        Write($":OUTP{ch.ToString(CultureInfo.InvariantCulture)}:STAT " + (on ? "ON" : "OFF"));
    }

    private static void ValidateChannel(int ch)
    {
        if (ch != 1 && ch != 2)
            throw new ArgumentOutOfRangeException(nameof(ch), "信号发生器只有 CH1/CH2 两个通道");
    }

    public (double freq, double vpp, double offset, double phase, bool output, double high, double low) ReadAll(int ch = 1)
    {
        ValidateChannel(ch);
        // SW-10: 6 条回读当成一次事务，避免与下发交错读出错位数据。
        lock (_sync)
        {
            string src = ":SOUR" + ch.ToString(CultureInfo.InvariantCulture);
            double freq = Parse(Query(src + ":FREQ?"), "FREQ");
            double vpp = Parse(Query(src + ":VOLT?"), "VOLT");
            double offset = Parse(Query(src + ":VOLT:OFFS?"), "VOLT:OFFS");
            double phase = Parse(Query(src + ":PHAS?"), "PHAS");
            var outState = Query($":OUTP{ch.ToString(CultureInfo.InvariantCulture)}:STAT?").Trim();
            bool output = outState.Equals("ON", StringComparison.OrdinalIgnoreCase) || outState == "1";
            double high = offset + vpp / 2.0;
            double low = offset - vpp / 2.0;
            return (freq, vpp, offset, phase, output, high, low);
        }
    }

    /// <summary>P1-4：回读解析失败必须报错，不再静默返回 0 去覆盖界面/配置。</summary>
    internal static double Parse(string text, string field = "")
    {
        var s = (text ?? "").Trim().Trim('"');
        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            throw new InvalidDataException($"信号发生器回读无法解析（{(field.Length == 0 ? "数值" : field)}）: \"{text}\"");
        return value;
    }

    public void Dispose()
    {
        // SW-10: 关闭也要进锁，防止"关会话"与别的线程正在读之间产生 0xBFFF 系列错误。
        lock (_sync)
        {
            if (_open && !_isLan && _visa != null)
            {
                try { _visa.Close(_session); } catch { }
                try { _visa.Close(_rm); } catch { }
            }
            if (_isLan)
            {
                try { _stream?.Close(); } catch { }
                try { _tcp?.Close(); } catch { }
            }
            _open = false;
            _isLan = false;
            _stream = null;
            _tcp = null;
            _session = 0;
            _rm = 0;
        }
    }

    private sealed class NativeVisa
    {
        private readonly IntPtr _dll;

        public NativeVisa(string path)
        {
            _dll = NativeLibrary.Load(path);
        }

        private T Get<T>(string name) where T : Delegate
            => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_dll, name));

        public int OpenDefaultRM(out uint rm)
        {
            var f = Get<OpenDefaultRm>( "viOpenDefaultRM");
            return f(out rm);
        }

        public int Open(uint rm, string resource, out uint session)
        {
            var f = Get<OpenFn>("viOpen");
            return f(rm, resource, 0, 0, out session);
        }

        public void Close(uint session)
        {
            var f = Get<CloseFn>("viClose");
            f(session);
        }

        public void SetTimeout(uint session, int ms)
        {
            var f = Get<SetAttribute>("viSetAttribute");
            f(session, 0x3FFF001A, (uint)ms);
        }

        public void Write(uint session, string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            var f = Get<WriteFn>("viWrite");
            uint written = 0;
            int status = f(session, bytes, (uint)bytes.Length, ref written);
            if (status != 0)
                throw new IOException("viWrite 失败: " + status);
        }

        public string Read(uint session)
        {
            var buffer = new byte[4096];
            var f = Get<ReadFn>("viRead");
            uint count = 0;
            int status = f(session, buffer, (uint)buffer.Length, ref count);
            if (status != 0)
                throw new IOException("viRead 失败: " + status);
            return Encoding.ASCII.GetString(buffer, 0, (int)count).Trim();
        }

        public int FindRsrc(uint rm, string expr, out uint findList, out uint count, StringBuilder desc)
        {
            var f = Get<FindRsrcFn>("viFindRsrc");
            return f(rm, expr, out findList, out count, desc);
        }

        public int FindNext(uint findList, StringBuilder desc)
        {
            var f = Get<FindNextFn>("viFindNext");
            return f(findList, desc);
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int OpenDefaultRm(out uint rm);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int OpenFn(uint rm, [MarshalAs(UnmanagedType.LPStr)] string resource, uint access, uint timeout, out uint session);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CloseFn(uint session);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetAttribute(uint session, uint attribute, uint value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int WriteFn(uint session, byte[] data, uint length, ref uint written);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReadFn(uint session, byte[] data, uint length, ref uint count);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FindRsrcFn(uint rm, [MarshalAs(UnmanagedType.LPStr)] string expr, out uint findList, out uint count, StringBuilder desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FindNextFn(uint findList, StringBuilder desc);
    }
}

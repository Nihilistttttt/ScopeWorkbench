using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ScopeWorkbench.Services;

/// <summary>RIGOL DG4102 control through NI-VISA visa32.dll.</summary>
public sealed class DgController : IDisposable
{
    public const double MaxVpp = 4.0;
    public const string DefaultResource = "USB0::0x1AB1::0x0641::DG4E184350235::INSTR";

    private uint _rm;
    private uint _session;
    private bool _open;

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

    public void Open(string? resource = null)
    {
        // SW-10: 打开/校验/首次 *IDN? 整段进锁，避免与其它线程的旧会话 IO 交叠。
        lock (_sync)
        {
            Dispose();
            var dll = FindVisaDll() ?? throw new InvalidOperationException("未找到 visa32.dll，请安装 NI-VISA 或 RIGOL UltraSigma");
            var visa = new NativeVisa(dll);
            if (visa.OpenDefaultRM(out _rm) != 0)
                throw new InvalidOperationException("viOpenDefaultRM 失败");
            Resource = string.IsNullOrWhiteSpace(resource) ? DefaultResource : resource.Trim();
            int openStatus = visa.Open(_rm, Resource, out _session);
            if (openStatus != 0)
                throw new InvalidOperationException(
                    $"无法打开 VISA 资源: {Resource}（VISA 状态 0x{openStatus & 0xFFFFFFFF:X8}）。\n" +
                    "USB 仪器常见于断电重启后 VISA 会话未恢复：请先尝试【重启信号发生器】，" +
                    "仍不行再拔插 USB 线。0xBFFF0000=系统错误，0xBFFF0011=资源未找到。");
            visa.SetTimeout(_session, 3000);
            _visa = visa;
            _open = true;
            Idn = Query("*IDN?");

            // 同一厂商的 USB 设备会被 VISA 一起枚举：示波器（PID 0x0515）也能打开成功，
            // 若不校验型号，会把示波器当成信号源，后续 :SOUR/:OUTP 命令全部打到错误设备。
            var parts = Idn.Split(',');
            var model = parts.Length >= 2 ? parts[1].Trim() : "";
            if (!model.StartsWith("DG", StringComparison.OrdinalIgnoreCase))
            {
                Dispose();
                throw new InvalidOperationException(
                    $"该 VISA 资源不是信号发生器（读到 \"{Idn}\"）。信号发生器型号通常为 DG 开头，MSO/DS 示波器会被误匹配。");
            }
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

    public void Write(string command)
    {
        // SW-10: 单条下发也进锁；Monitor 可重入，所以 Query/SetSine 内部再调 Write 不会死锁。
        lock (_sync)
        {
            if (!_open || _visa == null)
                throw new InvalidOperationException("信号发生器未连接");
            _visa.Write(_session, command.Trim() + "\n");
        }
    }

    public string Query(string command)
    {
        // SW-10: 写+读必须在同一段临界区内完成，否则别的线程的下发会插进来把回包错位。
        lock (_sync)
        {
            Write(command);
            return _visa!.Read(_session);
        }
    }

    public void SetSine(double frequencyHz, double vpp, double offsetV, double phaseDeg = 0)
    {
        if (vpp < 0.001 || vpp > MaxVpp)
            throw new ArgumentOutOfRangeException(nameof(vpp), $"幅度必须在 0.001~{MaxVpp} Vpp 内");
        // SW-10: 一条"设正弦"是一组 6 条命令，整组进锁，别让别的线程插进中间。
        lock (_sync)
        {
            Write(":SOUR1:APPL:SIN");
            // SW-28: 用 InvariantCulture。默认 ToString 在逗号小数区域（如 de-DE）会发出 "1,5"，
            // 设备按 "1" 解析并报错，表现为"设了 1.5 V 实际是 1 V 或直接失败"。
            Write(":SOUR1:FREQ " + frequencyHz.ToString("G12", CultureInfo.InvariantCulture));
            Write(":SOUR1:VOLT:UNIT VPP");
            Write(":SOUR1:VOLT " + vpp.ToString("G12", CultureInfo.InvariantCulture));
            Write(":SOUR1:VOLT:OFFS " + offsetV.ToString("G12", CultureInfo.InvariantCulture));
            Write(":SOUR1:PHAS " + phaseDeg.ToString("G12", CultureInfo.InvariantCulture));
        }
    }

    public void SetHighLow(double highV, double lowV, double phaseDeg = 0)
    {
        if (highV <= lowV)
            throw new ArgumentException("高电平必须大于低电平");
        if (highV - lowV > MaxVpp)
            throw new ArgumentOutOfRangeException(nameof(highV), $"高低电平差不能超过 {MaxVpp} V");
        // SW-10: 整组进锁（HIGH/LOW 是成对语义，中间被插入别的命令会短暂给出错误电平）。
        lock (_sync)
        {
            Write(":SOUR1:APPL:SIN");
            Write(":SOUR1:PHAS " + phaseDeg.ToString("G12", CultureInfo.InvariantCulture));
            // SW-28: 同上，数值必须按 InvariantCulture 格式化。
            Write(":SOUR1:VOLT:HIGH " + highV.ToString("G12", CultureInfo.InvariantCulture));
            Write(":SOUR1:VOLT:LOW " + lowV.ToString("G12", CultureInfo.InvariantCulture));
        }
    }

    public void SetOutput(bool on) => Write(":OUTP1:STAT " + (on ? "ON" : "OFF"));

    public (double freq, double vpp, double offset, double phase, bool output, double high, double low) ReadAll()
    {
        // SW-10: 6 条回读当成一次事务，避免与下发交错读出错位数据。
        lock (_sync)
        {
            double freq = Parse(Query(":SOUR1:FREQ?"));
            double vpp = Parse(Query(":SOUR1:VOLT?"));
            double offset = Parse(Query(":SOUR1:VOLT:OFFS?"));
            double phase = Parse(Query(":SOUR1:PHAS?"));
            bool output = Query(":OUTP1:STAT?").Trim().Equals("ON", StringComparison.OrdinalIgnoreCase);
            double high = offset + vpp / 2.0;
            double low = offset - vpp / 2.0;
            return (freq, vpp, offset, phase, output, high, low);
        }
    }

    private static double Parse(string text)
    {
        return double.TryParse(text.Trim().Trim('"'), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    public void Dispose()
    {
        // SW-10: 关闭也要进锁，防止"关会话"与别的线程正在读之间产生 0xBFFF 系列错误。
        lock (_sync)
        {
            if (_open && _visa != null)
            {
                try { _visa.Close(_session); } catch { }
                try { _visa.Close(_rm); } catch { }
            }
            _open = false;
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

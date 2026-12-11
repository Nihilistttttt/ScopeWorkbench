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

    public string Host { get; private set; } = "";
    public bool IsConnected => _client?.Connected == true && _stream != null;

    public void Connect(string host, int port = 5555, int timeoutMs = 4000)
    {
        Dispose();
        Host = host.Trim();
        _client = new TcpClient();
        var task = _client.ConnectAsync(Host, port);
        if (!task.Wait(timeoutMs))
            throw new TimeoutException($"连接示波器 {Host}:{port} 超时");
        _stream = _client.GetStream();
        _stream.ReadTimeout = timeoutMs;
        _stream.WriteTimeout = timeoutMs;
        _pending = -1;
        var idn = Query("*IDN?");
        if (string.IsNullOrWhiteSpace(idn))
            throw new IOException("示波器未返回 *IDN?");
    }

    public void Write(string command)
    {
        Ensure();
        lock (_sync)
        {
            var data = Encoding.ASCII.GetBytes(command.Trim() + "\n");
            _stream!.Write(data, 0, data.Length);
            _stream.Flush();
        }
    }

    public string Query(string command, int timeoutMs = 4000)
    {
        lock (_sync)
        {
            PreDrain();
            try
            {
                return QueryCore(command, timeoutMs);
            }
            catch (IOException)
            {
                // 读超时后迟到的回复会污染下一次读取：清掉残留字节再重试一次
                DrainStale();
            }
            return QueryCore(command, timeoutMs);
        }
    }

    private string QueryCore(string command, int timeoutMs)
    {
        Write(command);
        return ReadLine(timeoutMs);
    }

    private void DrainStale()
    {
        try
        {
            _stream!.ReadTimeout = 300;
            while (_stream.ReadByte() >= 0) { }
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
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
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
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
            PreDrain();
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
            int length = int.Parse(lenText.ToString());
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
            return data;
        }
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
                sb.Append((char)b);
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
        try { _stream?.Dispose(); } catch { }
        try { _client?.Dispose(); } catch { }
        _stream = null;
        _client = null;
        _pending = -1;
    }
}

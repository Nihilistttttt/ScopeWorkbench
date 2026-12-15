using System.Net;
using System.Net.Sockets;
using System.Text;
using ScopeWorkbench.Services;

static class Program
{
    static int fail;

    static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}  {detail}");
        if (!ok) fail++;
    }

    // 假示波器：idn 为空串时复现"连上了但 *IDN? 没回话"的失败路径
    static TcpListener StartServer(string idnReply, int readTimeoutMs = 3000)
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await l.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(async () =>
                {
                    using var _c = c;
                    var ns = c.GetStream();
                    ns.ReadTimeout = readTimeoutMs;
                    var buf = new List<byte>();
                    var one = new byte[1];
                    try
                    {
                        while (true)
                        {
                            int n = ns.Read(one, 0, 1);
                            if (n <= 0) return;
                            if (one[0] == (byte)'\n')
                            {
                                var cmd = Encoding.ASCII.GetString(buf.ToArray()).Trim();
                                buf.Clear();
                                if (cmd.EndsWith("?"))
                                {
                                    var reply = cmd.Contains("*IDN?") ? idnReply : "WAIT";
                                    var bytes = Encoding.ASCII.GetBytes(reply + "\n");
                                    ns.Write(bytes, 0, bytes.Length);
                                    ns.Flush();
                                }
                            }
                            else if (one[0] != (byte)'\r') buf.Add(one[0]);
                        }
                    }
                    catch { }
                });
            }
        });
        return l;
    }

    // 可脚本化假示波器：handler 按命令返回 (应答, 延迟毫秒)；Reply 为 null 表示不回包。
    // 用于测超长行、并发查询、迟到应答这些时序/边界场景。
    static TcpListener StartScriptedServer(Func<string, (string? Reply, int DelayMs)> handler)
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await l.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(async () =>
                {
                    using var _c = c;
                    var ns = c.GetStream();
                    var buf = new List<byte>();
                    var one = new byte[1];
                    try
                    {
                        while (true)
                        {
                            int n = ns.Read(one, 0, 1);
                            if (n <= 0) return;
                            if (one[0] == (byte)'\n')
                            {
                                var cmd = Encoding.ASCII.GetString(buf.ToArray()).Trim();
                                buf.Clear();
                                var (reply, delayMs) = handler(cmd);
                                if (reply == null) continue;
                                if (delayMs > 0) await Task.Delay(delayMs);
                                var bytes = Encoding.ASCII.GetBytes(reply + "\n");
                                await ns.WriteAsync(bytes);
                                await ns.FlushAsync();
                            }
                            else if (one[0] != (byte)'\r') buf.Add(one[0]);
                        }
                    }
                    catch { }
                });
            }
        });
        return l;
    }

    static void Main()
    {
        // 1) 正常链路：*IDN? 有回包 → 连接成功且在线
        var okSrv = StartServer("RIGOL TECHNOLOGIES,MSO5354,SN123,00.01");
        var port = ((IPEndPoint)okSrv.LocalEndpoint).Port;
        using (var c = new ScopeClient())
        {
            c.Connect("127.0.0.1", port, 2000);
            Check("正常连接后 IsConnected", c.IsConnected);
            var idn = c.Query("*IDN?");
            Check("Query 回包正确", idn.Contains("MSO5354"), idn);
            c.Write(":CHAN1:DISP ON");
            Check("Write 后仍在线", c.IsConnected);
        }
        okSrv.Stop();

        // 2) 关键回归：连上了但 *IDN? 空回包 → Connect 必须抛异常且立刻判离线（P2 修复点）
        var badSrv = StartServer("");
        var badPort = ((IPEndPoint)badSrv.LocalEndpoint).Port;
        using (var c = new ScopeClient())
        {
            bool threw = false;
            try { c.Connect("127.0.0.1", badPort, 1500); }
            catch (IOException) { threw = true; }
            Check("空 IDN 时 Connect 抛 IOException", threw);
            // 修复前：_client/_stream 留着半条连接，这里会是 true（界面闪"在线"）
            Check("失败瞬间 IsConnected 必须为 false", !c.IsConnected);
            // 失败后 Write 应该是明确的"未连接"，不是空引用
            bool writeThrew = false;
            try { c.Write(":CHAN1:DISP ON"); } catch (InvalidOperationException) { writeThrew = true; }
            Check("失败后 Write 报未连接", writeThrew);
        }
        badSrv.Stop();

        // 3) 端口不可达 → 连接失败且不在线
        using (var c = new ScopeClient())
        {
            bool threw = false;
            try { c.Connect("127.0.0.1", 1, 800); } catch (Exception) { threw = true; }
            Check("不可达端口 Connect 抛异常", threw);
            Check("不可达端口 IsConnected 为 false", !c.IsConnected);
        }

        // 4) 并发：写线程与 Dispose 抢跑，不允许出现 NullReferenceException（P2 修复点）
        var slowSrv = StartServer("RIGOL,MSO5354,SN,00", 4000);
        var slowPort = ((IPEndPoint)slowSrv.LocalEndpoint).Port;
        var race = new ScopeClient();
        race.Connect("127.0.0.1", slowPort, 2000);

        int nre = 0, invalidOp = 0, other = 0, ok = 0;
        var stop = DateTime.UtcNow.AddSeconds(2);
        var workers = Enumerable.Range(0, 6).Select(_ => new Thread(() =>
        {
            while (DateTime.UtcNow < stop)
            {
                try { race.Write(":CHAN1:DISP ON"); Interlocked.Increment(ref ok); }
                catch (NullReferenceException) { Interlocked.Increment(ref nre); }
                catch (ObjectDisposedException) { Interlocked.Increment(ref other); }
                catch (InvalidOperationException) { Interlocked.Increment(ref invalidOp); }
                catch (IOException) { }
                catch { Interlocked.Increment(ref other); }
            }
        })).ToList();
        workers.ForEach(t => t.Start());
        for (int i = 0; i < 40; i++)
        {
            Thread.Sleep(50);
            race.Dispose();
            if (i % 10 == 0)
            {
                try { race.Connect("127.0.0.1", slowPort, 2000); } catch { }
            }
        }
        workers.ForEach(t => t.Join());
        Console.WriteLine($"      并发统计: ok={ok} 未连接={invalidOp} 已释放={other} 空引用={nre}");
        Check("并发 Dispose 期间无 NullReferenceException", nre == 0);
        Check("并发 Dispose 期间未抛 ObjectDisposedException", other == 0);
        race.Dispose();
        slowSrv.Stop();

        // 5) 连接被拒：异常应是原始 SocketException（P1-12：原来 task.Wait 会包成 AggregateException）
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            using var c = new ScopeClient();
            Exception? caught = null;
            // 本机实测：Windows 对 loopback 闭合端口约 2.0 s 才回 RST，超时必须设在其之上（原来 1500 会先超时）
            try { c.Connect("127.0.0.1", closedPort, 5000); } catch (Exception ex) { caught = ex; }
            Check("连接被拒抛 SocketException 而非 AggregateException", caught is SocketException,
                caught == null ? "未抛异常" : caught.GetType().Name + ": " + caught.Message);
            Check("连接被拒后 IsConnected=false", !c.IsConnected);
        }

        // 6) 超长单行应答（> 1 MiB）：ReadLine 必须抛 IOException，不能无限分配
        {
            var big = new string('A', (1 << 20) + 64);
            var srv = StartScriptedServer(cmd =>
                cmd.Contains(":SYST:ERR?") ? (big, 0)
                : cmd.Contains("*IDN?") ? ("RIGOL TECHNOLOGIES,MSO5354,SN,00.01", 0)
                : (null, 0));
            int p = ((IPEndPoint)srv.LocalEndpoint).Port;
            using var c = new ScopeClient();
            c.Connect("127.0.0.1", p, 3000);
            bool threw = false;
            string msg = "";
            try { c.Query(":SYST:ERR?", 3000); }
            catch (IOException ex) { threw = true; msg = ex.Message; }
            Check("超长应答行抛 IOException 且提示过长", threw && msg.Contains("过长"), msg);
            srv.Stop();
        }

        // 7) 并发 Query：6 线程 × 8 次，应答必须与命令一一对应（不串包）
        {
            var srv = StartScriptedServer(cmd =>
                cmd.EndsWith("?") ? ("REPLY:" + cmd, 15) : (null, 0));
            int p = ((IPEndPoint)srv.LocalEndpoint).Port;
            using var c = new ScopeClient();
            c.Connect("127.0.0.1", p, 3000);
            int totals = 0, mismatches = 0, errors = 0;
            var threads = Enumerable.Range(0, 6).Select(t => new Thread(() =>
            {
                for (int i = 0; i < 8; i++)
                {
                    var cmd = $"CMD{t}_{i}?";
                    try
                    {
                        var reply = c.Query(cmd, 4000);
                        Interlocked.Increment(ref totals);
                        if (reply != "REPLY:" + cmd) Interlocked.Increment(ref mismatches);
                    }
                    catch { Interlocked.Increment(ref errors); }
                }
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            Check("并发 Query 全部成功且不串包", errors == 0 && mismatches == 0 && totals == 48,
                $"totals={totals} mismatches={mismatches} errors={errors}");
            srv.Stop();
        }

        // 8) 迟到应答：首问超时、应答迟到；重试时必须拿到新应答，而不是上一条迟到的 "LATE"
        {
            int slowCount = 0;
            var srv = StartScriptedServer(cmd =>
            {
                if (cmd.Contains("*IDN?")) return ("RIGOL TECHNOLOGIES,MSO5354,SN,00.01", 0);
                if (!cmd.Contains("SLOW?")) return (null, 0);
                return Interlocked.Increment(ref slowCount) == 1 ? ("LATE", 400) : ("FRESH", 0);
            });
            int p = ((IPEndPoint)srv.LocalEndpoint).Port;
            using var c = new ScopeClient();
            c.Connect("127.0.0.1", p, 3000);
            var reply = c.Query("SLOW?", 200);
            Check("迟到应答不污染重试结果", reply == "FRESH", $"reply={reply} slowCount={slowCount}");
            srv.Stop();
        }

        Console.WriteLine(fail == 0 ? "\n全部通过" : $"\n失败 {fail} 项");
        Environment.Exit(fail == 0 ? 0 : 1);
    }
}

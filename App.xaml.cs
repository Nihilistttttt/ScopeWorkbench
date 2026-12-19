using System.Configuration;
using System.Data;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using ScopeWorkbench.Services;

namespace ScopeWorkbench;

public partial class App : Application
{
    private static readonly object CrashLogLock = new();

    /// <summary>[12-19 M2] 供后门 /uimode、/show 切换运行模式（App 类外的写入口）。</summary>
    public static void SetTrayMode(bool tray) => TrayMode = tray;

    /// <summary>[12-19 M2] 托盘模式：主窗隐藏、仅托盘图标 + 测试后门（AI 自动化）。</summary>
    public static bool TrayMode { get; private set; }

    /// <summary>[12-19 M2] 托盘菜单「退出」置位后 Closing 不再隐藏（走真实关闭流程）。</summary>
    public static bool TrayQuitRequested { get; set; }

    private static EventWaitHandle? _showMainEvent;
    // [12-19 审计修复] 必须保活：局部 Mutex 被 GC 回收时终结器会释放句柄，单实例锁随之失效。
    private static Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // [12-19 M2] 单实例互斥：防双开抢 SCPI 连接（ScopeClient 独占连接）。
        // 已有实例时唤醒其主窗口（命名事件）并退出本实例。
        bool createdNew;
        _singleInstanceMutex = new Mutex(true, @"Local\ScopeWorkbench.SingleInstance", out createdNew);
        if (!createdNew)
        {
            // 等第一个实例把命名事件建好（启动瞬间可能还没建）；最多重试 600ms。
            for (int i = 0; i < 6; i++)
            {
                try
                {
                    EventWaitHandle.OpenExisting(@"Local\ScopeWorkbench.ShowMain").Set();
                    break;
                }
                catch { Thread.Sleep(100); }
            }
            // [12-19 审计修复] Shutdown() 在 OnStartup 阶段（消息循环尚未启动、无窗口）不会结束进程，
            // 实测第二实例会变成无窗口僵尸进程常驻；这里显式退出进程。
            Shutdown();
            Environment.Exit(0);
            return;
        }
        _showMainEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ScopeWorkbench.ShowMain");

        // 运行模式：启动参数 --tray/--headless（托盘）、--normal 优先；否则读 settings.UiMode。
        bool paramTray = e.Args is { Length: > 0 } a && Array.Exists(a, s => s is "--tray" or "--headless");
        bool paramNormal = e.Args is { Length: > 0 } a2 && Array.Exists(a2, s => s == "--normal");
        var settings = AppSettings.Load();
        TrayMode = paramTray || (!paramNormal && string.Equals(settings.UiMode, "tray", StringComparison.OrdinalIgnoreCase));

        var win = new MainWindow();
        if (TrayMode)
        {
            // 托盘模式：不进任务栏、渲染完成后隐藏；退出只走托盘菜单或后门 /quit。
            // ⚠ 不要设 ShowActivated=false：与恢复的 Maximized 窗口状态冲突（WPF 校验直接抛，
            //   12-19 实测启动即崩成无窗僵尸进程）；防闪帧由 EnableTrayHide 的 ContentRendered→Hide 兜住。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            win.ShowInTaskbar = false;
            win.EnableTrayHide();
        }
        // [12-19 审计修复] 唤醒已有实例的监听对所有模式生效：正常模式最小化时再次双击程序也会恢复主窗。
        var evt = _showMainEvent;
        Task.Run(() =>
        {
            while (evt.WaitOne())
            {
                try
                {
                    Dispatcher.Invoke(() =>
                    {
                        win.Show();
                        win.WindowState = WindowState.Normal;
                        win.ShowInTaskbar = true;
                        win.Activate();
                    });
                }
                catch { /* 退出途中忽略 */ }
            }
        });
        win.Show();
        if (!TrayMode) win.Activate();
    }

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        // P2-4 (E8)：原来的 %TEMP%\swb_diag.log 退出痕迹（App ctor/Application.Exit/ProcessExit）已移除——
        // 排查 12-12 无痕退出时临时加的插桩，长期在临时目录留文件；crash.log 仍按原样记录真实异常。
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrashLog(e.Exception, "DispatcherUnhandledException");
        // 不让 UI 线程异常直接终止进程；MainWindow 的 Log 可能已被销毁，所以只写文件。
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception ?? new Exception("非 Exception 类型的未处理异常: " + e.ExceptionObject);
        WriteCrashLog(ex, e.IsTerminating ? "AppDomain.UnhandledException(terminating)" : "AppDomain.UnhandledException");
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        // socket 超时/关窗中断属于"预期内的后台失败"（设备离线、轮询被打断），
        // 真正的处理已在调用点用 try/catch 记进界面日志；这里不再污染 crash.log，
        // 只保留非 IO 类的未观察异常，便于 crash.log 空=健康 这个判断仍然成立。
        if (IsExpectedIoFailure(e.Exception))
        {
            e.SetObserved();
            return;
        }
        WriteCrashLog(e.Exception, "TaskScheduler.UnobservedTaskException");
        e.SetObserved();
    }

    private static bool IsExpectedIoFailure(Exception? ex)
    {
        while (ex != null)
        {
            if (ex is System.Net.Sockets.SocketException or ObjectDisposedException or System.IO.IOException)
                return true;
            ex = ex.InnerException;
        }
        return false;
    }

    /// <summary>后台服务记录非致命异常，统一写入 %APPDATA%\ScopeWorkbench\crash.log。</summary>
    internal static void WriteDiagnostic(string message, string? context = null)
    {
        WriteCrashLogText(DateTime.Now.ToString("O") + " [" + (context ?? "Diagnostic") + "] " + message);
    }

    internal static void WriteCrashLog(Exception ex, string? context = null)
    {
        var text = DateTime.Now.ToString("O") + " [" + (context ?? "Exception") + "] " +
                   ex.GetType().FullName + ": " + ex.Message + Environment.NewLine +
                   (ex.StackTrace ?? "(no stack trace)");
        if (ex.InnerException != null)
            text += Environment.NewLine + "Inner: " + ex.InnerException.GetType().FullName + ": " + ex.InnerException.Message;
        WriteCrashLogText(text);
    }

    private static void WriteCrashLogText(string text)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScopeWorkbench");
            Directory.CreateDirectory(dir);
            lock (CrashLogLock)
            {
                var path = Path.Combine(dir, "crash.log");
                // P2-3 (B3)：crash.log 只增不减，长期运行会无限增长；超过 1 MiB 时把旧文件挪成 crash.log.1
                //（只保留一份旧档），轮转失败不影响本次写入。
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > CrashLogMaxBytes)
                    {
                        var old = path + ".1";
                        if (File.Exists(old))
                            File.Delete(old);
                        File.Move(path, old);
                    }
                }
                catch
                {
                    // 轮转失败（被占用等）继续追加即可。
                }
                File.AppendAllText(path,
                    text + Environment.NewLine + new string('-', 80) + Environment.NewLine);
            }
        }
        catch
        {
            // 日志失败不能再抛异常，否则会掩盖原始故障。
        }
    }

    private const long CrashLogMaxBytes = 1 << 20; // 1 MiB
}

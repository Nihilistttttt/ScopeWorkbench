using System.Configuration;
using System.Data;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace ScopeWorkbench;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private static readonly object CrashLogLock = new();

    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // [诊断]（2026-12-12 夜间出现无痕"崩溃"：事件日志/WER/crash.log 全空）：
        // ProcessExit 只在**优雅退出**（含 Environment.Exit）时触发，被 taskkill/强杀不会触发。
        // 下次再消失：swb_diag.log 有 [exit] 行 = 优雅退出（看退出码追调用链）；
        // 没有 = 被外部强杀（排查是谁杀的）。
        ExitTrace($"App ctor pid={Environment.ProcessId}");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => ExitTrace("ProcessExit（优雅退出）");
        Exit += (_, e) => ExitTrace($"Application.Exit code={e.ApplicationExitCode}");
    }

    private static void ExitTrace(string what)
    {
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "swb_diag.log"),
                $"{DateTime.Now:HH:mm:ss.fff}  [exit] {what}\n");
        }
        catch { /* 诊断失败不影响主流程 */ }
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
                File.AppendAllText(Path.Combine(dir, "crash.log"),
                    text + Environment.NewLine + new string('-', 80) + Environment.NewLine);
            }
        }
        catch
        {
            // 日志失败不能再抛异常，否则会掩盖原始故障。
        }
    }
}

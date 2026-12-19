using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;

namespace ScopeWorkbench.Controls;

/// <summary>
/// [12-19 M2] 系统托盘图标（AI 自动化托盘模式）：Shell_NotifyIconW P/Invoke 实现，
/// 不引入 WinForms（WPF + WinForms 混合的消息循环/字体口径有坑）。
/// 菜单：显示主窗口 / 退出；双击 = 显示主窗口；Explorer 重启（TaskbarCreated 广播）后自动重建图标。
/// 失败降级：托盘不可用时 Install 返回 false 且不抛——窗口仍可经后门 /show 调出，不影响功能。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const uint CallbackMessage = 0x0400 + 100;   // WM_APP + 100
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    private const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10;
    private const int WM_LBUTTONDBLCLK = 0x0203, WM_RBUTTONUP = 0x0205;

    private Window _window = null!;
    private HwndSource? _source;
    private uint _taskbarCreatedMsg;
    private bool _iconAdded;
    private IntPtr _iconHandle;
    private ContextMenu? _menu;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractAssociatedIconW(IntPtr hInst, string lpIconPath, out ushort piIcon);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private NOTIFYICONDATA NewData(string tip) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _source!.Handle,
        uID = 0x2026,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = CallbackMessage,
        hIcon = _iconHandle,
        szTip = tip,
    };

    /// <summary>
    /// 安装托盘图标（必须在主窗口 HWND 建立后调用，例如 Loaded）。
    /// quitRequested：托盘菜单「退出」前置标志的写入委托（绕过托盘模式的隐藏式 Closing）。
    /// </summary>
    public bool Install(Window window, Action showMainWindow, Action quitApplication)
    {
        try
        {
            _window = window;
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return false;
            _source = HwndSource.FromHwnd(hwnd);
            if (_source == null) return false;

            _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
            ushort _;
            _iconHandle = ExtractAssociatedIconW(IntPtr.Zero,
                Environment.ProcessPath ?? window.GetType().Assembly.Location, out _);

            _source.AddHook(WndProc);

            _menu = new ContextMenu();
            var show = new MenuItem { Header = "显示主窗口" };
            show.Click += (_, _) => ShowMain(showMainWindow);
            var quit = new MenuItem { Header = "退出" };
            quit.Click += (_, _) => quitApplication();
            _menu.Items.Add(show);
            _menu.Items.Add(quit);

            var data = NewData("ScopeWorkbench（AI 自动化托盘模式）");
            _iconAdded = Shell_NotifyIconW(NIM_ADD, ref data);
            return _iconAdded;
        }
        catch
        {
            // 托盘失败降级：不影响主功能；窗口可经后门 /show 调出。
            return false;
        }
    }

    private void ShowMain(Action showMainWindow)
    {
        _window.Dispatcher.Invoke(() =>
        {
            _window.Show();
            _window.WindowState = WindowState.Normal;
            _window.ShowInTaskbar = true;
            _window.Activate();
        });
        showMainWindow?.Invoke();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == (int)_taskbarCreatedMsg && _taskbarCreatedMsg != 0)
        {
            // Explorer 重启：重建图标。
            if (_iconAdded)
            {
                var data = NewData("ScopeWorkbench（AI 自动化托盘模式）");
                _iconAdded = Shell_NotifyIconW(NIM_ADD, ref data);
            }
            return IntPtr.Zero;
        }
        if (msg != (int)CallbackMessage) return IntPtr.Zero;
        switch ((int)(long)lParam)
        {
            case WM_LBUTTONDBLCLK:
                ShowMain(null);
                handled = true;
                break;
            case WM_RBUTTONUP:
                _window.Dispatcher.Invoke(() =>
                {
                    // 先给托盘前台焦点，否则点击别处菜单不会收起。
                    SetForegroundWindow(_source!.Handle);
                    if (_menu != null)
                    {
                        _menu.Placement = PlacementMode.MousePoint;
                        _menu.IsOpen = true;
                    }
                });
                handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    /// <summary>托盘气泡提示（隐藏到托盘时的首次引导）。</summary>
    public void ShowBalloon(string title, string text)
    {
        if (!_iconAdded) return;
        try
        {
            var data = NewData("ScopeWorkbench（AI 自动化托盘模式）");
            data.uFlags |= NIF_INFO;
            data.szInfo = text;
            data.szInfoTitle = title;
            data.dwInfoFlags = 0; // 无图标
            Shell_NotifyIconW(NIM_MODIFY, ref data);
        }
        catch
        {
            // 气泡失败不影响功能。
        }
    }

    public void Dispose()
    {
        if (_iconAdded)
        {
            try
            {
                var data = NewData("ScopeWorkbench（AI 自动化托盘模式）");
                Shell_NotifyIconW(NIM_DELETE, ref data);
            }
            catch { }
            _iconAdded = false;
        }
        if (_iconHandle != IntPtr.Zero)
        {
            try { DestroyIcon(_iconHandle); } catch { }
            _iconHandle = IntPtr.Zero;
        }
        try { _menu = null; } catch { }
        _source?.RemoveHook(WndProc);
        _source = null;
    }
}
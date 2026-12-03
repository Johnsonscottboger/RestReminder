using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using RestReminder.Core;

namespace RestReminder.Services;

/// <summary>
/// 纯 Win32 隐藏窗口：托盘回调、右键菜单、WTS 锁屏与电源广播共用同一个 HWND。
///
/// 关键：这里刻意不使用 HwndSource。HwndSource 是 WPF 的互操作宿主，创建它就会
/// 初始化 WPF 渲染管线，把 wpfgfx / D3D / 显卡驱动整套拉进一个只显示托盘图标的
/// 常驻进程（实测多占几十 MB）。纯 Win32 窗口不触发任何 WPF 呈现逻辑。
/// </summary>
internal sealed class HiddenMessageWindow : IDisposable
{
    internal const uint WM_TRAY = 0x8000 + 1; // WM_APP + 1

    private const string ClassName = "RestReminder.HiddenWindow";
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const int SW_HIDE = 0;

    private delegate IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static readonly WindowProc StaticWindowProc = WindowProcImpl;
    private static readonly Dictionary<IntPtr, HiddenMessageWindow> Instances = new();
    private static readonly object RegistrationLock = new();
    private static bool _classRegistered;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW")]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegisterClassExW", SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW", SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "AppendMenuW")]
    private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string text);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "TrackPopupMenuEx")]
    private static extern int TrackPopupMenuEx(
        IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);

    // 这几个原生菜单 / 光标辅助函数供 TrayController 复用，避免两处重复声明。
    internal static IntPtr NewPopupMenu() => CreatePopupMenu();
    internal static bool AddMenuItem(IntPtr menu, uint flags, uint id, string text) =>
        AppendMenu(menu, flags, (UIntPtr)id, text);
    internal static bool AddSubMenu(IntPtr menu, uint flags, IntPtr subMenu, string text) =>
        AppendMenu(menu, flags, (UIntPtr)subMenu.ToInt64(), text);
    internal static void DeleteMenu(IntPtr menu) => DestroyMenu(menu);
    internal static bool CursorPosition(out int x, out int y)
    {
        bool ok = GetCursorPos(out var point);
        x = point.X;
        y = point.Y;
        return ok;
    }
    internal static int PopupMenu(IntPtr menu, uint flags, IntPtr owner)
    {
        CursorPosition(out int x, out int y);
        SetForegroundWindow(owner);
        int command = TrackPopupMenuEx(menu, flags, x, y, owner, IntPtr.Zero);
        // TPM_RETURNCMD 下仍需投递一条空消息，确保菜单内部消息循环干净退出。
        PostMessage(owner, 0, IntPtr.Zero, IntPtr.Zero);
        return command;
    }

    public IntPtr Handle { get; private set; }

    public event Action<uint, IntPtr, IntPtr>? Message;
    public event Action<bool>? LockChanged;
    public event Action<bool>? SuspendChanged;

    public HiddenMessageWindow()
    {
        EnsureClassRegistered();

        Handle = CreateWindowEx(
            WS_EX_TOOLWINDOW, ClassName, "RestReminder", 0,
            0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero,
            GetModuleHandle(null), IntPtr.Zero);

        if (Handle == IntPtr.Zero)
            throw new InvalidOperationException("无法创建隐藏消息窗口");

        lock (Instances)
            Instances[Handle] = this;

        NativeMethods.ShowWindow(Handle, SW_HIDE);
        NativeMethods.WTSRegisterSessionNotification(Handle, NativeMethods.NOTIFY_FOR_THIS_SESSION);
    }

    private static void EnsureClassRegistered()
    {
        lock (RegistrationLock)
        {
            if (_classRegistered)
                return;

            var windowClass = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWindowProc),
                hInstance = GetModuleHandle(null),
                lpszClassName = ClassName
            };

            if (RegisterClassEx(ref windowClass) == 0)
                throw new InvalidOperationException("无法注册隐藏窗口类");

            _classRegistered = true;
        }
    }

    private static IntPtr WindowProcImpl(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        HiddenMessageWindow? target;
        lock (Instances)
            Instances.TryGetValue(hWnd, out target);

        if (target is not null)
        {
            // 事件回调绝不能把异常抛过 P/Invoke 边界，否则会直接终止进程。
            try
            {
                if (msg == NativeMethods.WM_WTSSESSION_CHANGE)
                {
                    int code = wParam.ToInt32();
                    if (code == NativeMethods.WTS_SESSION_LOCK)
                        target.LockChanged?.Invoke(true);
                    else if (code == NativeMethods.WTS_SESSION_UNLOCK)
                        target.LockChanged?.Invoke(false);
                }
                else if (msg == NativeMethods.WM_POWERBROADCAST)
                {
                    int code = wParam.ToInt32();
                    if (code == NativeMethods.PBT_APMSUSPEND)
                        target.SuspendChanged?.Invoke(true);
                    else if (code is NativeMethods.PBT_APMRESUMEAUTOMATIC or NativeMethods.PBT_APMRESUMESUSPEND)
                        target.SuspendChanged?.Invoke(false);
                }

                target.Message?.Invoke(msg, wParam, lParam);
            }
            catch
            {
                // 单个回调失败不影响消息循环
            }
        }

        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (Handle == IntPtr.Zero)
            return;

        NativeMethods.WTSUnRegisterSessionNotification(Handle);
        lock (Instances)
            Instances.Remove(Handle);
        DestroyWindow(Handle);
        Handle = IntPtr.Zero;
    }
}

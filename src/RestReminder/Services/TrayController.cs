using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using RestReminder.Core;

namespace RestReminder.Services;

internal enum TrayAction
{
    ShowStatus,
    ShowHistory,
    RestNow,
    SkipOnce,
    Pause,
    PauseIndefinite,
    Resume,
    Settings,
    Exit
}

/// <summary>
/// 纯 Win32 托盘：Shell_NotifyIcon + 原生弹出菜单 + 原生气泡，不使用 NotifyIcon /
/// ContextMenuStrip（会拉起 System.Windows.Forms、System.Drawing 与 GDI+）。
///
/// 另一个重点：状态机每秒都会推一份快照，但托盘只在「状态 / 进度档 / 文案」真的
/// 变化时才发 NIM_MODIFY。旧实现每秒 Clone 一个 Icon 并 Dispose，既制造 GDI 对象
/// 又不断触发 shell 通知，这里全部改成 HICON 缓存复用。
/// </summary>
internal sealed class TrayController : IDisposable
{
    private const uint NIM_ADD = 0;
    private const uint NIM_MODIFY = 1;
    private const uint NIM_DELETE = 2;

    private const uint NIF_MESSAGE = 0x0001;
    private const uint NIF_ICON = 0x0002;
    private const uint NIF_TIP = 0x0004;

    private const uint MF_STRING = 0x0000;
    private const uint MF_DISABLED = 0x0002;
    private const uint MF_POPUP = 0x0010;
    private const uint MF_SEPARATOR = 0x0800;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_NONOTIFY = 0x0080;

    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;

    private const uint CmdShowStatus = 1;
    private const uint CmdRestNow = 2;
    private const uint CmdSkipOnce = 3;
    private const uint CmdResume = 4;
    private const uint CmdSettings = 5;
    private const uint CmdExit = 6;
    private const uint CmdShowHistory = 7;
    private const uint CmdPauseBase = 100;
    private const uint CmdPauseIndefinite = 1000;

    private const uint IconId = 1;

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
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    private static uint StructSize => (uint)Marshal.SizeOf<NOTIFYICONDATA>();

    private readonly HiddenMessageWindow _window;
    private readonly Dictionary<int, IntPtr> _icons = new();
    private NOTIFYICONDATA _data;
    private int _lastIconKey = -1;
    private string _lastTip = string.Empty;
    private bool _disposed;
    private bool _iconAdded;

    /// <summary>NIM_ADD 是否成功，供自检 / 诊断确认真托盘图标挂上了。</summary>
    public bool IconAdded => _iconAdded;
    public int CachedIconCount => _icons.Count;

    public string StatusLine { get; set; } = "初始化中";
    public bool ShowResume { get; set; }
    public int[] PausePresets { get; set; } = [15, 30, 60];

    public event Action<TrayAction, int>? Command;

    public TrayController(HiddenMessageWindow window)
    {
        _window = window;
        _window.Message += OnWindowMessage;

        _data = new NOTIFYICONDATA
        {
            cbSize = StructSize,
            hWnd = window.Handle,
            uID = IconId,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = HiddenMessageWindow.WM_TRAY,
            hIcon = GetIcon(ReminderState.Working, 0, false),
            szTip = "RestReminder",
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
        _iconAdded = Shell_NotifyIcon(NIM_ADD, ref _data);
    }

    /// <summary>由 1 秒 tick 调用。内部做变化检测，绝大多数 tick 不会产生任何 Win32 调用或分配。</summary>
    public void Update(ReminderState state, double progress, bool badge,
        string tooltip, string statusLine, bool showResume)
    {
        if (_disposed)
            return;

        StatusLine = statusLine;
        ShowResume = showResume;

        int step = (int)Math.Round(Math.Clamp(progress, 0, 1) * 8);
        int key = ((int)state << 8) | (step << 1) | (badge ? 1 : 0);
        string tip = tooltip.Length > 63 ? tooltip[..63] : tooltip;

        bool iconChanged = key != _lastIconKey;
        bool tipChanged = !string.Equals(tip, _lastTip, StringComparison.Ordinal);
        _lastIconKey = key;
        _lastTip = tip;
        if (!iconChanged && !tipChanged)
            return;

        var data = _data;
        data.uFlags = 0;

        if (iconChanged)
        {
            IntPtr icon = GetIcon(state, step, badge);
            if (icon != IntPtr.Zero)
            {
                data.hIcon = icon;
                _data.hIcon = icon;
                data.uFlags |= NIF_ICON;
            }
        }

        if (tipChanged)
        {
            data.szTip = tip;
            _data.szTip = tip;
            data.uFlags |= NIF_TIP;
        }

        if (data.uFlags != 0)
            Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    // 系统托盘气泡（Shell_NotifyIcon + NIF_INFO）已彻底停用。
    // 它会和 Views.ReminderWindow 的自绘通知同时出现在右下角造成遮挡；实测还会把
    // WPF 的 milcore / D3D 渲染管线拉进常驻后台进程（工作集 48MB → 150MB 且不回落）。
    // 所有通知统一走自绘窗口，这里刻意不保留 ShowBalloon 方法，避免以后误改回去。

    private IntPtr GetIcon(ReminderState state, int step, bool badge)
    {
        int key = ((int)state << 8) | (step << 1) | (badge ? 1 : 0);
        if (_icons.TryGetValue(key, out IntPtr cached))
            return cached;

        IntPtr icon = TrayIconPainter.Create(TrayIconPainter.ColorOf(state), step / 8.0, badge);
        if (icon != IntPtr.Zero)
            _icons[key] = icon;
        return icon;
    }

    private void OnWindowMessage(uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message != HiddenMessageWindow.WM_TRAY)
            return;

        uint mouse = (uint)(lParam.ToInt64() & 0xFFFF);
        if (mouse is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            Command?.Invoke(TrayAction.ShowStatus, 0);
        else if (mouse is WM_RBUTTONUP or WM_CONTEXTMENU)
            ShowContextMenu();
    }

    private void ShowContextMenu()
    {
        IntPtr menu = HiddenMessageWindow.NewPopupMenu();
        if (menu == IntPtr.Zero)
            return;

        string status = StatusLine.Length > 90 ? StatusLine[..90] : StatusLine;
        HiddenMessageWindow.AddMenuItem(menu, MF_STRING | MF_DISABLED, 0, status);
        HiddenMessageWindow.AddMenuItem(menu, MF_SEPARATOR, 0, string.Empty);
        HiddenMessageWindow.AddMenuItem(menu, MF_STRING, CmdShowStatus, "显示状态");
        HiddenMessageWindow.AddMenuItem(menu, MF_STRING, CmdShowHistory, "查看工作 / 休息记录");
        HiddenMessageWindow.AddMenuItem(menu, MF_STRING, CmdRestNow, "立即休息");
        HiddenMessageWindow.AddMenuItem(menu, MF_STRING, CmdSkipOnce, "跳过本次");
        HiddenMessageWindow.AddMenuItem(menu, MF_SEPARATOR, 0, string.Empty);

        IntPtr pauseMenu = HiddenMessageWindow.NewPopupMenu();
        var presets = PausePresets;
        for (int i = 0; i < presets.Length; i++)
        {
            HiddenMessageWindow.AddMenuItem(menu: pauseMenu, flags: MF_STRING,
                id: CmdPauseBase + (uint)i, text: $"暂停 {presets[i]} 分钟（自动恢复）");
        }
        HiddenMessageWindow.AddMenuItem(pauseMenu, MF_STRING, CmdPauseIndefinite, "直到我手动恢复");
        HiddenMessageWindow.AddSubMenu(menu, MF_POPUP, pauseMenu, "临时关闭（会议）");

        if (ShowResume)
            HiddenMessageWindow.AddMenuItem(menu, MF_STRING, CmdResume, "恢复提醒");

        HiddenMessageWindow.AddMenuItem(menu, MF_STRING, CmdSettings, "设置");
        HiddenMessageWindow.AddMenuItem(menu, MF_SEPARATOR, 0, string.Empty);
        HiddenMessageWindow.AddMenuItem(menu, MF_STRING, CmdExit, "退出");

        int command = HiddenMessageWindow.PopupMenu(
            menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NONOTIFY, _window.Handle);
        HiddenMessageWindow.DeleteMenu(menu);

        if (command <= 0)
            return;

        uint id = (uint)command;
        switch (id)
        {
            case CmdShowStatus: Command?.Invoke(TrayAction.ShowStatus, 0); break;
            case CmdShowHistory: Command?.Invoke(TrayAction.ShowHistory, 0); break;
            case CmdRestNow: Command?.Invoke(TrayAction.RestNow, 0); break;
            case CmdSkipOnce: Command?.Invoke(TrayAction.SkipOnce, 0); break;
            case CmdResume: Command?.Invoke(TrayAction.Resume, 0); break;
            case CmdSettings: Command?.Invoke(TrayAction.Settings, 0); break;
            case CmdExit: Command?.Invoke(TrayAction.Exit, 0); break;
            case CmdPauseIndefinite: Command?.Invoke(TrayAction.PauseIndefinite, 0); break;
            default:
                if (id >= CmdPauseBase)
                {
                    int index = (int)(id - CmdPauseBase);
                    if (index < presets.Length)
                        Command?.Invoke(TrayAction.Pause, presets[index]);
                }
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _window.Message -= OnWindowMessage;

        var data = new NOTIFYICONDATA
        {
            cbSize = StructSize,
            hWnd = _window.Handle,
            uID = IconId,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
        Shell_NotifyIcon(NIM_DELETE, ref data);

        foreach (IntPtr icon in _icons.Values)
            DestroyIcon(icon);
        _icons.Clear();
    }
}

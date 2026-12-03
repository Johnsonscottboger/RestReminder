using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RestReminder.Services;

/// <summary>
/// 让标准 WPF 窗口的系统标题栏使用深色模式，与深色内容区协调。
/// 只设置 DWM 属性，不用 WindowChrome 自绘标题栏 —— 保留标准的系统菜单、
/// 最小化 / 最大化 / 关闭按钮、贴边停靠与 DPI 行为。
/// 不支持该属性的系统（旧版 Windows）会静默忽略。
/// </summary>
internal static class WindowStyling
{
    // Windows 10 1903+ / Windows 11
    private const int DwmwaUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd, int attribute, ref int value, int valueSize);

    public static void UseDarkTitleBar(Window window)
    {
        window.SourceInitialized += (_, _) => Apply(window);

        // 极少数情况下 HWND 已存在（例如复用窗口），立即应用一次。
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            Apply(window);
    }

    private static void Apply(Window window)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return;

            int dark = 1;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode,
                ref dark, sizeof(int));
        }
        catch
        {
            // 深色标题栏是纯外观增强，失败不影响窗口功能
        }
    }
}

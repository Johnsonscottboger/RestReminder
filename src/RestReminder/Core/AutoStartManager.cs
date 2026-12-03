using System;
using System.IO;
using Microsoft.Win32;

namespace RestReminder.Core;

/// <summary>
/// 开机自启：HKCU\Software\Microsoft\Windows\CurrentVersion\Run。
/// 只有「稳定安装路径」才允许写入，因为 bin / obj / publish-opt 下的开发或诊断实例
/// 一旦把自启入口改成构建产物，清理解决方案后开机自启就会静默失效。
/// </summary>
public static class AutoStartManager
{
    public const string ValueName = "RestReminder";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private static readonly string[] UnstableSegments =
        ["\\bin\\", "\\obj\\", "\\publish-opt\\", "\\tests\\", "\\temp\\"];

    /// <summary>判断一个 exe 路径是否适合作为长期自启入口。</summary>
    public static bool IsStableExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        string full;
        try { full = Path.GetFullPath(path); }
        catch { return false; }

        if (!full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        string probe = full + Path.DirectorySeparatorChar;
        foreach (string segment in UnstableSegments)
            if (probe.Contains(segment, StringComparison.OrdinalIgnoreCase))
                return false;

        return true;
    }

    /// <summary>把 exe 路径包成 Run 项可执行的命令行（兼容含空格的路径）。</summary>
    public static string Quote(string path) => "\"" + path.Trim('"') + "\"";

    /// <summary>读取当前注册的自启命令；未启用返回 null。</summary>
    public static string? CurrentCommand()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            return key?.GetValue(ValueName) as string;
        }
        catch
        {
            return null;
        }
    }

    public static bool IsEnabled => CurrentCommand() is not null;

    /// <summary>
    /// 同步自启状态。enabled=false 时删除注册项；
    /// enabled=true 但当前进程位于构建/临时目录时，保留已有注册项不动，也不误删。
    /// </summary>
    public static bool Apply(bool enabled, string? processPath = null)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        processPath ??= Environment.ProcessPath;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (key is null)
                return false;

            if (!enabled)
            {
                key.DeleteValue(ValueName, false);
                return true;
            }

            if (!IsStableExecutable(processPath))
                return CurrentCommand() is not null;

            key.SetValue(ValueName, Quote(Path.GetFullPath(processPath!)));
            return true;
        }
        catch
        {
            // 无注册表权限时不影响主功能
            return false;
        }
    }
}

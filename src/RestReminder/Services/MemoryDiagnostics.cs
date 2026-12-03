using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace RestReminder.Services;

/// <summary>
/// 轻量内存诊断。刻意只用 CoreLib + 几个 P/Invoke，不引入 System.Diagnostics.Process /
/// System.Text.Json 等额外程序集，避免测量动作本身改变内存画像。
/// 由 --diag=&lt;path&gt; 触发，结果写成 JSON 供外部脚本比对。
/// </summary>
internal static class MemoryDiagnostics
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS_EX
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(
        IntPtr process, out PROCESS_MEMORY_COUNTERS_EX counters, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW")]
    private static extern IntPtr GetModuleHandle(string moduleName);

    private static bool NativeLoaded(string name) => GetModuleHandle(name) != IntPtr.Zero;

    private static bool AssemblyLoaded(string name)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (string.Equals(assembly.GetName().Name, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static double Mb(ulong bytes) => Math.Round(bytes / 1048576.0, 1);

    private static string Num(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);

    public static string Capture(bool trayIconAdded, int cachedIcons)
    {
        var counters = default(PROCESS_MEMORY_COUNTERS_EX);
        counters.cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX>();
        bool ok = GetProcessMemoryInfo(GetCurrentProcess(), out counters, counters.cb);

        long managed = GC.GetTotalMemory(false);
        long gcHeap = GC.GetGCMemoryInfo().HeapSizeBytes;

        bool gpuDriver = NativeLoaded("igc64.dll") || NativeLoaded("igd9trinity64.dll") ||
                         NativeLoaded("d3d9.dll") || NativeLoaded("wpfgfx_cor3.dll");
        bool gdiPlus = NativeLoaded("gdiplus.dll");
        bool winForms = AssemblyLoaded("System.Windows.Forms");
        bool wpf = AssemblyLoaded("PresentationFramework");

        var sb = new StringBuilder(512);
        sb.Append("{\n");
        sb.Append("  \"pid\": ").Append(Environment.ProcessId).Append(",\n");
        sb.Append("  \"workingSetMB\": ").Append(Num(ok ? Mb(counters.WorkingSetSize.ToUInt64()) : 0)).Append(",\n");
        sb.Append("  \"privateBytesMB\": ").Append(Num(ok ? Mb(counters.PrivateUsage.ToUInt64()) : 0)).Append(",\n");
        sb.Append("  \"managedHeapMB\": ").Append(Num(Mb((ulong)managed))).Append(",\n");
        sb.Append("  \"gcHeapMB\": ").Append(Num(Mb((ulong)gcHeap))).Append(",\n");
        sb.Append("  \"assemblies\": ").Append(AppDomain.CurrentDomain.GetAssemblies().Length).Append(",\n");
        sb.Append("  \"gpuDriverLoaded\": ").Append(gpuDriver ? "true" : "false").Append(",\n");
        sb.Append("  \"gdiPlusLoaded\": ").Append(gdiPlus ? "true" : "false").Append(",\n");
        sb.Append("  \"winFormsLoaded\": ").Append(winForms ? "true" : "false").Append(",\n");
        sb.Append("  \"wpfLoaded\": ").Append(wpf ? "true" : "false").Append(",\n");
        sb.Append("  \"trayIconAdded\": ").Append(trayIconAdded ? "true" : "false").Append(",\n");
        sb.Append("  \"cachedIcons\": ").Append(cachedIcons).Append("\n");
        sb.Append("}\n");
        return sb.ToString();
    }

    public static void Write(string path, bool trayIconAdded, int cachedIcons)
    {
        try
        {
            File.WriteAllText(path, Capture(trayIconAdded, cachedIcons), new UTF8Encoding(false));
        }
        catch
        {
            // 诊断失败不能影响主程序
        }
    }
}

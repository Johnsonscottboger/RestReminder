using System;
using System.Runtime.InteropServices;
using RestReminder.Core;

namespace RestReminder.Services;

/// <summary>
/// 用纯 GDI 画 32x32 托盘图标（进度环 + 状态色 + 角标）。
/// 不引用 System.Drawing / GDI+ —— 后者会额外加载 gdiplus.dll 及一整套图形栈。
/// 生成的 HICON 由 TrayController 缓存复用，退出时统一 DestroyIcon。
/// </summary>
internal static class TrayIconPainter
{
    private const int Size = 32;
    private const double Center = 15.5;

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFOHEADER info, uint usage,
        out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(
        int width, int height, uint planes, uint bitsPerPixel, byte[] bits);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO info);

    /// <param name="rgb">0x00RRGGBB 状态色</param>
    /// <param name="progress">0..1 进度环填充比例</param>
    public static IntPtr Create(uint rgb, double progress, bool badge)
    {
        byte[] pixels = new byte[Size * Size * 4];
        byte[] mask = new byte[Size * 4]; // 1bpp，每行 4 字节对齐
        Paint(pixels, mask, rgb, progress, badge);

        var info = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = Size,
            biHeight = -Size, // top-down，像素数组无需上下翻转
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0 // BI_RGB
        };

        IntPtr hdc = GetDC(IntPtr.Zero);
        IntPtr colorBitmap = CreateDIBSection(hdc, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
        ReleaseDC(IntPtr.Zero, hdc);

        if (colorBitmap == IntPtr.Zero || bits == IntPtr.Zero)
        {
            if (colorBitmap != IntPtr.Zero)
                DeleteObject(colorBitmap);
            return IntPtr.Zero;
        }

        Marshal.Copy(pixels, 0, bits, pixels.Length);
        IntPtr maskBitmap = CreateBitmap(Size, Size, 1, 1, mask);

        var iconInfo = new ICONINFO
        {
            fIcon = true,
            hbmColor = colorBitmap,
            hbmMask = maskBitmap
        };
        IntPtr icon = CreateIconIndirect(ref iconInfo);

        DeleteObject(colorBitmap);
        if (maskBitmap != IntPtr.Zero)
            DeleteObject(maskBitmap);
        return icon;
    }

    /// <summary>2x2 超采样，让 32px 小图标的圆环边缘不至于全是锯齿。</summary>
    private static void Paint(byte[] pixels, byte[] mask, uint rgb, double progress, bool badge)
    {
        byte r = (byte)((rgb >> 16) & 0xFF);
        byte g = (byte)((rgb >> 8) & 0xFF);
        byte b = (byte)(rgb & 0xFF);
        double sweep = Math.Clamp(progress, 0, 1) * 360.0;

        for (int py = 0; py < Size; py++)
        {
            for (int px = 0; px < Size; px++)
            {
                int track = 0, arc = 0, dot = 0, marker = 0;

                for (int sy = 0; sy < 2; sy++)
                {
                    for (int sx = 0; sx < 2; sx++)
                    {
                        double x = px + (sx + 0.5) / 2.0;
                        double y = py + (sy + 0.5) / 2.0;
                        double dx = x - Center;
                        double dy = y - Center;
                        double distance = Math.Sqrt(dx * dx + dy * dy);

                        if (distance is >= 10.2 and <= 13.6)
                        {
                            track++;
                            // 0° = 正上方，顺时针为正（屏幕 y 轴向下）
                            double angle = Math.Atan2(dx, -dy) * 180.0 / Math.PI;
                            if (angle < 0)
                                angle += 360;
                            if (sweep > 0 && angle <= sweep)
                                arc++;
                        }

                        if (distance <= 3.3)
                            dot++;

                        if (badge)
                        {
                            double bx = x - 25.0;
                            double by = y - 6.5;
                            if (bx * bx + by * by <= 4.4 * 4.4)
                                marker++;
                        }
                    }
                }

                double alpha = 0;
                byte pr = 0, pg = 0, pb = 0;

                if (track > 0)
                {
                    alpha = track / 4.0 * 0.45; // 未填充轨道：半透明灰蓝
                    pr = 90; pg = 105; pb = 125;
                }
                if (arc > 0)
                {
                    alpha = arc / 4.0;
                    pr = r; pg = g; pb = b;
                }
                if (dot > 0)
                {
                    alpha = dot / 4.0;
                    pr = r; pg = g; pb = b;
                }
                if (marker > 0)
                {
                    alpha = marker / 4.0;
                    pr = 239; pg = 159; pb = 39; // 橙角标：提醒中 / 会议勿扰
                }

                int offset = (py * Size + px) * 4;
                pixels[offset] = pb;
                pixels[offset + 1] = pg;
                pixels[offset + 2] = pr;
                pixels[offset + 3] = (byte)Math.Round(alpha * 255);

                // 同时写 AND mask：万一系统忽略 32bpp alpha，透明区域仍不会变成黑块。
                if (alpha < 0.5)
                    mask[py * 4 + (px >> 3)] |= (byte)(0x80 >> (px & 7));
            }
        }
    }

    internal static uint ColorOf(ReminderState state) => state switch
    {
        ReminderState.Reminding => 0xEF9F27,
        ReminderState.Resting => 0x5DCAA5,
        ReminderState.Paused => 0xB4B2A9,
        ReminderState.Locked => 0xAFA9EC,
        _ => 0x85B7EB
    };
}

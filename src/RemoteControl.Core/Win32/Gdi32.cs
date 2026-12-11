using System.Runtime.InteropServices;
using static RemoteControl.Core.Win32.Win32Types;

namespace RemoteControl.Core.Win32;

/// <summary>gdi32.dll: захват экрана и масштабирование.</summary>
public static class Gdi32
{
    private const string Dll = "gdi32.dll";

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits,
        IntPtr hSection, uint dwOffset);

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool DeleteObject(IntPtr hObject);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc,
        int nXSrc, int nYSrc, int dwRop);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc,
        int xSrc, int ySrc, int wSrc, int hSrc, int dwRop);

    [DllImport(Dll, SetLastError = true)]
    public static extern int SetStretchBltMode(IntPtr hdc, int iStretchMode);

    [DllImport(Dll, SetLastError = true)]
    public static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines, IntPtr lpvBits,
        ref BITMAPINFO lpbmi, uint usage);

    [DllImport(Dll, SetLastError = true)]
    public static extern int GetDeviceCaps(IntPtr hdc, int nIndex);

    [DllImport(Dll, SetLastError = true)]
    public static extern int GetObject(IntPtr hgdiobj, int cbBuffer, ref BITMAP lpobject);

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    public const int LOGPIXELSX = 88;
    public const int LOGPIXELSY = 90;

    [DllImport(Dll, SetLastError = true)]
    public static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);

    [DllImport(Dll, SetLastError = true)]
    public static extern IntPtr CreateDC(string? lpszDriver, string? lpszDevice, string? lpszOutput, IntPtr lpInitData);
}

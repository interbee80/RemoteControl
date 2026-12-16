using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Win32;
using static RemoteControl.Core.Win32.Win32Types;

namespace RemoteControl.Core.Video;

/// <summary>
/// Буфер кадра на основе DIB-секции: BitBlt пишет прямо в память, доступную и GDI,
/// и GDI+ (JSON-обёртка <see cref="Wrap"/> не копирует пиксели).
/// Верх-вниз (biHeight &lt; 0), 32 бита, BGRA.
/// </summary>
public sealed class FrameBuffer : IDisposable
{
    private IntPtr _bitmap;
    private IntPtr _oldBitmap;

    public FrameBuffer(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Размер буфера кадра должен быть положительным.");
        }

        Width = width;
        Height = height;

        var info = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB,
            },
            bmiColors = new uint[256],
        };

        MemoryDc = Gdi32.CreateCompatibleDC(IntPtr.Zero);
        if (MemoryDc == IntPtr.Zero)
        {
            throw new InvalidOperationException("CreateCompatibleDC не удалась.");
        }

        _bitmap = Gdi32.CreateDIBSection(MemoryDc, ref info, DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero)
        {
            Gdi32.DeleteDC(MemoryDc);
            throw new InvalidOperationException("CreateDIBSection не удалась.");
        }

        Bits = bits;
        _oldBitmap = Gdi32.SelectObject(MemoryDc, _bitmap);
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride => Width * 4;
    public int ByteLength => Stride * Height;
    public IntPtr Bits { get; }
    public IntPtr MemoryDc { get; }

    /// <summary>Обёртка GDI+ над памятью DIB. Владение памятью остаётся за буфером.</summary>
    public Bitmap Wrap() => new(Width, Height, Stride, PixelFormat.Format32bppRgb, Bits);

    /// <summary>Копирование области из другого буфера (для «предыдущего» кадра).</summary>
    public unsafe void CopyRegionFrom(FrameBuffer source, Rectangle region)
    {
        var rect = Rectangle.Intersect(new Rectangle(0, 0, Width, Height), region);
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        var sourceStride = source.Stride;
        var destinationStride = Stride;
        var sourceBase = (byte*)source.Bits;
        var destinationBase = (byte*)Bits;
        for (var row = 0; row < rect.Height; row++)
        {
            var sourceRow = sourceBase + ((rect.Top + row) * sourceStride) + (rect.Left * 4);
            var destinationRow = destinationBase + ((rect.Top + row) * destinationStride) + (rect.Left * 4);
            Buffer.MemoryCopy(sourceRow, destinationRow, destinationStride - (rect.Left * 4), rect.Width * 4);
        }
    }

    public void Clear()
    {
        unsafe
        {
            new Span<byte>((void*)Bits, ByteLength).Clear();
        }
    }

    public void Dispose()
    {
        if (_bitmap != IntPtr.Zero)
        {
            if (_oldBitmap != IntPtr.Zero)
            {
                Gdi32.SelectObject(MemoryDc, _oldBitmap);
                _oldBitmap = IntPtr.Zero;
            }

            Gdi32.DeleteObject(_bitmap);
            _bitmap = IntPtr.Zero;
        }

        if (MemoryDc != IntPtr.Zero)
        {
            Gdi32.DeleteDC(MemoryDc);
        }
    }
}

/// <summary>Захват экрана через GDI (BitBlt) с поддержкой защищённых рабочих столов.</summary>
public sealed class ScreenGrabber : IDisposable
{
    private FrameBuffer? _native;
    private FrameBuffer? _scaled;
    private bool _warnedNoDesktopAccess;
    private bool _warnedSecureDisabled;

    /// <summary>Захваченный кадр в натуральном разрешении (действителен до следующего вызова).</summary>
    public FrameBuffer? Native => _native;

    /// <summary>Кадр после масштабирования (равен <see cref="Native"/>, если масштаб 1.0).</summary>
    public FrameBuffer? Scaled => _scaled;

    /// <summary>Имя рабочего стола, с которого снят последний кадр.</summary>
    public string LastDesktopName { get; private set; } = DesktopAccess.DefaultDesktop;

    /// <summary>Последний кадр снят с защищённого рабочего стола (UAC, вход в систему).</summary>
    public bool LastWasSecureDesktop { get; private set; }

    /// <summary>
    /// Снять область экрана. Масштаб применяется через StretchBlt, курсор рисуется поверх.
    /// </summary>
    /// <param name="source">Область рабочего стола.</param>
    /// <param name="scale">Масштаб кадра.</param>
    /// <param name="drawCursor">Рисовать ли курсор в картинке.</param>
    /// <param name="geometryChanged">Геометрия изменилась — нужен новый опорный кадр.</param>
    /// <param name="error">Причина отказа.</param>
    /// <param name="allowSecureDesktop">
    /// Переключаться ли на защищённый рабочий стол (UAC, экран входа). Выключено — кадр снимается
    /// с рабочего стола пользователя, а на время UAC картинка остаётся прежней.
    /// </param>
    public bool Capture(Rectangle source, double scale, bool drawCursor, out bool geometryChanged,
        out string error, bool allowSecureDesktop = true, bool attachDesktop = true)
    {
        error = string.Empty;
        geometryChanged = false;
        var width = Math.Max(1, source.Width);
        var height = Math.Max(1, source.Height);
        var scaledWidth = Math.Max(1, (int)Math.Round(width * scale));
        var scaledHeight = Math.Max(1, (int)Math.Round(height * scale));

        if (_native is null || _native.Width != width || _native.Height != height)
        {
            _native?.Dispose();
            _native = new FrameBuffer(width, height);
            geometryChanged = true;
        }

        if (Math.Abs(scale - 1.0) < 0.001)
        {
            _scaled?.Dispose();
            _scaled = null;
        }
        else if (_scaled is null || _scaled.Width != scaledWidth || _scaled.Height != scaledHeight)
        {
            _scaled?.Dispose();
            _scaled = new FrameBuffer(scaledWidth, scaledHeight);
            geometryChanged = true;
        }

        // Вызывающий может сам держать поток на нужном рабочем столе (см. DesktopAttachedThread):
        // тогда переключать здесь нечего, и повторный SetThreadDesktop только мешает.
        using var desktop = attachDesktop && allowSecureDesktop
            ? DesktopAccess.Scope.EnterInputDesktop()
            : null;
        var input = DesktopAccess.QueryInputDesktop();
        LastDesktopName = attachDesktop
            ? desktop?.Name ?? DesktopAccess.GetThreadDesktopName()
            : input.Opened ? input.Name : DesktopAccess.GetThreadDesktopName();

        // Запрещённый защищённый стол: сообщаем честно, с какого рабочего стола снимаем кадр.
        // Картинку не подменяем — она остаётся прежней, пока UAC не закроется.
        LastWasSecureDesktop =
            allowSecureDesktop && (desktop is { IsSecure: true } || DesktopAccess.IsSecureName(LastDesktopName));

        if (!allowSecureDesktop && input.IsSecure)
        {
            LastDesktopName = input.Name;
            if (!_warnedSecureDisabled)
            {
                _warnedSecureDisabled = true;
                Log.Warn($"Защищённый рабочий стол «{input.Name}» не захватывается: " +
                         "secureDesktop выключен в настройках сервера.", nameof(ScreenGrabber));
            }

            error = "защищённый рабочий стол выключен настройкой secureDesktop";
            return false;
        }

        if (desktop is { Switched: false, IsSecure: false } &&
            !LastWasSecureDesktop &&
            !string.Equals(LastDesktopName, DesktopAccess.DefaultDesktop, StringComparison.OrdinalIgnoreCase))
        {
            if (!_warnedNoDesktopAccess)
            {
                _warnedNoDesktopAccess = true;
                Log.Warn($"Захват идёт с рабочего стола «{LastDesktopName}»: защищённый рабочий стол недоступен. " +
                         "Проверьте, что агент запущен в интерактивном сеансе от имени SYSTEM.", nameof(ScreenGrabber));
            }
        }

        var screenDc = User32.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            error = "GetDC(NULL) вернула 0 — рабочий стол недоступен.";
            return false;
        }

        try
        {
            var ok = Gdi32.BitBlt(_native.MemoryDc, 0, 0, width, height, screenDc, source.X, source.Y,
                SRCCOPY | CAPTUREBLT);
            if (!ok)
            {
                error = $"BitBlt не удалась: {Marshal.GetLastWin32Error()}";
                return false;
            }
        }
        finally
        {
            User32.ReleaseDC(IntPtr.Zero, screenDc);
        }

        if (drawCursor)
        {
            DrawCursor(_native, source);
        }

        if (_scaled is not null)
        {
            var previous = Gdi32.SetStretchBltMode(_scaled.MemoryDc, HALFTONE);
            Gdi32.SetBrushOrgEx(_scaled.MemoryDc, 0, 0, IntPtr.Zero);
            var ok = Gdi32.StretchBlt(_scaled.MemoryDc, 0, 0, _scaled.Width, _scaled.Height,
                _native.MemoryDc, 0, 0, _native.Width, _native.Height, SRCCOPY);
            Gdi32.SetStretchBltMode(_scaled.MemoryDc, previous);
            if (!ok)
            {
                error = $"StretchBlt не удалась: {Marshal.GetLastWin32Error()}";
                return false;
            }
        }

        return true;
    }

    private static void DrawCursor(FrameBuffer buffer, Rectangle source)
    {
        var info = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!User32.GetCursorInfo(ref info) || info.flags != CURSOR_SHOWING || info.hCursor == IntPtr.Zero)
        {
            return;
        }

        var x = info.ptScreenPos.X - source.X;
        var y = info.ptScreenPos.Y - source.Y;
        if (x < -64 || y < -64 || x > buffer.Width + 64 || y > buffer.Height + 64)
        {
            return;
        }

        // CopyIcon, чтобы не рисовать чужой освобождённый дескриптор.
        var icon = User32.CopyIcon(info.hCursor);
        if (icon == IntPtr.Zero)
        {
            return;
        }

        try
        {
            User32.DrawIconEx(buffer.MemoryDc, x, y, icon, 0, 0, 0, IntPtr.Zero, DI_NORMAL);
        }
        finally
        {
            User32.DestroyIcon(icon);
        }
    }

    /// <summary>Понижение глубины цвета до 16 бит (уменьшает размер JPEG при низком качестве).</summary>
    public static unsafe void PosterizeTo16Bit(FrameBuffer buffer)
    {
        var pixels = (uint*)buffer.Bits;
        var count = buffer.Width * buffer.Height;
        for (var i = 0; i < count; i++)
        {
            var value = pixels[i];
            var b = value & 0xF8;
            var g = (value >> 8) & 0xFC;
            var r = (value >> 16) & 0xF8;
            pixels[i] = 0xFF000000u | (r << 16) | (g << 8) | b;
        }
    }

    public void Dispose()
    {
        _native?.Dispose();
        _native = null;
        _scaled?.Dispose();
        _scaled = null;
    }
}

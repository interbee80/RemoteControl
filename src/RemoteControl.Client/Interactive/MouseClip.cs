using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Client.Interactive;

/// <summary>
/// Запирает курсор в области экрана, пока ввод захвачен.
/// </summary>
/// <remarks>
/// Так же ведёт себя RDP: пока управление у удалённой машины, указатель не уходит за пределы
/// картинки, и его нельзя «потерять» на локальных окнах. Курсор один на всю систему, поэтому
/// захват должен быть один на приложение — это и обеспечивает внедрение: экземпляр создаётся в
/// композиционном корне и передаётся окнам, а не берётся из статики.
/// </remarks>
public sealed class MouseClip : IMouseClip
{
    /// <summary>Запирает курсор в пределах области изображения.</summary>
    public void Clip(Image host)
    {
        if (!TryGetScreenBounds(host, out var left, out var top, out var right, out var bottom))
        {
            return;
        }

        var rect = new NativeRect { Left = left, Top = top, Right = right, Bottom = bottom };
        if (!ClipCursor(ref rect))
        {
            Log.Debug($"Курсор не заперт: код {Marshal.GetLastWin32Error()}", nameof(MouseClip));
        }
    }

    /// <summary>Освобождает курсор.</summary>
    public void Release() => ClipCursor(IntPtr.Zero);

    /// <summary>
    /// Прямоугольник изображения в экранных пикселях. Учитывает масштаб экрана: WPF живёт в
    /// логических единицах, а Win32 ждёт физические пиксели.
    /// </summary>
    private static bool TryGetScreenBounds(Image host, out int left, out int top, out int right,
        out int bottom)
    {
        left = top = right = bottom = 0;

        if (host.ActualWidth <= 0 || host.ActualHeight <= 0 || !host.IsVisible)
        {
            return false;
        }

        // Точка привязки — верхний левый угол самой картинки, а не окна.
        var origin = host.PointToScreen(new Point(0, 0));
        var scale = Scale(host);
        left = (int)Math.Round(origin.X);
        top = (int)Math.Round(origin.Y);
        right = (int)Math.Round(origin.X + host.ActualWidth * scale);
        bottom = (int)Math.Round(origin.Y + host.ActualHeight * scale);
        return right > left && bottom > top;
    }

    /// <summary>Масштаб экрана, к которому относится окно.</summary>
    private static double Scale(Visual visual)
    {
        var source = PresentationSource.FromVisual(visual);
        return source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClipCursor(ref NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClipCursor(IntPtr rect);
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Client.Extension;

/// <summary>
/// Перевод точки на экране клиента в долю области удалённого стола.
/// </summary>
/// <remarks>
/// Картинка показывается с <c>Stretch=Uniform</c>, поэтому между окном и изображением есть
/// поля: пиксель окна не равен пикселю кадра. Здесь считается реальный прямоугольник
/// нарисованного изображения, точка переводится в пиксели кадра и уже оттуда — в долю
/// 0..65535, которую понимает команда ввода.
/// </remarks>
public static class ScreenPointer
{
    /// <summary>Верхняя граница доли.</summary>
    public const int Max = 65535;

    /// <summary>
    /// Переводит точку внутри <paramref name="host"/> в долю кадра. Возвращает <c>false</c>,
    /// если точка попала на поля вокруг изображения или картинки ещё нет.
    /// </summary>
    public static bool TryMap(Image host, Point point, out ushort x, out ushort y)
    {
        x = 0;
        y = 0;

        if (host.Source is not BitmapSource source || source.PixelWidth <= 0 || source.PixelHeight <= 0)
        {
            return false;
        }

        var actualWidth = host.ActualWidth;
        var actualHeight = host.ActualHeight;
        if (actualWidth <= 0 || actualHeight <= 0)
        {
            return false;
        }

        // Uniform: изображение вписано по меньшей стороне и центрировано в области.
        var scale = Math.Min(actualWidth / source.PixelWidth, actualHeight / source.PixelHeight);
        if (scale <= 0)
        {
            return false;
        }

        var drawnWidth = source.PixelWidth * scale;
        var drawnHeight = source.PixelHeight * scale;
        var left = (actualWidth - drawnWidth) / 2;
        var top = (actualHeight - drawnHeight) / 2;

        var pixelX = (point.X - left) / scale;
        var pixelY = (point.Y - top) / scale;
        if (pixelX < 0 || pixelY < 0 || pixelX > source.PixelWidth || pixelY > source.PixelHeight)
        {
            return false;
        }

        x = ToFraction(pixelX, source.PixelWidth);
        y = ToFraction(pixelY, source.PixelHeight);
        return true;
    }

    /// <summary>Кнопка WPF → кнопка нового протокола.</summary>
    public static MouseButtonKind? ToMouseButtonKind(System.Windows.Input.MouseButton button) => button switch
    {
        System.Windows.Input.MouseButton.Left => MouseButtonKind.Left,
        System.Windows.Input.MouseButton.Right => MouseButtonKind.Right,
        System.Windows.Input.MouseButton.Middle => MouseButtonKind.Middle,
        System.Windows.Input.MouseButton.XButton1 => MouseButtonKind.XButton1,
        System.Windows.Input.MouseButton.XButton2 => MouseButtonKind.XButton2,
        _ => null,
    };

    /// <summary>Делит координату пикселя на размер кадра и растягивает до 0..65535.</summary>
    private static ushort ToFraction(double pixel, int size)
        => (ushort)Math.Clamp(Math.Round(pixel / Math.Max(1, size - 1) * Max), 0, Max);
}

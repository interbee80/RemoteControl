using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using RemoteControl.Client.Models;

namespace RemoteControl.Client.Converters;

/// <summary>
/// Состояние ПК → кисть: «неизвестно» и «проверяю» — предупреждение, «в сети» и «не отвечает» —
/// свои цвета из темы. Кисти берутся из ресурсов приложения, чтобы палитра оставалась в одном месте.
/// </summary>
[ValueConversion(typeof(ServerPresence), typeof(Brush))]
public sealed class PresenceToBrushConverter : IValueConverter
{
    /// <summary>Какая кисть соответствует состоянию.</summary>
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var presence = value is ServerPresence state ? state : ServerPresence.Unknown;
        var key = presence switch
        {
            ServerPresence.Online => "ServerOnlineBrush",
            ServerPresence.Offline => "ServerOfflineBrush",
            ServerPresence.Ping => "ServerPingBrush",
            _ => "ServerUnknownBrush",
        };

        return Application.Current?.TryFindResource(key) as Brush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException("Кисть в состояние ПК не переводится.");
}

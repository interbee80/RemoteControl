namespace RemoteControl.Core.Discovery.V2;

/// <summary>
/// Обмен «есть ли кто в сети» по UDP: широковещательный запрос и ответ на него, либо тот же
/// запрос конкретному адресу.
/// </summary>
/// <remarks>
/// Форма пакетов повторяет старую (те же поля JSON и та же метка), но типы свои: старые модели
/// помечены устаревшими и тянyт за собой протокол v1. Новое поле — <see cref="DiscoveryResponse.ServerVersion"/>:
/// клиенту нужно знать версию сервера до подключения, чтобы показать её в списке и понять,
/// стоит ли предлагать обновление.
/// <para>
/// Обмен без аутентификации и без секретов: в ответе только имя, адрес, порт, версия и
/// разрешённые способы входа. Сеанс всегда открывается по TLS отдельно.
/// </para>
/// </remarks>
public static class DiscoveryWire
{
    /// <summary>Метка протокола: защищает от обработки чужого трафика на этом порту.</summary>
    public const string Magic = "REMOTECONTROL-DISCOVERY";

    /// <summary>Версия формата пакетов обнаружения (у v2 — вторая).</summary>
    public const int Version = 2;

    /// <summary>Порт обнаружения по умолчанию.</summary>
    public const int DefaultPort = 54320;

    /// <summary>Предел размера датаграммы: защита от мусора и усиления.</summary>
    public const int MaxDatagramBytes = 1024;

    /// <summary>Сколько запросов от одного адреса обрабатывается в секунду.</summary>
    public const int RequestsPerSecondPerAddress = 5;

    /// <summary>Сколько ждём ответ, если сервер молчит.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(600);
}

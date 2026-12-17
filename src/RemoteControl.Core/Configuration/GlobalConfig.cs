namespace RemoteControl.Core.Configuration;

/// <summary>
/// Общие настройки приложения: то, что относится ко всем сеансам сразу.
/// </summary>
/// <remarks>
/// Здесь только то, что задаётся один раз и действует везде: темп проверки живучести, качество и
/// частота кадров по умолчанию, разрешено ли управление. Настройки конкретного подключения (адрес,
/// порт, пароль) живут в списке подключений и здесь не дублируются.
/// <para>
/// Значения ограничены при загрузке: испорченный или подправленный руками файл не должен превращаться
/// в «качество 900» или «пять кадров в час» — такие числа просто не пройдут в команду настройки.
/// </para>
/// </remarks>
public sealed class GlobalConfig
{
    /// <summary>Темп проверки живучести по умолчанию, секунд.</summary>
    public const int DefaultPingIntervalSeconds = 10;

    /// <summary>Качество картинки по умолчанию (JPEG).</summary>
    public const int DefaultQuality = 70;

    /// <summary>Частота кадров по умолчанию.</summary>
    public const int DefaultFps = 15;

    /// <summary>
    /// Интервал пинга в секундах: как часто клиент проверяет, что сервер жив.
    /// </summary>
    public int PingIntervalSeconds { get; set; } = DefaultPingIntervalSeconds;

    /// <summary>Качество по умолчанию: 10…95, больше — визуально без разницы, меньше — каша.</summary>
    public int DefaultQualityValue { get; set; } = DefaultQuality;

    /// <summary>Частота кадров по умолчанию: 1…60.</summary>
    public int DefaultFpsValue { get; set; } = DefaultFps;

    /// <summary>
    /// Разрешено ли управление в новых сеансах. Выключено — сеанс открывается только для просмотра.
    /// </summary>
    public bool AllowControl { get; set; } = true;

    /// <summary>Приводит значения в допустимые пределы и возвращает список того, что было исправлено.</summary>
    public IReadOnlyList<string> Normalize()
    {
        var fixedValues = new List<string>();

        var ping = Math.Clamp(PingIntervalSeconds, 1, 300);
        if (ping != PingIntervalSeconds)
        {
            fixedValues.Add($"интервал пинга {PingIntervalSeconds} → {ping}");
            PingIntervalSeconds = ping;
        }

        var quality = Math.Clamp(DefaultQualityValue, 10, 95);
        if (quality != DefaultQualityValue)
        {
            fixedValues.Add($"качество {DefaultQualityValue} → {quality}");
            DefaultQualityValue = quality;
        }

        var fps = Math.Clamp(DefaultFpsValue, 1, 60);
        if (fps != DefaultFpsValue)
        {
            fixedValues.Add($"частота кадров {DefaultFpsValue} → {fps}");
            DefaultFpsValue = fps;
        }

        return fixedValues;
    }
}

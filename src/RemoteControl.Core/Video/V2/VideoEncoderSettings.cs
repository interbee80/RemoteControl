namespace RemoteControl.Core.Video.V2;

/// <summary>
/// Настройки кодирования кадров для протокола v2: качество, тайл детекции изменений,
/// передача только изменившихся областей, период опорного кадра и глубина цвета.
/// </summary>
/// <remarks>
/// Значения приходят из настройки передачи (<c>ConfigSet</c>/<c>ConfigState</c>) — здесь они
/// уже приведены к допустимым, поэтому кодировщик не перепроверяет их диапазоны.
/// </remarks>
public sealed class VideoEncoderSettings
{
    /// <summary>Настройки по умолчанию: JPEG 70, тайл 64, только изменения, опорный кадр раз в 3 с.</summary>
    public static VideoEncoderSettings Default => new();

    /// <summary>Качество JPEG (10…95).</summary>
    public int JpegQuality { get; init; } = 70;

    /// <summary>Сторона тайла детекции изменений (32, 64 или 128).</summary>
    public int TileSize { get; init; } = 64;

    /// <summary>Передавать только изменившиеся области.</summary>
    public bool OnlyChangedRegions { get; init; } = true;

    /// <summary>Период принудительного опорного кадра, мс; 0 — только по запросу и смене геометрии.</summary>
    public int KeyFrameIntervalMs { get; init; } = 3000;

    /// <summary>Предел числа прямоугольников в кадре: больше — дешевле отправить кадр целиком.</summary>
    public int MaxChangedRects { get; init; } = 48;

    /// <summary>Глубина цвета: 32 (полная) или 16 (экономия трафика).</summary>
    public int ColorBits { get; init; } = 32;

    public override string ToString()
        => $"JPEG {JpegQuality}, тайл {TileSize}, " +
           (OnlyChangedRegions ? "только изменения" : "полный кадр") +
           $", опорный кадр {KeyFrameIntervalMs} мс, {ColorBits} бита";
}

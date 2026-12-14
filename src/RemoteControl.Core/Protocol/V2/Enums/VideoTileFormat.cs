namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>Формат данных тайла видео.</summary>
public enum VideoTileFormat : ushort
{
    /// <summary>Не определён — тайл отбрасывается.</summary>
    Unknown = 0,

    /// <summary>JPEG: так кодируются прямоугольники изменившихся областей.</summary>
    Jpeg = 1,

    /// <summary>PNG: зарезервировано под кодирование без потерь (текст, интерфейс).</summary>
    Png = 2,
}

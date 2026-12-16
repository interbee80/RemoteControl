namespace RemoteControl.Core.Protocol.V2.Enums;

/// <summary>Флаги начала кадра видео.</summary>
[Flags]
public enum VideoFrameFlags : ushort
{
    None = 0,

    /// <summary>Полный кадр: клиент очищает буфер перед наложением тайлов.</summary>
    KeyFrame = 1,

    /// <summary>Первым делом пришла новая геометрия (<c>VideoScreenInfo</c>).</summary>
    GeometryChanged = 2,

    /// <summary>Курсор нарисован внутри изображения (не используется, пока курсор передаётся отдельно).</summary>
    CursorBaked = 4,
}

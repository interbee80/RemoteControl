using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Начало кадра видео (<see cref="Enums.CommandType.VideoFrameBegin"/>, сервер → клиент).
/// Данные: <c>[u32 frameId][u16 флаги][u16 geometryId][u32 tileCount][u32 totalBytes]</c>.
/// </summary>
/// <remarks>
/// Кадр — это начало плюс <see cref="VideoFrameTileCommand"/> по числу <see cref="TileCount"/>.
/// Клиент рисует тайлы сразу, а «кадр собран» понимает по счётчику; если пришло новое начало
/// с другим <c>frameId</c>, остаток старого кадра считается брошенным. Отдельного «конца
/// кадра» поэтому нет.
/// </remarks>
public sealed class VideoFrameBeginCommand : BaseCommandData
{
    /// <summary>Разумный предел числа тайлов в кадре — защита от мусора в счётчике.</summary>
    public const int MaxTiles = 4096;

    private static readonly PropertyInfo?[] Fields =
    [
        typeof(VideoFrameBeginCommand).GetProperty(nameof(FrameId)),
        typeof(VideoFrameBeginCommand).GetProperty(nameof(Flags)),
        typeof(VideoFrameBeginCommand).GetProperty(nameof(GeometryId)),
        typeof(VideoFrameBeginCommand).GetProperty(nameof(TileCount)),
        typeof(VideoFrameBeginCommand).GetProperty(nameof(TotalBytes)),
    ];

    /// <summary>Для разбора: поля заполняет база.</summary>
    private VideoFrameBeginCommand()
    {
    }

    public VideoFrameBeginCommand(int frameId, VideoFrameFlags flags, int geometryId, int tileCount,
        int totalBytes)
    {
        FrameId = frameId;
        Flags = flags;
        GeometryId = (ushort)geometryId;
        TileCount = tileCount;
        TotalBytes = totalBytes;
        ThrowIfInvalid();
    }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.VideoFrameBegin;

    /// <summary>Номер кадра, монотонно растёт.</summary>
    public int FrameId { get; private set; }

    /// <summary>Флаги кадра: опорный, сменилась геометрия.</summary>
    public VideoFrameFlags Flags { get; private set; }

    /// <summary>Поколение геометрии, к которому относится кадр.</summary>
    public ushort GeometryId { get; private set; }

    /// <summary>Сколько тайлов будет в этом кадре.</summary>
    public int TileCount { get; private set; }

    /// <summary>Сколько байт данных во всём кадре (для метрик и оценки отставания).</summary>
    public int TotalBytes { get; private set; }

    /// <summary>Полный кадр — клиент очищает буфер перед наложением тайлов.</summary>
    public bool IsKeyFrame => (Flags & VideoFrameFlags.KeyFrame) != 0;

    /// <inheritdoc />
    protected override PropertyInfo?[]? Schema => Fields;

    /// <inheritdoc />
    protected override string? Validate()
    {
        if (FrameId < 0)
        {
            return "номер кадра не может быть отрицательным";
        }

        if (TileCount is < 0 or > MaxTiles)
        {
            return $"число тайлов должно быть в пределах 0…{MaxTiles}, получено {TileCount}";
        }

        if (TotalBytes < 0)
        {
            return "объём кадра не может быть отрицательным";
        }

        return null;
    }

    public override string ToString()
        => $"кадр {FrameId}: тайлов {TileCount}, {TotalBytes} байт, геометрия {GeometryId}" +
           (IsKeyFrame ? ", опорный" : string.Empty);
}

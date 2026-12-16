using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Video.V2;

/// <summary>
/// Готовый к отправке кадр видео: начало кадра и его тайлы — ровно те команды, что пойдут
/// на провод, без промежуточной упаковки.
/// </summary>
public sealed class EncodedFrame
{
    /// <param name="begin">Начало кадра.</param>
    /// <param name="tiles">Тайлы кадра в порядке отправки.</param>
    public EncodedFrame(VideoFrameBeginCommand begin, IReadOnlyList<VideoFrameTileCommand> tiles)
    {
        Begin = begin ?? throw new ArgumentNullException(nameof(begin));
        Tiles = tiles ?? throw new ArgumentNullException(nameof(tiles));
    }

    /// <summary>Начало кадра: номер, флаги, геометрия, число тайлов, объём.</summary>
    public VideoFrameBeginCommand Begin { get; }

    /// <summary>Тайлы кадра.</summary>
    public IReadOnlyList<VideoFrameTileCommand> Tiles { get; }

    /// <summary>Полный кадр: клиент очищает буфер перед наложением.</summary>
    public bool IsKeyFrame => Begin.IsKeyFrame;

    /// <summary>Геометрия сменилась — клиенту нужно новое описание экрана.</summary>
    public bool GeometryChanged => (Begin.Flags & VideoFrameFlags.GeometryChanged) != 0;

    /// <summary>Объём данных кадра.</summary>
    public int TotalBytes => Begin.TotalBytes;

    public override string ToString()
        => $"кадр {Begin.FrameId}: тайлов {Tiles.Count}, {TotalBytes} байт" +
           (IsKeyFrame ? ", опорный" : string.Empty);
}

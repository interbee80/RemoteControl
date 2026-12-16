using RemoteControl.Core.Protocol.V2.Extensions;
using RemoteControl.Core.Protocol.V2.Interfaces;

namespace RemoteControl.Core.Video.V2;

/// <summary>
/// Отправка закодированного кадра по привязанному соединению видео: сначала
/// <c>VideoFrameBegin</c>, затем тайлы в том порядке, в котором они закодированы.
/// </summary>
/// <remarks>
/// Порядок обязателен: клиент по началу кадра узнаёт, сколько тайлов ждать, а по новому
/// началу с другим номером — что остаток предыдущего кадра брошен. Поэтому кадр целиком
/// отправляется прежде, чем начнётся следующий.
/// </remarks>
public static class VideoFrameSender
{
    /// <summary>Отправляет кадр целиком.</summary>
    public static async Task SendAsync(IProtocol protocol, EncodedFrame frame,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        ArgumentNullException.ThrowIfNull(frame);

        await protocol.Send(frame.Begin, cancellationToken).ConfigureAwait(false);
        foreach (var tile in frame.Tiles)
        {
            await protocol.Send(tile, cancellationToken).ConfigureAwait(false);
        }
    }
}

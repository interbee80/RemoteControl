using System.Buffers.Binary;
using RemoteControl.Core.Diagnostics;

#pragma warning disable CS0618 // legacy-код v1 законно ссылается на собственные типы

// === Протокол RemoteControl v1 — LEGACY (obsolete) ========================================
// Заморожен: раскладки кадров и пакетов менять нельзя, пока обмен идёт через него.
// Новый протокол — src\RemoteControl.Core\Protocol\V2, описание — docs\PROTOCOL.md.
// ==========================================================================================
namespace RemoteControl.Core.Protocol.V1;

/// <summary>Один кадр протокола.</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class RcMessage
{
    public RcMessage(MessageType type, byte[] payload, FrameFlags flags = FrameFlags.None)
    {
        Type = type;
        Payload = payload;
        Flags = flags;
    }

    public MessageType Type { get; }
    public byte[] Payload { get; }
    public FrameFlags Flags { get; }

    public T? Deserialize<T>() => RcJson.Deserialize<T>(Payload);

    public override string ToString() => $"{Type} ({Payload.Length} байт)";
}

/// <summary>
/// Кадрирование поверх любого Stream (NetworkStream поверх SslStream).
/// Заголовок 8 байт: версия, флаги, тип (LE16), длина (LE32).
/// </summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class MessageChannel
{
    public const int HeaderSize = 8;

    /// <summary>Максимальный payload: с запасом под JPEG-кадр 4K при высоком качестве.</summary>
    public const int MaxPayloadBytes = 64 * 1024 * 1024;

    private readonly Stream _stream;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    // Заголовки отправки и приёма — РАЗНЫЕ буферы. Общий буфер ломал кадрирование:
    // приём читает заголовок в несколько await-ов, а отправка (видео каждые десятки
    // миллисекунд, плюс ввод) в это время перезаписывала тот же массив. Обе стороны
    // начинали видеть мусор вместо кадра («Неподдерживаемая версия протокола: 54»,
    // «'0xEB' is an invalid start of a value»), и канал рассыпался под нагрузкой.
    private readonly byte[] _sendHeader = new byte[HeaderSize];
    private readonly byte[] _receiveHeader = new byte[HeaderSize];

    private int _disposed;

    public MessageChannel(Stream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }

    public Stream BaseStream => _stream;

    /// <summary>Последнее время приёма данных (для watchdog бездействия).</summary>
    public DateTime LastReceiveUtc { get; private set; } = DateTime.UtcNow;

    public async ValueTask SendAsync(MessageType type, ReadOnlyMemory<byte> payload, FrameFlags flags,
        CancellationToken cancellationToken)
    {
        if (payload.Length > MaxPayloadBytes)
        {
            throw new RcProtocolException(
                $"Payload {payload.Length} байт превышает предел {MaxPayloadBytes}.");
        }

        _sendHeader[0] = RcJson.ProtocolVersion;
        _sendHeader[1] = (byte)flags;
        BinaryPrimitives.WriteUInt16LittleEndian(_sendHeader.AsSpan(2), (ushort)type);
        BinaryPrimitives.WriteInt32LittleEndian(_sendHeader.AsSpan(4), payload.Length);

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(_sendHeader, cancellationToken).ConfigureAwait(false);
            if (payload.Length > 0)
            {
                await _stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            }

            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public ValueTask SendJsonAsync<T>(MessageType type, T value, CancellationToken cancellationToken)
        => SendAsync(type, RcJson.Serialize(value), FrameFlags.None, cancellationToken);

    public ValueTask SendEmptyAsync(MessageType type, CancellationToken cancellationToken)
        => SendAsync(type, ReadOnlyMemory<byte>.Empty, FrameFlags.None, cancellationToken);

    /// <summary>Читает один кадр. Возвращает null при чистом закрытии потока.</summary>
    public async ValueTask<RcMessage?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var headerRead = await ReadExactlyOrEofAsync(_receiveHeader, cancellationToken).ConfigureAwait(false);
        if (!headerRead)
        {
            return null;
        }

        var version = _receiveHeader[0];
        if (version != RcJson.ProtocolVersion)
        {
            throw new RcProtocolException($"Неподдерживаемая версия протокола: {version}.");
        }

        var flags = (FrameFlags)_receiveHeader[1];
        var type = (MessageType)BinaryPrimitives.ReadUInt16LittleEndian(_receiveHeader.AsSpan(2));
        var length = BinaryPrimitives.ReadInt32LittleEndian(_receiveHeader.AsSpan(4));

        if (length < 0 || length > MaxPayloadBytes)
        {
            throw new RcProtocolException($"Некорректная длина кадра: {length}.");
        }

        byte[] payload;
        if (length == 0)
        {
            payload = [];
        }
        else
        {
            payload = new byte[length];
            if (!await ReadExactlyOrEofAsync(payload, cancellationToken).ConfigureAwait(false))
            {
                throw new RcProtocolException("Обрыв соединения внутри кадра.");
            }
        }

        LastReceiveUtc = DateTime.UtcNow;
        return new RcMessage(type, payload, flags);
    }

    private async ValueTask<bool> ReadExactlyOrEofAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await _stream.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                if (offset == 0)
                {
                    return false;
                }

                throw new RcProtocolException("Обрыв соединения внутри кадра.");
            }

            offset += read;
        }

        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug($"Ошибка закрытия потока: {ex.Message}", nameof(MessageChannel));
        }

        _sendLock.Dispose();
    }
}

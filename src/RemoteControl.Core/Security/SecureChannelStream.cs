using System.Buffers.Binary;

namespace RemoteControl.Core.Security;

/// <summary>
/// Поток поверх защищённого канала: то, что видят протокол и его команды.
/// </summary>
/// <remarks>
/// Встраивается вместо обычного сетевого потока — протокол об этом ничего не знает: он по-прежнему
/// пишет и читает байты, а шифрование, метки и проверка порядка кадров происходят здесь.
/// <para>
/// Кадр канала: 4 байта длины (старший байт первым) и зашифрованный блок с меткой. Длина ограничена
/// <see cref="MaxFrameBytes"/>, поэтому чужая программа не заставит выделить произвольный буфер.
/// Каждая запись бьётся на блоки — так же, как это делает TLS.
/// </para>
/// <para>
/// Поток создаётся только вместе с готовой сессией канала: рукопожатие выполняется до него, поэтому
/// «отправить команду до обмена ключами» физически невозможно — нечем шифровать.
/// </para>
/// </remarks>
public sealed class SecureChannelStream : Stream
{
    /// <summary>Предел одного кадра канала.</summary>
    public const int MaxFrameBytes = 64 * 1024;

    /// <summary>Сколько открытых байт кладём в один кадр, оставляя место метке.</summary>
    private const int MaxPlaintextBytes = MaxFrameBytes - 256;

    private readonly Stream _inner;

    private readonly SecureChannelSession _session;

    private readonly byte[] _lengthBuffer = new byte[4];

    private byte[] _receiveBuffer = [];

    private int _receiveOffset;

    private int _receiveCount;

    public SecureChannelStream(Stream inner, SecureChannelSession session)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => true;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Канал привязан к секрету: собеседник подтвердил знание ключа.</summary>
    public bool IsAuthenticated => _session.IsAuthenticated;

    /// <summary>Отпечаток сессии — для журнала, чтобы сверять стороны глазами.</summary>
    public string Fingerprint => _session.Fingerprint;

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count)
        => Write(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            var chunk = buffer.Length > MaxPlaintextBytes ? buffer[..MaxPlaintextBytes] : buffer;
            buffer = buffer[chunk.Length..];

            var sealedFrame = _session.Seal(chunk);
            BinaryPrimitives.WriteInt32BigEndian(_lengthBuffer, sealedFrame.Length);
            _inner.Write(_lengthBuffer);
            _inner.Write(sealedFrame);
        }

        _inner.Flush();
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count)
        => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        if (_receiveOffset < _receiveCount)
        {
            return CopyFromReceiveBuffer(buffer);
        }

        if (!TryReadFrame())
        {
            return 0;
        }

        return CopyFromReceiveBuffer(buffer);
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        if (_receiveOffset < _receiveCount)
        {
            return CopyFromReceiveBuffer(buffer.Span);
        }

        if (!await TryReadFrameAsync(cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        return CopyFromReceiveBuffer(buffer.Span);
    }

    /// <inheritdoc />
    public override void Flush() => _inner.Flush();

    /// <inheritdoc />
    public override Task FlushAsync(CancellationToken cancellationToken)
        => _inner.FlushAsync(cancellationToken);

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
            _session.Dispose();
        }

        base.Dispose(disposing);
    }

    private int CopyFromReceiveBuffer(Span<byte> buffer)
    {
        var available = _receiveCount - _receiveOffset;
        var take = Math.Min(available, buffer.Length);
        _receiveBuffer.AsSpan(_receiveOffset, take).CopyTo(buffer);
        _receiveOffset += take;
        return take;
    }

    private bool TryReadFrame()
    {
        if (_inner.Read(_lengthBuffer, 0, 4) < 4)
        {
            return false;
        }

        return ReadPayload();
    }

    private async ValueTask<bool> TryReadFrameAsync(CancellationToken cancellationToken)
    {
        var read = await _inner.ReadAsync(_lengthBuffer, cancellationToken).ConfigureAwait(false);
        if (read < 4 && !await FillLengthAsync(read, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var length = BinaryPrimitives.ReadInt32BigEndian(_lengthBuffer);
        var sealedFrame = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var got = await _inner.ReadAsync(sealedFrame.AsMemory(offset), cancellationToken)
                .ConfigureAwait(false);
            if (got <= 0)
            {
                return false;
            }

            offset += got;
        }

        return AcceptSealed(sealedFrame);
    }

    private async ValueTask<bool> FillLengthAsync(int alreadyRead, CancellationToken cancellationToken)
    {
        var offset = alreadyRead;
        while (offset < 4)
        {
            var got = await _inner.ReadAsync(_lengthBuffer.AsMemory(offset), cancellationToken)
                .ConfigureAwait(false);
            if (got <= 0)
            {
                return false;
            }

            offset += got;
        }

        return true;
    }

    private bool ReadPayload()
    {
        var length = BinaryPrimitives.ReadInt32BigEndian(_lengthBuffer);
        var sealedFrame = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var got = _inner.Read(sealedFrame, offset, length - offset);
            if (got <= 0)
            {
                return false;
            }

            offset += got;
        }

        return AcceptSealed(sealedFrame);
    }

    private bool AcceptSealed(byte[] sealedFrame)
    {
        if (sealedFrame.Length is <= 0 or > MaxFrameBytes)
        {
            throw new InvalidDataException($"Недопустимый кадр канала: {sealedFrame.Length} байт.");
        }

        if (!_session.TryOpen(sealedFrame, out var plaintext))
        {
            throw new InvalidDataException(
                "Кадр канала не принят: подмена, чужой ключ или нарушенный порядок кадров.");
        }

        _receiveBuffer = plaintext;
        _receiveOffset = 0;
        _receiveCount = plaintext.Length;
        return true;
    }
}

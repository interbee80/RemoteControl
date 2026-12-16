using System.Buffers;

namespace RemoteControl.Core.Util;

/// <summary>
/// Растущий буфер на арендованной памяти: собираем кадр протокола без лишних копий,
/// затем отправляем одним куском и возвращаем массив в пул.
/// </summary>
public sealed class PooledBufferWriter : IDisposable
{
    private byte[] _buffer;
    private int _length;

    public PooledBufferWriter(int initialCapacity = 64 * 1024, int maxCapacity = 64 * 1024 * 1024)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1024, initialCapacity));
        MaxCapacity = maxCapacity;
    }

    public int MaxCapacity { get; }

    public int Length => _length;

    public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _length);

    public Span<byte> GetSpan(int sizeHint)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(_length);
    }

    public void Advance(int count)
    {
        if (count < 0 || _length + count > _buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        _length += count;
    }

    public void WriteByte(byte value)
    {
        EnsureCapacity(1);
        _buffer[_length++] = value;
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        EnsureCapacity(data.Length);
        data.CopyTo(_buffer.AsSpan(_length));
        _length += data.Length;
    }

    public void WriteInt32(int value)
    {
        EnsureCapacity(4);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_length), value);
        _length += 4;
    }

    public void WriteUInt16(ushort value)
    {
        EnsureCapacity(2);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_length), value);
        _length += 2;
    }

    public void WriteDouble(double value)
    {
        EnsureCapacity(8);
        System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(_buffer.AsSpan(_length), value);
        _length += 8;
    }

    public void WriteInt64(long value)
    {
        EnsureCapacity(8);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(_buffer.AsSpan(_length), value);
        _length += 8;
    }

    public void Reset() => _length = 0;

    private void EnsureCapacity(int sizeHint)
    {
        if (_length + sizeHint <= _buffer.Length)
        {
            return;
        }

        var required = _length + sizeHint;
        if (required > MaxCapacity)
        {
            throw new InvalidOperationException($"Кадр превышает предел {MaxCapacity} байт.");
        }

        var next = Math.Min(MaxCapacity, Math.Max(required, _buffer.Length * 2));
        var rented = ArrayPool<byte>.Shared.Rent(next);
        _buffer.AsSpan(0, _length).CopyTo(rented);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = rented;
    }

    public void Dispose()
    {
        if (_buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
        }

        _length = 0;
    }
}

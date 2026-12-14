using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;

namespace RemoteControl.Core.Protocol.V2.Commands;

/// <summary>
/// Сборка данных команды по правилам кодека v2 (docs\PROTOCOL.md §7):
/// little-endian, без выравнивания, строки — UTF-8 с префиксом длины u32,
/// массивы байтов — с префиксом u32.
/// </summary>
public sealed class CommandWriter
{
    private readonly ArrayBufferWriter<byte> _buffer = new(64);

    public void WriteByte(byte value)
    {
        var span = _buffer.GetSpan(1);
        span[0] = value;
        _buffer.Advance(1);
    }

    public void WriteUInt16(ushort value)
    {
        var span = _buffer.GetSpan(sizeof(ushort));
        BinaryPrimitives.WriteUInt16LittleEndian(span, value);
        _buffer.Advance(sizeof(ushort));
    }

    public void WriteUInt32(uint value)
    {
        var span = _buffer.GetSpan(sizeof(uint));
        BinaryPrimitives.WriteUInt32LittleEndian(span, value);
        _buffer.Advance(sizeof(uint));
    }

    public void WriteBytes(ReadOnlySpan<byte> value)
    {
        WriteUInt32((uint)value.Length);
        if (value.Length == 0)
        {
            return;
        }

        var span = _buffer.GetSpan(value.Length);
        value.CopyTo(span);
        _buffer.Advance(value.Length);
    }

    /// <summary>
    /// Пишет байты как есть, без префикса длины. Нужно там, где длина блока уже задана
    /// снаружи (например, поля настройки передают её отдельным байтом).
    /// </summary>
    public void WriteBytesRaw(ReadOnlySpan<byte> value)
    {
        if (value.Length == 0)
        {
            return;
        }

        var span = _buffer.GetSpan(value.Length);
        value.CopyTo(span);
        _buffer.Advance(value.Length);
    }

    public void WriteString(string? value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        WriteBytes(bytes);
    }

    public byte[] ToArray() => _buffer.WrittenSpan.ToArray();
}

/// <summary>
/// Разбор данных команды. Все чтения возвращают <c>false</c> вместо исключений: данные
/// пришли из сети, и «не разобралось» — штатная ситуация, а не авария.
/// </summary>
public ref struct CommandReader
{
    /// <summary>Предел на одно поле (строка или массив): защита от длины, пришедшей из сети.</summary>
    public const int MaxFieldBytes = 1024 * 1024;

    private readonly ReadOnlySpan<byte> _data;
    private int _offset;

    public CommandReader(ReadOnlySpan<byte> data)
    {
        _data = data;
        _offset = 0;
    }

    public int Remaining => _data.Length - _offset;

    public bool IsAtEnd => _offset >= _data.Length;

    public bool TryReadByte(out byte value)
    {
        if (Remaining < 1)
        {
            value = 0;
            return false;
        }

        value = _data[_offset];
        _offset++;
        return true;
    }

    public bool TryReadUInt32(out uint value)
    {
        if (Remaining < sizeof(uint))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt32LittleEndian(_data[_offset..]);
        _offset += sizeof(uint);
        return true;
    }

    public bool TryReadUInt16(out ushort value)
    {
        if (Remaining < sizeof(ushort))
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt16LittleEndian(_data[_offset..]);
        _offset += sizeof(ushort);
        return true;
    }

    /// <summary>Читает ровно столько байт, сколько указано (для полей с длиной от писателя).</summary>
    public bool TryReadRaw(int length, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (length < 0 || length > Remaining)
        {
            return false;
        }

        value = _data.Slice(_offset, length);
        _offset += length;
        return true;
    }

    public bool TryReadBytes(out ReadOnlySpan<byte> value)
    {
        value = default;
        if (!TryReadUInt32(out var length))
        {
            return false;
        }

        if (length > MaxFieldBytes || length > (uint)Remaining)
        {
            return false;
        }

        value = _data.Slice(_offset, (int)length);
        _offset += (int)length;
        return true;
    }

    public bool TryReadString(out string value)
    {
        value = string.Empty;
        if (!TryReadBytes(out var bytes))
        {
            return false;
        }

        if (!Utf8.IsValid(bytes))
        {
            return false;
        }

        value = Encoding.UTF8.GetString(bytes);
        return true;
    }

    /// <summary>Пропускает хвост данных: неизвестные поля в конце — расширение, а не ошибка.</summary>
    public void SkipRemaining() => _offset = _data.Length;
}

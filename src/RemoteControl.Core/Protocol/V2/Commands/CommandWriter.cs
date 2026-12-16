using System.Buffers;
using System.Buffers.Binary;
using System.Text;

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

    /// <summary>Пишет знаковое 32-битное значение (i32): координаты виртуального стола бывают
    /// отрицательными, если монитор стоит слева или выше основного.</summary>
    public void WriteInt32(int value)
    {
        var span = _buffer.GetSpan(sizeof(int));
        BinaryPrimitives.WriteInt32LittleEndian(span, value);
        _buffer.Advance(sizeof(int));
    }

    public void WriteUInt32(uint value)
    {
        var span = _buffer.GetSpan(sizeof(uint));
        BinaryPrimitives.WriteUInt32LittleEndian(span, value);
        _buffer.Advance(sizeof(uint));
    }

    public void WriteDouble(double value)
    {
        var span = _buffer.GetSpan(sizeof(double));
        BinaryPrimitives.WriteDoubleLittleEndian(span, value);
        _buffer.Advance(sizeof(double));
    }

    public void WriteBytes(ReadOnlySpan<byte> value)
    {
        WriteUInt32((uint)value.Length);
        WriteBytesRaw(value);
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

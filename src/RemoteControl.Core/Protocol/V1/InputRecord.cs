using System.Buffers.Binary;
using RemoteControl.Core.Util;

#pragma warning disable CS0618 // legacy-код v1 законно ссылается на собственные типы

// === Протокол RemoteControl v1 — LEGACY (obsolete) ========================================
// Заморожен: раскладки кадров и пакетов менять нельзя, пока обмен идёт через него.
// Новый протокол — src\RemoteControl.Core\Protocol\V2, описание — docs\PROTOCOL.md.
// ==========================================================================================
namespace RemoteControl.Core.Protocol.V1;

/// <summary>Вид события ввода. Все события — фиксированные записи по 16 байт.</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public enum InputKind : byte
{
    None = 0,
    MouseMove = 1,
    MouseButton = 2,
    MouseWheel = 3,
    MouseHWheel = 4,
    KeyDown = 5,
    KeyUp = 6,
}

[Flags]
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public enum InputFlags : byte
{
    None = 0,

    /// <summary>Клавиша расширенная (стрелки, Insert/Delete/Home/End/PgUp/PgDn, правый Ctrl/Alt, Win).</summary>
    Extended = 0x01,

    /// <summary>Кнопка мыши нажата (для MouseButton).</summary>
    ButtonDown = 0x02,

    /// <summary>Событие получено низкоуровневым хуком клиента (не из UI-фреймворка).</summary>
    FromHook = 0x04,

    /// <summary>Системная комбинация (Alt/Ctrl/Win) — нужно подавить локально.</summary>
    SystemKey = 0x08,

    /// <summary>Прокрутка колеса выполняется построчно (иначе — страницами).</summary>
    WheelLines = 0x10,
}

/// <summary>
/// Одна запись ввода. Координаты мыши нормализованы в 0..65535 относительно
/// прямоугольника текущего кадра, поэтому устойчивы к смене разрешения и масштаба.
/// </summary>
public readonly struct InputRecord
{
    public const int SizeBytes = 16;

    public InputRecord(InputKind kind, InputFlags flags, ushort x, ushort y, short data1, ushort scanCode,
        ushort textChar, int timestampMs)
    {
        Kind = kind;
        Flags = flags;
        X = x;
        Y = y;
        Data1 = data1;
        ScanCode = scanCode;
        TextChar = textChar;
        TimestampMs = timestampMs;
    }

    public InputKind Kind { get; }
    public InputFlags Flags { get; }
    public ushort X { get; }
    public ushort Y { get; }
    public short Data1 { get; }
    public ushort ScanCode { get; }
    public ushort TextChar { get; }
    public int TimestampMs { get; }

    public bool IsButtonDown => (Flags & InputFlags.ButtonDown) != 0;

    public static InputRecord MouseMove(ushort x, ushort y, int timestampMs)
        => new(InputKind.MouseMove, InputFlags.None, x, y, 0, 0, 0, timestampMs);

    public static InputRecord MouseButton(int button, bool down, ushort x, ushort y, int timestampMs)
        => new(InputKind.MouseButton, down ? InputFlags.ButtonDown : InputFlags.None, x, y, (short)button, 0, 0,
            timestampMs);

    public static InputRecord MouseWheel(short delta, bool horizontal, ushort x, ushort y, int timestampMs)
        => new(horizontal ? InputKind.MouseHWheel : InputKind.MouseWheel, InputFlags.WheelLines, x, y, delta, 0, 0,
            timestampMs);

    public static InputRecord Key(InputKind kind, ushort virtualKey, ushort scanCode, bool extended, bool systemKey,
        int timestampMs)
    {
        var flags = InputFlags.None;
        if (extended)
        {
            flags |= InputFlags.Extended;
        }

        if (systemKey)
        {
            flags |= InputFlags.SystemKey;
        }

        return new InputRecord(kind, flags, 0, 0, (short)virtualKey, scanCode, 0, timestampMs);
    }

    public static InputRecord Text(ushort utf16Char, int timestampMs)
        => new(InputKind.KeyDown, InputFlags.None, 0, 0, 0, 0, utf16Char, timestampMs);
}

/// <summary>Кодирование и разбор пакета событий ввода (без выделения памяти на запись).</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public static class InputPacket
{
    public static void Encode(PooledBufferWriter writer, ReadOnlySpan<InputRecord> records)
    {
        writer.WriteInt32(records.Length * InputRecord.SizeBytes);
        foreach (var record in records)
        {
            Write(writer, in record);
        }
    }

    public static void Write(PooledBufferWriter writer, in InputRecord record)
    {
        Span<byte> buffer = stackalloc byte[InputRecord.SizeBytes];
        buffer[0] = (byte)record.Kind;
        buffer[1] = (byte)record.Flags;
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[2..], record.X);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[4..], record.Y);
        BinaryPrimitives.WriteInt16LittleEndian(buffer[6..], record.Data1);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[8..], record.ScanCode);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer[10..], record.TextChar);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[12..], record.TimestampMs);
        writer.Write(buffer);
    }

    /// <summary>Разбирает пакет в список записей. Возвращает количество разобранных записей.</summary>
    public static int Decode(ReadOnlySpan<byte> payload, List<InputRecord> destination, int maxRecords = 4096)
    {
        if (payload.Length < 4)
        {
            return 0;
        }

        var declared = BinaryPrimitives.ReadInt32LittleEndian(payload);
        var bodyEnd = 4 + Math.Min(declared, Math.Min(payload.Length - 4, maxRecords * InputRecord.SizeBytes));
        var offset = 4;
        var count = 0;
        while (offset + InputRecord.SizeBytes <= bodyEnd)
        {
            var slice = payload[offset..];
            var record = new InputRecord(
                (InputKind)slice[0],
                (InputFlags)slice[1],
                BinaryPrimitives.ReadUInt16LittleEndian(slice[2..]),
                BinaryPrimitives.ReadUInt16LittleEndian(slice[4..]),
                BinaryPrimitives.ReadInt16LittleEndian(slice[6..]),
                BinaryPrimitives.ReadUInt16LittleEndian(slice[8..]),
                BinaryPrimitives.ReadUInt16LittleEndian(slice[10..]),
                BinaryPrimitives.ReadInt32LittleEndian(slice[12..]));
            destination.Add(record);
            offset += InputRecord.SizeBytes;
            count++;
        }

        return count;
    }
}

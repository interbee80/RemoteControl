using System.Buffers.Binary;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands;

/// <summary>
/// Формат команды на проводе — жёсткий и минимальный, 6 байт заголовка:
/// <code>
///  0  u16  тип команды (CommandType, little-endian)
///  2  u32  длина данных (little-endian, без учёта заголовка)
///  6  ...  данные
/// </code>
/// </summary>
/// <remarks>
/// Никаких магии, флагов и версий в заголовке нет: заголовок должен быть настолько
/// простым, чтобы его нельзя было разобрать неправильно, а версия и возможности
/// согласуются командами выше уровнем. Длина — u32, а не u16: кадр видео с областями
/// изменения легко перерастает 64 КиБ, а дробить одну команду на части ради экономии
/// двух байт заголовка — источник ошибок сборки.
/// </remarks>
public static class CommandFraming
{
    /// <summary>Размер заголовка команды: u16 тип + u32 длина.</summary>
    public const int HeaderSize = 6;

    /// <summary>Смещение поля «тип команды» в заголовке.</summary>
    public const int TypeOffset = 0;

    /// <summary>Смещение поля «длина данных» в заголовке.</summary>
    public const int LengthOffset = 2;

    /// <summary>
    /// Предел длины данных команды. Ограничение защитное: длина приходит из сети, и без
    /// него ошибка или чужой протокол на этом порту заставят выделить гигабайты памяти.
    /// </summary>
    public const int MaxDataLength = 16 * 1024 * 1024;

    /// <summary>Записывает заголовок команды в буфер.</summary>
    /// <param name="destination">Буфер длиной не менее <see cref="HeaderSize"/>.</param>
    /// <param name="type">Тип команды.</param>
    /// <param name="length">Длина данных, которая будет передана после заголовка.</param>
    public static void WriteHeader(Span<byte> destination, CommandType type, int length)
    {
        if (destination.Length < HeaderSize)
        {
            throw new ArgumentException($"Буфер заголовка меньше {HeaderSize} байт.", nameof(destination));
        }

        if (length < 0 || length > MaxDataLength)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length,
                $"Длина данных команды должна быть в пределах 0…{MaxDataLength}.");
        }

        BinaryPrimitives.WriteUInt16LittleEndian(destination[TypeOffset..], (ushort)type);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[LengthOffset..], (uint)length);
    }

    /// <summary>
    /// Разбирает заголовок команды. Неизвестный тип — это не ошибка: решение принимает
    /// вызывающий. Ошибкой считается только длина сверх <see cref="MaxDataLength"/> —
    /// по такому заголовку продолжать разбор потока нельзя.
    /// </summary>
    public static bool TryReadHeader(ReadOnlySpan<byte> header, out CommandType type, out int length)
    {
        type = CommandType.Unknown;
        length = 0;
        if (header.Length < HeaderSize)
        {
            return false;
        }

        var rawLength = BinaryPrimitives.ReadUInt32LittleEndian(header[LengthOffset..]);
        if (rawLength > MaxDataLength)
        {
            return false;
        }

        type = (CommandType)BinaryPrimitives.ReadUInt16LittleEndian(header[TypeOffset..]);
        length = (int)rawLength;
        return true;
    }
}

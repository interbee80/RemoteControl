using RemoteControl.Core.Metrics;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Настройка передачи данных (<see cref="Enums.CommandType.ConfigSet"/>, клиент → сервер).
/// Данные: <c>[u8 число полей]{[u16 идентификатор][u8 длина][значение]}…</c>.
/// </summary>
/// <remarks>
/// Отправляются только заданные поля: сервер применит их и не тронет остальные. Именно
/// поэтому клиент может поменять одну частоту курсора, не пересылая весь набор, и не
/// рискует затереть настройку, о которой не знает.
/// </remarks>
public sealed class ConfigSetCommand : BaseCommandData
{
    /// <param name="changes">Изменяемые поля; незаданные (<c>null</c>) не отправляются.</param>
    public ConfigSetCommand(TransferConfig changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        Changes = changes;
    }

    /// <summary>Изменяемые поля.</summary>
    public TransferConfig Changes { get; }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.ConfigSet;

    /// <inheritdoc />
    public override byte[] GenerateData()
    {
        var writer = new CommandWriter();
        Changes.WriteFields(writer);
        return writer.ToArray();
    }

    /// <summary>
    /// Разбирает настройку, пришедшую из сети. Неизвестные поля и значения неподходящей
    /// длины пропускаются и попадают в <paramref name="ignored"/>: обмен не ломается, а
    /// сторона узнаёт, что часть настройки до неё не дошла.
    /// </summary>
    /// <summary>
    /// Разбирает данные команды. Неудачный разбор учитывается в метриках как «не разобрана»:
    /// иначе кривые данные терялись бы молча.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> data, out ConfigSetCommand? command, out string? error,
        List<ConfigRejection>? ignored = null)
    {
        if (TryDecodeCore(data, out command, out error, ignored))
        {
            return true;
        }

        RemoteControlMetrics.RecordCommand(Enums.CommandType.ConfigSet, CommandFlow.Failed, data.Length);
        return false;
    }

    private static bool TryDecodeCore(ReadOnlySpan<byte> data, out ConfigSetCommand? command, out string? error,
        List<ConfigRejection>? ignored)
    {
        command = null;
        error = null;

        var reader = new CommandReader(data);
        if (!TransferConfig.TryReadFields(reader, out var changes, ignored))
        {
            error = "данные настройки передачи не разобраны";
            return false;
        }

        // Хвост после известных полей — расширение новой версией, а не ошибка.
        reader.SkipRemaining();
        command = new ConfigSetCommand(changes);
        return true;
    }

    public override string ToString() => $"настройка передачи: {Changes}";
}

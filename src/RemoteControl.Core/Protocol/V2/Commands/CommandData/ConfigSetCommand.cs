using System.Reflection;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Настройка передачи данных (<see cref="Enums.CommandType.ConfigSet"/>, клиент → сервер).
/// Данные: <c>[u8 число полей]{[u16 идентификатор][u8 длина][значение]}…</c>.
/// </summary>
/// <remarks>
/// Отправляются только заданные поля: сервер применит их и не тронет остальные. Именно
/// поэтому клиент может поменять одну частоту курсора, не пересылая весь набор, и не
/// рискует затереть настройку, о которой не знает. Поля, которые не удалось разобрать,
/// остаются в <see cref="Ignored"/> — сторона узнаёт, что часть настройки не доехала.
/// </remarks>
public sealed class ConfigSetCommand : BaseCommandData
{
    /// <summary>Для разбора: поля заполняет <see cref="TryReadFields"/>.</summary>
    private ConfigSetCommand()
    {
    }

    /// <param name="changes">Изменяемые поля; незаданные (<c>null</c>) не отправляются.</param>
    public ConfigSetCommand(TransferConfig changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        Changes = changes;
    }

    /// <summary>Изменяемые поля.</summary>
    public TransferConfig Changes { get; private set; } = new();

    /// <summary>Поля, которые не удалось разобрать (неизвестный идентификатор, неверная длина).</summary>
    public List<ConfigRejection> Ignored { get; } = [];

    /// <inheritdoc />
    /// <summary>Раскладка зависит от содержимого — поля описываются вручную.</summary>
    protected override PropertyInfo?[]? Schema => null;

    public override CommandType CommandType => Enums.CommandType.ConfigSet;

    /// <inheritdoc />
    public override byte[] GenerateData()
    {
        var writer = new CommandWriter();
        Changes.WriteFields(writer);
        return writer.ToArray();
    }

    /// <inheritdoc />
    protected override bool TryReadFields(ref CommandReader reader, out string? error)
    {
        error = null;
        Ignored.Clear();

        if (!TransferConfig.TryReadFields(ref reader, out var changes, Ignored))
        {
            error = "данные настройки передачи не разобраны";
            return false;
        }

        Changes = changes;
        reader.SkipRemaining();
        return true;
    }

    public override string ToString() => $"настройка передачи: {Changes}";
}

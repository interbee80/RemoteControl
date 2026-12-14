using RemoteControl.Core.Metrics;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Действующая настройка передачи данных (<see cref="Enums.CommandType.ConfigState"/>,
/// сервер → клиент). Данные: <c>[u8 число полей]{[u16 идентификатор][u8 длина][значение]}…
/// [u8 число отказов]{[u16 идентификатор][u16 причина]}…</c>.
/// </summary>
/// <remarks>
/// Одна команда служит и ответом на <see cref="ConfigSetCommand"/>, и сообщением о том, что
/// сервер поменял настройку сам. В наборе всегда все действующие поля: клиенту не нужно
/// догадываться, что именно применилось после ограничений сервера, а отказы объясняют,
/// какие значения пришли не в том виде.
/// </remarks>
public sealed class ConfigStateCommand : BaseCommandData
{
    /// <param name="values">Действующие значения — полный набор.</param>
    /// <param name="rejected">Что не принято как есть (неизвестное поле, значение вне пределов).</param>
    public ConfigStateCommand(TransferConfig values, IReadOnlyList<ConfigRejection>? rejected = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        Values = values;
        Rejected = rejected ?? [];
    }

    /// <summary>Действующие значения настройки.</summary>
    public TransferConfig Values { get; }

    /// <summary>Поля, которые не применены как присланы.</summary>
    public IReadOnlyList<ConfigRejection> Rejected { get; }

    /// <inheritdoc />
    public override CommandType CommandType => Enums.CommandType.ConfigState;

    /// <inheritdoc />
    public override byte[] GenerateData()
    {
        var writer = new CommandWriter();
        Values.WriteFields(writer);

        var count = Math.Min(Rejected.Count, byte.MaxValue);
        writer.WriteByte((byte)count);
        for (var i = 0; i < count; i++)
        {
            writer.WriteUInt16((ushort)Rejected[i].Field);
            writer.WriteUInt16((ushort)Rejected[i].Reason);
        }

        return writer.ToArray();
    }

    /// <summary>Разбирает действующую настройку, пришедшую из сети.</summary>
    /// <summary>
    /// Разбирает данные команды. Неудачный разбор учитывается в метриках как «не разобрана»:
    /// иначе кривые данные терялись бы молча.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> data, out ConfigStateCommand? command, out string? error)
    {
        if (TryDecodeCore(data, out command, out error))
        {
            return true;
        }

        RemoteControlMetrics.RecordCommand(Enums.CommandType.ConfigState, CommandFlow.Failed, data.Length);
        return false;
    }

    private static bool TryDecodeCore(ReadOnlySpan<byte> data, out ConfigStateCommand? command, out string? error)
    {
        command = null;
        error = null;

        var reader = new CommandReader(data);
        var ignored = new List<ConfigRejection>();
        if (!TransferConfig.TryReadFields(reader, out var values, ignored))
        {
            error = "данные настройки передачи не разобраны";
            return false;
        }

        if (!reader.TryReadByte(out var rejectedCount))
        {
            error = "в данных настройки нет числа отказов";
            return false;
        }

        var rejected = new List<ConfigRejection>(rejectedCount);
        for (var i = 0; i < rejectedCount; i++)
        {
            if (!reader.TryReadUInt16(out var rawField) || !reader.TryReadUInt16(out var rawReason))
            {
                error = "список отказов обрезан";
                return false;
            }

            rejected.Add(new ConfigRejection((TransferConfigField)rawField, (ConfigRejectReason)rawReason));
        }

        // Неизвестные поля сервера тоже считаем отказом: клиенту полезно знать, что его
        // настройка сюда не доехала.
        rejected.AddRange(ignored);

        reader.SkipRemaining();
        command = new ConfigStateCommand(values, rejected);
        return true;
    }

    public override string ToString() => Rejected.Count == 0
        ? $"настройка передачи: {Values}"
        : $"настройка передачи: {Values} (не принято: {string.Join(", ", Rejected)})";
}

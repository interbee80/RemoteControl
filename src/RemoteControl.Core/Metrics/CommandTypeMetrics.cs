using System.Text;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Metrics;

/// <summary>
/// Метрики одного типа команды — удобное представление счётчиков, разложенных по типу
/// и судьбе. Собирается из <see cref="MetricsSnapshot"/>.
/// </summary>
public readonly record struct CommandTypeMetrics(
    CommandType CommandType,
    long SentCommands,
    long SentBytes,
    long ReceivedCommands,
    long ReceivedBytes,
    long DroppedCommands,
    long FailedCommands,
    int MaxBytes,
    DateTime? LastSentUtc,
    DateTime? LastReceivedUtc)
{
    /// <summary>Сколько всего команд этого типа прошло через метрику.</summary>
    public long TotalCommands => SentCommands + ReceivedCommands + DroppedCommands + FailedCommands;

    /// <summary>Сколько всего байт данных этого типа.</summary>
    public long TotalBytes => SentBytes + ReceivedBytes;

    public override string ToString()
    {
        var builder = new StringBuilder(96);
        builder.Append(CommandType);
        builder.Append(": отправлено ").Append(SentCommands).Append(" (").Append(SentBytes).Append(" Б)");
        builder.Append(", принято ").Append(ReceivedCommands).Append(" (").Append(ReceivedBytes).Append(" Б)");

        if (DroppedCommands > 0)
        {
            builder.Append(", отброшено ").Append(DroppedCommands);
        }

        if (FailedCommands > 0)
        {
            builder.Append(", ошибок ").Append(FailedCommands);
        }

        if (MaxBytes > 0)
        {
            builder.Append(", максимум ").Append(MaxBytes).Append(" Б");
        }

        return builder.ToString();
    }
}

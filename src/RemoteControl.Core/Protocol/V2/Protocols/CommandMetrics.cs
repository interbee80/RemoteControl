using System.Collections.Concurrent;
using System.Text;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Protocols;

/// <summary>
/// Метрики по одному типу команды: сколько отправлено, принято, отброшено и не разобрано.
/// </summary>
/// <param name="CommandType">Тип команды.</param>
/// <param name="SentCommands">Сколько команд отправлено.</param>
/// <param name="SentBytes">Сколько байт данных отправлено (без заголовков команд).</param>
/// <param name="ReceivedCommands">Сколько команд принято.</param>
/// <param name="ReceivedBytes">Сколько байт данных принято.</param>
/// <param name="DroppedCommands">Сколько команд отброшено правилом сеанса.</param>
/// <param name="FailedCommands">Сколько команд не разобрано.</param>
/// <param name="MaxBytes">Наибольший размер данных команды этого типа.</param>
/// <param name="LastSentUtc">Когда последний раз отправлена (UTC).</param>
/// <param name="LastReceivedUtc">Когда последний раз принята (UTC).</param>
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

/// <summary>
/// Счётчики по типам команд для одного соединения: сколько чего отправлено, принято,
/// отброшено и не разобрано, плюс наибольший размер и время последней команды.
/// </summary>
/// <remarks>
/// Зачем по типам, а не одной цифрой: когда «сеанс тормозит», нужно знать, что именно
/// растёт — кадры видео, пакеты ввода или служебные команды. Считать по типу почти
/// бесплатно (одна запись в словарь на команду), а отвечает на главный вопрос диагностики.
/// Экземпляр общий для транспорта и правила входа: отброшенные команды попадают в те же
/// счётчики, что и отправленные, поэтому по одному типу видно всю его судьбу.
/// </remarks>
public sealed class CommandMetrics
{
    private readonly ConcurrentDictionary<CommandType, Counters> _byType = new();

    private long _sentCommands;
    private long _sentBytes;
    private long _receivedCommands;
    private long _receivedBytes;
    private long _droppedCommands;
    private long _failedCommands;

    /// <summary>Учитывает команду.</summary>
    /// <param name="type">Тип команды.</param>
    /// <param name="flow">Судьба команды.</param>
    /// <param name="bytes">Размер данных команды без заголовка.</param>
    public void Add(CommandType type, CommandFlow flow, int bytes)
    {
        var size = Math.Max(0, bytes);

        switch (flow)
        {
            case CommandFlow.Sent:
                Interlocked.Increment(ref _sentCommands);
                Interlocked.Add(ref _sentBytes, size);
                break;

            case CommandFlow.Received:
                Interlocked.Increment(ref _receivedCommands);
                Interlocked.Add(ref _receivedBytes, size);
                break;

            case CommandFlow.Dropped:
                Interlocked.Increment(ref _droppedCommands);
                break;

            default:
                Interlocked.Increment(ref _failedCommands);
                break;
        }

        var counters = _byType.GetOrAdd(type, static _ => new Counters());
        counters.Add(flow, size);
    }

    public long SentCommands => Interlocked.Read(ref _sentCommands);

    public long SentBytes => Interlocked.Read(ref _sentBytes);

    public long ReceivedCommands => Interlocked.Read(ref _receivedCommands);

    public long ReceivedBytes => Interlocked.Read(ref _receivedBytes);

    public long DroppedCommands => Interlocked.Read(ref _droppedCommands);

    public long FailedCommands => Interlocked.Read(ref _failedCommands);

    /// <summary>Сколько всего команд прошло через метрику.</summary>
    public long TotalCommands => SentCommands + ReceivedCommands + DroppedCommands + FailedCommands;

    /// <summary>Метрики одного типа команды (нули, если такой тип не встречался).</summary>
    public CommandTypeMetrics For(CommandType type)
        => _byType.TryGetValue(type, out var counters)
            ? counters.ToMetrics(type)
            : new CommandTypeMetrics(type, 0, 0, 0, 0, 0, 0, 0, null, null);

    /// <summary>Снимок всех типов, по которым что-то происходило, по возрастанию типа.</summary>
    public IReadOnlyList<CommandTypeMetrics> Snapshot()
        => _byType
            .Select(pair => pair.Value.ToMetrics(pair.Key))
            .OrderBy(metrics => (ushort)metrics.CommandType)
            .ToList();

    /// <summary>Одна строка на тип команды — для журнала при закрытии соединения.</summary>
    public string Describe()
    {
        var snapshot = Snapshot();
        if (snapshot.Count == 0)
        {
            return "обмен не состоялся: команд не было";
        }

        var builder = new StringBuilder(256);
        builder.Append("всего команд ").Append(TotalCommands)
            .Append(", отправлено ").Append(SentCommands).Append(" (").Append(SentBytes).Append(" Б)")
            .Append(", принято ").Append(ReceivedCommands).Append(" (").Append(ReceivedBytes).Append(" Б)");

        if (DroppedCommands > 0)
        {
            builder.Append(", отброшено ").Append(DroppedCommands);
        }

        if (FailedCommands > 0)
        {
            builder.Append(", ошибок ").Append(FailedCommands);
        }

        foreach (var metrics in snapshot)
        {
            builder.Append(Environment.NewLine).Append("    ").Append(metrics);
        }

        return builder.ToString();
    }

    /// <summary>Обнуляет счётчики (например, при переоткрытии соединения тем же объектом).</summary>
    public void Reset()
    {
        _byType.Clear();
        Interlocked.Exchange(ref _sentCommands, 0);
        Interlocked.Exchange(ref _sentBytes, 0);
        Interlocked.Exchange(ref _receivedCommands, 0);
        Interlocked.Exchange(ref _receivedBytes, 0);
        Interlocked.Exchange(ref _droppedCommands, 0);
        Interlocked.Exchange(ref _failedCommands, 0);
    }

    /// <summary>Счётчики одного типа. Живут долго, читаются редко — отдельным объектом.</summary>
    private sealed class Counters
    {
        private long _sentCommands;
        private long _sentBytes;
        private long _receivedCommands;
        private long _receivedBytes;
        private long _droppedCommands;
        private long _failedCommands;
        private int _maxBytes;
        private long _lastSentTicks;
        private long _lastReceivedTicks;

        public void Add(CommandFlow flow, int bytes)
        {
            switch (flow)
            {
                case CommandFlow.Sent:
                    Interlocked.Increment(ref _sentCommands);
                    Interlocked.Add(ref _sentBytes, bytes);
                    Volatile.Write(ref _lastSentTicks, DateTime.UtcNow.Ticks);
                    break;

                case CommandFlow.Received:
                    Interlocked.Increment(ref _receivedCommands);
                    Interlocked.Add(ref _receivedBytes, bytes);
                    Volatile.Write(ref _lastReceivedTicks, DateTime.UtcNow.Ticks);
                    break;

                case CommandFlow.Dropped:
                    Interlocked.Increment(ref _droppedCommands);
                    break;

                default:
                    Interlocked.Increment(ref _failedCommands);
                    break;
            }

            UpdateMax(bytes);
        }

        private void UpdateMax(int bytes)
        {
            int current;
            while ((current = Volatile.Read(ref _maxBytes)) < bytes &&
                   Interlocked.CompareExchange(ref _maxBytes, bytes, current) != current)
            {
                // повторяем, пока кто-то другой не поставил больше
            }
        }

        public CommandTypeMetrics ToMetrics(CommandType type) => new(
            type,
            Interlocked.Read(ref _sentCommands),
            Interlocked.Read(ref _sentBytes),
            Interlocked.Read(ref _receivedCommands),
            Interlocked.Read(ref _receivedBytes),
            Interlocked.Read(ref _droppedCommands),
            Interlocked.Read(ref _failedCommands),
            Volatile.Read(ref _maxBytes),
            ToTime(Volatile.Read(ref _lastSentTicks)),
            ToTime(Volatile.Read(ref _lastReceivedTicks)));

        private static DateTime? ToTime(long ticks) => ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
    }
}

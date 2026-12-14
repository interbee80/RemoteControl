using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Metrics;

/// <summary>
/// Снимок метрик внутри процесса: слушает <see cref="Meter"/> приложения и складывает
/// измерения по инструменту и набору тегов.
/// </summary>
/// <remarks>
/// Нужен для журнала и самотестов. Внешней оснастке (dotnet-counters, OpenTelemetry,
/// экспортёры) этот класс не требуется: она читает те же инструменты сама.
/// <para>
/// Слушатель подключается к уже опубликованным инструментам и получает только те
/// измерения, которые случились после <see cref="Start"/>. Поэтому снимок на всё
/// приложение поднимается один раз при старте (см. журнал при закрытии соединений).
/// </para>
/// </remarks>
public sealed class MetricsSnapshot : IDisposable
{
    private readonly MeterListener _listener;
    private readonly ConcurrentDictionary<MeasurementKey, Accumulator> _aggregates = new();
    private int _disposed;

    private MetricsSnapshot(string meterName)
    {
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (string.Equals(instrument.Meter.Name, meterName, StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };

        _listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            Add(instrument, tags, measurement));
        _listener.SetMeasurementEventCallback<int>((instrument, measurement, tags, _) =>
            Add(instrument, tags, measurement));
        _listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            Add(instrument, tags, measurement));
        _listener.Start();
    }

    /// <summary>Начинает слушать Meter приложения (по имени).</summary>
    public static MetricsSnapshot Start(string meterName = RemoteControlMetrics.MeterName)
        => new(meterName);

    /// <summary>Сколько всего команд зафиксировано (можно сузить по типу и судьбе).</summary>
    public long Commands(CommandType? type = null, CommandFlow? flow = null)
        => SumWhere(RemoteControlMetrics.InstrumentCommands, type, flow);

    /// <summary>Сколько всего байт данных команд (можно сузить по типу и судьбе).</summary>
    public long CommandBytes(CommandType? type = null, CommandFlow? flow = null)
        => SumWhere(RemoteControlMetrics.InstrumentCommandBytes, type, flow);

    /// <summary>Сумма измерений инструмента по всем тегам (для активных соединений — текущее значение).</summary>
    public long Total(string instrument)
    {
        var total = 0L;
        foreach (var (key, accumulator) in _aggregates)
        {
            if (string.Equals(key.Instrument, instrument, StringComparison.Ordinal))
            {
                total += (long)Math.Round(accumulator.Sum);
            }
        }

        return total;
    }

    /// <summary>Снимок по типам команд: отправлено, принято, отброшено и не разобрано.</summary>
    public IReadOnlyList<CommandTypeMetrics> CommandSummary()
    {
        var byType = new Dictionary<CommandType, Accumulators>();

        foreach (var (key, accumulator) in _aggregates)
        {
            if (!IsCommandInstrument(key.Instrument) ||
                !TryParseTags(key.Tags, out var typeName, out var flowName) ||
                !RemoteControlMetrics.TryParseCommandName(typeName, out var type) ||
                !RemoteControlMetrics.TryParseFlowName(flowName, out var flow))
            {
                continue;
            }

            if (!byType.TryGetValue(type, out var target))
            {
                target = new Accumulators();
                byType[type] = target;
            }

            switch (key.Instrument)
            {
                case RemoteControlMetrics.InstrumentCommands:
                    target.Commands[(int)flow] += accumulator.Count;
                    target.LastUtc[(int)flow] = accumulator.LastUtc;
                    break;

                case RemoteControlMetrics.InstrumentCommandBytes:
                    target.Bytes[(int)flow] += (long)Math.Round(accumulator.Sum);
                    break;

                default:
                    target.MaxBytes = Math.Max(target.MaxBytes, accumulator.Max);
                    break;
            }
        }

        var result = new List<CommandTypeMetrics>(byType.Count);
        foreach (var (type, counters) in byType)
        {
            result.Add(new CommandTypeMetrics(
                type,
                counters.Commands[(int)CommandFlow.Sent],
                counters.Bytes[(int)CommandFlow.Sent],
                counters.Commands[(int)CommandFlow.Received],
                counters.Bytes[(int)CommandFlow.Received],
                counters.Commands[(int)CommandFlow.Dropped],
                counters.Commands[(int)CommandFlow.Failed],
                counters.MaxBytes,
                counters.LastUtc[(int)CommandFlow.Sent],
                counters.LastUtc[(int)CommandFlow.Received]));
        }

        result.Sort((left, right) => ((ushort)left.CommandType).CompareTo((ushort)right.CommandType));
        return result;
    }

    /// <summary>Строки «инструмент {теги} = количество (сумма)» — для журнала.</summary>
    public string Describe()
    {
        if (_aggregates.IsEmpty)
        {
            return "измерений не было";
        }

        var builder = new StringBuilder(256);
        foreach (var (key, accumulator) in _aggregates
                     .OrderBy(pair => pair.Key.Instrument, StringComparer.Ordinal)
                     .ThenBy(pair => pair.Key.Tags, StringComparer.Ordinal))
        {
            builder.Append(key.Instrument);

            if (key.Tags.Length > 0)
            {
                builder.Append('{').Append(key.Tags).Append('}');
            }

            builder.Append(" = ").Append(accumulator.Count);

            if (Math.Abs(accumulator.Sum) > 0.0001)
            {
                builder.Append(" (").Append(Math.Round(accumulator.Sum, 3)).Append(')');
            }

            builder.Append(Environment.NewLine);
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>Обнуляет накопленное.</summary>
    public void Reset() => _aggregates.Clear();

    private long SumWhere(string instrument, CommandType? type, CommandFlow? flow)
    {
        var total = 0L;
        foreach (var (key, accumulator) in _aggregates)
        {
            if (!string.Equals(key.Instrument, instrument, StringComparison.Ordinal))
            {
                continue;
            }

            if (type is not null || flow is not null)
            {
                if (!TryParseTags(key.Tags, out var typeName, out var flowName))
                {
                    continue;
                }

                if (type is not null &&
                    (!RemoteControlMetrics.TryParseCommandName(typeName, out var actualType) || actualType != type))
                {
                    continue;
                }

                if (flow is not null &&
                    (!RemoteControlMetrics.TryParseFlowName(flowName, out var actualFlow) || actualFlow != flow))
                {
                    continue;
                }
            }

            // У счётчика команд важна сама величина измерения (каждая команда — это 1),
            // у счётчика байт — сумма измерений.
            total += string.Equals(instrument, RemoteControlMetrics.InstrumentCommands, StringComparison.Ordinal)
                ? accumulator.Count
                : (long)Math.Round(accumulator.Sum);
        }

        return total;
    }

    private static bool IsCommandInstrument(string instrument)
        => instrument is RemoteControlMetrics.InstrumentCommands
            or RemoteControlMetrics.InstrumentCommandBytes
            or RemoteControlMetrics.InstrumentCommandSize;

    /// <summary>Достаёт из нормализованных тегов тип команды и её судьбу.</summary>
    private static bool TryParseTags(string tags, out string typeName, out string flowName)
    {
        typeName = string.Empty;
        flowName = string.Empty;

        var start = 0;
        while (start < tags.Length)
        {
            var end = tags.IndexOf(',', start);
            var part = end < 0 ? tags[start..] : tags[start..end];
            var equals = part.IndexOf('=');
            if (equals > 0)
            {
                var key = part[..equals];
                var value = part[(equals + 1)..];
                if (string.Equals(key, RemoteControlMetrics.CommandTypeTag, StringComparison.Ordinal))
                {
                    typeName = value;
                }
                else if (string.Equals(key, RemoteControlMetrics.CommandFlowTag, StringComparison.Ordinal))
                {
                    flowName = value;
                }
            }

            if (end < 0)
            {
                break;
            }

            start = end + 1;
        }

        return typeName.Length > 0 && flowName.Length > 0;
    }

    private void Add<T>(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags, T measurement)
        where T : struct
    {
        var key = new MeasurementKey(instrument.Name, NormalizeTags(tags));
        var accumulator = _aggregates.GetOrAdd(key, static _ => new Accumulator());

        var value = measurement switch
        {
            long asLong => asLong,
            int asInt => asInt,
            double asDouble => asDouble,
            _ => 0.0,
        };

        lock (accumulator)
        {
            accumulator.Count++;
            accumulator.Sum += value;
            accumulator.Max = Math.Max(accumulator.Max, (int)Math.Min(value, int.MaxValue));
            accumulator.LastUtc = DateTime.UtcNow;
        }
    }

    private static string NormalizeTags(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (tags.Length == 0)
        {
            return string.Empty;
        }

        var parts = new string[tags.Length];
        for (var i = 0; i < tags.Length; i++)
        {
            parts[i] = tags[i].Key + "=" + (tags[i].Value?.ToString() ?? string.Empty);
        }

        Array.Sort(parts, StringComparer.Ordinal);
        return string.Join(',', parts);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _listener.Dispose();
    }

    private readonly record struct MeasurementKey(string Instrument, string Tags);

    private sealed class Accumulator
    {
        public long Count;
        public double Sum;
        public int Max;
        public DateTime LastUtc;
    }

    private sealed class Accumulators
    {
        public readonly long[] Commands = new long[4];
        public readonly long[] Bytes = new long[4];
        public readonly DateTime?[] LastUtc = new DateTime?[4];
        public int MaxBytes;
    }
}

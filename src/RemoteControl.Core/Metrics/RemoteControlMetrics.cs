using System.Diagnostics;
using System.Diagnostics.Metrics;
using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Metrics;

/// <summary>
/// Единая точка метрик приложения на <see cref="System.Diagnostics.Metrics"/>: один
/// <see cref="Meter"/> и инструменты по подсистемам.
/// </summary>
/// <remarks>
/// Метрики лежат в корне Core, а не внутри протокола: измеряется не только обмен. Сюда же
/// добавляются видео, звук, ввод, проверки входа — по мере появления.
/// <para>
/// Инструменты стандартные, поэтому значения видны любой внешней оснастке
/// (dotnet-counters, OpenTelemetry, экспортёры) без нашего участия. Внутри процесса снимок
/// для журнала и самотестов собирает <see cref="MetricsSnapshot"/>.
/// </para>
/// </remarks>
public static class RemoteControlMetrics
{
    /// <summary>Имя Meter: по нему подключаются слушатели.</summary>
    public const string MeterName = "RemoteControl";

    /// <summary>Тег «тип команды».</summary>
    public const string CommandTypeTag = "command.type";

    /// <summary>Тег «судьба команды»: sent, received, dropped, failed.</summary>
    public const string CommandFlowTag = "flow";

    /// <summary>Тег «причина закрытия»: normal, error.</summary>
    public const string CloseReasonTag = "reason";

    public const string InstrumentCommands = "remotecontrol.commands";
    public const string InstrumentCommandBytes = "remotecontrol.command.bytes";
    public const string InstrumentCommandSize = "remotecontrol.command.size";
    public const string InstrumentConnectionsActive = "remotecontrol.connections.active";
    public const string InstrumentConnectionsClosed = "remotecontrol.connections.closed";
    public const string InstrumentConnectionDuration = "remotecontrol.connection.duration";

    private static readonly string AssemblyVersion =
        typeof(RemoteControlMetrics).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private static readonly Dictionary<CommandType, string> CommandNames = BuildCommandNames();

    private static readonly Meter SdkMeter = new(MeterName, AssemblyVersion);

    /// <summary>Сколько команд прошло — по типу и судьбе.</summary>
    public static readonly Counter<long> Commands = SdkMeter.CreateCounter<long>(
        InstrumentCommands, "{command}", "Команды обмена по типу и судьбе");

    /// <summary>Сколько байт данных команд прошло — по типу и судьбе (без заголовков).</summary>
    public static readonly Counter<long> CommandBytes = SdkMeter.CreateCounter<long>(
        InstrumentCommandBytes, "By", "Данные команд без заголовков");

    /// <summary>Размер данных команды — распределение по типам.</summary>
    public static readonly Histogram<int> CommandSize = SdkMeter.CreateHistogram<int>(
        InstrumentCommandSize, "By", "Размер данных команды");

    /// <summary>Сколько соединений открыто прямо сейчас.</summary>
    public static readonly UpDownCounter<long> ConnectionsActive = SdkMeter.CreateUpDownCounter<long>(
        InstrumentConnectionsActive, "{connection}", "Активные соединения");

    /// <summary>Сколько соединений закрылось — по причине.</summary>
    public static readonly Counter<long> ConnectionsClosed = SdkMeter.CreateCounter<long>(
        InstrumentConnectionsClosed, "{connection}", "Закрытые соединения");

    /// <summary>Сколько жило соединение, в секундах.</summary>
    public static readonly Histogram<double> ConnectionDuration = SdkMeter.CreateHistogram<double>(
        InstrumentConnectionDuration, "s", "Время жизни соединения");

    /// <summary>Meter приложения — для слушателей, которым нужен сам Meter.</summary>
    public static Meter Meter => SdkMeter;

    /// <summary>Версия сборки, с которой создан Meter.</summary>
    public static string Version => AssemblyVersion;

    /// <summary>
    /// Учитывает команду: количество, объём данных и размер (по типу команды и её судьбе).
    /// </summary>
    public static void RecordCommand(CommandType type, CommandFlow flow, int bytes)
    {
        var size = Math.Max(0, bytes);
        var tags = new TagList
        {
            { CommandTypeTag, CommandName(type) },
            { CommandFlowTag, FlowName(flow) },
        };

        Commands.Add(1, tags);
        CommandBytes.Add(size, tags);
        CommandSize.Record(size, in tags);
    }

    /// <summary>Соединение открыто.</summary>
    public static void RecordConnectionOpened() => ConnectionsActive.Add(1);

    /// <summary>Соединение закрыто: причина и время жизни.</summary>
    public static void RecordConnectionClosed(bool withError, double seconds)
    {
        ConnectionsActive.Add(-1);

        var reason = new KeyValuePair<string, object?>(CloseReasonTag, withError ? "error" : "normal");
        ConnectionsClosed.Add(1, reason);
        ConnectionDuration.Record(Math.Max(0, seconds), reason);
    }

    /// <summary>Имя типа команды для тегов: имя из перечисления или <c>0x0100</c>.</summary>
    public static string CommandName(CommandType type)
        => CommandNames.TryGetValue(type, out var name) ? name : $"0x{(ushort)type:X4}";

    /// <summary>Обратное преобразование имени тега в тип команды.</summary>
    public static bool TryParseCommandName(string name, out CommandType type)
    {
        foreach (var pair in CommandNames)
        {
            if (string.Equals(pair.Value, name, StringComparison.Ordinal))
            {
                type = pair.Key;
                return true;
            }
        }

        if (name.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            ushort.TryParse(name.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out var raw))
        {
            type = (CommandType)raw;
            return true;
        }

        type = CommandType.Unknown;
        return false;
    }

    /// <summary>Имя судьбы команды для тегов.</summary>
    public static string FlowName(CommandFlow flow) => flow switch
    {
        CommandFlow.Sent => "sent",
        CommandFlow.Received => "received",
        CommandFlow.Dropped => "dropped",
        _ => "failed",
    };

    /// <summary>Обратное преобразование имени судьбы.</summary>
    public static bool TryParseFlowName(string name, out CommandFlow flow)
    {
        switch (name)
        {
            case "sent":
                flow = CommandFlow.Sent;
                return true;
            case "received":
                flow = CommandFlow.Received;
                return true;
            case "dropped":
                flow = CommandFlow.Dropped;
                return true;
            case "failed":
                flow = CommandFlow.Failed;
                return true;
            default:
                flow = CommandFlow.Sent;
                return false;
        }
    }

    private static Dictionary<CommandType, string> BuildCommandNames()
    {
        var names = new Dictionary<CommandType, string>();
        foreach (var value in Enum.GetValues<CommandType>())
        {
            names[value] = value.ToString();
        }

        return names;
    }
}

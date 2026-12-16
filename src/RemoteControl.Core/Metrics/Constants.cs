namespace RemoteControl.Core.Metrics;

/// <summary>
/// Константы метрик: имя <see cref="System.Diagnostics.Metrics.Meter"/>, имена инструментов
/// и тегов. Здесь они в одном месте, потому что по этим строкам настраиваются внешние
/// сборщики (дашборды, алерты) — разъехавшееся имя молча ломает наблюдение.
/// </summary>
public static class Constants
{
    /// <summary>Имя Meter приложения: по нему подключаются слушатели и внешние сборщики.</summary>
    public const string MeterName = "RemoteControl";

    /// <summary>Тег «тип команды».</summary>
    public const string CommandTypeTag = "command.type";

    /// <summary>Тег «судьба команды»: sent, received, dropped, failed.</summary>
    public const string CommandFlowTag = "flow";

    /// <summary>Тег «причина закрытия»: normal, error.</summary>
    public const string CloseReasonTag = "reason";

    /// <summary>Инструмент: сколько команд прошло по типу и судьбе.</summary>
    public const string InstrumentCommands = "remotecontrol.commands";

    /// <summary>Инструмент: сколько байт данных команд прошло по типу и судьбе.</summary>
    public const string InstrumentCommandBytes = "remotecontrol.command.bytes";

    /// <summary>Инструмент: распределение размеров команд по типу.</summary>
    public const string InstrumentCommandSize = "remotecontrol.command.size";

    /// <summary>Инструмент: сколько соединений открыто прямо сейчас.</summary>
    public const string InstrumentConnectionsActive = "remotecontrol.connections.active";

    /// <summary>Инструмент: сколько соединений закрылось, по причине.</summary>
    public const string InstrumentConnectionsClosed = "remotecontrol.connections.closed";

    /// <summary>Инструмент: сколько жило соединение, в секундах.</summary>
    public const string InstrumentConnectionDuration = "remotecontrol.connection.duration";
}

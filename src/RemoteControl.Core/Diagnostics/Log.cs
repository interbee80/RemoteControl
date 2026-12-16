using System.Text;

namespace RemoteControl.Core.Diagnostics;

/// <summary>Уровень важности записи журнала.</summary>
public enum LogLevel
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warning = 3,
    Error = 4,
    Fatal = 5,
}

/// <summary>Одна запись журнала. Не содержит ссылок на живые объекты рантайма.</summary>
public readonly record struct LogEntry(
    DateTime TimestampLocal,
    LogLevel Level,
    string Category,
    string Message,
    string? ExceptionText)
{
    public override string ToString()
    {
        var sb = new StringBuilder(160);
        sb.Append(TimestampLocal.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        sb.Append(" [").Append(LevelName(Level)).Append("] ");
        if (!string.IsNullOrEmpty(Category))
        {
            sb.Append('(').Append(Category).Append(") ");
        }

        sb.Append(Message);
        if (!string.IsNullOrEmpty(ExceptionText))
        {
            sb.AppendLine();
            sb.Append(ExceptionText);
        }

        return sb.ToString();
    }

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Info => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        _ => "FTL",
    };
}

/// <summary>
/// Простой потокобезопасный журнал без внешних зависимостей: файл с ротацией,
/// консоль и произвольные приёмники (например, окно журнала в WPF-клиенте).
/// Работает и внутри службы, и в обычном процессе.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static readonly List<Action<LogEntry>> Sinks = new();

    private static StreamWriter? _writer;
    private static string? _filePath;
    private static long _bytesWritten;
    private static long _maxFileBytes = 8L * 1024 * 1024;
    private static int _fileIndex;

    public static LogLevel MinLevel { get; set; } = LogLevel.Info;

    public static bool EchoToConsole { get; set; }

    /// <summary>Каталог файловых журналов; null — писать только в приёмники.</summary>
    public static string? Directory { get; private set; }

    public static string? CurrentFile => _filePath;

    public static void Configure(string? logDirectory, string filePrefix = "remotecontrol",
        LogLevel minLevel = LogLevel.Info, bool echoToConsole = true, long maxFileBytes = 8L * 1024 * 1024)
    {
        lock (Gate)
        {
            MinLevel = minLevel;
            EchoToConsole = echoToConsole;
            _maxFileBytes = Math.Max(256 * 1024, maxFileBytes);
            if (logDirectory is null)
            {
                return;
            }

            Directory = logDirectory;
            try
            {
                System.IO.Directory.CreateDirectory(logDirectory);
            }
            catch
            {
                Directory = null;
                return;
            }

            _fileIndex = 0;
            OpenFileLocked(filePrefix);
        }
    }

    private static void OpenFileLocked(string prefix)
    {
        try
        {
            _writer?.Flush();
            _writer?.Dispose();
        }
        catch
        {
            // журнал не должен ломать работу
        }

        _writer = null;
        _bytesWritten = 0;
        if (Directory is null)
        {
            return;
        }

        for (var i = 0; i < 32; i++)
        {
            var name = i == 0
                ? $"{prefix}.log"
                : $"{prefix}.{i}.log";
            var path = Path.Combine(Directory, name);
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length < _maxFileBytes)
                {
                    _filePath = path;
                    _bytesWritten = new FileInfo(path).Length;
                    _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8);
                    _writer.AutoFlush = true;
                    return;
                }

                if (!File.Exists(path))
                {
                    _filePath = path;
                    _writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8);
                    _writer.AutoFlush = true;
                    return;
                }
            }
            catch
            {
                // пробуем следующий индекс
            }
        }

        _writer = null;
        _filePath = null;
    }

    public static void AddSink(Action<LogEntry> sink)
    {
        lock (Gate)
        {
            Sinks.Add(sink);
        }
    }

    public static void RemoveSink(Action<LogEntry> sink)
    {
        lock (Gate)
        {
            Sinks.Remove(sink);
        }
    }

    public static void Shutdown()
    {
        lock (Gate)
        {
            try
            {
                _writer?.Flush();
                _writer?.Dispose();
            }
            catch
            {
                // ignore
            }

            _writer = null;
            _filePath = null;
            Sinks.Clear();
        }
    }

    public static bool IsEnabled(LogLevel level) => level >= MinLevel;

    public static void Trace(string message, string category = "") => Write(LogLevel.Trace, category, message, null);
    public static void Debug(string message, string category = "") => Write(LogLevel.Debug, category, message, null);
    public static void Info(string message, string category = "") => Write(LogLevel.Info, category, message, null);
    public static void Warn(string message, string category = "") => Write(LogLevel.Warning, category, message, null);
    public static void Warn(string message, Exception ex, string category = "") => Write(LogLevel.Warning, category, message, ex);
    public static void Error(string message, string category = "") => Write(LogLevel.Error, category, message, null);
    public static void Error(string message, Exception ex, string category = "") => Write(LogLevel.Error, category, message, ex);
    public static void Fatal(string message, Exception? ex = null, string category = "") => Write(LogLevel.Fatal, category, message, ex);

    public static void Write(LogLevel level, string category, string message, Exception? exception)
    {
        if (!IsEnabled(level))
        {
            return;
        }

        var entry = new LogEntry(
            DateTime.Now,
            level,
            category ?? string.Empty,
            message ?? string.Empty,
            exception?.ToString());

        lock (Gate)
        {
            if (EchoToConsole)
            {
                var previous = Console.ForegroundColor;
                try
                {
                    Console.ForegroundColor = ColorFor(level);
                    Console.WriteLine(entry.ToString());
                }
                catch
                {
                    // консоль может отсутствовать (служба)
                }
                finally
                {
                    try
                    {
                        Console.ForegroundColor = previous;
                    }
                    catch
                    {
                        // ignore
                    }
                }
            }

            if (_writer is not null)
            {
                try
                {
                    var line = entry.ToString();
                    _writer.WriteLine(line);
                    _bytesWritten += line.Length + Environment.NewLine.Length;
                    if (_bytesWritten >= _maxFileBytes)
                    {
                        _fileIndex++;
                        OpenFileLocked("remotecontrol");
                    }
                }
                catch
                {
                    // ignore
                }
            }

            foreach (var sink in Sinks.ToArray())
            {
                try
                {
                    sink(entry);
                }
                catch
                {
                    // приёмник не должен влиять на вызывающий код
                }
            }
        }
    }

    private static ConsoleColor ColorFor(LogLevel level) => level switch
    {
        LogLevel.Trace => ConsoleColor.DarkGray,
        LogLevel.Debug => ConsoleColor.Gray,
        LogLevel.Info => ConsoleColor.White,
        LogLevel.Warning => ConsoleColor.Yellow,
        LogLevel.Error => ConsoleColor.Red,
        _ => ConsoleColor.Magenta,
    };
}

using System.Text;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Util;

namespace RemoteControl.Server.Install;

/// <summary>
/// Журнал установки: дублирует весь вывод установщика в файл с немедленным сбросом на диск.
///
/// Зачем: если процесс установки убивает антивирус (типичный признак — завершение без
/// сообщения и код выхода 0x40000015 / STATUS_FATAL_APP_EXIT), журнал обрывается ровно
/// на том шаге, который не понравился средству защиты. Это самый быстрый способ
/// понять, что именно заблокировано.
/// </summary>
public sealed class InstallLog : IDisposable
{
    private readonly TextWriter _originalOut;
    private readonly TextWriter _originalError;
    private readonly StreamWriter? _writer;
    private readonly bool _lockFiles;

    private InstallLog(TextWriter originalOut, TextWriter originalError, StreamWriter? writer, bool lockFiles)
    {
        _originalOut = originalOut;
        _originalError = originalError;
        _writer = writer;
        _lockFiles = lockFiles;
    }

    /// <summary>Начать запись журнала. При неудаче создания файла журнал просто не ведётся.</summary>
    public static InstallLog Begin()
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;

        var path = ResolveLogPath(out var directory);
        StreamWriter? writer = null;
        var lockFiles = false;

        if (path is not null)
        {
            try
            {
                RcPaths.EnsureDirectory(directory);
                var stream = new FileStream(path, FileMode.Append, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                writer = new StreamWriter(stream, new UTF8Encoding(true)) { AutoFlush = true };
                lockFiles = true;
            }
            catch (Exception ex)
            {
                writer = null;
                Console.Error.WriteLine($"Предупреждение: журнал установки недоступен ({ex.Message}).");
            }
        }

        var log = new InstallLog(originalOut, originalError, writer, lockFiles);
        Console.SetOut(new TeeWriter(originalOut, writer));
        Console.SetError(new TeeWriter(originalError, writer));

        if (writer is not null)
        {
            writer.WriteLine();
            writer.WriteLine(new string('=', 72));
            writer.WriteLine($"Установка/удаление RemoteControl: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            writer.WriteLine($"Процесс: {Environment.ProcessPath}");
            writer.WriteLine($"Пользователь: {Core.Win32.SessionHelper.GetCurrentProcessUser()}, " +
                             $"повышенные права: {Core.Win32.SessionHelper.IsElevated}");
            writer.WriteLine($"Журнал: {path}");
            writer.WriteLine(new string('-', 72));
            Console.WriteLine($"Журнал установки: {path}");
        }

        return log;
    }

    private static string? ResolveLogPath(out string directory)
    {
        // 1. Каталог данных (создаётся установщиком).
        directory = RcPaths.ServerLogDirectory;
        try
        {
            RcPaths.EnsureDirectory(directory);
            return Path.Combine(directory, "install.log");
        }
        catch
        {
            // прав может не быть до создания каталога — пробуем дальше
        }

        // 2. Временный каталог.
        try
        {
            directory = Path.GetTempPath();
            return Path.Combine(directory, "RemoteControl-install.log");
        }
        catch
        {
            directory = string.Empty;
            return null;
        }
    }

    public void Dispose()
    {
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);

        try
        {
            _writer?.Flush();
            _writer?.Dispose();
        }
        catch
        {
            // ignore
        }

        _ = _lockFiles;
    }

    /// <summary>Писатель, который выводит и в консоль, и в файл.</summary>
    private sealed class TeeWriter(TextWriter console, TextWriter? file) : TextWriter
    {
        public override Encoding Encoding => console.Encoding;

        public override void Write(char value)
        {
            console.Write(value);
            SafeFile(() => file!.Write(value));
        }

        public override void Write(string? value)
        {
            console.Write(value);
            SafeFile(() => file!.Write(value));
        }

        public override void WriteLine(string? value)
        {
            console.WriteLine(value);
            SafeFile(() => file!.WriteLine(value));
        }

        public override void WriteLine()
        {
            console.WriteLine();
            SafeFile(() => file!.WriteLine());
        }

        public override void Flush()
        {
            console.Flush();
            SafeFile(() => file!.Flush());
        }

        private void SafeFile(Action action)
        {
            if (file is null)
            {
                return;
            }

            try
            {
                action();
            }
            catch (Exception ex)
            {
                Log.Debug($"Запись журнала установки: {ex.Message}", nameof(InstallLog));
            }
        }
    }
}

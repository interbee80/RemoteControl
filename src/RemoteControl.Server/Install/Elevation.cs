using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Win32;

namespace RemoteControl.Server.Install;

/// <summary>
/// Самоповышение прав: установка, удаление и работа со службой требуют администратора,
/// поэтому exe запускает сам себя повторно через UAC.
///
/// Манифест приложения объявлен как asInvoker: иначе процесс вообще не смог бы стартовать
/// без прав (ошибка 740), и «самоустановка» была бы невозможна — ни из обычной консоли,
/// ни через dotnet RemoteControl.Server.dll. Служба и агент от этого не страдают:
/// их запускает диспетчер служб от имени SYSTEM, манифест там не применяется.
/// </summary>
public static class Elevation
{
    /// <summary>Процесс уже имеет нужные права (администратор или SYSTEM).</summary>
    public static bool IsElevated => SessionHelper.IsElevated || SessionHelper.IsSystem;

    /// <summary>Код отмены запроса UAC.</summary>
    private const int ErrorCancelled = 1223;

    /// <summary>Как будет перезапущен процесс (для диагностики).</summary>
    public static (string FileName, string Arguments) DescribeRelaunch(string[] originalArgs)
    {
        // Маркер, чтобы дочерний процесс знал: повышение уже запрашивалось.
        var args = originalArgs.Contains("--elevated-attempt", StringComparer.OrdinalIgnoreCase)
            ? originalArgs
            : originalArgs.Append("--elevated-attempt").ToArray();

        return BuildCommandLine(args);
    }

    /// <summary>
    /// Командная строка для запуска этого же exe с указанными аргументами.
    /// Учитывает случай запуска через «dotnet RemoteControl.Server.dll».
    /// </summary>
    public static (string FileName, string Arguments) BuildCommandLine(IEnumerable<string> args)
    {
        var processPath = Environment.ProcessPath ?? "RemoteControl.Server.exe";
        var arguments = string.Join(" ", args.Select(Quote));

        if (processPath.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            var assembly = Assembly.GetEntryAssembly()?.Location;
            if (!string.IsNullOrEmpty(assembly))
            {
                return (processPath, $"{Quote(assembly)} {arguments}".Trim());
            }
        }

        return (processPath, arguments);
    }

    /// <summary>
    /// Перезапустить себя с повышением прав и дождаться завершения.
    /// Возвращает false, если пользователь отказался или запуск невозможен.
    /// </summary>
    public static bool TryRelaunchElevated(string[] originalArgs, out int exitCode, out string error)
    {
        exitCode = -1;
        error = string.Empty;

        var (fileName, arguments) = DescribeRelaunch(originalArgs);

        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = true, // обязательно для Verb=runas
            Verb = "runas",
            Arguments = arguments,
            WorkingDirectory = AppContext.BaseDirectory,
        };

        try
        {
            Log.Info($"Запрашиваю повышение прав: {fileName} {arguments}", nameof(Elevation));
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                error = "Не удалось запустить процесс с повышением прав.";
                return false;
            }

            process.WaitForExit();
            exitCode = process.ExitCode;
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            error = "Запрос на повышение прав отклонён пользователем.";
            Log.Warn(error, nameof(Elevation));
            return false;
        }
        catch (Exception ex)
        {
            error = $"Не удалось повысить права: {ex.Message}";
            Log.Warn(error, nameof(Elevation));
            return false;
        }
    }

    /// <summary>
    /// Убедиться, что процесс имеет права администратора.
    /// Возвращает код выхода для завершения текущего процесса или null, если можно продолжать.
    /// </summary>
    /// <param name="menuFallbackAllowed">
    /// Для интерактивного меню отсутствие прав не фатально: оно покажет ограниченный набор
    /// действий. Для команд установки и удаления без прав работать нельзя.
    /// </param>
    public static int? EnsureElevated(string[] originalArgs, bool noElevate, bool alreadyAttempted,
        bool menuFallbackAllowed)
    {
        if (IsElevated)
        {
            return null;
        }

        if (noElevate)
        {
            Console.Error.WriteLine("Требуются права администратора, а самоповышение отключено ключом --no-elevate.");
            if (menuFallbackAllowed)
            {
                return null;
            }

            Console.Error.WriteLine("Запустите из консоли администратора или уберите --no-elevate.");
            return 5;
        }

        if (alreadyAttempted)
        {
            // Повышение уже запрашивалось в родительском процессе и не сработало.
            Console.Error.WriteLine("Процесс запущен без прав администратора, и повторный запрос UAC не помог.");
            if (menuFallbackAllowed)
            {
                return null;
            }

            return 5;
        }

        Console.WriteLine("Для этой операции требуются права администратора.");
        Console.WriteLine("Запрашиваю повышение прав — подтвердите запрос UAC…");

        if (TryRelaunchElevated(originalArgs, out var exitCode, out var error))
        {
            return exitCode;
        }

        Console.Error.WriteLine(error);
        if (menuFallbackAllowed)
        {
            Console.Error.WriteLine("Продолжаю без прав администратора: доступны только информационные действия.");
            return null;
        }

        Console.Error.WriteLine();
        Console.Error.WriteLine("Можно запустить вручную из консоли администратора:");
        var (fileName, arguments) = DescribeRelaunch(originalArgs);
        Console.Error.WriteLine($"  {fileName} {arguments}");
        return 5;
    }

    private static string Quote(string value)
        => value.Contains(' ') || value.Contains('"')
            ? "\"" + value.Replace("\"", "\\\"") + "\""
            : value;

    /// <summary>Нужны ли права администратора для указанного режима.</summary>
    public static bool ModeNeedsElevation(string mode) => mode switch
    {
        // apply-update намеренно НЕ в списке: обновление запускает служебный процесс, который
        // наследует права уже работающего сервера (служба — SYSTEM, консольный режим — как есть).
        // Запрос UAC здесь означал бы появление окна «разрешите изменения» в момент обновления.
        "install" or "uninstall" or "start" or "stop" or "menu" or "exclusions" or "remove-exclusions"
            or "new-key" or "keys" or "remove-key" or "set-password" => true,
        _ => false,
    };
}

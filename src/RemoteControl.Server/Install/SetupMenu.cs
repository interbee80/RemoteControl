using RemoteControl.Server.Legacy;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Security;
using RemoteControl.Core.Util;
using RemoteControl.Server.Service;
#pragma warning disable CS0618 // типы старого обмена помечены устаревшими намеренно: он ещё работает

namespace RemoteControl.Server.Install;

/// <summary>
/// Интерактивное меню установки: один exe делает всё сам.
///
/// Появляется при запуске RemoteControl.Server.exe без аргументов (обычный двойной щелчок)
/// или по команде --menu. Если прав администратора нет, exe сначала запросит повышение
/// через UAC (см. <see cref="Elevation"/>), а при отказе покажет меню в ограниченном режиме.
/// </summary>
internal static class SetupMenu
{
    public static int Run(string[] originalArgs, bool elevated)
    {
        Console.WriteLine();
        Console.WriteLine("══════════════════════════════════════════════════════════════════");
        Console.WriteLine($"  RemoteControl Server {ServerHost.Version} — автономная установка");
        Console.WriteLine("══════════════════════════════════════════════════════════════════");
        Console.WriteLine($"  Файл:     {Environment.ProcessPath}");
        Console.WriteLine($"  Права:    {(elevated ? "администратор" : "обычный пользователь — установка недоступна")}");
        Console.WriteLine($"  Данные:   {RcPaths.ServerRoot}");
        Console.WriteLine();

        while (true)
        {
            PrintState();

            Console.WriteLine("  Выберите действие:");
            Console.WriteLine(elevated
                ? "    1 — установить службу (файлы, сертификат, фаервол, запуск)"
                : "    1 — установить службу (требуются права администратора)");
            Console.WriteLine("    2 — переустановить / обновить файлы");
            Console.WriteLine("    3 — состояние службы и средства защиты");
            Console.WriteLine("    4 — выпустить файл-ключ для оператора");
            Console.WriteLine("    5 — список файлов-ключей");
            Console.WriteLine("    6 — задать пароль сервера");
            Console.WriteLine("    7 — исключения антивируса");
            Console.WriteLine("    8 — удалить службу");
            Console.WriteLine("    0 — выход");
            Console.Write("  Действие: ");

            var choice = ReadLine();
            if (choice is null)
            {
                // Ввод недоступен или завершён (закрытый или перенаправленный stdin) —
                // не зацикливаемся на пустом выборе.
                Console.WriteLine();
                Console.WriteLine("  Ввод завершён — выход из меню.");
                return 0;
            }

            Console.WriteLine();

            switch (choice)
            {
                case "1":
                case "2":
                    if (!elevated)
                    {
                        Console.WriteLine("  Нужны права администратора. Запустите exe заново и подтвердите UAC.");
                        break;
                    }

                    InstallInteractive();
                    break;

                case "3":
                    Installer.Status();
                    break;

                case "4":
                    if (!elevated)
                    {
                        Console.WriteLine("  Нужны права администратора для записи в каталог сервера.");
                        break;
                    }

                    IssueKeyInteractive();
                    break;

                case "5":
                    ListKeysInteractive();
                    break;

                case "6":
                    if (!elevated)
                    {
                        Console.WriteLine("  Нужны права администратора для изменения пароля сервера.");
                        break;
                    }

                    SetPasswordInteractive();
                    break;

                case "7":
                    if (!elevated)
                    {
                        Console.WriteLine("  Нужны права администратора для изменения настроек защиты.");
                        break;
                    }

                    Installer.Exclusions(add: true);
                    break;

                case "8":
                    if (!elevated)
                    {
                        Console.WriteLine("  Нужны права администратора.");
                        break;
                    }

                    Console.Write("  Удалить службу вместе с данными (ключи, сертификат, настройки)? [y/N]: ");
                    var purge = ReadLine()?.Equals("y", StringComparison.OrdinalIgnoreCase) == true;
                    Installer.Uninstall(purge);
                    break;

                case "0":
                case "q":
                case "exit":
                    Console.WriteLine("  Выход.");
                    return 0;

                default:
                    Console.WriteLine("  Неизвестный пункт. Введите число от 0 до 8.");
                    break;
            }

            Console.WriteLine();
            Console.Write("  Нажмите Enter, чтобы вернуться в меню…");
            if (Console.ReadLine() is null)
            {
                Console.WriteLine();
                Console.WriteLine("  Ввод завершён — выход.");
                return 0;
            }

            Console.WriteLine();
        }
    }

    private static void PrintState()
    {
        var (installed, state) = ServiceInstaller.GetStatus();
        Console.WriteLine("  ────────────────────────────────────────────────────────────────");
        Console.WriteLine(installed
            ? $"  Служба «{ServiceInstaller.DefaultServiceName}»: {ServiceInstaller.DescribeState(state)}"
            : $"  Служба «{ServiceInstaller.DefaultServiceName}»: не установлена");
        Console.WriteLine(installed
            ? $"  Файлы:  {Installer.InstallRoot}"
            : $"  Будет установлена в: {Installer.InstallRoot}");
        Console.WriteLine("  ────────────────────────────────────────────────────────────────");
        Console.WriteLine();
    }

    private static void InstallInteractive()
    {
        var options = new InstallOptions();

        var port = AskInt("  Порт подключений (TCP)", 7443, 1, 65535);
        options.Port = port;

        var discoveryPort = AskInt("  Порт поиска в сети (UDP)", Core.Discovery.DiscoveryProtocol.DefaultPort, 1, 65535);
        options.DiscoveryPort = discoveryPort;

        var password = AskString("  Пароль сервера для входа клиентов (Enter — сгенерировать)", null);
        if (!string.IsNullOrWhiteSpace(password))
        {
            options.Password = password.Trim();
        }

        var addExclusions = AskYesNo("  Добавить исключения Microsoft Defender автоматически", true);
        options.AddExclusions = addExclusions;

        Console.WriteLine();
        var code = Installer.Install(options);

        if (code == 0)
        {
            Console.WriteLine();
            Console.WriteLine("  Установка завершена успешно.");
            Console.WriteLine("  Дальше: клиент RemoteControl.Client.exe → адрес сервера → пароль сервера,");
            Console.WriteLine("  файл-ключ из каталога keys или логин/пароль администратора сервера.");
        }
        else
        {
            Console.WriteLine();
            Console.WriteLine($"  Установка завершилась с кодом {code}. Смотрите пояснения выше");
            Console.WriteLine("  и журнал: " + Path.Combine(RcPaths.ServerLogDirectory, "install.log"));
        }
    }

    private static void IssueKeyInteractive()
    {
        var bytes = AskInt("  Размер ключа в байтах (0 — случайный 64…128)",
            KeyFileStore.DefaultMinBytes, 0, KeyFileStore.MaxBytes);
        Installer.NewKeyFile(null, bytes > 0 ? bytes : null);
    }

    private static void SetPasswordInteractive() => Installer.SetPassword(null);

    private static void ListKeysInteractive() => Installer.ListKeys();

    // ---------------------------------------------------------------- ввод

    /// <summary>Чтение строки. null означает конец ввода (EOF) или отсутствие консоли.</summary>
    private static string? ReadLine()
    {
        try
        {
            return Console.ReadLine()?.Trim();
        }
        catch (Exception)
        {
            // нет консоли (запуск службой) — ввод недоступен
            return null;
        }
    }

    private static string? AskString(string prompt, string? defaultValue)
    {
        Console.Write(defaultValue is null ? $"{prompt}: " : $"{prompt} [{defaultValue}]: ");
        var value = ReadLine();
        return string.IsNullOrEmpty(value) ? defaultValue : value;
    }

    private static int AskInt(string prompt, int defaultValue, int min, int max)
    {
        while (true)
        {
            Console.Write($"{prompt} [{defaultValue}]: ");
            var value = ReadLine();
            if (string.IsNullOrEmpty(value))
            {
                return defaultValue;
            }

            if (int.TryParse(value, out var parsed) && parsed >= min && parsed <= max)
            {
                return parsed;
            }

            Console.WriteLine($"  Введите число от {min} до {max}.");
        }
    }

    private static bool AskYesNo(string prompt, bool defaultValue)
    {
        Console.Write($"{prompt} [{(defaultValue ? "Y/n" : "y/N")}]: ");
        var value = ReadLine();
        if (string.IsNullOrEmpty(value))
        {
            return defaultValue;
        }

        return value.Equals("y", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("д", StringComparison.OrdinalIgnoreCase);
    }
}

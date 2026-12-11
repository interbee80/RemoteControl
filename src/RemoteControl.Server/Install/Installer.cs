using System.Text;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol;
using RemoteControl.Core.Security;
using RemoteControl.Core.Transport;
using RemoteControl.Core.Util;
using RemoteControl.Core.Win32;
using RemoteControl.Server.Config;
using RemoteControl.Server.Service;

namespace RemoteControl.Server.Install;

/// <summary>Установка, обновление и удаление сервера (служба + сертификаты + правила фаервола).</summary>
public static class Installer
{
    public static string InstallRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RemoteControl");

    public static string InstalledExePath => Path.Combine(InstallRoot, "RemoteControl.Server.exe");

    public static int Install(InstallOptions options)
    {
        // Журнал установки дублирует весь вывод в файл: если процесс прервёт средство защиты,
        // журнал покажет, на каком шаге это произошло.
        using var installLog = InstallLog.Begin();

        Console.WriteLine("=== Установка RemoteControl Server ===");

        if (!SessionHelper.IsElevated && !SessionHelper.IsSystem)
        {
            Console.Error.WriteLine("Требуются права администратора. Запустите командную строку от имени администратора.");
            return 5;
        }

        // 1. Копирование файлов в Program Files.
        var sourceDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var binaryPath = InstalledExePath;

        if (!string.Equals(sourceDirectory, InstallRoot.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"Копирование файлов: {sourceDirectory} → {InstallRoot}");
            if (!CopyDirectory(sourceDirectory, InstallRoot, out var copyError))
            {
                Console.Error.WriteLine($"Не удалось скопировать файлы: {copyError}");
                return 6;
            }
        }

        // 2. Состояние сервера: конфигурация, УЦ, сертификат, политика доступа.
        var state = ServerState.Load(createIfMissing: true);
        if (options.Port is > 0 and < 65536)
        {
            state.Config.Port = options.Port;
        }

        if (options.DiscoveryPort is > 0 and < 65536)
        {
            state.Config.DiscoveryPort = options.DiscoveryPort;
        }

        if (options.DisableDiscovery)
        {
            state.Config.DiscoveryEnabled = false;
        }

        foreach (var host in options.HostNames)
        {
            if (!state.Config.HostNames.Contains(host, StringComparer.OrdinalIgnoreCase))
            {
                state.Config.HostNames.Add(host);
            }
        }

        state.Config.Normalize();

        // Пароль сервера: из параметра установки, иначе — уже сохранённый, иначе сгенерированный.
        if (!string.IsNullOrWhiteSpace(options.Password))
        {
            state.Auth.SetServerPassword(options.Password!);
        }

        state.Save();

        Console.WriteLine($"Каталог данных: {RcPaths.ServerRoot}");
        Console.WriteLine($"Порт подключений (TCP): {state.Config.Port}");
        Console.WriteLine(state.Config.DiscoveryEnabled
            ? $"Поиск серверов в сети (UDP): {state.Config.DiscoveryPort}"
            : "Поиск серверов в сети: отключён");
        Console.WriteLine($"Сертификат сервера: {state.ServerCertificate.Thumbprint}");

        // Файл-ключ по умолчанию: чтобы администратору было что передать оператору.
        var defaultKey = EnsureDefaultKeyFile(state);
        WriteCredentials(state.Auth, state.InitialPassword, defaultKey);

        // 3. Антивирусы: обнаружение, инструкция и (по запросу) исключения для Defender.
        //    Делается ДО регистрации и запуска службы: именно запуск службы от SYSTEM
        //    чаще всего блокирует поведенческий модуль средства защиты.
        var guide = RunAntivirusStep(options);

        // 4. Регистрация службы.
        Console.WriteLine("Регистрация службы…");
        var (installed, message) = ServiceInstaller.Install(binaryPath);
        Console.WriteLine(message);
        if (!installed)
        {
            state.Dispose();
            return 7;
        }

        // 5. Правила фаервола: TCP для подключений и UDP для поиска серверов в сети.
        AddFirewallRule(state.Config.Port, state.Config.DiscoveryEnabled ? state.Config.DiscoveryPort : 0);

        // 7. Запуск службы с проверкой, что она действительно работает.
        Console.WriteLine("Запуск службы…");
        // Через отдельный процесс: если средство защиты завершит процесс, запускающий службу,
        // установщик выживет и объяснит причину (иначе установка обрывается молча).
        var (started, startMessage) = ServiceInstaller.StartViaChildProcess();
        Console.WriteLine(startMessage);

        Console.WriteLine();
        Console.WriteLine("=== Установка завершена ===");
        Console.WriteLine($"Служба: {ServiceInstaller.DefaultServiceName} — " +
                          (started ? "работает" : "НЕ ЗАПУЩЕНА"));
        Console.WriteLine($"Журнал: {Path.Combine(RcPaths.ServerLogDirectory, "remotecontrol.log")}");
        if (guide is not null)
        {
            Console.WriteLine($"Исключения антивируса: {guide}");
        }

        if (!started)
        {
            Console.WriteLine();
            Console.WriteLine("ЧТО ДЕЛАТЬ, ЕСЛИ СЛУЖБА НЕ ЗАПУСТИЛАСЬ:");
            Console.WriteLine("  1. Скорее всего запуск заблокировал антивирус (Kaspersky, ESET, Dr.Web…):");
            Console.WriteLine("     создание службы от SYSTEM — типовое поведение, которое он блокирует.");
            Console.WriteLine("  2. Добавьте в исключения папки и RemoteControl.Server.exe как «доверенное");
            Console.WriteLine("     приложение» с отключением контроля активности. Инструкция выше.");
            Console.WriteLine("  3. Запустите службу повторно: RemoteControl.Server.exe --start");
            Console.WriteLine("  4. Если причина не в антивирусе, пришлите журнал установки и журнал службы.");
        }

        state.Dispose();
        return started ? 0 : 8;
    }

    /// <summary>
    /// Обнаружение средств защиты, запись инструкции по исключениям и,
    /// если попросили, автоматическое добавление исключений Microsoft Defender.
    /// </summary>
    private static string? RunAntivirusStep(InstallOptions options)
    {
        Console.WriteLine();
        Console.WriteLine("--- Средства защиты ---");

        var detected = AntivirusSupport.Detect(out var detectError);
        if (detectError is not null)
        {
            Console.WriteLine($"  Windows Security Center: {detectError}");
            Console.WriteLine("  Использовано резервное обнаружение по службам и процессам.");
        }

        if (detected.Count == 0)
        {
            Console.WriteLine("  Средства защиты не обнаружены (ни Security Center, ни по службам).");
        }
        else
        {
            Console.WriteLine($"  Обнаружены средства защиты ({detected.Count}):");
            foreach (var product in detected)
            {
                Console.WriteLine($"    • {product}");
            }
        }

        var guideText = AntivirusSupport.BuildGuide(detected, InstallRoot, RcPaths.ServerRoot);
        var guidePath = AntivirusSupport.WriteGuideFile(RcPaths.ServerRoot, guideText, out var guideError);
        if (guidePath.Length == 0)
        {
            Console.WriteLine($"  Не удалось записать инструкцию по исключениям: {guideError}");
            guidePath = null;
        }

        if (options.AddExclusions)
        {
            if (AntivirusSupport.IsDefenderManagementAvailable())
            {
                var (ok, message) = AntivirusSupport.AddDefenderExclusions(
                    AntivirusSupport.DefaultExclusionPaths, AntivirusSupport.DefaultExclusionProcesses);
                Console.WriteLine("  " + message);
                if (!ok)
                {
                    Console.WriteLine("  Добавьте исключения вручную — команды есть в инструкции.");
                }
            }
            else
            {
                Console.WriteLine("  Microsoft Defender недоступен — исключения добавьте вручную.");
            }
        }
        else
        {
            Console.WriteLine("  Автоматические исключения не запрашивались (--exclusions добавит их для Defender).");
        }

        if (guidePath is not null)
        {
            Console.WriteLine($"  Инструкция по исключениям: {guidePath}");
        }

        Console.WriteLine("  Добавьте в исключения средства защиты:");
        foreach (var path in AntivirusSupport.DefaultExclusionPaths)
        {
            Console.WriteLine($"    папка:   {path}");
        }

        Console.WriteLine($"    процесс: {string.Join(", ", AntivirusSupport.DefaultExclusionProcesses)}");

        if (detected.Count > 0)
        {
            Console.WriteLine("  Одних исключений папок недостаточно: добавьте RemoteControl.Server.exe");
            Console.WriteLine("  в «доверенные приложения» и отключите для него контроль активности,");
            Console.WriteLine("  доступ к реестру и сети, блокировку сетевого трафика.");
        }

        var hasRealTime = detected.Any(product => product.Enabled) || detected.Count > 0;
        if (hasRealTime)
        {
            Console.WriteLine("  Важно: перед запуском службы добавьте программу в исключения,");
            Console.WriteLine("  иначе средство защиты может прервать установку или запуск службы.");
        }

        return guidePath;
    }

    /// <summary>Первый подходящий адрес сервера — показывается администратору при установке.</summary>
    private static string ResolveDefaultHost()
    {
        var addresses = ServerState.GetLocalAddresses();
        var preferred = addresses.FirstOrDefault(address => !address.StartsWith("169.254.", StringComparison.Ordinal));
        return preferred ?? Environment.MachineName;
    }

    /// <summary>
    /// Убедиться, что в каталоге keys есть хотя бы один файл-ключ: при первой установке
    /// сервер создаёт его сам, чтобы администратору было что передать оператору.
    /// </summary>
    private static string? EnsureDefaultKeyFile(ServerState state)
    {
        if (state.KeyFiles.List().Count > 0)
        {
            return null;
        }

        var path = state.KeyFiles.Generate("key-default.bin");
        Log.Info($"Создан файл-ключ по умолчанию: {path}", nameof(Installer));
        return path;
    }

    private static void WriteCredentials(AuthPolicy policy, string? initialPassword, string? keyPath)
    {
        Console.WriteLine();
        Console.WriteLine("┌──────────────────────────────────────────────────────────────┐");
        Console.WriteLine("│ СПОСОБЫ ВХОДА                                               │");
        Console.WriteLine("├──────────────────────────────────────────────────────────────┤");

        if (initialPassword is not null)
        {
            Console.WriteLine($"│ Пароль сервера: {initialPassword,-45}│");
            Console.WriteLine("│ Сохраните пароль — он больше не будет показан.               │");
            Console.WriteLine("│ Сменить: RemoteControl.Server.exe --set-password             │");
        }
        else if (policy.HasServerPassword)
        {
            Console.WriteLine("│ Пароль сервера: задан ранее (--set-password для смены)        │");
        }
        else
        {
            Console.WriteLine("│ Пароль сервера: не задан                                      │");
        }

        Console.WriteLine("│                                                              │");
        Console.WriteLine("│ Файл-ключ: любой файл 32…256 байт в каталоге                 │");
        Console.WriteLine($"│   {RcPaths.ServerKeysDirectory,-58}│");
        if (keyPath is not null)
        {
            Console.WriteLine($"│   создан: {Path.GetFileName(keyPath),-51}│");
        }

        Console.WriteLine("│                                                              │");
        Console.WriteLine("│ Учётная запись ПК: логин/пароль администратора самого сервера │");
        Console.WriteLine("└──────────────────────────────────────────────────────────────┘");
        Console.WriteLine();
    }

    public static int Uninstall(bool purge)
    {
        using var installLog = InstallLog.Begin();

        Console.WriteLine("=== Удаление RemoteControl Server ===");

        if (!SessionHelper.IsElevated && !SessionHelper.IsSystem)
        {
            Console.Error.WriteLine("Требуются права администратора.");
            return 5;
        }

        // Перед удалением вернуть устройства, если замок остался.
        try
        {
            var guard = new Core.Devices.HardwareLockGuard();
            guard.RecoverOnStartup();
            guard.Dispose();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Предупреждение: не удалось проверить состояние устройств: {ex.Message}");
        }

        var (success, message) = ServiceInstaller.UninstallViaChildProcess();
        Console.WriteLine(message);

        RemoveFirewallRule();

        // Снимаем исключения антивируса: оставлять доверенную папку после удаления нельзя.
        if (AntivirusSupport.IsDefenderManagementAvailable())
        {
            var (removed, removeMessage) = AntivirusSupport.RemoveDefenderExclusions(
                AntivirusSupport.DefaultExclusionPaths, AntivirusSupport.DefaultExclusionProcesses);
            Console.WriteLine("  " + removeMessage);
            if (!removed)
            {
                Console.WriteLine("  Проверьте исключения вручную: Безопасность Windows → Защита от вирусов → Исключения.");
            }
        }

        Console.WriteLine("  Если антивирус настраивался вручную (Kaspersky, ESET и др.),");
        Console.WriteLine("  удалите добавленные исключения и доверенные приложения самостоятельно.");

        if (purge)
        {
            try
            {
                if (Directory.Exists(RcPaths.ServerRoot))
                {
                    Directory.Delete(RcPaths.ServerRoot, recursive: true);
                    Console.WriteLine($"Каталог данных удалён: {RcPaths.ServerRoot}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Не удалось удалить каталог данных: {ex.Message}");
            }
        }
        else
        {
            Console.WriteLine($"Каталог данных сохранён: {RcPaths.ServerRoot} (удалить: --uninstall --purge)");
        }

        return success ? 0 : 9;
    }

    public static void Status()
    {
        var (installed, serviceState) = ServiceInstaller.GetStatus();
        Console.WriteLine($"Служба «{ServiceInstaller.DefaultServiceName}»: " +
                          (installed ? ServiceInstaller.DescribeState(serviceState) : "не установлена"));

        try
        {
            var state = ServerState.Load(createIfMissing: false);
            Console.WriteLine($"  Порт подключений (TCP): {state.Config.Port}");
            Console.WriteLine(state.Config.DiscoveryEnabled
                ? $"  Поиск в сети (UDP): {state.Config.DiscoveryPort}"
                : "  Поиск в сети: отключён");
            Console.WriteLine($"  Сертификат: {state.ServerCertificate.Thumbprint}");
            Console.WriteLine("  Способы входа: " + (state.Auth.EnabledAuthModes() is { Count: > 0 } modes
                ? string.Join(", ", modes.Select(mode => mode switch
                {
                    AuthModes.ServerPassword => "пароль сервера",
                    AuthModes.KeyFile => "файл-ключ",
                    AuthModes.WindowsAccount => "учётная запись ПК",
                    _ => mode,
                }))
                : "запрещены все"));
            Console.WriteLine($"  Файлов-ключей: {state.KeyFiles.List().Count} ({RcPaths.ServerKeysDirectory})");
            Console.WriteLine($"  Каталог данных: {RcPaths.ServerRoot}");
            state.Dispose();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  Состояние недоступно: {ex.Message}");
        }

        var agent = SessionHelper.FindTargetSession();
        Console.WriteLine($"  Интерактивный сеанс: {agent?.DisplayName ?? "не найден"}");
        Console.WriteLine($"  Текущий пользователь процесса: {SessionHelper.GetCurrentProcessUser()}");

        Console.WriteLine();
        Console.WriteLine("  Средства защиты и исключения:");
        AntivirusSupport.PrintSummary(Console.WriteLine, verbose: false);
    }

    /// <summary>
    /// Управление исключениями антивирусов без установки службы.
    /// Полезно, когда средство защиты уже заблокировало установку: сначала исключения,
    /// потом повторный запуск установщика.
    /// </summary>
    public static int Exclusions(bool add)
    {
        RcPaths.EnsureServerLayout();

        Console.WriteLine(add
            ? "=== Добавление исключений антивируса для RemoteControl ==="
            : "=== Снятие исключений антивируса для RemoteControl ===");

        var detected = AntivirusSupport.Detect(out var error);
        if (error is not null)
        {
            Console.WriteLine($"Не удалось опросить Windows Security Center: {error}");
        }
        else if (detected.Count == 0)
        {
            Console.WriteLine("Антивирусы через Windows Security Center не зарегистрированы.");
        }
        else
        {
            Console.WriteLine("Обнаружены средства защиты:");
            foreach (var product in detected)
            {
                Console.WriteLine($"  • {product}");
            }
        }

        var defenderAvailable = AntivirusSupport.IsDefenderManagementAvailable();
        var automated = false;
        if (defenderAvailable)
        {
            var (ok, message) = add
                ? AntivirusSupport.AddDefenderExclusions(AntivirusSupport.DefaultExclusionPaths,
                    AntivirusSupport.DefaultExclusionProcesses)
                : AntivirusSupport.RemoveDefenderExclusions(AntivirusSupport.DefaultExclusionPaths,
                    AntivirusSupport.DefaultExclusionProcesses);

            Console.WriteLine("Microsoft Defender: " + message);
            automated = ok;
        }
        else
        {
            Console.WriteLine("Microsoft Defender недоступен (или управляется политикой) — настройте вручную.");
        }

        var guide = AntivirusSupport.BuildGuide(detected, InstallRoot, RcPaths.ServerRoot);
        var path = AntivirusSupport.WriteGuideFile(RcPaths.ServerRoot, guide, out var guideError);
        if (path.Length > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"Инструкция для остальных продуктов: {path}");
        }
        else
        {
            Console.WriteLine($"Не удалось записать инструкцию: {guideError}");
        }

        var others = detected.Where(product => !product.IsDefender).ToList();
        if (add && others.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Для этих продуктов автоматическое добавление невозможно —");
            Console.WriteLine("у них нет публичного API, исключения задаются в их интерфейсе:");
            foreach (var product in others)
            {
                Console.WriteLine($"  • {product.DisplayName} — см. инструкцию выше");
            }
        }

        return automated || detected.Count == 0 ? 0 : 1;
    }

    /// <summary>
    /// Создать новый файл-ключ в каталоге keys сервера. Ключ — просто случайные байты
    /// (по умолчанию 64…128); при необходимости копия сохраняется по указанному пути,
    /// чтобы передать её оператору.
    /// </summary>
    public static int NewKeyFile(string? output, int? bytes)
    {
        ServerState state;
        try
        {
            state = ServerState.Load(createIfMissing: false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Сервер не установлен или состояние недоступно: {ex.Message}");
            return 4;
        }

        try
        {
            var path = state.KeyFiles.Generate(bytes: bytes);
            var size = new FileInfo(path).Length;
            Console.WriteLine($"Файл-ключ создан: {path}");
            Console.WriteLine($"  Размер: {size} байт");
            Console.WriteLine($"  Допустимый диапазон: {KeyFileStore.MinBytes}…{KeyFileStore.MaxBytes} байт");

            if (!string.IsNullOrWhiteSpace(output))
            {
                try
                {
                    var target = Path.GetFullPath(output!);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(path, target, overwrite: true);
                    Console.WriteLine($"  Копия для оператора: {target}");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Не удалось сохранить копию: {ex.Message}");
                    return 6;
                }
            }

            Console.WriteLine("Передайте файл оператору целиком — содержимое и есть ключ.");
            return 0;
        }
        finally
        {
            state.Dispose();
        }
    }

    /// <summary>Список действительных файлов-ключей на сервере.</summary>
    public static int ListKeys()
    {
        ServerState state;
        try
        {
            state = ServerState.Load(createIfMissing: false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Сервер не установлен или состояние недоступно: {ex.Message}");
            return 4;
        }

        try
        {
            var keys = state.KeyFiles.List();
            Console.WriteLine($"Каталог файлов-ключей: {RcPaths.ServerKeysDirectory}");
            if (keys.Count == 0)
            {
                Console.WriteLine("Действительных файлов-ключей нет. Создайте: --new-key");
                return 1;
            }

            foreach (var key in keys.OrderBy(k => k.FileName, StringComparer.OrdinalIgnoreCase))
            {
                Console.WriteLine($"  {key.FileName} — {key.Length} байт");
            }

            var ignored = 0;
            try
            {
                ignored = Directory.EnumerateFiles(RcPaths.ServerKeysDirectory)
                    .Count(path => !KeyFileStore.IsAcceptableSize(new FileInfo(path).Length));
            }
            catch
            {
                // ignore
            }

            if (ignored > 0)
            {
                Console.WriteLine($"Игнорируется файлов неподходящего размера: {ignored} " +
                                  $"(нужно {KeyFileStore.MinBytes}…{KeyFileStore.MaxBytes} байт).");
            }

            return 0;
        }
        finally
        {
            state.Dispose();
        }
    }

    /// <summary>Удалить файл-ключ из каталога сервера (он сразу перестаёт действовать).</summary>
    public static int RemoveKeyFile(string nameOrPath)
    {
        ServerState state;
        try
        {
            state = ServerState.Load(createIfMissing: false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Сервер не установлен или состояние недоступно: {ex.Message}");
            return 4;
        }

        try
        {
            var candidate = Path.IsPathRooted(nameOrPath)
                ? nameOrPath
                : Path.Combine(RcPaths.ServerKeysDirectory, nameOrPath);
            if (!File.Exists(candidate))
            {
                // Возможно, передан путь к копии у оператора — ищем файл с таким же содержимым.
                if (File.Exists(nameOrPath))
                {
                    var data = File.ReadAllBytes(nameOrPath);
                    var match = state.KeyFiles.List().FirstOrDefault(entry =>
                        File.Exists(entry.Path) &&
                        File.ReadAllBytes(entry.Path).AsSpan().SequenceEqual(data));
                    if (match is not null)
                    {
                        candidate = match.Path;
                    }
                }
            }

            if (!File.Exists(candidate))
            {
                Console.Error.WriteLine($"Файл-ключ не найден: {nameOrPath}");
                return 1;
            }

            File.Delete(candidate);
            Console.WriteLine($"Файл-ключ удалён: {Path.GetFileName(candidate)}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Не удалось удалить файл-ключ: {ex.Message}");
            return 6;
        }
        finally
        {
            state.Dispose();
        }
    }

    /// <summary>Задать пароль сервера. Без --password пароль генерируется и показывается один раз.</summary>
    public static int SetPassword(string? password)
    {
        ServerState state;
        try
        {
            state = ServerState.Load(createIfMissing: false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Сервер не установлен или состояние недоступно: {ex.Message}");
            return 4;
        }

        try
        {
            var generated = string.IsNullOrWhiteSpace(password);
            var actual = generated ? PasswordHasher.Generate(20) : password!;
            if (actual.Length < 8)
            {
                Console.Error.WriteLine("Пароль слишком короткий: нужно не менее 8 символов.");
                return 2;
            }

            state.Auth.SetServerPassword(actual);
            state.Save();

            Console.WriteLine(generated
                ? $"Пароль сервера создан: {actual}"
                : "Пароль сервера обновлён.");
            Console.WriteLine("Действует сразу после перезапуска службы (или следующего подключения).");
            return 0;
        }
        finally
        {
            state.Dispose();
        }
    }

    private static bool CopyDirectory(string source, string destination, out string error)
    {
        error = string.Empty;
        try
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                if (relative.StartsWith("logs", StringComparison.OrdinalIgnoreCase) ||
                    relative.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
                    relative.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var target = Path.Combine(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private const string TcpRuleName = "RemoteControl Server (TCP)";
    private const string UdpRuleName = "RemoteControl Server (UDP discovery)";

    private static void AddFirewallRule(int port, int discoveryPort)
    {
        try
        {
            RunNetsh($"advfirewall firewall delete rule name=\"{TcpRuleName}\"");
            var result = RunNetsh(
                $"advfirewall firewall add rule name=\"{TcpRuleName}\" dir=in action=allow protocol=TCP localport={port} profile=any description=\"RemoteControl TLS\"");
            Console.WriteLine(result.Contains("ОК") || result.Contains("OK") || string.IsNullOrWhiteSpace(result)
                ? $"Правило фаервола добавлено для TCP {port}."
                : $"Правило фаервола: {result.Trim()}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Не удалось изменить правила фаервола: {ex.Message}. " +
                              $"Разрешите входящий TCP {port} вручную.");
        }

        if (discoveryPort is not (> 0 and < 65536))
        {
            RunNetsh($"advfirewall firewall delete rule name=\"{UdpRuleName}\"");
            return;
        }

        try
        {
            RunNetsh($"advfirewall firewall delete rule name=\"{UdpRuleName}\"");
            var result = RunNetsh(
                $"advfirewall firewall add rule name=\"{UdpRuleName}\" dir=in action=allow protocol=UDP localport={discoveryPort} profile=any description=\"RemoteControl network discovery\"");
            Console.WriteLine(result.Contains("ОК") || result.Contains("OK") || string.IsNullOrWhiteSpace(result)
                ? $"Правило фаервола добавлено для UDP {discoveryPort} (поиск серверов в сети)."
                : $"Правило фаервола (UDP): {result.Trim()}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Не удалось добавить правило для UDP {discoveryPort}: {ex.Message}. " +
                              "Разрешите входящий UDP вручную, иначе поиск серверов не будет работать.");
        }
    }

    private static void RemoveFirewallRule()
    {
        try
        {
            RunNetsh($"advfirewall firewall delete rule name=\"{TcpRuleName}\"");
            RunNetsh($"advfirewall firewall delete rule name=\"{UdpRuleName}\"");
            Console.WriteLine("Правила фаервола удалены.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Не удалось удалить правила фаервола: {ex.Message}");
        }
    }

    private static string RunNetsh(string arguments)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("netsh", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };

        using var process = System.Diagnostics.Process.Start(startInfo);
        if (process is null)
        {
            return "не удалось запустить netsh";
        }

        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit(15000);
        return output;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Replace(' ', '_');
    }
}

public sealed class InstallOptions
{
    public int Port { get; set; }
    public int DiscoveryPort { get; set; }
    public bool DisableDiscovery { get; set; }

    /// <summary>Добавить исключения Microsoft Defender (поддерживаемый API).</summary>
    public bool AddExclusions { get; set; }

    /// <summary>Пароль сервера: если не задан, установщик сгенерирует и покажет его.</summary>
    public string? Password { get; set; }

    public List<string> HostNames { get; } = [];
}

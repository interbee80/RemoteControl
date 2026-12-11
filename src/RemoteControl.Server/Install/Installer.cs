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
        state.Save();

        Console.WriteLine($"Каталог данных: {RcPaths.ServerRoot}");
        Console.WriteLine($"Порт подключений (TCP): {state.Config.Port}");
        Console.WriteLine(state.Config.DiscoveryEnabled
            ? $"Поиск серверов в сети (UDP): {state.Config.DiscoveryPort}"
            : "Поиск серверов в сети: отключён");
        Console.WriteLine($"Сертификат сервера: {state.ServerCertificate.Thumbprint}");
        Console.WriteLine($"Корневой УЦ: {state.CaCertificate.Thumbprint}");

        if (state.InitialAdminPassword is not null)
        {
            WriteInitialCredentials(state.InitialAdminPassword);
        }

        // 3. Регистрация службы.
        var (installed, message) = ServiceInstaller.Install(binaryPath);
        Console.WriteLine(message);
        if (!installed)
        {
            state.Dispose();
            return 7;
        }

        // 4. Правила фаервола: TCP для подключений и UDP для поиска серверов в сети.
        AddFirewallRule(state.Config.Port, state.Config.DiscoveryEnabled ? state.Config.DiscoveryPort : 0);

        // 5. Первый файл-ключ, если попросили.
        if (options.CreateKeyFor is not null)
        {
            var keyPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                $"RemoteControl-{SanitizeFileName(options.CreateKeyFor)}.rckey");
            var (_, envelope) = state.IssueClientKey(options.CreateKeyFor, Permissions.Full,
                "Выпущен при установке", null, "127.0.0.1");
            KeyFile.Save(envelope, keyPath);
            Console.WriteLine();
            Console.WriteLine($"Файл-ключ создан: {keyPath}");
            Console.WriteLine("Передайте его администратору вместе с адресом сервера.");
        }

        // 6. Запуск.
        var (started, startMessage) = ServiceInstaller.Start();
        Console.WriteLine(startMessage);

        Console.WriteLine();
        Console.WriteLine("=== Установка завершена ===");
        Console.WriteLine($"Служба: {ServiceInstaller.DefaultServiceName}");
        Console.WriteLine($"Журнал: {Path.Combine(RcPaths.ServerLogDirectory, "remotecontrol.log")}");
        Console.WriteLine("Проверка состояния: RemoteControl.Server.exe --status");

        state.Dispose();
        return started ? 0 : 8;
    }

    private static void WriteInitialCredentials(string password)
    {
        Console.WriteLine();
        Console.WriteLine("┌──────────────────────────────────────────────────────────────┐");
        Console.WriteLine("│ СОЗДАНА УЧЁТНАЯ ЗАПИСЬ АДМИНИСТРАТОРА                        │");
        Console.WriteLine("│ Логин:  admin                                                │");
        Console.WriteLine($"│ Пароль: {password,-52}│");
        Console.WriteLine("│ Сохраните пароль — он больше не будет показан.               │");
        Console.WriteLine("│ Рекомендуется вход по файлу-ключу (.rckey), а не по паролю.   │");
        Console.WriteLine("└──────────────────────────────────────────────────────────────┘");
        Console.WriteLine();
    }

    public static int Uninstall(bool purge)
    {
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

        var (success, message) = ServiceInstaller.Uninstall();
        Console.WriteLine(message);

        RemoveFirewallRule();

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
            Console.WriteLine($"  Пользователей: {state.Auth.Users.Count}");
            Console.WriteLine($"  Отозванных сертификатов: {state.Auth.RevokedThumbprints.Count}");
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
    }

    public static int CreateKey(string displayName, Permissions permissions, string? host, string? output,
        int validDays, string? comment)
    {
        var state = ServerState.Load(createIfMissing: false);
        try
        {
            var expires = validDays > 0 ? DateTimeOffset.UtcNow.AddDays(validDays) : (DateTimeOffset?)null;
            var (certificate, envelope) = state.IssueClientKey(displayName, permissions, comment, expires,
                host ?? "127.0.0.1");

            var path = output ?? Path.Combine(Environment.CurrentDirectory,
                $"RemoteControl-{SanitizeFileName(displayName)}.rckey");
            KeyFile.Save(envelope, path);

            Console.WriteLine($"Файл-ключ создан: {Path.GetFullPath(path)}");
            Console.WriteLine($"  Клиент:      {displayName} ({envelope.KeyId})");
            Console.WriteLine($"  Права:       {envelope.Permissions}");
            Console.WriteLine($"  Действителен до: {envelope.ExpiresUtc ?? "бессрочно"}");
            Console.WriteLine($"  Сервер:      {envelope.ServerHost}:{envelope.ServerPort}");
            Console.WriteLine($"  Отпечаток:   {envelope.ClientCertificateThumbprint}");
            certificate.Dispose();
            return 0;
        }
        finally
        {
            state.Dispose();
        }
    }

    public static int CreateUser(string userName, Permissions permissions, string? password)
    {
        var state = ServerState.Load(createIfMissing: false);
        try
        {
            var existing = state.Auth.Users.FirstOrDefault(u =>
                string.Equals(u.UserName, userName, StringComparison.OrdinalIgnoreCase));

            var generated = password is null;
            var actual = password ?? PasswordHasher.Generate(20);

            if (existing is null)
            {
                state.Auth.Users.Add(new UserRecord
                {
                    UserName = userName,
                    PasswordHash = PasswordHasher.Hash(actual),
                    Permissions = permissions,
                    Enabled = true,
                });
            }
            else
            {
                existing.PasswordHash = PasswordHasher.Hash(actual);
                existing.Permissions = permissions;
                existing.Enabled = true;
            }

            state.Save();
            Console.WriteLine($"Учётная запись «{userName}» {(existing is null ? "создана" : "обновлена")}.");
            Console.WriteLine($"  Права: {permissions}");
            if (generated)
            {
                Console.WriteLine($"  Пароль: {actual}");
            }
            else
            {
                Console.WriteLine("  Пароль: задан пользователем");
            }

            return 0;
        }
        finally
        {
            state.Dispose();
        }
    }

    public static int RevokeCertificate(string thumbprintOrKeyFile)
    {
        var state = ServerState.Load(createIfMissing: false);
        try
        {
            string thumbprint = thumbprintOrKeyFile;
            if (File.Exists(thumbprintOrKeyFile))
            {
                var envelope = KeyFile.Load(thumbprintOrKeyFile);
                thumbprint = envelope.ClientCertificateThumbprint;
            }

            state.Auth.Revoke(thumbprint);
            state.Save();
            Console.WriteLine($"Сертификат отозван: {thumbprint}");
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
    public List<string> HostNames { get; } = [];
    public string? CreateKeyFor { get; set; }
}

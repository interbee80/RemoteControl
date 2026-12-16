using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Util;
using RemoteControl.Core.Win32;
using RemoteControl.Server.Service;

namespace RemoteControl.Server.V2;

/// <summary>
/// Установка сервера: файлы в Program Files, служба, настройки с паролем.
/// </summary>
/// <remarks>
/// Установка идёт из того каталога, откуда запущен exe: сначала файлы копируются в
/// <see cref="InstallRoot"/>, служба регистрируется на копию, а не на папку сборки. Так после
/// установки папку с исходной сборкой можно удалить — служба продолжит работать.
/// <para>
/// Пароль задаётся ключом <c>--password</c> или генерируется; он показывается один раз, в
/// настройках остаётся только хеш.
/// </para>
/// </remarks>
public static class V2Installer
{
    /// <summary>Куда устанавливается сервер.</summary>
    public static string InstallRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RemoteControl");

    /// <summary>Путь к установленному exe — на него ссылается служба.</summary>
    public static string InstalledExePath => Path.Combine(InstallRoot, "RemoteControl.Server.exe");

    /// <summary>Устанавливает сервер и запускает службу. Возвращает код выхода.</summary>
    public static int Install(string[] args)
    {
        Console.WriteLine("=== Установка RemoteControl Server ===");

        if (!SessionHelper.IsElevated && !SessionHelper.IsSystem)
        {
            Console.Error.WriteLine("Требуются права администратора: запустите консоль от имени администратора.");
            return 5;
        }

        // 1. Файлы в Program Files. Если запущено уже оттуда — копировать нечего.
        var source = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(source, InstallRoot.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"Копирование файлов: {source} → {InstallRoot}");
            if (!TryCopyFiles(source, InstallRoot, out var copyError))
            {
                Console.Error.WriteLine($"Не удалось скопировать файлы: {copyError}");
                return 6;
            }
        }

        // 2. Настройки: порт и пароль. Пароль из ключа, иначе уже сохранённый, иначе новый.
        ReinstallPreviousService(args);

        var (config, generated) = V2ServiceConfig.LoadOrCreate();
        var port = ReadInt(args, "--port");
        if (port is > 0 and < 65536)
        {
            config.Port = port;
        }

        var frameRate = ReadInt(args, "--fps");
        if (frameRate is > 0 and <= 60)
        {
            config.FrameRate = frameRate;
        }

        var quality = ReadInt(args, "--quality");
        if (quality is >= 10 and <= 95)
        {
            config.Quality = quality;
        }

        var password = ReadText(args, "--password");
        if (!string.IsNullOrWhiteSpace(password))
        {
            config.PasswordHash = Core.Security.PasswordHasher.Hash(password);
            generated = null;
        }

        if (!V2ServiceConfig.TrySave(config, out var configError))
        {
            Console.Error.WriteLine(configError);
            return 7;
        }

        // 3. Служба: регистрируется на установленный exe и запускается.
        var (installed, message) = ServiceInstaller.Install(InstalledExePath, V2ServiceMode.ServiceName,
            V2ServiceMode.ServiceArgument);
        Console.WriteLine(message);
        if (!installed)
        {
            return 8;
        }

        // Политику SoftwareSASGeneration установщик НЕ трогает: это ослабляет защиту машины, и
        // решать это должен администратор. Кнопка Ctrl+Alt+Del отложена (см. TODO), а сервер
        // честно сообщает причину, если политика её запрещает.
        if (!Core.Security.SasPolicy.IsAllowed)
        {
            Console.WriteLine($"Ctrl+Alt+Del: {Core.Security.SasPolicy.Explain(Core.Security.SasPolicy.Read())}");
        }

        Console.WriteLine(ServiceInstaller.Start(V2ServiceMode.ServiceName).Message);

        Console.WriteLine();
        Console.WriteLine($"Установлено в: {InstallRoot}");
        Console.WriteLine($"Служба:        {V2ServiceMode.ServiceName}");
        Console.WriteLine($"Порт:          {config.Port}");
        Console.WriteLine("Захват экрана: сеанс вошедшего пользователя (пока никто не вошёл, порт не слушается)");
        Console.WriteLine($"Настройки:     {V2ServiceConfig.FilePath}");

        if (password is not null)
        {
            Console.WriteLine("Пароль задан ключом --password.");
        }
        else if (generated is not null)
        {
            Console.WriteLine($"Пароль сервера: {generated}");
            Console.WriteLine("Сохраните его: в настройках остался только хеш.");
        }
        else
        {
            Console.WriteLine("Пароль прежний: он уже был задан в настройках.");
        }

        Console.WriteLine();
        Console.WriteLine($"Подключение: RemoteControl.Client.exe → {Environment.MachineName}:{config.Port}");
        Log.Info($"Установка завершена: {InstallRoot}, порт {config.Port}", nameof(V2Installer));
        return 0;
    }

    /// <summary>Полное удаление: служба, файлы, настройки.</summary>
    public static int Uninstall(string[] args)
    {
        Console.WriteLine("=== Удаление RemoteControl Server ===");

        if (!SessionHelper.IsElevated && !SessionHelper.IsSystem)
        {
            Console.Error.WriteLine("Требуются права администратора.");
            return 5;
        }

        Console.WriteLine(ServiceInstaller.StopService(V2ServiceMode.ServiceName).Message);
        Console.WriteLine(ServiceInstaller.Uninstall(V2ServiceMode.ServiceName).Message);

        // Файлы удаляем только из каталога установки: запущенный из сборки exe сам себя не тронет.
        var purge = args.Any(argument => string.Equals(argument, "--purge", StringComparison.OrdinalIgnoreCase));
        var runningFromInstall = string.Equals(
            AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar),
            InstallRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

        if (Directory.Exists(InstallRoot) && !runningFromInstall)
        {
            try
            {
                Directory.Delete(InstallRoot, recursive: true);
                Console.WriteLine($"Файлы удалены: {InstallRoot}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Файлы не удалены ({ex.Message}). Удалите папку вручную.");
            }
        }

        if (purge && Directory.Exists(RcPaths.ServerRoot))
        {
            try
            {
                Directory.Delete(RcPaths.ServerRoot, recursive: true);
                Console.WriteLine($"Настройки и данные удалены: {RcPaths.ServerRoot}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Данные не удалены ({ex.Message}).");
            }
        }
        else if (!purge)
        {
            Console.WriteLine($"Настройки оставлены: {V2ServiceConfig.FilePath} (ключ --purge удалит их)");
        }

        return 0;
    }

    /// <summary>Запрошена работа с файлами-ключами: <c>--new-key</c>, <c>--keys</c>, <c>--remove-key</c>.</summary>
    public static bool IsKeysRequested(string[] args) => args.Any(argument =>
        string.Equals(argument, "--new-key", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(argument, "--keys", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(argument, "--remove-key", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Файлы-ключи нового протокола: создание, список, удаление. Каталог тот же, что у старого
    /// сервера (`keys` в данных сервера) — ключ один на установку, а не на протокол.
    /// </summary>
    public static int Keys(string[] args)
    {

        var keys = new Core.Security.KeyFileStore(RcPaths.ServerKeysDirectory);

        if (Has(args, "--new-key"))
        {
            var bytes = ReadInt(args, "--bytes");
            try
            {
                var path = keys.Generate(bytes: bytes is >= Core.Security.KeyFileStore.MinBytes
                    and <= Core.Security.KeyFileStore.MaxBytes ? bytes : null);
                Console.WriteLine($"Файл-ключ создан: {path}");
                Console.WriteLine($"  Размер: {new FileInfo(path).Length} байт");
                Console.WriteLine($"  Каталог: {keys.Directory}");
                Console.WriteLine("  Копию передайте оператору: клиент входит по ней, а не по паролю.");

                var output = ReadText(args, "--out");
                if (!string.IsNullOrWhiteSpace(output))
                {
                    File.Copy(path, Path.GetFullPath(output), overwrite: true);
                    Console.WriteLine($"  Копия: {Path.GetFullPath(output)}");
                }

                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Файл-ключ не создан: {ex.Message}");
                return 1;
            }
        }

        if (Has(args, "--remove-key"))
        {
            var name = ReadText(args, "--name");
            if (string.IsNullOrWhiteSpace(name))
            {
                Console.Error.WriteLine("Укажите имя файла-ключа: --remove-key --name «key-default.bin»");
                return 2;
            }

            var path = Path.Combine(keys.Directory, Path.GetFileName(name));
            if (!File.Exists(path))
            {
                Console.Error.WriteLine($"Файл-ключ не найден: {path}");
                return 1;
            }

            File.Delete(path);
            Console.WriteLine($"Файл-ключ удалён: {path}");
            return 0;
        }

        // --keys: что вообще можно предъявить серверу.
        var entries = keys.List();
        Console.WriteLine($"Файлы-ключи: {keys.Directory}");
        if (entries.Count == 0)
        {
            Console.WriteLine("  нет ни одного — создайте: --new-key");
            return 0;
        }

        foreach (var entry in entries)
        {
            Console.WriteLine($"  {entry.FileName}: {entry.Length} байт, SHA-256 {Convert.ToHexString(entry.Sha256)[..16]}…");
        }

        return 0;
    }


    /// <summary>Состояние установки: служба, версия, порт.</summary>
    public static int Status()
    {
        var (installed, state) = ServiceInstaller.GetStatus(V2ServiceMode.ServiceName);
        var serviceText = installed
            ? $"установлена, состояние: {DescribeState(state)}"
            : "не установлена";

        Console.WriteLine("=== RemoteControl Server ===");
        Console.WriteLine($"Служба:    {V2ServiceMode.ServiceName} — {serviceText}");
        var filesText = !File.Exists(InstalledExePath)
            ? "не установлены"
            : installed ? InstallRoot : $"{InstallRoot} (файлы есть, служба не установлена)";
        Console.WriteLine($"Файлы:     {filesText}");
        Console.WriteLine($"Версия:    {BuildVersion.Current}");

        if (File.Exists(V2ServiceConfig.FilePath))
        {
            var (config, _) = V2ServiceConfig.LoadOrCreate();
            Console.WriteLine($"Настройки: {V2ServiceConfig.FilePath}");
            Console.WriteLine($"Порт:      {config.Port}");
        }

        return installed ? 0 : 1;
    }

    /// <summary>Останавливает прежнюю службу перед переустановкой файлов.</summary>
    private static void ReinstallPreviousService(string[] args)
    {
        var (installed, _) = ServiceInstaller.GetStatus(V2ServiceMode.ServiceName);
        if (installed)
        {
            Console.WriteLine(ServiceInstaller.StopService(V2ServiceMode.ServiceName).Message);
        }
        else
        {
            _ = args;
        }
    }

    private static string DescribeState(uint state) => state switch
    {
        4 => "работает",
        1 => "остановлена",
        2 => "запускается",
        3 => "останавливается",
        _ => $"код {state}",
    };

    private static bool TryCopyFiles(string source, string destination, out string error)
    {
        try
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                var target = Path.Combine(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }

            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static int ReadInt(string[] args, string name)
    {
        var value = ReadText(args, name);
        return int.TryParse(value, out var parsed) ? parsed : 0;
    }

    private static string? ReadText(string[] args, string name)
    {
        var index = Array.FindIndex(args, argument =>
            string.Equals(argument, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && args.Length > index + 1 ? args[index + 1] : null;
    }

    private static bool Has(string[] args, string name) => Array.Exists(args,
        argument => string.Equals(argument, name, StringComparison.OrdinalIgnoreCase));
}

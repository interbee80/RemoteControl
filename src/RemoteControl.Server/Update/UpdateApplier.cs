using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Update;
using RemoteControl.Core.Util;
using RemoteControl.Server.Service;

namespace RemoteControl.Server.Update;

/// <summary>Принятый и проверенный пакет: манифест и распакованный каталог.</summary>
public sealed record StagedUpdate(UpdateManifest Manifest, string PackagePath, string StagingDirectory);

/// <summary>
/// Установка пакета обновления. Работающий exe нельзя перезаписать, поэтому применяет
/// обновление его копия, запущенная из временного каталога: она дожидается остановки
/// службы, делает резервную копию, подменяет файлы и запускает службу обратно.
/// </summary>
public static class UpdateApplier
{
    public static string UpdatesDirectory => Path.Combine(RcPaths.ServerRoot, "updates");

    public static string BackupDirectory => Path.Combine(RcPaths.ServerRoot, "backup");

    /// <summary>
    /// Принять пакет: прочитать манифест, убедиться, что версия новее текущей,
    /// сохранить архив и распаковать его в каталог подготовки с проверкой всех SHA-256.
    /// </summary>
    public static bool TryStage(byte[] package, string currentVersion, out StagedUpdate? staged, out string error)
        => TryStage(package, currentVersion, UpdatesDirectory, out staged, out error);

    /// <summary>
    /// То же, но с явным каталогом подготовки — так путь проверяется самотестом, не трогая
    /// настоящий каталог обновлений установки.
    /// </summary>
    public static bool TryStage(byte[] package, string currentVersion, string updatesDirectory,
        out StagedUpdate? staged, out string error)
    {
        staged = null;

        if (!UpdatePackage.TryReadManifest(package, out var manifest, out error))
        {
            return false;
        }

        if (!UpdatePackage.IsNewer(manifest!.Version, currentVersion))
        {
            error = $"Версия {manifest.Version} не новее установленной {currentVersion} — обновление не требуется.";
            return false;
        }

        try
        {
            Directory.CreateDirectory(updatesDirectory);

            // Чистим каталоги подготовки прошлых попыток.
            foreach (var old in Directory.EnumerateDirectories(updatesDirectory, "staging-*"))
            {
                try
                {
                    Directory.Delete(old, recursive: true);
                }
                catch
                {
                    // не критично
                }
            }

            var packagePath = Path.Combine(updatesDirectory,
                $"update-{manifest.Version}-{UpdatePackage.Sha256Bytes(package)[..8]}.zip");
            File.WriteAllBytes(packagePath, package);

            var staging = Path.Combine(updatesDirectory, "staging-" + manifest.Version);
            if (!UpdatePackage.TryExtract(package, staging, out var extracted, out error))
            {
                return false;
            }

            // Манифест кладём рядом с файлами: по нему применяющая сторона проверяет каталог.
            File.WriteAllText(Path.Combine(staging, UpdatePackage.ManifestName),
                JsonSerializer.Serialize(extracted!, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));

            staged = new StagedUpdate(extracted!, packagePath, staging);
            Log.Info($"Пакет обновления принят: {UpdatePackage.Describe(extracted!)}", nameof(UpdateApplier));
            return true;
        }
        catch (Exception ex)
        {
            error = "Не удалось подготовить пакет: " + ex.Message;
            Log.Error($"Подготовка пакета обновления: {ex}", nameof(UpdateApplier));
            return false;
        }
    }

    /// <summary>
    /// Принять пакет из файла — путь протокола v2: он складывает пакет кусками в файл и
    /// передаёт его сюда. Дальше: манифест, проверка версии, распаковка и
    /// контрольные суммы файлов.
    /// </summary>
    public static bool TryStageFromFile(string packagePath, string currentVersion,
        out StagedUpdate? staged, out string error)
        => TryStageFromFile(packagePath, currentVersion, UpdatesDirectory, out staged, out error);

    /// <summary>То же с явным каталогом подготовки.</summary>
    public static bool TryStageFromFile(string packagePath, string currentVersion, string updatesDirectory,
        out StagedUpdate? staged, out string error)
    {
        staged = null;
        error = string.Empty;

        try
        {
            var package = File.ReadAllBytes(packagePath);
            return TryStage(package, currentVersion, updatesDirectory, out staged, out error);
        }
        catch (Exception ex)
        {
            error = "Не удалось прочитать пакет: " + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Запустить применение обновления отдельным процессом и вернуть его PID.
    /// Процесс — копия текущего exe во временном каталоге, поэтому подмена файлов
    /// в каталоге программы ему не мешает.
    /// </summary>
    public static bool TryStartDetached(StagedUpdate staged, string targetDirectory, int waitForProcessId,
        out string error)
        => TryStartDetachedFromDirectory(staged.StagingDirectory, staged.Manifest, targetDirectory, waitForProcessId,
            out error);

    /// <summary>
    /// Запустить применение обновления отдельным процессом из указанного каталога подготовки.
    /// Нужен и серверу (по пакету от клиента), и ручному режиму --apply-update, когда
    /// обновляется именно текущая установка: работающий exe заменить нельзя.
    /// </summary>
    public static bool TryStartDetachedFromDirectory(string stagingDirectory, UpdateManifest manifest,
        string targetDirectory, int waitForProcessId, out string error)
    {
        error = string.Empty;

        try
        {
            var tempDirectory = Path.Combine(Path.GetTempPath(),
                "RemoteControlUpdate-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tempDirectory);

            var sourceDirectory = AppContext.BaseDirectory;
            var copied = 0;
            foreach (var file in Directory.EnumerateFiles(sourceDirectory, "*"))
            {
                var extension = Path.GetExtension(file);
                if (extension is not (".exe" or ".dll" or ".json"))
                {
                    continue;
                }

                var name = Path.GetFileName(file);
                if (name.Equals("server.json", StringComparison.OrdinalIgnoreCase))
                {
                    // Настройки сервера — данные, а не программа: они лежат в каталоге данных.
                    continue;
                }

                File.Copy(file, Path.Combine(tempDirectory, name), overwrite: true);
                copied++;
            }

            if (copied == 0)
            {
                error = "Не удалось подготовить применяющий процесс: рядом нет файлов программы.";
                return false;
            }

            var updaterExe = Path.Combine(tempDirectory, Path.GetFileName(Environment.ProcessPath!) ?? "RemoteControl.Server.exe");

            var arguments = new StringBuilder();
            arguments.Append("--apply-update ").Append(Quote(stagingDirectory));
            arguments.Append(" --target ").Append(Quote(targetDirectory));
            arguments.Append(" --wait-pid ").Append(waitForProcessId);
            arguments.Append(" --data-dir ").Append(Quote(RcPaths.ServerRoot));

            // --no-elevate обязателен: иначе служебный процесс решил бы, что ему нужны права
            // администратора, и показал бы пользователю окно UAC прямо во время обновления.
            arguments.Append(" --no-elevate");

            var startInfo = new ProcessStartInfo(updaterExe, arguments.ToString())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = tempDirectory,
            };

            var process = Process.Start(startInfo);
            if (process is null)
            {
                error = "Не удалось запустить применяющий процесс.";
                return false;
            }

            // Даём процессу полторы секунды: если он не смог стартовать (нет файлов, среда,
            // права), лучше сообщить об этом сразу, чем оставить пользователя гадать,
            // почему сервер не обновился.
            Thread.Sleep(1500);
            try
            {
                if (process.HasExited)
                {
                    // Код 0 — работа уже сделана. Так бывает в портативном режиме, когда
                    // службы на этот каталог нет: ждать остановки нечего, файлы заменены,
                    // и процесс успевает завершиться раньше, чем мы это проверим.
                    if (process.ExitCode == 0)
                    {
                        Log.Info($"Обновление до {manifest.Version} применено: применяющий процесс " +
                                 "завершился с кодом 0.", nameof(UpdateApplier));
                        return true;
                    }

                    error = $"Применяющий процесс завершился сразу после запуска (код {process.ExitCode}). " +
                            $"Журнал: {Path.Combine(RcPaths.ServerLogDirectory, "update.log")}";
                    Log.Error(error, nameof(UpdateApplier));
                    return false;
                }
            }
            catch (InvalidOperationException)
            {
                // процесс уже освобождён — считаем, что стартовал
            }

            Log.Info($"Обновление до {manifest.Version} запущено отдельным процессом (PID {process.Id}).",
                nameof(UpdateApplier));
            return true;
        }
        catch (Exception ex)
        {
            error = "Не удалось запустить обновление: " + ex.Message;
            Log.Error($"Запуск обновления: {ex}", nameof(UpdateApplier));
            return false;
        }
    }

    /// <summary>
    /// Применить обновление (выполняется в отдельном процессе, режим --apply-update).
    /// </summary>
    public static int Apply(string stagingDirectory, string targetDirectory, int waitForProcessId)
    {
        Log.Info($"=== Обновление: {stagingDirectory} → {targetDirectory} ===", nameof(UpdateApplier));

        try
        {
            var manifestPath = Path.Combine(stagingDirectory, UpdatePackage.ManifestName);
            if (!File.Exists(manifestPath))
            {
                Log.Error($"В каталоге подготовки нет {UpdatePackage.ManifestName}.", nameof(UpdateApplier));
                return 1;
            }

            var manifest = JsonSerializer.Deserialize<UpdateManifest>(File.ReadAllText(manifestPath, Encoding.UTF8));
            if (manifest is null)
            {
                Log.Error("Не удалось разобрать манифест обновления.", nameof(UpdateApplier));
                return 1;
            }

            if (!UpdatePackage.VerifyDirectory(stagingDirectory, manifest, out var verifyError))
            {
                Log.Error($"Файлы обновления повреждены: {verifyError}", nameof(UpdateApplier));
                return 1;
            }

            if (!Directory.Exists(targetDirectory))
            {
                Log.Error($"Каталог программы не найден: {targetDirectory}", nameof(UpdateApplier));
                return 1;
            }

            // Служба, зарегистрированная ИМЕННО на этот каталог. Чужие установки
            // (например, соседняя копия сервера) не трогаем вообще.
            var serviceName = FindServiceForDirectory(targetDirectory);
            Log.Info(serviceName is null
                ? "Служба для этого каталога не зарегистрирована — портативный режим."
                : $"Служба этого каталога: {serviceName}", nameof(UpdateApplier));

            // 1. Остановить службу и дождаться завершения старого процесса.
            if (serviceName is not null)
            {
                var (stopped, stopMessage) = ServiceInstaller.StopService(serviceName);
                Log.Info($"Остановка службы: {stopMessage}", nameof(UpdateApplier));
                if (!stopped)
                {
                    Log.Warn($"Штатная остановка не удалась ({stopMessage}) — ждём завершения процесса.",
                        nameof(UpdateApplier));
                }
            }

            WaitForProcessExit(waitForProcessId, TimeSpan.FromSeconds(60));
            if (serviceName is not null)
            {
                WaitForServiceStopped(serviceName, TimeSpan.FromSeconds(60));
            }

            // 2. Резервная копия текущей версии.
            var backup = Path.Combine(BackupDirectory, $"backup-{DateTime.Now:yyyyMMdd-HHmmss}");
            if (!TryBackup(targetDirectory, backup, out var backupError))
            {
                Log.Error($"Резервная копия не создана: {backupError}", nameof(UpdateApplier));
                return 1;
            }

            Log.Info($"Резервная копия: {backup}", nameof(UpdateApplier));

            // 3. Подмена файлов.
            var copied = CopyFiles(stagingDirectory, targetDirectory, manifest);
            if (copied != manifest.Files.Count)
            {
                Log.Error($"Скопировано файлов: {copied} из {manifest.Files.Count}.", nameof(UpdateApplier));
                Restore(backup, targetDirectory);
                return 1;
            }

            Log.Info($"Файлы обновлены до версии {manifest.Version}.", nameof(UpdateApplier));

            // 4. Запуск службы и проверка, что она жива.
            if (serviceName is null)
            {
                Log.Info("Портативный режим: файлы заменены, запустите сервер заново.", nameof(UpdateApplier));
                return 0;
            }

            var (started, startMessage) = ServiceInstaller.Start(serviceName);
            Log.Info($"Запуск службы: {startMessage}", nameof(UpdateApplier));
            if (started && WaitForServiceRunning(serviceName, TimeSpan.FromSeconds(60)))
            {
                Log.Info("Обновление завершено: служба работает на новой версии.", nameof(UpdateApplier));
                return 0;
            }

            // 5. Не поднялась — откат.
            Log.Error("Новая версия не запустилась: откатываюсь на резервную копию.", nameof(UpdateApplier));
            Restore(backup, targetDirectory);
            var (rolledBack, rolledBackMessage) = ServiceInstaller.Start(serviceName);
            Log.Warn($"После отката: {rolledBackMessage}", nameof(UpdateApplier));
            return rolledBack ? 2 : 3;
        }
        catch (Exception ex)
        {
            Log.Error($"Обновление не удалось: {ex}", nameof(UpdateApplier));
            return 1;
        }
        finally
        {
            Log.Shutdown();
        }
    }

    /// <summary>
    /// Имя службы, зарегистрированной на этот каталог программы, или null.
    /// Смотрим через реестр: в образе пути служб лежат имена exe и их каталоги.
    /// </summary>
    public static string? FindServiceForDirectory(string targetDirectory)
    {
        try
        {
            var target = Path.GetFullPath(targetDirectory).TrimEnd(Path.DirectorySeparatorChar);
            using var services = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services");
            if (services is null)
            {
                return null;
            }

            foreach (var name in services.GetSubKeyNames())
            {
                using var key = services.OpenSubKey(name);
                if (key?.GetValue("ImagePath") is not string imagePath || imagePath.Length == 0)
                {
                    continue;
                }

                var expanded = Environment.ExpandEnvironmentVariables(imagePath).Trim();
                if (expanded.StartsWith('"'))
                {
                    var closing = expanded.IndexOf('"', 1);
                    expanded = closing > 0 ? expanded[1..closing] : expanded.Trim('"');
                }
                else
                {
                    var space = expanded.IndexOf(" -", StringComparison.Ordinal);
                    if (space > 0)
                    {
                        expanded = expanded[..space];
                    }
                }

                var directory = Path.GetDirectoryName(expanded.Trim());
                if (directory is null)
                {
                    continue;
                }

                if (string.Equals(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar), target,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return name;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Не удалось определить службу каталога: {ex.Message}", nameof(UpdateApplier));
        }

        return null;
    }

    private static void WaitForProcessExit(int processId, TimeSpan timeout)
    {
        if (processId <= 0)
        {
            return;
        }

        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                if (process.HasExited)
                {
                    Log.Info($"Процесс {processId} завершён.", nameof(UpdateApplier));
                    return;
                }
            }
            catch (ArgumentException)
            {
                Log.Info($"Процесс {processId} уже завершён.", nameof(UpdateApplier));
                return;
            }

            Thread.Sleep(300);
        }

        // Не дождались — завершаем принудительно: это тот самый процесс, который мы заменяем.
        try
        {
            using var stuck = Process.GetProcessById(processId);
            stuck.Kill(entireProcessTree: false);
            Log.Warn($"Процесс {processId} не завершился за {timeout.TotalSeconds:0} с — остановлен принудительно.",
                nameof(UpdateApplier));
        }
        catch (Exception ex)
        {
            Log.Warn($"Не удалось остановить процесс {processId}: {ex.Message}", nameof(UpdateApplier));
        }
    }

    private static void WaitForServiceStopped(string serviceName, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var (installed, state) = ServiceInstaller.GetStatus(serviceName);
            if (!installed || state == 1) // SERVICE_STOPPED
            {
                return;
            }

            Thread.Sleep(300);
        }

        Log.Warn("Служба не остановилась за отведённое время.", nameof(UpdateApplier));
    }

    private static bool WaitForServiceRunning(string serviceName, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var (installed, state) = ServiceInstaller.GetStatus(serviceName);
            if (installed && state == 4) // SERVICE_RUNNING
            {
                return true;
            }

            Thread.Sleep(500);
        }

        return false;
    }

    private static bool TryBackup(string targetDirectory, string backupDirectory, out string error)
    {
        error = string.Empty;
        try
        {
            Directory.CreateDirectory(backupDirectory);
            foreach (var file in Directory.EnumerateFiles(targetDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(targetDirectory, file);
                var destination = Path.Combine(backupDirectory, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static int CopyFiles(string stagingDirectory, string targetDirectory, UpdateManifest manifest)
    {
        var copied = 0;
        foreach (var file in manifest.Files)
        {
            var source = Path.Combine(stagingDirectory, file.Path.Replace('/', Path.DirectorySeparatorChar));
            var destination = Path.Combine(targetDirectory, file.Path.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination, overwrite: true);
                copied++;
            }
            catch (Exception ex)
            {
                Log.Error($"Файл «{file.Path}» не заменён: {ex.Message}", nameof(UpdateApplier));
            }
        }

        return copied;
    }

    private static void Restore(string backupDirectory, string targetDirectory)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(backupDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(backupDirectory, file);
                var destination = Path.Combine(targetDirectory, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }

            Log.Warn($"Файлы восстановлены из {backupDirectory}.", nameof(UpdateApplier));
        }
        catch (Exception ex)
        {
            Log.Error($"Откат не удался: {ex.Message}", nameof(UpdateApplier));
        }
    }

    /// <summary>
    /// Заключить путь в кавычки по правилам командной строки Windows. Обратная косая черта
    /// перед закрывающей кавычкой экранирует её, поэтому завершающие разделители снимаем:
    /// иначе, например, «--target "C:\Program Files\RemoteControl\"» проглотит весь
    /// остаток командной строки, и применяющий процесс получит мусор вместо аргументов.
    /// </summary>
    private static string Quote(string value)
    {
        var text = value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (text.Length == 0)
        {
            text = value;
        }

        if (text.EndsWith(':'))
        {
            // Корень диска: разделитель нужен, но его придётся удвоить.
            return $"\"{text}\\\\\"";
        }

        return $"\"{text}\"";
    }
}

using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Util;
using RemoteControl.Core.Win32;
using RemoteControl.Server.Legacy;
using RemoteControl.Server.Install;
using RemoteControl.Server.Service;
#pragma warning disable CS0618 // типы старого обмена помечены устаревшими намеренно: он ещё работает

namespace RemoteControl.Server;

internal static class Program
{
    private static ServerHost? _host;
    private static AgentSupervisor? _supervisor;

    private static int Main(string[] args)
    {
        try
        {
            // Каталог данных применяем до всех входов: иначе --screen, --session-host и работа
            // с файлами-ключами игнорировали бы его и лезли в настоящий ProgramData. Именно так
            // ключ, созданный с --data-dir, оказывался «не найден на сервере».
            ApplyDataDirectory(args);

            // Служба нового протокола: отдельные входы установки, удаления и работы под SCM.
            if (V2.V2ServiceMode.IsInstallRequested(args))
            {
                return V2.V2Installer.Install(args);
            }

            if (V2.V2ServiceMode.IsUninstallRequested(args))
            {
                return V2.V2Installer.Uninstall(args);
            }

            if (args.Any(argument =>
                    string.Equals(argument, "--status", StringComparison.OrdinalIgnoreCase)))
            {
                return V2.V2Installer.Status();
            }

            if (V2.V2ServiceMode.IsServiceRequested(args))
            {
                return V2.V2ServiceMode.Run();
            }

            // Файлы-ключи нужны и новому протоколу: вход по ключу принимает сервер экрана,
            // а каталог ключей общий на установку. Без этого ключ было бы негде взять.
            if (V2.V2Installer.IsKeysRequested(args))
            {
                return V2.V2Installer.Keys(args);
            }

            // Сервер экрана в интерактивном сеансе: эту копию запускает служба, вручную она
            // не нужна (для проверки в консоли есть --screen).
            if (V2.V2SessionHost.IsRequested(args))
            {
                var hostOptions = CommandLine.Parse(args);
                return V2.V2SessionHost.Run(hostOptions.ParentProcessId, hostOptions.SessionId);
            }

            // Работник сеанса: служба держит протокол с клиентом, а этот процесс снимает экран и
            // внедряет ввод, общаясь со службой по именованному каналу.
            if (V2.V2WorkerMode.IsRequested(args))
            {
                var workerOptions = CommandLine.Parse(args);
                return V2.V2WorkerMode.Run(workerOptions.WorkerPipeName ?? string.Empty,
                    workerOptions.DataDirectory);
            }

            // Пакет обновления собирается тем же кодом, что применяет его на сервере:
            // так формат не разъедется между сборкой и установкой.
            if (args.Any(argument =>
                    string.Equals(argument, "--make-update-package", StringComparison.OrdinalIgnoreCase)))
            {
                return MakeUpdatePackage(args);
            }

            // Режим просмотра на новом протоколе — только по явному флагу. Без аргументов
            // сервер, как и раньше, показывает меню установки и настройки.
            if (V2.V2ScreenServer.IsRequested(args))
            {
                return V2.V2ScreenServer.Run(args);
            }

            return Run(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Критическая ошибка: {ex}");
            return 1;
        }
    }

    /// <summary>
    /// Старый протокол (v1) отключён: код остался в проекте, но ни один его вход не запускается —
    /// ни меню, ни консоль, ни служба, ни агент. Вернуть можно одной строкой.
    /// </summary>
    private static readonly bool LegacyProtocolEnabled = false;

    /// <summary>
    /// Собирает пакет обновления: <c>--make-update-package --from «каталог» --version «x.y.z» --out «файл.zip»</c>.
    /// </summary>
    private static int MakeUpdatePackage(string[] args)
    {
        var source = ReadArgument(args, "--from");
        var version = ReadArgument(args, "--version");
        var output = ReadArgument(args, "--out");

        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(version) ||
            string.IsNullOrWhiteSpace(output))
        {
            Console.Error.WriteLine("Нужны --from «каталог публикации», --version «x.y.z.N» и --out «файл.zip».");
            return 2;
        }

        try
        {
            var manifest = Core.Update.UpdatePackage.Create(source, version, output);
            var info = new FileInfo(output);
            Console.WriteLine($"Пакет {manifest.Version}: {manifest.Files.Count} файлов, " +
                              $"{info.Length / 1024} КБ → {output}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Пакет не собран: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Значение именованного аргумента вида <c>--name значение</c>.</summary>
    private static string? ReadArgument(string[] args, string name)
    {
        var index = Array.FindIndex(args, argument => string.Equals(argument, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && args.Length > index + 1 ? args[index + 1] : null;
    }

    /// <summary>Каталог данных из <c>--data-dir</c>: применяется до разбора режима, для всех входов.</summary>
    private static void ApplyDataDirectory(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (!string.Equals(args[i], "--data-dir", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(args[i + 1]))
            {
                continue;
            }

            RcPaths.OverrideServerRoot(Path.GetFullPath(args[i + 1]));
            return;
        }
    }

    /// <summary>
    /// Входы старого протокола: служба, консоль, агент, меню и установка v1. Всё остальное
    /// (<c>--selftest</c>, <c>--make-package</c>, <c>--apply-update</c>) — механизмы нового
    /// сервиса, и отключать их вместе со старым обменом нельзя.
    /// </summary>
    internal static bool IsLegacyMode(string mode) => mode is
        "service" or "console" or "run" or "agent" or "menu" or
        "install" or "uninstall" or "status" or "start" or "stop" or "discover" or
        "new-key" or "keys" or "remove-key" or "set-password" or
        "exclusions" or "remove-exclusions" or "internal-start" or "internal-remove-service";

    private static int Run(string[] args)
    {
        var options = CommandLine.Parse(args);

        // Старый протокол отключён: его входы (служба, консоль, агент, меню установки)
        // не запускаются. Режимы, которыми пользуется новый сервис, остаются: их вызывает
        // не человек, а сборка (--make-package), самотест и применяющий процесс обновления
        // (--apply-update). Раньше запрет стоял на всём сразу, и обновление сервера из
        // клиента не могло примениться: запущенный установщик печатал это меню и выходил.
        if (!LegacyProtocolEnabled && IsLegacyMode(options.Mode))
        {
            var message = "RemoteControl Server" + Environment.NewLine +
                          "  Проверка в консоли:  --screen [--port 7451] [--password «пароль»]" + Environment.NewLine +
                          "  Установить:          --install [--password «пароль»] [--port 7451]  (права администратора)" + Environment.NewLine +
                          "  Удалить:             --uninstall [--purge]" + Environment.NewLine +
                          "  Состояние:           --status";
            Log.Warn(message, category: "SERVER");
            Console.Error.WriteLine(message);
            return 2;
        }


        if (options.ShowHelp)
        {
            CommandLine.PrintHelp();
            return 0;
        }

        // Самоповышение прав: процесс объявлен как asInvoker и для операций, требующих
        // администратора, перезапускает себя через UAC. Флаг --elevated-attempt защищает
        // от бесконечного цикла, если повышение не сработало.
        if (Elevation.ModeNeedsElevation(options.Mode))
        {
            var elevationResult = Elevation.EnsureElevated(args, options.NoElevate, options.ElevatedAttempt,
                menuFallbackAllowed: options.Mode == "menu");
            if (elevationResult is not null)
            {
                return elevationResult.Value;
            }
        }

        switch (options.Mode)
        {
            case "menu":
                return SetupMenu.Run(args, Elevation.IsElevated);

            // Внутренние режимы: выполняются в отдельном процессе, чтобы блокировка
            // средства защиты не убивала сам установщик (см. ServiceInstaller).
            case "internal-start":
            {
                var (started, startMessage) = ServiceInstaller.StartAndWait();
                Console.WriteLine(startMessage);
                return started ? 0 : 8;
            }

            case "internal-remove-service":
            {
                var (removed, removeMessage) = ServiceInstaller.Uninstall();
                Console.WriteLine(removeMessage);
                return removed ? 0 : 9;
            }

            case "install":
            {
                var installOptions = new InstallOptions
                {
                    Port = options.Port,
                    DiscoveryPort = options.DiscoveryPort,
                    DisableDiscovery = options.DisableDiscovery,
                    AddExclusions = options.AddExclusions,
                    Password = options.Password,
                };
                installOptions.HostNames.AddRange(options.HostNames);
                return Installer.Install(installOptions);
            }

            case "uninstall":
                return Installer.Uninstall(options.Purge);

            case "status":
                Installer.Status();
                return 0;

            case "start":
            {
                var (ok, message) = ServiceInstaller.Start();
                Console.WriteLine(message);
                return ok ? 0 : 1;
            }

            case "stop":
            {
                var (ok, message) = ServiceInstaller.StopService();
                Console.WriteLine(message);
                return ok ? 0 : 1;
            }

            case "new-key":
                return Installer.NewKeyFile(options.Output, options.Bytes);

            case "keys":
                return Installer.ListKeys();

            case "remove-key":
                return Installer.RemoveKeyFile(options.Name ?? string.Empty);

            case "set-password":
                return Installer.SetPassword(options.Password);

            case "apply-update":
                return RunApplyUpdate(options);

            case "make-package":
                return RunMakePackage(options);

            case "selftest":
                ConfigureConsoleLogging();
                return SelfTest.Run();

            case "discover":
                return RunDiscover(options);

            case "exclusions":
                return Installer.Exclusions(add: true);

            case "remove-exclusions":
                return Installer.Exclusions(add: false);

            case "agent":
                return RunAgent(options);

            case "console":
            case "run":
                return RunConsole(options);

            default:
                return RunService(options, args);
        }
    }

    // ---------------------------------------------------------------- служба

    private static int RunService(CommandLine options, string[] originalArgs)
    {
        var ranAsService = RcWindowsService.TryRunAsService(
            ServiceInstaller.DefaultServiceName,
            RunServerAsync,
            (eventType, _) => _supervisor?.Nudge());

        if (ranAsService)
        {
            return 0;
        }

        // Запуск вручную: двойной щелчок по exe или запуск из консоли без аргументов.
        // Показываем меню самоустановки, предварительно запросив права администратора.
        if (Environment.UserInteractive)
        {
            var elevationResult = Elevation.EnsureElevated(originalArgs, options.NoElevate,
                options.ElevatedAttempt, menuFallbackAllowed: true);
            if (elevationResult is not null)
            {
                return elevationResult.Value;
            }

            return SetupMenu.Run(originalArgs, Elevation.IsElevated);
        }

        Console.Error.WriteLine("Этот процесс не запущен как служба Windows.");
        Console.Error.WriteLine("Установите службу: RemoteControl.Server.exe --install");
        Console.Error.WriteLine("Или запустите в консоли для отладки: RemoteControl.Server.exe --console");
        Console.Error.WriteLine();
        CommandLine.PrintHelp();
        return 2;
    }

    private static async Task RunServerAsync(CancellationToken cancellationToken)
    {
        var state = ServerState.Load(createIfMissing: true);

        Log.Configure(RcPaths.ServerLogDirectory, "remotecontrol", state.Config.LogLevel,
            echoToConsole: false, maxFileBytes: state.Config.MaxLogMegabytes * 1024L * 1024L);

        Log.Info("════════════════════════════════════════════════════", category: "START");
        Log.Info($"RemoteControl Server {ServerHost.Version}", category: "START");
        Log.Info($"Процесс: {Environment.ProcessPath}", category: "START");
        Log.Info($"Сеанс процесса: {System.Diagnostics.Process.GetCurrentProcess().SessionId}, " +
                 $"пользователь: {SessionHelper.GetCurrentProcessUser()}", category: "START");
        Log.Info($"Каталог данных: {RcPaths.ServerRoot}", category: "START");

        if (state.InitialPassword is not null)
        {
            Log.Warn($"Создан пароль сервера: {state.InitialPassword} — " +
                     "смените его командой --set-password.", category: "START");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var host = new ServerHost(state);
        _host = host;
        _supervisor = GetSupervisor(host);

        try
        {
            await host.RunAsync(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _host = null;
            _supervisor = null;
            state.Dispose();
            Log.Info("Служба RemoteControl остановлена.", category: "STOP");
            Log.Shutdown();
        }
    }

    private static AgentSupervisor? GetSupervisor(ServerHost host)
    {
        // AgentSupervisor создаётся внутри ServerHost; для уведомлений о смене сеанса
        // используем отдельную ссылку через публичное свойство.
        return host.AgentSupervisor;
    }

    // ---------------------------------------------------------------- поиск серверов в сети

    /// <summary>Диагностическая команда: найти серверы RemoteControl в локальной сети.</summary>
    private static int RunDiscover(CommandLine options)
    {
        ConfigureConsoleLogging();

        var port = options.DiscoveryPort is > 0 and < 65536
            ? options.DiscoveryPort
            : Core.Discovery.DiscoveryProtocol.DefaultPort;

        Console.WriteLine($"Поиск серверов RemoteControl: UDP-порт {port}, ожидание 3 с…");
        Console.WriteLine($"Адреса рассылки: {string.Join(", ", Core.Discovery.DiscoveryScanner.GetBroadcastTargets())}");

        var results = Core.Discovery.DiscoveryScanner.ScanAsync(new Core.Discovery.DiscoveryScanOptions
        {
            Port = port,
            Timeout = TimeSpan.FromSeconds(3),
            Attempts = 3,
        }).GetAwaiter().GetResult();

        if (results.Count == 0)
        {
            Console.WriteLine("Серверы не найдены. Проверьте, что служба запущена и разрешён UDP " +
                              $"{port} (правило фаервола «RemoteControl Server (UDP discovery)»).");
            return 1;
        }

        Console.WriteLine();
        Console.WriteLine($"Найдено серверов: {results.Count}");
        foreach (var result in results)
        {
            Console.WriteLine($"  «{result.DisplayName}» — {result.AddressText}");
            Console.WriteLine($"      версия {result.Response.ServerVersion}, протокол {result.Response.ProtocolVersion}, " +
                              $"агент: {(result.Response.AgentConnected ? "да" : "нет")}" +
                              (result.Response.SecureDesktopAvailable ? " (SYSTEM)" : string.Empty));
            Console.WriteLine($"      вход: {result.Capabilities}; ОС: {result.Response.OsVersion}; " +
                              $"~{result.RoundtripMs:0} мс");
        }

        return 0;
    }

    // ---------------------------------------------------------------- консольный режим
    private static int RunConsole(CommandLine options)
    {
        ConfigureConsoleLogging();

        var state = ServerState.Load(createIfMissing: true);
        if (options.Port is > 0 and < 65536)
        {
            state.Config.Port = options.Port;
            state.Save();
        }

        if (options.DiscoveryPort is > 0 and < 65536)
        {
            state.Config.DiscoveryPort = options.DiscoveryPort;
            state.Save();
        }

        if (options.DisableDiscovery)
        {
            state.Config.DiscoveryEnabled = false;
            state.Save();
        }

        Log.Configure(RcPaths.ServerLogDirectory, "remotecontrol-console", state.Config.LogLevel,
            echoToConsole: true);

        Console.WriteLine($"RemoteControl Server {ServerHost.Version}");
        Console.WriteLine($"Данные: {RcPaths.ServerRoot}");
        Console.WriteLine($"Сертификат: {state.ServerCertificate.Thumbprint}");
        Console.WriteLine("Способы входа: " + string.Join(", ", state.Auth.EnabledAuthModes()));
        Console.WriteLine($"Файлов-ключей: {state.KeyFiles.List().Count} ({RcPaths.ServerKeysDirectory})");
        Console.WriteLine(state.Config.DiscoveryEnabled
            ? $"Обнаружение в сети: UDP {state.Config.DiscoveryPort}"
            : "Обнаружение в сети: отключено");
        if (state.InitialPassword is not null)
        {
            Console.WriteLine($"Пароль сервера: {state.InitialPassword}");
        }

        Console.WriteLine("Сервер запускается. Ctrl+C — остановка.");
        Console.WriteLine();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            Console.WriteLine("Остановка…");
            cts.Cancel();
        };

        var host = new ServerHost(state);
        try
        {
            host.RunAsync(cts.Token).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal($"Ошибка сервера: {ex}", category: "CONSOLE");
            return 1;
        }
        finally
        {
            state.Dispose();
            Log.Shutdown();
        }
    }

    // ---------------------------------------------------------------- агент

    private static int RunAgent(CommandLine options)
    {
        if (string.IsNullOrEmpty(options.PipeName))
        {
            Console.Error.WriteLine("Агент запускается службой: --agent --pipe <имя> --session <id>");
            return 3;
        }

        ConfigureAgentLogging(options);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };

        // Если родительская служба исчезла, агент должен завершиться.
        if (options.ParentProcessId > 0)
        {
            _ = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(2000, cts.Token).ConfigureAwait(false);
                    try
                    {
                        using var parent = System.Diagnostics.Process.GetProcessById(options.ParentProcessId);
                        if (parent.HasExited)
                        {
                            throw new InvalidOperationException("родительский процесс завершён");
                        }
                    }
                    catch (ArgumentException)
                    {
                        Log.Info("Родительская служба завершилась — агент останавливается.", nameof(Program));
                        cts.Cancel();
                        return;
                    }
                    catch (InvalidOperationException)
                    {
                        cts.Cancel();
                        return;
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch
                    {
                        // прочие ошибки игнорируем
                    }
                }
            });
        }

        try
        {
            return AgentHost.RunAsync(options.PipeName, options.SessionId, cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal($"Агент аварийно завершился: {ex}", category: "AGENT");
            return 4;
        }
        finally
        {
            Log.Shutdown();
        }
    }

    // ---------------------------------------------------------------- обновление

    /// <summary>
    /// Применить подготовленное обновление. Вызывается отдельным процессом (копией exe
    /// из временного каталога), потому что работающий файл программы заменить нельзя.
    /// </summary>
    private static int RunApplyUpdate(CommandLine options)
    {
        // Журналируем до любых проверок: даже отказ должен быть виден в logs\update.log,
        // иначе неудачное обновление выглядит как «ничего не произошло».
        Log.Configure(RcPaths.ServerLogDirectory, "update", LogLevel.Info, echoToConsole: true);

        if (string.IsNullOrWhiteSpace(options.UpdatePath))
        {
            Log.Error("Не указан каталог обновления: --apply-update <каталог> [--target <каталог>]",
                "UPDATE");
            return 2;
        }

        var staging = Path.GetFullPath(options.UpdatePath!);
        if (!Directory.Exists(staging))
        {
            // Разрешаем передать сам zip: распакуем в каталог данных с проверкой сумм.
            // Именно в каталог данных, а не во временный: содержимое понадобится
            // применяющему процессу уже после того, как этот процесс завершится.
            if (!File.Exists(staging) || !staging.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                Log.Error($"Каталог или пакет обновления не найден: {staging}", "UPDATE");
                return 2;
            }

            Directory.CreateDirectory(Update.UpdateApplier.UpdatesDirectory);
            var unpacked = Path.Combine(Update.UpdateApplier.UpdatesDirectory, "staging-manual");
            if (!Core.Update.UpdatePackage.TryExtract(File.ReadAllBytes(staging), unpacked,
                    out var extracted, out var extractError))
            {
                Log.Error($"Пакет не принят: {extractError}", "UPDATE");
                return 1;
            }

            File.WriteAllText(Path.Combine(unpacked, Core.Update.UpdatePackage.ManifestName),
                System.Text.Json.JsonSerializer.Serialize(extracted,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
                new System.Text.UTF8Encoding(false));
            Log.Info($"Пакет распакован: версия {extracted!.Version}, файлов {extracted.Files.Count}", "UPDATE");
            staging = unpacked;
        }

        string target;
        if (!string.IsNullOrWhiteSpace(options.TargetDirectory))
        {
            target = Path.GetFullPath(options.TargetDirectory!);
        }
        else
        {
            var serviceName = Update.UpdateApplier.FindServiceForDirectory(AppContext.BaseDirectory);
            target = serviceName is not null ? Path.GetFullPath(AppContext.BaseDirectory) : Installer.InstallRoot;
        }

        var manifestPath = Path.Combine(staging, Core.Update.UpdatePackage.ManifestName);
        if (!File.Exists(manifestPath))
        {
            Log.Error($"В каталоге обновления нет {Core.Update.UpdatePackage.ManifestName}.", "UPDATE");
            return 1;
        }

        var manifest = System.Text.Json.JsonSerializer.Deserialize<Core.Update.UpdateManifest>(
            File.ReadAllText(manifestPath, System.Text.Encoding.UTF8));

        // Та же проверка, что и при обновлении по пакету от клиента: применяем только
        // версию новее установленной. Иначе легко случайно откатиться назад.
        if (manifest is not null && !options.Force)
        {
            var installed = ReadInstalledVersion(target);
            if (installed is not null && !Core.Update.UpdatePackage.IsNewer(manifest.Version, installed))
            {
                Log.Error($"Версия пакета {manifest.Version} не новее установленной {installed}. " +
                          "Для принудительной установки добавьте --force.", "UPDATE");
                return 1;
            }
        }

        // Обновляем сами себя: работающий exe заменить нельзя, поэтому применяет копия
        // из временного каталога (тот же путь, что и при обновлении по пакету от клиента).
        if (manifest is not null &&
            string.Equals(
                Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar),
                target.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            Log.Info("Обновляется текущая установка — запускаю применяющий процесс отдельно.", "UPDATE");
            if (!Update.UpdateApplier.TryStartDetachedFromDirectory(staging, manifest, target,
                    Environment.ProcessId, out var startError))
            {
                Log.Error($"Не удалось запустить обновление: {startError}", "UPDATE");
                return 1;
            }

            Log.Info("Обновление выполняется в отдельном процессе, этот можно закрыть.", "UPDATE");
            return 0;
        }

        return Update.UpdateApplier.Apply(staging, target, options.WaitProcessId);
    }

    /// <summary>
    /// Версия программы в целевом каталоге (из свойств exe) или null, если её не узнать.
    /// Нужна, чтобы не устанавливать пакет старее уже стоящего.
    /// </summary>
    private static string? ReadInstalledVersion(string targetDirectory)
    {
        try
        {
            var exe = Path.Combine(targetDirectory, "RemoteControl.Server.exe");
            if (!File.Exists(exe))
            {
                return null;
            }

            var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).FileVersion;
            return string.IsNullOrWhiteSpace(version) ? null : version;
        }
        catch (Exception ex)
        {
            Log.Warn($"Не удалось определить установленную версию: {ex.Message}", "UPDATE");
            return null;
        }
    }

    /// <summary>Собрать пакет обновления из каталога программы.</summary>
    private static int RunMakePackage(CommandLine options)
    {
        var source = string.IsNullOrWhiteSpace(options.SourceDirectory)
            ? Path.GetFullPath(AppContext.BaseDirectory)
            : Path.GetFullPath(options.SourceDirectory!);

        var version = string.IsNullOrWhiteSpace(options.PackageVersion)
            ? typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"
            : options.PackageVersion!;

        var output = options.Output ?? Path.Combine(Environment.CurrentDirectory,
            $"RemoteControl-update-{version}.zip");

        try
        {
            var manifest = Core.Update.UpdatePackage.Create(source, version, output);
            Console.WriteLine($"Пакет обновления создан: {Path.GetFullPath(output)}");
            Console.WriteLine($"  Версия:   {manifest.Version}");
            Console.WriteLine($"  Файлов:   {manifest.Files.Count}");
            Console.WriteLine($"  Размер:   {new FileInfo(output).Length / 1024} КБ");
            Console.WriteLine($"  Источник: {source}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Не удалось собрать пакет: {ex.Message}");
            return 1;
        }
    }

    private static void ConfigureConsoleLogging()
        => Log.Configure(RcPaths.ServerLogDirectory, "remotecontrol-cli", LogLevel.Info, echoToConsole: true);

    private static void ConfigureAgentLogging(CommandLine options)
    {
        // Агент — отдельный процесс: свой журнал, чтобы не мешать журналу службы.
        // Уровень берём из настроек сервера: без этого диагностика ввода и захвата
        // (всё на уровне Debug) в журнале агента просто не появляется.
        var level = LogLevel.Info;
        try
        {
            if (File.Exists(RcPaths.ServerConfigFile))
            {
                var config = Config.ServerConfig.Deserialize(
                    File.ReadAllText(RcPaths.ServerConfigFile, System.Text.Encoding.UTF8));
                if (config is not null)
                {
                    level = config.LogLevel;
                }
            }
        }
        catch
        {
            // журнал не критичен для работы агента
        }

        Log.Configure(RcPaths.ServerLogDirectory, $"agent-session{options.SessionId}", level, echoToConsole: false);
        Log.Info($"Агент: сеанс {options.SessionId}, канал «{options.PipeName}», " +
                 $"пользователь {SessionHelper.GetCurrentProcessUser()}", category: "AGENT");
    }
}

/// <summary>Простой разбор аргументов командной строки.</summary>
internal sealed class CommandLine
{
    public string Mode { get; private set; } = "service";
    public bool ShowHelp { get; private set; }
    public int Port { get; private set; }
    public bool Purge { get; private set; }
    public string? Name { get; private set; }

    /// <summary>Пароль сервера: для --install и --set-password.</summary>
    public string? Password { get; private set; }

    public string? Output { get; private set; }
    public string? DataDirectory { get; private set; }

    /// <summary>Имя канала к службе — для режима работника сеанса.</summary>
    public string? WorkerPipeName { get; private set; }
    public int DiscoveryPort { get; private set; }
    public bool DisableDiscovery { get; private set; }
    public bool AddExclusions { get; private set; }
    public bool NoElevate { get; private set; }
    public bool ElevatedAttempt { get; private set; }
    public string? PipeName { get; private set; }
    public int SessionId { get; private set; } = -1;
    public int ParentProcessId { get; private set; }

    /// <summary>Размер файла-ключа в байтах (0 — случайный в диапазоне 64…128).</summary>
    public int Bytes { get; private set; }

    /// <summary>Каталог подготовленного обновления (режим --apply-update).</summary>
    public string? UpdatePath { get; private set; }

    /// <summary>Каталог программы, который заменяется обновлением.</summary>
    public string? TargetDirectory { get; private set; }

    /// <summary>PID процесса, завершения которого ждёт применяющий обновление.</summary>
    public int WaitProcessId { get; private set; }

    /// <summary>Применять пакет даже если его версия не новее установленной.</summary>
    public bool Force { get; private set; }

    /// <summary>Каталог, из которого собирается пакет обновления.</summary>
    public string? SourceDirectory { get; private set; }

    /// <summary>Версия, записываемая в манифест пакета.</summary>
    public string? PackageVersion { get; private set; }

    public List<string> HostNames { get; } = [];

    public static CommandLine Parse(string[] args)
    {
        var result = new CommandLine();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg.ToLowerInvariant())
            {
                case "--install":
                    result.Mode = "install";
                    break;
                case "--uninstall":
                    result.Mode = "uninstall";
                    break;
                case "--status":
                    result.Mode = "status";
                    break;
                case "--start":
                    result.Mode = "start";
                    break;
                case "--stop":
                    result.Mode = "stop";
                    break;
                case "--console":
                case "--run":
                    result.Mode = "console";
                    break;
                case "--agent":
                    result.Mode = "agent";
                    break;
                case "--selftest":
                    result.Mode = "selftest";
                    break;
                case "--discover":
                    result.Mode = "discover";
                    break;
                case "--new-key":
                    result.Mode = "new-key";
                    break;
                case "--keys":
                    result.Mode = "keys";
                    break;
                case "--remove-key":
                    result.Mode = "remove-key";
                    break;
                case "--set-password":
                    result.Mode = "set-password";
                    break;
                case "--apply-update":
                    result.Mode = "apply-update";
                    result.UpdatePath = Next(args, ref i);
                    break;
                case "--make-package":
                    result.Mode = "make-package";
                    break;
                case "--target":
                    result.TargetDirectory = Next(args, ref i);
                    break;
                case "--wait-pid":
                    result.WaitProcessId = ParseInt(Next(args, ref i), 0);
                    break;
                case "--force":
                    result.Force = true;
                    break;
                case "--source":
                    result.SourceDirectory = Next(args, ref i);
                    break;
                case "--version":
                    result.PackageVersion = Next(args, ref i);
                    break;
                case "--purge":
                    result.Purge = true;
                    break;
                case "--help":
                case "-h":
                case "/?":
                    result.ShowHelp = true;
                    break;
                case "--port":
                    result.Port = ParseInt(Next(args, ref i), 0);
                    break;
                case "--session":
                    result.SessionId = ParseInt(Next(args, ref i), -1);
                    break;
                case "--session-host":
                    result.Mode = "session-host";
                    break;
                case "--parent":
                    result.ParentProcessId = ParseInt(Next(args, ref i), 0);
                    break;
                case "--pipe":
                    result.PipeName = Next(args, ref i);
                    break;
                case "--hostname":
                    var hostName = Next(args, ref i);
                    if (hostName is not null)
                    {
                        result.HostNames.Add(hostName);
                    }

                    break;
                case "--data-dir":
                    result.DataDirectory = Next(args, ref i);
                    break;
                case "--discovery-port":
                case "--udp-port":
                    result.DiscoveryPort = ParseInt(Next(args, ref i), 0);
                    break;
                case "--no-discovery":
                    result.DisableDiscovery = true;
                    break;
                case "--exclusions":
                    result.AddExclusions = true;
                    if (result.Mode == "service") { result.Mode = "exclusions"; }
                    break;
                case "--remove-exclusions":
                    result.Mode = "remove-exclusions";
                    break;
                case "--menu":
                case "--setup":
                    result.Mode = "menu";
                    break;
                case "--internal-start":
                    result.Mode = "internal-start";
                    break;
                case "--internal-remove-service":
                    result.Mode = "internal-remove-service";
                    break;
                case "--no-elevate":
                    result.NoElevate = true;
                    break;
                case "--elevated-attempt":
                    result.ElevatedAttempt = true;
                    break;
                case "--bytes":
                    result.Bytes = ParseInt(Next(args, ref i), 0);
                    break;
                case "--out":
                    result.Output = Next(args, ref i);
                    break;
                case "--password":
                    result.Password = Next(args, ref i);
                    break;
                default:
                    if (!arg.StartsWith('-') && result.Name is null)
                    {
                        result.Name = arg;
                    }

                    break;
            }
        }

        return result;
    }

    private static string? Next(string[] args, ref int index)
        => index + 1 < args.Length ? args[++index] : null;

    private static int ParseInt(string? value, int fallback)
        => int.TryParse(value, out var parsed) ? parsed : fallback;
    public static void PrintHelp()
    {
        Console.WriteLine("""
            RemoteControl Server — установщик, служба и административная утилита в одном exe.

            Быстрый старт:
              RemoteControl.Server.exe             меню установки (то же, что двойной щелчок)
              RemoteControl.Server.exe --install   установить службу
              RemoteControl.Server.exe --status    состояние службы и средства защиты
            Exe объявлен как asInvoker и сам запрашивает повышение прав (UAC) только там,
            где оно нужно. Служба работает от SYSTEM, агент — в интерактивном сеансе.

            Установка и обслуживание:
              --install [--port 7443] [--discovery-port 54320] [--hostname myhost]
                        [--password Пароль] [--no-discovery] [--exclusions]
                  Копирует файлы в Program Files, создаёт самоподписанный сертификат сервера,
                  проверяет средства защиты, создаёт службу от имени SYSTEM с автозапуском,
                  открывает порты в фаерволе (TCP для подключений и UDP для поиска серверов),
                  запускает службу и проверяет, что она действительно работает.
                  Если --password не указан, пароль сервера генерируется и печатается один раз;
                  сразу же создаётся первый файл-ключ в каталоге keys.
                  --no-discovery отключает ответы на UDP-поиск.
                  --exclusions добавляет исключения Microsoft Defender (см. ниже).
              --uninstall [--purge]   Остановить и удалить службу (--purge — вместе с данными),
                                      добавленные исключения антивируса будут сняты.
              --start | --stop        Управление службой.
              --status                Состояние службы, порт, сертификат, способы входа,
                                      файлы-ключи, обнаруженные антивирусы.
              --menu                  Интерактивное меню установки.
              --no-elevate            Не запрашивать повышение прав (для систем развёртывания,
                                      которые сами запускают установку от имени SYSTEM).

            Антивирусы и EDR (важно при установке):
              --exclusions            Добавить исключения Microsoft Defender и записать инструкцию
                                      для остальных продуктов (можно вместе с --install).
              --remove-exclusions     Снять добавленные исключения.
                  Универсального API для исключений не существует: поддерживаемо настраивается
                  только Microsoft Defender. Для Kaspersky, ESET, Dr.Web, Bitdefender и других
                  создаётся файл ANTIVIRUS-EXCLUSIONS.txt с точной инструкцией — им нужны и
                  исключения папок, и «доверенное приложение» с отключением контроля активности.
                  Признак блокировки: установка обрывается без сообщения (код 0x40000015),
                  в журнале событий появляются записи провайдера avp (Kaspersky).

            Поиск серверов в локальной сети:
              --discovery-port <порт> Порт UDP-обнаружения (по умолчанию 54320).
              --no-discovery          Не отвечать на широковещательные запросы клиентов.
                  Клиент рассылает UDP-запрос на этот порт и показывает найденные серверы
                  в окне «Поиск серверов в сети».

            Вход (сертификатов и УЦ нет):
              --set-password [--password Пароль]
                  Задать пароль сервера. Без --password генерируется и печатается.
                  Клиент вводит его в поле «Пароль сервера».
              --new-key [--bytes 96] [--out file.bin]
                  Создать файл-ключ: случайные байты 64…128 (или --bytes), копия сохраняется
                  по указанному пути, чтобы передать оператору. Ключ — просто набор байт:
                  любой файл 32…256 байт, положенный в каталог keys, тоже работает.
              --keys                  Список действительных файлов-ключей.
              --remove-key <файл>     Удалить файл-ключ (он сразу перестаёт действовать).
                  Третий способ — учётная запись Windows самого сервера: клиент вводит
                  логин/пароль, сервер проверяет LogonUser и членство в «Администраторы».

            Обновление сервера:
              --make-package [--source <каталог>] [--version 1.1.0] [--out update.zip]
                  Собрать пакет обновления: zip с программой и манифестом update.json
                  (версия + SHA-256 каждого файла). Клиент отправляет пакет по каналу,
                  сервер проверяет версию и контрольные суммы, затем заменяет файлы
                  и перезапускает службу; при неудаче откатывается из резервной копии.
                  Право на обновление — Update (входит в Full), отключается ключом
                  allowUpdates в server.json.
              --apply-update <каталог> [--target <каталог>] [--wait-pid <pid>]
                  Применить уже подготовленный пакет вручную (без клиента).

            Отладка:
              --console [--data-dir C:\RC] [--port 7443] [--discovery-port 54320]
                  Запустить сервер в консоли (без регистрации службы). --data-dir выносит
                  каталог данных из %ProgramData% (портируемый режим).
              --selftest              Проверить TLS, вход (пароль, файл-ключ), видео, устройства,
                                      звук и поиск.
              --discover [--discovery-port 54320]
                  Найти серверы RemoteControl в локальной сети (диагностика).

            Агент запускается службой автоматически:
              --agent --pipe <имя> --session <id> --parent <pid>
            """);
    }
}

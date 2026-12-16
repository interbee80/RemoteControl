using System.Diagnostics;
using System.Net;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Util;
using RemoteControl.Core.Video.V2;
using RemoteControl.Core.Win32;

namespace RemoteControl.Server.V2;

/// <summary>
/// Сервер экрана внутри интерактивного сеанса пользователя.
/// </summary>
/// <remarks>
/// Служба Windows работает в сеансе 0, своего рабочего стола у неё нет: захват экрана оттуда
/// отвечает «отказано в доступе» (BitBlt, код 5), и клиент навсегда остаётся на «Ожидание кадров…».
/// Поэтому порт слушает не служба, а этот процесс: служба запускает его в активном сеансе
/// (см. <see cref="V2SessionSupervisor"/>), здесь доступны и экран, и ввод.
/// <para>
/// Настройки берутся из того же <c>v2.json</c>, что читает служба: порт, хеш пароля, частота и
/// качество. Процесс завершается сам, когда завершается запустившая его служба.
/// </para>
/// </remarks>
public static class V2SessionHost
{
    /// <summary>Аргумент, с которым служба запускает сервер экрана в сеансе.</summary>
    public const string HostArgument = "--session-host";

    /// <summary>Запрошен ли режим сервера в интерактивном сеансе.</summary>
    public static bool IsRequested(string[] args)
        => args.Any(argument => string.Equals(argument, HostArgument, StringComparison.OrdinalIgnoreCase));

    /// <summary>Работает сервер экрана до остановки или до завершения службы-родителя.</summary>
    public static int Run(int parentProcessId, int sessionId)
    {
        ConfigureLog(sessionId);
        Log.Info($"Сервер экрана: сеанс {sessionId}, процесс в сеансе " +
                 $"{Process.GetCurrentProcess().SessionId}, пользователь {SessionHelper.GetCurrentProcessUser()}",
            category: "HOST");

        V2ServiceConfig config;
        string? generatedPassword;
        try
        {
            (config, generatedPassword) = V2ServiceConfig.LoadOrCreate();
        }
        catch (Exception ex)
        {
            Log.Error($"Настройки недоступны: {ex.Message}", category: "HOST");
            return 1;
        }

        if (generatedPassword is not null)
        {
            // Файл настроек создаётся только установкой: здесь показать пароль некому.
            Log.Warn("Файл настроек создан заново — пароль не показан, задайте его установкой.",
                category: "HOST");
        }

        // Сертификат готовится здесь, а не в службе: TLS нужен тому процессу, который слушает.
        var certificate = V2ScreenServer.TryCreateCertificate(out var certificateError);
        if (certificate is null)
        {
            Log.Warn($"Канал без шифрования: {certificateError}", category: "HOST");
        }

        // Отвечаем на обнаружение рядом с сервером и столько же, сколько он живёт: клиент по
        // этому ответу показывает «ПК в сети» и версию сервера ещё до входа.
        using var discovery = new V2DiscoveryResponder(config.Port, config.DiscoveryPort);
        if (!discovery.Start())
        {
            Log.Warn($"Обнаружение не запущено: порт {config.DiscoveryPort} занят — клиент не увидит " +
                     "этот сервер в списке до подключения.", category: "HOST");
        }

        using var certificateOwner = certificate;
        var server = new V2ScreenServer(IPAddress.Any, config.Port, certificate, config.PasswordHash,
            new VideoEncoderSettings { JpegQuality = config.Quality, KeyFrameIntervalMs = 2000 },
            config.FrameRate, new ServerUpdateInstaller())
        {
            // Отсюда настройка доходит до захвата: разрешено ли показывать UAC и экран входа.
            AllowSecureDesktop = config.SecureDesktop,
        };

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };

        if (parentProcessId > 0)
        {
            WatchParent(parentProcessId, cts);
        }

        // Кто мы и на каком столе работаем: без этого по журналу не понять, почему виден экран
        // UAC, а ввод в него не доходит (не SYSTEM, чужой рабочий стол, нет прав на переключение).
        var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var desktop = Core.Win32.DesktopAccess.QueryInputDesktop();
        var threadDesktop = Core.Win32.DesktopAccess.GetThreadDesktopName();
        Log.Info($"Сервер экрана работает как «{identity.Name}», входной рабочий стол «{desktop.Name}»" +
                 $"{(desktop.IsSecure ? " (защищённый)" : string.Empty)}, поток на «{threadDesktop}»",
            category: "HOST");
        if (!desktop.Opened)
        {
            Log.Warn("Входной рабочий стол не открылся: скорее всего, процесс не в интерактивном сеансе " +
                     "или запущен не от SYSTEM — тогда ввод на UAC и экран входа работать не будет.",
                category: "HOST");
        }

        Log.Info($"Защищённый рабочий стол (UAC, экран входа): " +
                 $"{(config.SecureDesktop ? "показывается" : "выключен настройкой secureDesktop")}",
            category: "HOST");
        Log.Info($"Сервер экрана слушает {config.Port}, кадров {config.FrameRate}, JPEG {config.Quality}; " +
                 $"обновление из клиента ставится в {AppContext.BaseDirectory}",
            category: "HOST");

        try
        {
            server.RunAsync(cts.Token).GetAwaiter().GetResult();
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error($"Сервер экрана остановлен: {ex}", category: "HOST");
            return 1;
        }
        finally
        {
            Log.Shutdown();
        }
    }

    /// <summary>
    /// Завершает процесс вместе со службой: служба запускает сервер экрана в другом сеансе,
    /// поэтому диспетчер служб его не остановит — следим за родителем сами.
    /// </summary>
    private static void WatchParent(int parentProcessId, CancellationTokenSource cts)
    {
        _ = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var parent = Process.GetProcessById(parentProcessId);
                    if (parent.HasExited)
                    {
                        throw new InvalidOperationException("родительский процесс завершён");
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    Log.Info("Служба остановлена — сервер экрана завершается.", category: "HOST");
                    await cts.CancelAsync().ConfigureAwait(false);
                    return;
                }

                try
                {
                    await Task.Delay(2000, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        });
    }

    /// <summary>Журнал сеанса: %ProgramData%\RemoteControl\logs\host-sessionN.log.</summary>
    private static void ConfigureLog(int sessionId)
    {
        try
        {
            var directory = Path.Combine(RcPaths.ServerRoot, "logs");
            Directory.CreateDirectory(directory);
            Log.Configure(directory, $"host-session{sessionId}", LogLevel.Debug, echoToConsole: false);
        }
        catch (Exception ex)
        {
            // Каталог данных может быть недоступен до установки — сервер всё равно стартует.
            Log.Warn($"Журнал сервера экрана не настроен: {ex.Message}", category: "HOST");
        }
    }
}

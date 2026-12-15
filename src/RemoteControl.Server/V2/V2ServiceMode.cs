using System.Net;
using System.Security.Cryptography.X509Certificates;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Util;
using RemoteControl.Core.Video.V2;
using RemoteControl.Server.Service;

namespace RemoteControl.Server.V2;

/// <summary>
/// Служба нового протокола: установка, удаление и работа под диспетчером служб.
/// </summary>
/// <remarks>
/// Отдельная служба (<see cref="ServiceName"/>) со своим файлом настроек: старую службу
/// <c>RemoteControlServer</c> это не трогает, и обе могут стоять на машине одновременно —
/// у них разные порты.
/// <para>
/// Пароль при установке генерируется и показывается один раз; в файле остаётся только хеш.
/// </para>
/// </remarks>
public static class V2ServiceMode
{
    /// <summary>Имя службы нового протокола.</summary>
    public const string ServiceName = "RemoteControl";

    /// <summary>Аргумент, с которым служба запускает сама себя под диспетчером.</summary>
    public const string ServiceArgument = "--service";

    /// <summary>Установить сервер и службу?</summary>
    public static bool IsInstallRequested(string[] args) => Has(args, "--install");

    /// <summary>Удалить службу и файлы?</summary>
    public static bool IsUninstallRequested(string[] args) => Has(args, "--uninstall");

    /// <summary>Запущены как служба?</summary>
    public static bool IsServiceRequested(string[] args) => Has(args, ServiceArgument);

    /// <summary>Работа службы: поднимает сервер и держит его до остановки.</summary>
    public static int Run()
    {
        // Службе нужен свой журнал: без него отладка невозможна — консоли у неё нет.
        ConfigureServiceLog();

        V2ServiceConfig config;
        string? newPassword;
        try
        {
            (config, newPassword) = V2ServiceConfig.LoadOrCreate();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{ServiceName}: настройки недоступны: {ex.Message}");
            Console.Error.WriteLine("Установку и запуск службы выполняйте с правами администратора.");
            return 1;
        }

        if (newPassword is not null)
        {
            // Служба стартовала без установки: пароль сгенерирован, но показать его негде.
            Log.Warn("Настройки созданы заново: пароль не показан, задайте его через установку.",
                nameof(V2ServiceMode));
        }

        var started = RcWindowsService.TryRunAsService(ServiceName, cancellationToken =>
        {
            Log.Info($"Служба слушает {config.Port}, кадров {config.FrameRate}, JPEG {config.Quality}",
                nameof(V2ServiceMode));
            var server = new V2ScreenServer(IPAddress.Any, config.Port, TryCertificate(config),
                config.PasswordHash,
                new VideoEncoderSettings { JpegQuality = config.Quality, KeyFrameIntervalMs = 2000 },
                config.FrameRate);
            return server.RunAsync(cancellationToken);
        }, (_, _) => { });

        if (!started)
        {
            Console.Error.WriteLine(
                $"{ServiceName}: служба не запущена диспетчером. Для проверки в консоли: --screen.");
            return 2;
        }

        return 0;
    }

    /// <summary>Сертификат для TLS или <c>null</c>, если его нельзя подготовить.</summary>
    private static X509Certificate2? TryCertificate(V2ServiceConfig config)
    {
        _ = config;
        var certificate = V2ScreenServer.TryCreateCertificate(out var error);
        if (certificate is null)
        {
            Log.Warn($"Служба без шифрования: {error}", nameof(V2ServiceMode));
        }

        return certificate;
    }

    /// <summary>
    /// Журнал службы в данных сервера: %ProgramData%\RemoteControl\logs\server.log.
    /// Уровень берётся из v2.json, по умолчанию Info.
    /// </summary>
    private static void ConfigureServiceLog()
    {
        try
        {
            var directory = Path.Combine(RcPaths.ServerRoot, "logs");
            Directory.CreateDirectory(directory);
            Log.Configure(directory, "server", LogLevel.Debug, echoToConsole: false);
            Log.Info($"Служба {ServiceName} запускается, журнал: {directory}", nameof(V2ServiceMode));
        }
        catch (Exception ex)
        {
            // Каталог данных может быть недоступен до установки — служба всё равно стартует.
            Log.Warn($"Журнал службы не настроен: {ex.Message}", nameof(V2ServiceMode));
        }
    }

    private static bool Has(string[] args, string name)
        => args.Any(argument => string.Equals(argument, name, StringComparison.OrdinalIgnoreCase));
}

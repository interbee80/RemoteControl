using System.Net;
using System.Security.Cryptography.X509Certificates;
using RemoteControl.Core.Diagnostics;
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
    public const string ServiceName = "RemoteControlV2";

    /// <summary>Аргумент, с которым служба запускает сама себя под диспетчером.</summary>
    public const string ServiceArgument = "--v2-service";

    /// <summary>Установить службу и запустить её?</summary>
    public static bool IsInstallRequested(string[] args) => Has(args, "--v2-install");

    /// <summary>Удалить службу?</summary>
    public static bool IsUninstallRequested(string[] args) => Has(args, "--v2-uninstall");

    /// <summary>Запущены как служба?</summary>
    public static bool IsServiceRequested(string[] args) => Has(args, ServiceArgument);

    /// <summary>Устанавливает службу и печатает пароль — единственный раз, когда он виден.</summary>
    public static int Install(string[] args)
    {
        var (config, password) = V2ServiceConfig.LoadOrCreate();

        var binary = Environment.ProcessPath ?? typeof(V2ServiceMode).Assembly.Location;
        var result = ServiceInstaller.Install(binary, ServiceName, ServiceArgument);
        Console.WriteLine(result.Message);

        if (!result.Success)
        {
            return 1;
        }

        var start = ServiceInstaller.Start(ServiceName);
        Console.WriteLine(start.Message);

        Console.WriteLine($"Порт: {config.Port} (файл {V2ServiceConfig.FilePath})");
        if (password is not null)
        {
            Console.WriteLine($"Пароль сервера: {password}");
            Console.WriteLine("Сохраните его: в файле настроек остался только хеш.");
        }
        else
        {
            Console.WriteLine("Пароль прежний: он уже был задан в настройках.");
        }

        return result.Success ? 0 : 1;
    }

    /// <summary>Останавливает и удаляет службу.</summary>
    public static int Uninstall()
    {
        ServiceInstaller.StopService(ServiceName);
        var result = ServiceInstaller.Uninstall(ServiceName);
        Console.WriteLine(result.Message);
        return result.Success ? 0 : 1;
    }

    /// <summary>Работа службы: поднимает сервер и держит его до остановки.</summary>
    public static int Run()
    {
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
            var server = new V2ScreenServer(IPAddress.Any, config.Port, TryCertificate(config),
                config.PasswordHash,
                new VideoEncoderSettings { JpegQuality = config.Quality, KeyFrameIntervalMs = 2000 },
                config.FrameRate);
            return server.RunAsync(cancellationToken);
        }, (_, _) => { });

        if (!started)
        {
            Console.Error.WriteLine(
                $"{ServiceName}: служба не запущена диспетчером. Для проверки в консоли: --v2-screen.");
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

    private static bool Has(string[] args, string name)
        => args.Any(argument => string.Equals(argument, name, StringComparison.OrdinalIgnoreCase));
}

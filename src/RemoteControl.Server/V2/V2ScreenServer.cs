using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Security;
using RemoteControl.Core.Video.V2;

namespace RemoteControl.Server.V2;

/// <summary>
/// Сервер: слушает порт, принимает клиента, выполняет вход
/// по паролю сервера и передаёт ему экран этой машины.
/// </summary>
/// <remarks>
/// Это первый сквозной путь нового протокола: одно управляющее соединение для входа и одно
/// соединение данных для видео. Интерактивности нет — ввод не принимается, буфер обмена и
/// команды сеанса не обслуживаются: цель режима — посмотреть, как протокол работает на живом
/// экране.
/// <para>
/// Запуск из консоли: <c>RemoteControl.Server.exe --screen --password «пароль» [--port 7451]</c>.
/// Сертификат создаётся самоподписанный в памяти: клиент проверяет вход по паролю, а не
/// сертификат: клиент проверяет вход по паролю, а не сертификат.
/// </para>
/// </remarks>
public sealed class V2ScreenServer
{
    private readonly IPAddress _address;
    private readonly int _port;
    private readonly X509Certificate2? _certificate;
    private readonly string _passwordHash;
    private readonly Core.Protocol.V2.Sessions.SessionTokenRegistry _tokens = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly VideoEncoderSettings _settings;
    private readonly int _frameRate;
    private readonly IServerUpdateInstaller? _installer;

    /// <summary>Обновление: один координатор на процесс, сеансы говорят от своего имени.</summary>
    private readonly Core.Update.V2.UpdateCoordinator _updates = new(
        System.IO.Path.Combine(Core.Util.RcPaths.ServerRoot, "updates"));

    /// <summary>Неудачные попытки входа считаются на сервер, а не на соединение: иначе перебор
    /// просто шёл бы по новым соединениям.</summary>
    private readonly Core.Security.LoginThrottle _loginThrottle = new();

    private TcpListener? _listener;
    private readonly List<Task> _sessions = [];
    private int _activeSessions;

    /// <param name="address">Адрес прослушивания.</param>
    /// <param name="port">Порт.</param>
    /// <param name="certificate">Сертификат для TLS (самоподписанный).</param>
    /// <param name="passwordHash">Хэш пароля сервера, которым выполняется вход.</param>
    /// <param name="settings">Начальные настройки кодирования.</param>
    /// <param name="frameRate">Начальная частота кадров.</param>
    /// <param name="installer">
    /// Чем ставить обновление, принятое от клиента. <c>null</c> — обновление не принимается:
    /// так запускается консольный просмотр экрана, где установки за спиной нет.
    /// </param>
    public V2ScreenServer(IPAddress address, int port, X509Certificate2? certificate, string passwordHash,
        VideoEncoderSettings settings, int frameRate, IServerUpdateInstaller? installer = null)
    {
        _address = address;
        _port = port;
        _certificate = certificate;
        _passwordHash = passwordHash;
        _settings = settings;
        _frameRate = frameRate;
        _installer = installer;
    }

    /// <summary>Канал шифруется (сертификат для TLS удалось подготовить).</summary>
    public bool IsSecure => _certificate is not null;

    /// <summary>
    /// Показывать клиенту защищённый рабочий стол (UAC, экран входа). Выключенный — кадры с него
    /// не снимаются, и клиент видит последнюю картинку обычного стола.
    /// </summary>
    public bool AllowSecureDesktop { get; init; } = true;

    /// <summary>
    /// Канал к серверу экрана в сеансе. Задан — служба держит протокол и пересылает команды,
    /// захват и ввод выполняет сеанс; не задан — всё работает в этом процессе (режим --screen).
    /// </summary>
    public WorkerLinkHub? WorkerHub { get; init; }

    /// <summary>
    /// Останавливает приём подключений. Нужен после установки обновления: применяющий процесс
    /// ждёт завершения этого процесса и только потом заменяет файлы программы.
    /// </summary>
    public void Stop()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // сервер уже остановлен
        }
    }

    /// <summary>
    /// Пробует подготовить сертификат для TLS. В ограниченном сеансе хранилище ключей
    /// недоступно (SChannel не умеет работать с эфемерными ключами), и тогда сервер
    /// работает по открытому каналу — с предупреждением в журнале и консоли.
    /// </summary>
    public static X509Certificate2? TryCreateCertificate(out string? error)
    {
        try
        {
            error = null;
            return CreateCertificate();
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }

    /// <summary>Уровень журнала из <c>--log-level trace|debug|info|warning|error</c>.</summary>
    private static LogLevel ReadLogLevel(string[] args)
    {
        var value = ReadValue(args, "--log-level");
        return value?.ToLowerInvariant() switch
        {
            "trace" => LogLevel.Trace,
            "debug" => LogLevel.Debug,
            "warning" => LogLevel.Warning,
            "error" => LogLevel.Error,
            _ => LogLevel.Info,
        };
    }

    /// <summary>Запрошен ли режим просмотра в командной строке.</summary>
    public static bool IsRequested(string[] args)
        => args.Any(argument => string.Equals(argument, "--screen", StringComparison.OrdinalIgnoreCase));

    /// <summary>Запускает сервер просмотра и ждёт Ctrl+C.</summary>
    public static int Run(string[] args)
    {
        var port = ReadInt(args, "--port", 7451, 1, 65535);
        var frameRate = ReadInt(args, "--fps", 15, 1, 60);
        var quality = ReadInt(args, "--quality", 70, 10, 95);
        var password = ReadValue(args, "--password");

        if (string.IsNullOrEmpty(password))
        {
            password = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6));
            Console.WriteLine($"Пароль не задан — сгенерирован: {password}");
        }

        Log.Configure(Path.Combine(Path.GetTempPath(), "RemoteControl-v2-logs"), "v2-screen", ReadLogLevel(args),
            echoToConsole: true);

        // В консольном режиме отвечаем на обнаружение так же, как в службе: иначе проверять
        // «ПК в сети» можно было бы только на установленном сервере.
        // Показ защищённого рабочего стола включён по умолчанию: --no-secure-desktop выключает,
        // если администратор не должен видеть экран входа и UAC удалённой машины.
        var allowSecureDesktop = !args.Any(argument =>
            string.Equals(argument, "--no-secure-desktop", StringComparison.OrdinalIgnoreCase));
        var discoveryPort = ReadInt(args, "--discovery-port", Core.Discovery.V2.DiscoveryWire.DefaultPort,
            1, 65535);
        using var discovery = new V2DiscoveryResponder(port, discoveryPort);
        if (!discovery.Start())
        {
            Console.WriteLine($"Обнаружение не запущено: порт {discoveryPort} занят.");
        }

        var certificate = TryCreateCertificate(out var certificateError);
        if (certificate is null)
        {
            Console.WriteLine($"TLS недоступен в этом сеансе ({certificateError}) — канал без шифрования.");
            Console.WriteLine("Пароль уйдёт открытым текстом: только для локальной проверки.");
        }

        var server = new V2ScreenServer(IPAddress.Any, port, certificate, PasswordHasher.Hash(password),
            new VideoEncoderSettings { JpegQuality = quality, KeyFrameIntervalMs = 2000 }, frameRate)
        {
            AllowSecureDesktop = allowSecureDesktop,
        };

        Console.WriteLine($"Сервер просмотра: порт {port}, частота {frameRate} кадров/с, JPEG {quality}.");
        Console.WriteLine(allowSecureDesktop
            ? "Защищённый рабочий стол (UAC, экран входа): показывается."
            : "Защищённый рабочий стол (UAC, экран входа): выключен (--no-secure-desktop).");
        Console.WriteLine($"Клиент: RemoteControl.Client.exe --view 127.0.0.1 {port} «пароль»");
        Console.WriteLine("Ctrl+C — остановить.");

        using var quit = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            quit.Cancel();
        };

        server.RunAsync(quit.Token).GetAwaiter().GetResult();
        return 0;
    }

    /// <summary>
    /// Самоподписанный сертификат, пригодный для TLS. Пересборка через PFX нужна: у только что
    /// созданного сертификата Schannel не видит закрытый ключ, и рукопожатие падает.
    /// </summary>
    public static X509Certificate2 CreateCertificate()
    {
        using var created = CertificateFactory.CreateSelfSignedServer(Environment.MachineName,
            ["localhost", "127.0.0.1"], new CertificateOptions { KeySizeBits = 2048, ValidityDays = 30 });
        // Пароль PFX не пустой: с пустой строкой загрузчик трактует её особым образом и
        // отказывается читать пакет.
        const string pfxPassword = "RemoteControl-v2-view";
        var pfx = CertificateFactory.ExportPfx(created, pfxPassword);
        return CertificateFactory.LoadPfxForTls(pfx, pfxPassword);
    }

    /// <summary>Запускает приём подключений до отмены.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);

        _listener = new TcpListener(_address, _port);
        _listener.Start(32);
        Log.Info($"Слушаю {_address}:{_port} (TLS: " +
                 (_certificate is null ? "канал без шифрования" : "TLS") + ")", nameof(V2ScreenServer));

        try
        {
            while (!linked.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Не крутимся вхолостую: при мгновенных ошибках цикла без паузы получается
                    // лавина строк в журнале и попыток принять уже мёртвые соединения.
                    Log.Warn($"Ожидание подключения: {ex.Message}", nameof(V2ScreenServer));
                    try
                    {
                        await Task.Delay(50, linked.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    if (_listener is null)
                    {
                        break;
                    }

                    continue;
                }

                Interlocked.Increment(ref _activeSessions);
                _ = Task.Run(() => HandleClientAsync(client, linked.Token), CancellationToken.None);
            }
        }
        finally
        {
            _listener.Stop();
            _listener = null;
            _tokens.Clear();
            Log.Info("Сервер просмотра остановлен.", nameof(V2ScreenServer));
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        var endpoint = client.Client.RemoteEndPoint as IPEndPoint;
        var address = endpoint?.ToString() ?? "?";

        SslStream? ssl = null;
        Core.Security.SecureChannelStream? channelStream = null;
        var secure = false;
        try
        {
            client.NoDelay = true;
            client.ReceiveBufferSize = 512 * 1024;
            client.SendBufferSize = 512 * 1024;

            Stream stream = client.GetStream();

            // Первым делом — ярлык версий. По нему обе стороны одинаково решают, шифровать канал или
            // нет: старые клиенты нового рукопожатия не знают, и слать им его байты нельзя.
            await Core.Security.ChannelNegotiation.WriteHelloAsync(stream, Core.Util.BuildVersion.Current,
                cancellationToken).ConfigureAwait(false);
            var clientVersion = await Core.Security.ChannelNegotiation
                .ReadHelloAsync(stream, cancellationToken).ConfigureAwait(false);

            if (Core.Security.ChannelNegotiation.RequiresSecureChannel(Core.Util.BuildVersion.Current))
            {
                using var channelTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                channelTimeout.CancelAfter(TimeSpan.FromSeconds(20));

                var channel = await Core.Security.SecureChannelSession.HandshakeAsync(
                    stream, isServer: true, cancellationToken: channelTimeout.Token).ConfigureAwait(false);
                channelStream = new Core.Security.SecureChannelStream(stream, channel);
                stream = channelStream;
                secure = true;
            }
            else if (_certificate is not null)
            {                ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                handshake.CancelAfter(TimeSpan.FromSeconds(20));

                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, handshake.Token).ConfigureAwait(false);

                stream = ssl;
            }

            var session = new V2ScreenSession(stream, _tokens, _passwordHash, address, _settings, _frameRate, _updates,
                _installer, Stop, _loginThrottle, cancellationToken, AllowSecureDesktop, WorkerHub);
            Log.Info($"[{address}] подключение принято " +
                     (secure ? $"(канал {Core.Security.SecureChannelSession.CipherSuite}, клиент {clientVersion})"
                         : _certificate is null ? "(без шифрования)" : $"({ssl!.SslProtocol})"),
                nameof(V2ScreenServer));

            await using (session)
            {
                await session.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // остановка сервера
        }
        catch (AuthenticationException ex)
        {
            Log.Warn($"[{address}] TLS: {ex.Message}", nameof(V2ScreenServer));
        }
        catch (Exception ex)
        {
            Log.Warn($"[{address}] соединение завершено: {ex.GetType().Name}: {ex.Message}",
                nameof(V2ScreenServer));
        }
        finally
        {
            if (ssl is not null)
            {
                await ssl.DisposeAsync().ConfigureAwait(false);
            }

            client.Dispose();
            Interlocked.Decrement(ref _activeSessions);
        }
    }

    private static string? ReadValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static int ReadInt(string[] args, string name, int fallback, int min, int max)
        => int.TryParse(ReadValue(args, name), out var value) && value >= min && value <= max ? value : fallback;
}

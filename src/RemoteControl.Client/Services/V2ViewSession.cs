using RemoteControl.Core.Mvvm;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V2.Commands.CommandData;
using RemoteControl.Core.Protocol.V2.Enums;
using RemoteControl.Core.Protocol.V2.Extensions;
using RemoteControl.Core.Protocol.V2.Protocols;
using RemoteControl.Core.Video.V2;

namespace RemoteControl.Client.Services;

/// <summary>
/// Сеанс просмотра экрана по протоколу v2: вход по паролю на управляющем соединении, привязка
/// потока видео по токену и приём кадров в буфер.
/// </summary>
/// <remarks>
/// Ровно тот путь, что описан в протоколе: пароль передаётся один раз, дальше соединение
/// данных открывается токеном. Кадры принимает <see cref="VideoFrameReceiver"/> — он же
/// отбрасывает чужую геометрию и устаревшие кадры.
/// </remarks>
public sealed class V2ViewSession : IAsyncDisposable
{
    private readonly CommandProtocol _control;

    /// <summary>Ответы на заявку обновления и на подтверждение ждёт вызывающий.</summary>
    private TaskCompletionSource<UpdateDecisionCommand?>? _pendingDecision;
    private TaskCompletionSource<UpdateResultCommand?>? _pendingResult;
    private readonly CommandProtocol _video;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>Интервал проверки живучести из общих настроек.</summary>
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(
        Core.Configuration.GlobalConfigStore.Load(Core.Util.RcPaths.ClientRoot).PingIntervalSeconds);

    private V2ViewSession(CommandProtocol control, CommandProtocol video)    {
        _control = control;
        _video = video;
        _video.Recv += OnVideoCommand;
        _control.Recv += OnControlCommand;

        // Понг с версией сервера: служебные команды до Recv не доходят, поэтому слушаем событие
        // обо всех командах и фильтруем по типу.
        _control.CommandReceived += (type, data) =>
        {
            if (type != CommandType.Pong)
            {
                return;
            }

            if (BaseCommandData.TryDecode<PongCommand>(data, out var pong, out _) &&
                pong is not null && pong.ServerVersion.Length > 0)
            {
                ServerVersionReceived?.Invoke(pong.ServerVersion);
            }
        };

        // Пинг держит сеанс живым: сервер закрывает соединение, если команды не приходят
        // дольше своего порога простоя.
        _ = KeepAliveAsync();
    }

    /// <summary>Приёмник кадров: буфер пикселей и номер версии для перерисовки.</summary>
    public VideoFrameReceiver Receiver { get; } = new();

    /// <summary>Описание экрана, последнее полученное от сервера.</summary>
    public VideoScreenInfoCommand? Screen { get; private set; }

    /// <summary>Геометрия изменилась — окну нужно пересоздать битмап.</summary>
    public event Action<VideoScreenInfoCommand>? ScreenChanged;

    /// <summary>
    /// Сервер сообщил действующую настройку канала: значения, которые он на самом деле
    /// применил, и список того, что не принял как есть.
    /// </summary>
    public event Action<TransferConfig, IReadOnlyList<ConfigRejection>>? ConfigChanged;

    /// <summary>Меняет настройку канала на ходу: частота кадров, качество и прочие поля.</summary>
    public Task SendConfigAsync(TransferConfig changes, CancellationToken cancellationToken)
        => _control.Send(new ConfigSetCommand(changes), cancellationToken);

    /// <summary>
    /// Спрашивает действующую настройку канала. Пустая настройка ничего не меняет, поэтому
    /// это безопасный вопрос «с чем ты сейчас работаешь».
    /// </summary>
    public Task RequestConfigAsync(CancellationToken cancellationToken)
        => _control.Send(new ConfigSetCommand(new TransferConfig()), cancellationToken);

    /// <summary>
    /// Сервер сообщил вид курсора. Клиент применяет его к своему указателю: стрелка, текстовый,
    /// рука, изменение размера — тот же вид, что у курсора на сервере.
    /// </summary>
    public event Action<CursorType>? CursorShapeChanged;

    /// <summary>Положение курсора в долях 0…65535 области экрана и признак «виден».</summary>
    public event Action<ushort, ushort, bool>? CursorMoved;

    /// <summary>
    /// Сервер ответил на пинг и сообщил свою версию. Версия нужна интерфейсу: показать её в списке
    /// подключений и понять, стоит ли предлагать обновление.
    /// </summary>
    public event Action<string>? ServerVersionReceived;

    /// <summary>Соединение закрыто.</summary>
    public event Action<string>? Closed;

    /// <summary>
    /// Подключается к серверу просмотра: вход, токен, привязка видео.
    /// Возвращает готовый сеанс или причину отказа.
    /// </summary>
    public static async Task<(V2ViewSession? Session, string? Error)> ConnectAsync(string host, int port,
        LoginCommand login, CancellationToken cancellationToken)
    {
        CommandProtocol? control = null;
        CommandProtocol? video = null;

        // Причина отказа шифрования: если обмен не сложится, она объясняет больше, чем
        // «сервер не ответил на вход» — именно так выглядит клиент без доступа к хранилищу ключей.
        string? tlsProblem = null;

        try
        {
            control = await OpenAsync(host, port, cancellationToken, problem => tlsProblem = problem)
                .ConfigureAwait(false);

            var loginResult = new TaskCompletionSource<LoginResultCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            control.Recv += (type, data) =>
            {
                if (type == CommandType.LoginResult)
                {
                    BaseCommandData.TryDecode<LoginResultCommand>(data, out var result, out _);
                    loginResult.TrySetResult(result);
                }
            };

            await control.Send(login, cancellationToken).ConfigureAwait(false);
            var result = await loginResult.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                .ConfigureAwait(false);

            if (result is null || !result.IsSuccess)
            {
                return (null, result is null
                    ? "сервер не ответил на вход"
                    : $"вход отклонён: {result.Status}" +
                      (string.IsNullOrEmpty(result.Text) ? string.Empty : $" — {result.Text}"));
            }

            video = await OpenAsync(host, port, cancellationToken).ConfigureAwait(false);

            var bindResult = new TaskCompletionSource<BindOkCommand?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            video.Recv += (type, data) =>
            {
                if (type == CommandType.BindOk)
                {
                    BaseCommandData.TryDecode<BindOkCommand>(data, out var bindOk, out _);
                    bindResult.TrySetResult(bindOk);
                }
            };

            await video.Send(new BindCommand(DataStreamKind.Video, result.Token), cancellationToken)
                .ConfigureAwait(false);
            var bind = await bindResult.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                .ConfigureAwait(false);

            if (bind is null || !bind.IsSuccess)
            {
                return (null, bind is null
                    ? "сервер не ответил на привязку потока"
                    : $"привязка отклонена: {bind.Status}" +
                      (string.IsNullOrEmpty(bind.Reason) ? string.Empty : $" — {bind.Reason}"));
            }

            var session = new V2ViewSession(control, video);
            control.Closed += (_, reason) => session.RaiseClosed(
                reason is null ? "управляющее соединение закрыто" : $"управляющее соединение: {reason.Message}");
            video.Closed += (_, reason) => session.RaiseClosed(
                reason is null ? "видеопоток закрыт" : $"видеопоток: {reason.Message}");
            return (session, null);
        }
        catch (Exception ex)
        {
            if (video is not null)
            {
                await video.DisposeAsync().ConfigureAwait(false);
            }

            if (control is not null)
            {
                await control.DisposeAsync().ConfigureAwait(false);
            }

            return (null, Describe(ex, host, port, tlsProblem));
        }
    }

    /// <summary>
    /// Переводит типовые сбои подключения в понятный текст: чаще всего дело в том, что сервер
    /// нового протокола не запущен, а на порту отвечает сервер старого.
    /// </summary>
    private static string Describe(Exception exception, string host, int port, string? tlsProblem)
    {
        var hint = string.IsNullOrEmpty(tlsProblem) ? string.Empty : $". Шифрование не поднялось: {tlsProblem}";
        return exception switch
        {
            SocketException socket => $"на {host}:{port} никто не слушает ({socket.SocketErrorCode}). " +
                                      "Для подключения нужен запущенный сервер: RemoteControl.Server.exe " +
                                      "--screen --port " + port,

            TimeoutException => $"соединение с {host}:{port} открыто, но сервер не ответил на вход. " +
                                "Похоже, на этом порту сервер старого протокола: он не понимает вход нового " +
                                "сервера. Нужен RemoteControl.Server.exe --screen" + hint,

            AuthenticationException or CryptographicException =>
                $"не удалось договориться о шифровании с {host}:{port}: {exception.Message}",

            _ => $"{exception.GetType().Name}: {exception.Message}",
        };
    }

    /// <summary>Просит опорный кадр (если картинка разошлась).</summary>
    /// <summary>
    /// Периодический пинг. Заодно заменяет «сколько молчим» на «сеанс жив» — без него сервер
    /// закрыл бы простаивающий сеанс по сторожу простоя.
    /// </summary>
    private async Task KeepAliveAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PingInterval, _cts.Token).ConfigureAwait(false);
                await _control.Send(new PingCommand(), _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // Не сдаёмся после первой ошибки: если пинг перестанет ходить, сервер закроет
                // сеанс по сторожу простоя, и у клиента «замирает картинка» и рвётся связь.
                Log.Warn($"Пинг не отправлен: {ex.Message} — повторю через 10 с", nameof(V2ViewSession));
            }
        }
    }

    public Task RequestKeyframeAsync(CancellationToken cancellationToken)
        => _video.Send(new VideoKeyframeRequestCommand(), cancellationToken);

    /// <summary>
    /// Отправляет нажатие или отпускание кнопки мыши. Координаты — доли 0..65535 по области
    /// экрана: сервер сам переводит их в точку виртуального стола.
    /// </summary>
    public Task SendMouseButtonAsync(ushort x, ushort y, MouseButtonKind button, MouseButtonAction state)
        => _control.Send(new MouseButtonCommand(x, y, button, state), _cts.Token);

    /// <summary>Просит сервер отправить защищённое внимание (Ctrl+Alt+Del).</summary>
    /// <summary>Команды управляющего соединения: ответы про обновление и состояние канала.</summary>
    private void OnControlCommand(CommandType type, byte[] data)
    {

        if (type == CommandType.UpdateDecision &&
            BaseCommandData.TryDecode<UpdateDecisionCommand>(data, out var decision, out _))
        {
            _pendingDecision?.TrySetResult(decision);
        }
        else if (type == CommandType.UpdateResult &&
                 BaseCommandData.TryDecode<UpdateResultCommand>(data, out var result, out _))
        {
            _pendingResult?.TrySetResult(result);
        }
        else if (type == CommandType.ConfigState &&
                 BaseCommandData.TryDecode<ConfigStateCommand>(data, out var state, out _) && state is not null)
        {
            // Состояние приходит и в ответ на нашу настройку, и само — если сервер поменял её у себя.
            ConfigChanged?.Invoke(state.Values, state.Rejected);
        }
    }

    /// <summary>Отправляет заявку на обновление и ждёт решения сервера.</summary>
    public async Task<UpdateDecisionCommand?> RequestUpdateDecisionAsync(int totalSize,
        ReadOnlyMemory<byte> sha256, string version, string name, CancellationToken cancellationToken)
    {
        _pendingDecision = new TaskCompletionSource<UpdateDecisionCommand?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await _control.Send(new UpdateOfferCommand(totalSize, sha256.Span, version, name), cancellationToken)
            .ConfigureAwait(false);
        return await _pendingDecision.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Отправляет кусок пакета обновления.</summary>
    public Task SendUpdateChunkAsync(int transferId, int offset, ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken)
        => _control.Send(new UpdateChunkCommand(transferId, offset, data), cancellationToken);

    /// <summary>Подтверждает пакет и ждёт итога применения.</summary>
    public async Task<UpdateResultCommand?> CommitUpdateAsync(int transferId,
        CancellationToken cancellationToken)
    {
        _pendingResult = new TaskCompletionSource<UpdateResultCommand?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await _control.Send(new UpdateCommitCommand(transferId), cancellationToken).ConfigureAwait(false);
        return await _pendingResult.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken)
            .ConfigureAwait(false);
    }
    public Task SendSecureAttentionAsync()
        => _control.Send(new SecureAttentionCommand(), _cts.Token);

    /// <summary>Отправляет нажатие или отпускание клавиши.</summary>
    public Task SendKeyAsync(KeyCommand command)
        => _control.Send(command, _cts.Token);
    /// <summary>Отправляет перемещение указателя (координаты — те же доли 0..65535).</summary>
    public Task SendMouseMoveAsync(ushort x, ushort y)
        => _control.Send(new MouseMoveCommand(x, y), _cts.Token);
    /// <summary>Отправляет прокрутку колеса в точке (координаты — те же доли).</summary>
    public Task SendMouseWheelAsync(ushort x, ushort y, int delta)
        => _control.Send(new MouseWheelCommand(x, y, delta), _cts.Token);

    private void OnVideoCommand(CommandType type, byte[] data)
    {
        switch (type)
        {
            case CommandType.VideoScreenInfo:
                if (BaseCommandData.TryDecode<VideoScreenInfoCommand>(data, out var screen, out var screenError) &&
                    screen is not null)
                {
                    Screen = screen;
                    Receiver.ApplyGeometry(screen);
                    ScreenChanged?.Invoke(screen);
                }
                else
                {
                    Log.Warn($"Геометрия экрана не разобрана: {screenError}", nameof(V2ViewSession));
                }

                break;

            case CommandType.VideoFrameBegin:
                if (BaseCommandData.TryDecode<VideoFrameBeginCommand>(data, out var begin, out _) && begin is not null)
                {
                    Receiver.ApplyBegin(begin);
                }

                break;

            case CommandType.VideoFrameTile:
                if (BaseCommandData.TryDecode<VideoFrameTileCommand>(data, out var tile, out _) && tile is not null)
                {
                    Receiver.ApplyTile(tile);
                }

                break;

            case CommandType.VideoCursorShape:
                if (BaseCommandData.TryDecode<VideoCursorShapeCommand>(data, out var shape, out _) && shape is not null)
                {
                    CursorShapeChanged?.Invoke(shape.CursorType);
                }

                break;

            case CommandType.VideoCursorUpdate:
                if (BaseCommandData.TryDecode<VideoCursorUpdateCommand>(data, out var cursor, out _) && cursor is not null)
                {
                    CursorMoved?.Invoke(cursor.X, cursor.Y, cursor.Visible);
                }

                break;
        }
    }

    private void RaiseClosed(string reason) => Closed?.Invoke(reason);

    /// <summary>
    /// Причина отказа TLS вместе с вложенными: у <see cref="AuthenticationException"/> своё
    /// сообщение — «Authentication failed, see inner exception», и без вложенного в журнале
    /// не остаётся ничего, по чему можно понять причину.
    /// </summary>
    private static string TlsError(Exception exception)
    {
        var text = exception.Message;
        for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            text += " ← " + inner.Message;
        }

        return text;
    }

    /// <summary>
    /// Открывает соединение: сначала пробует TLS, а если сервер поднят без шифрования (в
    /// ограниченном сеансе нет доступа к хранилищу ключей Windows), подключается открытым
    /// каналом. Режим канала пишется в журнал.
    /// </summary>
    private static async Task<CommandProtocol> OpenAsync(string host, int port,
        CancellationToken cancellationToken, Action<string>? reportTlsProblem = null)
    {
        var secure = new TcpClient { NoDelay = true };
        try
        {
            await secure.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            secure.ReceiveBufferSize = 512 * 1024;
            secure.SendBufferSize = 512 * 1024;

            // Сначала ярлык версий: сервер присылает свой первым, клиент отвечает своим. По версии
            // сервера решается, будет ли канал шифроваться.
            var serverVersion = await Core.Security.ChannelNegotiation
                .ReadHelloAsync(secure.GetStream(), cancellationToken).ConfigureAwait(false);
            await Core.Security.ChannelNegotiation.WriteHelloAsync(secure.GetStream(),
                Core.Util.BuildVersion.Current, cancellationToken).ConfigureAwait(false);

            if (Core.Security.ChannelNegotiation.RequiresSecureChannel(serverVersion))
            {
                var channel = await Core.Security.SecureChannelSession.HandshakeAsync(
                    secure.GetStream(), isServer: false, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                var channelStream = new Core.Security.SecureChannelStream(secure.GetStream(), channel);
                var channelProtocol = new ClientCommandProtocol();
                await channelProtocol.Init(channelStream, cancellationToken).ConfigureAwait(false);
                Log.Info($"Режим просмотра: канал {Core.Security.SecureChannelSession.CipherSuite} " +
                         $"(сервер {serverVersion}, отпечаток {channel.Fingerprint})", nameof(V2ViewSession));
                return channelProtocol;
            }

            var ssl = new SslStream(secure.GetStream(), leaveInnerStreamOpen: false,
                (_, _, _, _) => true); // сертификат не проверяем: вход проверяется паролем сервера
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, cancellationToken).ConfigureAwait(false);

            var secureProtocol = new ClientCommandProtocol();
            await secureProtocol.Init(ssl, cancellationToken).ConfigureAwait(false);
            Log.Info("Режим просмотра: канал TLS", nameof(V2ViewSession));
            return secureProtocol;
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or CryptographicException)
        {
            secure.Dispose();
            var problem = TlsError(ex);
            reportTlsProblem?.Invoke(problem);
            Log.Warn($"Режим просмотра: TLS не поднялся ({problem}), подключаюсь без шифрования",
                nameof(V2ViewSession));

            var plain = new TcpClient { NoDelay = true };
            await plain.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            plain.ReceiveBufferSize = 512 * 1024;
            plain.SendBufferSize = 512 * 1024;

            var plainVersion = await Core.Security.ChannelNegotiation
                .ReadHelloAsync(plain.GetStream(), cancellationToken).ConfigureAwait(false);
            await Core.Security.ChannelNegotiation.WriteHelloAsync(plain.GetStream(),
                Core.Util.BuildVersion.Current, cancellationToken).ConfigureAwait(false);

            var protocol = new ClientCommandProtocol();
            await protocol.Init(plain.GetStream(), cancellationToken).ConfigureAwait(false);
            return protocol;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _video.DisposeAsync().ConfigureAwait(false);
        await _control.DisposeAsync().ConfigureAwait(false);
        Receiver.Dispose();
        _cts.Dispose();
    }
}

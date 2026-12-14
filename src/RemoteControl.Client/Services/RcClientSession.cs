using System.Text.Json;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Security;
using RemoteControl.Core.Transport;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Client.Services;

public sealed class ConnectRequest
{
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; } = 7443;
    public string ClientName { get; init; } = Environment.MachineName;

    /// <summary>Способ входа: пароль сервера, файл-ключ или учётная запись ПК сервера.</summary>
    public string AuthMode { get; init; } = AuthModes.ServerPassword;

    /// <summary>Логин учётной записи Windows на сервере (только для режима «учётная запись»).</summary>
    public string? UserName { get; init; }

    /// <summary>Пароль сервера или пароль учётной записи ПК.</summary>
    public string? Password { get; init; }

    /// <summary>Содержимое выбранного файла-ключа (только для режима «файл-ключ»).</summary>
    public byte[]? KeyFileBytes { get; init; }

    public bool WantSystemAudio { get; init; }
    public bool WantMicrophone { get; init; }
    public QualityProfileDto? Quality { get; init; }
}

/// <summary>
/// Клиентский сеанс: TLS-подключение, рукопожатие, приём видео и звука, RPC-вызовы.
/// Все события приходят из фоновых потоков — интерфейс обязан маршалить их сам.
/// </summary>
public sealed class RcClientSession : IAsyncDisposable
{
    private RcClientConnection? _connection;
    private TaskCompletionSource<ServerHelloDto>? _helloCompletion;
    private int _connected;

    public ServerHelloDto? Hello { get; private set; }

    public bool IsConnected => Volatile.Read(ref _connected) != 0 && _connection?.Connection.IsClosed == false;

    public RcConnection? Connection => _connection?.Connection;

    public string? DisconnectReason { get; private set; }

    /// <summary>Кадр видео (сырой пакет протокола).</summary>
    public event Action<byte[]>? VideoFrameReceived;

    /// <summary>Кадр звука (сырой пакет протокола).</summary>
    public event Action<byte[]>? AudioFrameReceived;

    /// <summary>Событие сервера: имя и полезная нагрузка.</summary>
    public event Action<string, JsonElement?>? ServerEventReceived;

    public event Action<string, string?>? Closed;

    public async Task<ServerHelloDto> ConnectAsync(ConnectRequest request, CancellationToken cancellationToken)
    {
        var options = new RcClientConnectOptions
        {
            Host = request.Host,
            Port = request.Port,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            HandshakeTimeout = TimeSpan.FromSeconds(20),
        };

        Log.Info($"Подключение к {request.Host}:{request.Port} ({request.AuthMode})…", nameof(RcClientSession));

        _connection = await RcClientConnector.ConnectAsync(options, cancellationToken).ConfigureAwait(false);
        var connection = _connection.Connection;

        var helloCompletion = new TaskCompletionSource<ServerHelloDto>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _helloCompletion = helloCompletion;

        connection.MessageHandler = HandleMessageAsync;
        connection.RequestHandler = null;
        connection.Closed = (_, reason) =>
        {
            Volatile.Write(ref _connected, 0);
            _helloCompletion?.TrySetException(new InvalidOperationException(
                "Соединение закрыто до завершения рукопожатия: " + (reason?.Message ?? "сервер закрыл канал")));
            Log.Warn($"Соединение закрыто: {reason?.Message ?? "нормальное завершение"}", nameof(RcClientSession));
            Closed?.Invoke(DisconnectCodes.Normal, reason?.Message);
        };

        var hello = new ClientHelloDto
        {
            ClientName = request.ClientName,
            ClientId = Environment.MachineName,
            AuthMode = request.AuthMode,
            UserName = request.UserName,
            Password = request.Password,
            KeyFileBytesBase64 = request.KeyFileBytes is { Length: > 0 }
                ? Convert.ToBase64String(request.KeyFileBytes)
                : null,
            WantsSystemAudio = request.WantSystemAudio,
            WantsMicrophone = request.WantMicrophone,
            ClientVersion = typeof(RcClientSession).Assembly.GetName().Version?.ToString(),
            OsVersion = Environment.OSVersion.VersionString,
        };

        await connection.SendJsonAsync(MessageType.ClientHello, hello, cancellationToken).ConfigureAwait(false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        await using (timeout.Token.Register(() =>
                         helloCompletion.TrySetException(new TimeoutException(
                             "Сервер не ответил на запрос подключения."))).ConfigureAwait(false))
        {
            Hello = await helloCompletion.Task.ConfigureAwait(false);
        }

        if (!Hello.Accepted)
        {
            await connection.CloseAsync(DisconnectCodes.AuthFailed, Hello.ErrorText).ConfigureAwait(false);
            throw new RpcException("hello", Hello.ErrorText ?? $"Сервер отклонил подключение ({Hello.ErrorCode}).");
        }

        Volatile.Write(ref _connected, 1);
        Log.Info($"Подключено: сервер «{Hello.ServerName}» {Hello.ServerVersion}, права {Hello.Permissions}, " +
                 $"сеанс Windows {Hello.RemoteSessionId}, пользователь «{Hello.ConsoleUser}»",
            nameof(RcClientSession));

        if (request.Quality is not null)
        {
            try
            {
                await CallAsync(RpcMethods.VideoSetQuality, request.Quality, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Агент может быть ещё не готов: это не повод рвать подключение —
                // картинка появится, когда агент запустится.
                Log.Warn($"Качество не применено: {ex.Message}", nameof(RcClientSession));
            }
        }

        return Hello;
    }

    private Task HandleMessageAsync(RcConnection connection, RcMessage message)
    {
        switch (message.Type)
        {
            case MessageType.ServerHello:
                var hello = message.Deserialize<ServerHelloDto>();
                if (hello is not null)
                {
                    _helloCompletion?.TrySetResult(hello);
                }

                break;

            case MessageType.VideoFrame:
                VideoFrameReceived?.Invoke(message.Payload);
                break;

            case MessageType.AudioFrame:
                AudioFrameReceived?.Invoke(message.Payload);
                break;

            case MessageType.Event:
                var serverEvent = message.Deserialize<RpcEventDto>();
                if (serverEvent is not null)
                {
                    ServerEventReceived?.Invoke(serverEvent.Name, serverEvent.Payload);
                }

                break;

            case MessageType.Disconnect:
                var disconnect = message.Deserialize<DisconnectDto>();
                DisconnectReason = $"{disconnect?.Code}: {disconnect?.Reason}";
                Log.Warn($"Сервер разорвал соединение: {DisconnectReason}", nameof(RcClientSession));
                Closed?.Invoke(disconnect?.Code ?? DisconnectCodes.Normal, disconnect?.Reason);
                break;
        }

        return Task.CompletedTask;
    }

    public async Task<JsonElement?> CallAsync(string method, object? payload, CancellationToken cancellationToken)
    {
        var connection = _connection?.Connection
                         ?? throw new InvalidOperationException("Соединение не установлено.");
        return await connection.RequestAsync(method, payload, cancellationToken).ConfigureAwait(false);
    }

    public async Task<T?> CallAsync<T>(string method, object? payload, CancellationToken cancellationToken)
    {
        var element = await CallAsync(method, payload, cancellationToken).ConfigureAwait(false);
        return element is null || element.Value.ValueKind == JsonValueKind.Null
            ? default
            : element.Value.Deserialize<T>(RcJson.Options);
    }

    public async Task SendInputAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var connection = _connection?.Connection;
        if (connection is null || connection.IsClosed)
        {
            return;
        }

        await connection.SendRawAsync(MessageType.InputEvent, payload, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendAudioAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var connection = _connection?.Connection;
        if (connection is null || connection.IsClosed)
        {
            return;
        }

        await connection.SendRawAsync(MessageType.AudioFrame, payload, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Отправить пакет обновления сервера (zip с манифестом внутри).</summary>
    public async Task SendUpdatePackageAsync(ReadOnlyMemory<byte> package, CancellationToken cancellationToken)
    {
        var connection = _connection?.Connection
                         ?? throw new InvalidOperationException("Соединение не установлено.");

        Log.Info($"Отправка пакета обновления: {package.Length / 1024} КБ", nameof(RcClientSession));
        await connection.SendRawAsync(MessageType.UpdatePackage, package, cancellationToken).ConfigureAwait(false);
    }

    public Task<TimeSpan?> MeasureLatencyAsync(CancellationToken cancellationToken)
        => _connection?.Connection.MeasureRoundtripAsync(cancellationToken) ?? Task.FromResult<TimeSpan?>(null);

    public async Task DisconnectAsync()
    {
        Volatile.Write(ref _connected, 0);
        var connection = _connection?.Connection;
        if (connection is not null && !connection.IsClosed)
        {
            await connection.CloseAsync(DisconnectCodes.ClientClosed, "клиент отключился").ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Volatile.Write(ref _connected, 0);
        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }
    }
}

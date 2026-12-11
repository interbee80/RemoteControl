using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol;
using RemoteControl.Core.Security;
using RemoteControl.Core.Transport;

namespace RemoteControl.Client.Services;

public sealed class ConnectRequest
{
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; } = 7443;
    public string ClientName { get; init; } = Environment.MachineName;

    /// <summary>Клиентский сертификат из файла-ключа (null при входе по паролю без ключа).</summary>
    public X509Certificate2? ClientCertificate { get; init; }

    /// <summary>Корневой УЦ из файла-ключа (для проверки сервера).</summary>
    public X509Certificate2? CaCertificate { get; init; }

    /// <summary>Закреплённый отпечаток сертификата сервера.</summary>
    public string? ExpectedServerThumbprint { get; init; }

    public string AuthMode { get; init; } = AuthModes.KeyFile;
    public string? UserName { get; init; }
    public string? Password { get; init; }
    public string? KeyId { get; init; }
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
            ClientCertificate = request.ClientCertificate,
            CaCertificate = request.CaCertificate,
            ExpectedServerThumbprint = request.ExpectedServerThumbprint,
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
            ClientId = request.KeyId ?? Environment.MachineName,
            AuthMode = request.AuthMode,
            UserName = request.UserName,
            Password = request.Password,
            ClientCertThumbprint = request.ClientCertificate?.Thumbprint,
            WantsSystemAudio = request.WantSystemAudio,
            WantsMicrophone = request.WantMicrophone,
            ClientVersion = typeof(RcClientSession).Assembly.GetName().Version?.ToString(),
            OsVersion = Environment.OSVersion.VersionString,
            KeyId = request.KeyId,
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
            await CallAsync(RpcMethods.VideoSetQuality, request.Quality, cancellationToken).ConfigureAwait(false);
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

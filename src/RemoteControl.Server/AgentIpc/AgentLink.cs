using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Util;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Server.AgentIpc;

/// <summary>Имена RPC-методов канала «служба ↔ агент».</summary>
public static class AgentMethods
{
    public const string Ping = "agent.ping";
    public const string Info = "agent.info";

    public const string SessionOpen = "agent.session.open";
    public const string SessionClose = "agent.session.close";
    public const string SetQuality = "agent.session.quality";
    public const string RequestKeyFrame = "agent.session.keyframe";
    public const string SetMonitorSelection = "agent.screen.selection";

    public const string SendSas = "agent.sas";
    public const string LockWorkstation = "agent.lock";
    public const string ClipboardGetText = "agent.clipboard.get";
    public const string ClipboardSetText = "agent.clipboard.set";
    public const string ScreenInfo = "agent.screen.info";
    public const string AudioOptions = "agent.audio.options";
}

/// <summary>Агент → служба: события, которые не являются ответами на RPC.</summary>
public static class AgentEvents
{
    public const string Hello = "agent.hello";
    public const string ScreenInfoChanged = "agent.screen.changed";
    public const string AudioState = "agent.audio.state";
    public const string Fatal = "agent.fatal";
    public const string Stats = "agent.stats";
}

/// <summary>
/// Канал между службой (сеанс 0) и агентом (интерактивный сеанс) через именованный канал.
/// Используется тот же протокол кадрирования, что и для сети: видео/звук/ввод передаются
/// бинарными кадрами с 4-байтовым префиксом идентификатора сеанса.
/// </summary>
public static class AgentPipe
{
    public const int SessionPrefixBytes = 4;

    public static string CreatePipeName() => $"{RcPaths.AgentPipeNamePrefix}.{Guid.NewGuid():N}";

    /// <summary>
    /// Создание серверной стороны канала. Доступ — SYSTEM, администраторам и пользователю,
    /// под которым работает сервер (портативный режим запускает агента тем же токеном,
    /// и без этого правила агент получает «отказано в доступе» при подключении к каналу).
    /// </summary>
    public static NamedPipeServerStream CreateServer(string pipeName, int maxInstances = 1)
    {
        var security = new PipeSecurity();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        // Владельцем канала делаем SYSTEM только если процесс вправе это сделать:
        // иначе создание падает с ERROR_INVALID_OWNER («идентификатор безопасности не может
        // быть назначен владельцем»), и агент не может подключиться вообще.
        try
        {
            var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var isElevated = new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            if (isElevated)
            {
                security.SetOwner(system);
            }
        }
        catch
        {
            // не администратор — владельцем останется создатель канала, доступа это не меняет
        }

        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(admins, PipeAccessRights.FullControl, AccessControlType.Allow));

        var currentUser = System.Security.Principal.WindowsIdentity.GetCurrent().User;
        if (currentUser is not null && !currentUser.Equals(system) && !currentUser.Equals(admins))
        {
            security.AddAccessRule(new PipeAccessRule(currentUser, PipeAccessRights.FullControl,
                AccessControlType.Allow));
        }

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.WriteThrough,
            64 * 1024,
            64 * 1024,
            security,
            HandleInheritability.None,
            PipeAccessRights.ChangePermissions);
    }

    public static NamedPipeClientStream CreateClient(string pipeName)
        => new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.WriteThrough);

    public static byte[] WithSessionId(int sessionId, ReadOnlySpan<byte> payload)
    {
        var result = new byte[SessionPrefixBytes + payload.Length];
        BitConverter.TryWriteBytes(result.AsSpan(0, 4), sessionId);
        payload.CopyTo(result.AsSpan(SessionPrefixBytes));
        return result;
    }

    public static bool TryReadSessionId(ReadOnlySpan<byte> payload, out int sessionId, out ReadOnlySpan<byte> body)
    {
        sessionId = 0;
        body = default;
        if (payload.Length <= SessionPrefixBytes)
        {
            return false;
        }

        sessionId = BitConverter.ToInt32(payload[..SessionPrefixBytes]);
        body = payload[SessionPrefixBytes..];
        return true;
    }
}

/// <summary>Сторона службы: подключение агента и вызов команд.</summary>
public sealed class AgentLink : IAsyncDisposable
{
    private readonly object _gate = new();
    private RcConnection? _connection;
    private NamedPipeServerStream? _pipe;
    private int _sessionIdCounter = 100;

    public bool IsConnected
    {
        get
        {
            lock (_gate)
            {
                return _connection is { IsClosed: false };
            }
        }
    }

    public string? PipeName { get; private set; }
    public string? AgentUserName { get; private set; }
    public int AgentSessionId { get; private set; } = -1;
    public int AgentProcessId { get; private set; }
    public bool AgentIsSystem { get; private set; }
    public string? AgentDesktopName { get; private set; }
    public DateTime? ConnectedSinceUtc { get; private set; }

    /// <summary>Видеокадр: (идентификатор сеанса, пакет VideoFrame).</summary>
    public event Action<int, byte[]>? VideoFrameReceived;

    /// <summary>Звуковой кадр: (идентификатор сеанса, пакет AudioFrame).</summary>
    public event Action<int, byte[]>? AudioFrameReceived;

    /// <summary>Событие от агента: (имя, JSON-полезная нагрузка).</summary>
    public event Action<string, System.Text.Json.JsonElement?>? EventReceived;

    public event Action? Disconnected;

    /// <summary>Ожидание подключения агента с таймаутом.</summary>
    public async Task<bool> WaitForAgentAsync(string pipeName, string? expectedUser, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        PipeName = pipeName;
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = AgentPipe.CreateServer(pipeName);
                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(5));

                await server.WaitForConnectionAsync(connectTimeout.Token).ConfigureAwait(false);

                var identity = TryGetClientIdentity(server);
                AgentUserName = identity;
                Log.Info($"Агент подключился к каналу {pipeName} (пользователь: {identity ?? "?"})",
                    nameof(AgentLink));

                var channel = new MessageChannel(server);
                var connection = new RcConnection(channel, "service-agent")
                {
                    MessageHandler = HandleAgentMessage,
                    Closed = (_, ex) => HandleAgentClosed(ex),
                };
                connection.Start();

                lock (_gate)
                {
                    _pipe = server;
                    _connection = connection;
                }

                ConnectedSinceUtc = DateTime.UtcNow;

                // Уточняем сведения об агенте.
                try
                {
                    var info = await connection.RequestAsync<AgentInfoDto>(AgentMethods.Info, null,
                        TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                    if (info is not null)
                    {
                        AgentSessionId = info.SessionId;
                        AgentProcessId = info.ProcessId;
                        AgentIsSystem = info.IsSystem;
                        AgentDesktopName = info.DesktopName;
                        AgentUserName = info.UserName ?? identity;
                        Log.Info($"Агент: PID {info.ProcessId}, сеанс {info.SessionId}, " +
                                 $"{(info.IsSystem ? "SYSTEM" : info.UserName)}, рабочий стол «{info.DesktopName}»",
                            nameof(AgentLink));
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"Не удалось получить сведения об агенте: {ex.Message}", nameof(AgentLink));
                }

                return true;
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                if (cancellationToken.IsCancellationRequested)
                {
                    return false;
                }
            }
            catch (Exception ex)
            {
                server?.Dispose();
                Log.Debug($"Ожидание агента: {ex.Message}", nameof(AgentLink));
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private static string? TryGetClientIdentity(NamedPipeServerStream server)
    {
        try
        {
            return server.GetImpersonationUserName();
        }
        catch
        {
            return null;
        }
    }

    private Task HandleAgentMessage(RcConnection connection, RcMessage message)
    {
        switch (message.Type)
        {
            case MessageType.VideoFrame:
                if (AgentPipe.TryReadSessionId(message.Payload, out var videoSession, out var videoBody))
                {
                    VideoFrameReceived?.Invoke(videoSession, videoBody.ToArray());
                }

                break;

            case MessageType.AudioFrame:
                if (AgentPipe.TryReadSessionId(message.Payload, out var audioSession, out var audioBody))
                {
                    AudioFrameReceived?.Invoke(audioSession, audioBody.ToArray());
                }

                break;

            case MessageType.Event:
                var dto = message.Deserialize<RpcEventDto>();
                if (dto is not null)
                {
                    EventReceived?.Invoke(dto.Name, dto.Payload);
                }

                break;
        }

        return Task.CompletedTask;
    }

    private void HandleAgentClosed(Exception? reason)
    {
        lock (_gate)
        {
            _connection = null;
        }

        Log.Warn($"Связь с агентом потеряна: {reason?.Message ?? "канал закрыт"}", nameof(AgentLink));
        try
        {
            Disconnected?.Invoke();
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>Вызов метода агента.</summary>
    public async Task<T?> CallAsync<T>(string method, object? payload, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        RcConnection connection;
        lock (_gate)
        {
            connection = _connection ?? throw new InvalidOperationException("Агент не подключён.");
        }

        return await connection.RequestAsync<T>(method, payload, timeout ?? TimeSpan.FromSeconds(10),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task CallAsync(string method, object? payload, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => await CallAsync<object>(method, payload, timeout, cancellationToken).ConfigureAwait(false);

    /// <summary>Отправить кадр ввода агенту.</summary>
    public async Task SendInputAsync(int sessionId, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        RcConnection? connection;
        lock (_gate)
        {
            connection = _connection;
        }

        if (connection is null)
        {
            return;
        }

        var envelope = AgentPipe.WithSessionId(sessionId, payload.Span);
        await connection.SendRawAsync(MessageType.InputEvent, envelope, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Отправить звук клиента агенту (для воспроизведения на сервере).</summary>
    public async Task SendAudioAsync(int sessionId, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        RcConnection? connection;
        lock (_gate)
        {
            connection = _connection;
        }

        if (connection is null)
        {
            return;
        }

        var envelope = AgentPipe.WithSessionId(sessionId, payload.Span);
        await connection.SendRawAsync(MessageType.AudioFrame, envelope, cancellationToken).ConfigureAwait(false);
    }

    public int NextSessionId() => Interlocked.Increment(ref _sessionIdCounter);

    public async ValueTask DisposeAsync()
    {
        RcConnection? connection;
        lock (_gate)
        {
            connection = _connection;
            _connection = null;
        }

        if (connection is not null)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }

        _pipe?.Dispose();
        _pipe = null;
    }
}

/// <summary>Сведения об агенте (RPC agent.info).</summary>
public sealed class AgentInfoDto
{
    public int ProcessId { get; set; }
    public int SessionId { get; set; }
    public string UserName { get; set; } = string.Empty;
    public bool IsSystem { get; set; }
    public string DesktopName { get; set; } = string.Empty;
    public bool CanCaptureSecureDesktop { get; set; }
    public string Version { get; set; } = string.Empty;
    public string OsVersion { get; set; } = string.Empty;
}

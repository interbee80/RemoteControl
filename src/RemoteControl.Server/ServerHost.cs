using System.Drawing;
using System.Net;
using System.Text.Json;
using RemoteControl.Core.Audio;
using RemoteControl.Core.Devices;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Discovery;
using RemoteControl.Core.Protocol;
using RemoteControl.Core.Transport;
using RemoteControl.Core.Win32;
using RemoteControl.Server.Agent;
using RemoteControl.Server.AgentIpc;
using RemoteControl.Server.Config;
using RemoteControl.Server.Service;

namespace RemoteControl.Server;

/// <summary>
/// Ядро сервера: TLS-приём подключений, аутентификация, сеансы администраторов,
/// проксирование видео/звука/ввода агенту, аппаратная блокировка и RPC-диспетчер.
/// </summary>
public sealed class ServerHost : IAsyncDisposable
{
    private readonly ServerState _state;
    private readonly AgentSupervisor _agent;
    private readonly HardwareLockGuard _devices;
    private readonly RcServerListener _listener;
    private readonly Dictionary<string, ClientSession> _sessions = new();
    private readonly Dictionary<int, ClientSession> _byWireId = new();
    private readonly object _gate = new();
    private readonly DateTime _startedUtc = DateTime.UtcNow;
    private readonly CancellationTokenSource _cts = new();
    private RcConnection? _pendingHandshake;
    private DiscoveryResponder? _discovery;

    private string? _controllerSessionId;
    private int _wireCounter = 1000;
    private int _totalConnections;

    public ServerHost(ServerState state)
    {
        _state = state;
        var exePath = Environment.ProcessPath ??
                      Path.Combine(AppContext.BaseDirectory, "RemoteControl.Server.exe");

        _agent = new AgentSupervisor(exePath, state.Config.PreferSystemAgent, state.Config.AgentRestartDelayMs);
        _devices = new HardwareLockGuard();
        _devices.StateChanged += (deviceState, reason) =>
        {
            Log.Info($"Состояние устройств: {reason}", nameof(ServerHost));
            _ = BroadcastEventAsync(RpcEvents.DeviceStateChanged, deviceState);
        };

        IPAddress address;
        if (!IPAddress.TryParse(state.Config.ListenAddress, out address!))
        {
            address = IPAddress.Any;
        }

        _listener = new RcServerListener(new RcServerListenerOptions
        {
            ServerCertificate = state.ServerCertificate,
            BindAddress = address,
            Port = state.Config.Port,
            TotalConnectionLimit = state.Config.MaxSessions,
            MaxPendingConnections = Math.Max(8, state.Config.MaxSessions * 2),
        })
        {
            ConnectionHandler = HandleConnectionAsync,
        };

        _agent.Link.VideoFrameReceived += OnAgentVideoFrame;
        _agent.Link.AudioFrameReceived += OnAgentAudioFrame;
        _agent.Link.EventReceived += OnAgentEvent;
        _agent.Link.Disconnected += OnAgentDisconnected;
    }

    public ServerState State => _state;
    public AgentSupervisor AgentSupervisor => _agent;

    public bool IsRunning { get; private set; }

    public int SessionCount
    {
        get
        {
            lock (_gate)
            {
                return _sessions.Count;
            }
        }
    }

    /// <summary>Запуск сервера: агент, аппаратное состояние, сетевой приём.</summary>
    public void Start()
    {
        _devices.RecoverOnStartup();
        _agent.Start();

        if (_state.Config.Enabled)
        {
            _listener.Start();
            Log.Info($"Сервер RemoteControl запущен. Порт {_state.Config.Port}, " +
                     $"имя «{_state.Config.ServerName}»", nameof(ServerHost));
        }
        else
        {
            Log.Warn("Приём подключений отключён в настройках (Enabled=false).", nameof(ServerHost));
        }

        // Слушатель UDP-поиска серверов в локальной сети (не зависит от Enabled:
        // даже при выключенном приёме подключений полезно видеть узел в поиске).
        StartDiscovery();

        IsRunning = true;
    }

    /// <summary>Слушатель UDP-поиска серверов в локальной сети.</summary>
    private void StartDiscovery()
    {
        if (!_state.Config.DiscoveryEnabled)
        {
            Log.Info("Обнаружение серверов отключено в настройках (DiscoveryEnabled=false).",
                nameof(ServerHost));
            return;
        }

        _discovery = new DiscoveryResponder(_state.Config.DiscoveryPort, BuildDiscoveryResponse,
            _state.Config.DiscoveryBindAddress);

        if (!_discovery.Start())
        {
            Log.Warn($"Обнаружение серверов недоступно: {_discovery.LastError}. " +
                     "Клиенты смогут подключаться по адресу вручную.", nameof(ServerHost));
        }
    }

    /// <summary>
    /// Сведения, которые сервер сообщает в ответ на запрос поиска.
    /// Ничего секретного: ни ключей, ни имён пользователей, только параметры подключения.
    /// </summary>
    private DiscoveryResponseDto BuildDiscoveryResponse() => new()
    {
        ServerName = _state.Config.ServerName,
        Machine = Environment.MachineName,
        Port = _state.Config.Port,
        ServerVersion = Version,
        ProtocolVersion = RcJson.ProtocolVersion,
        OsVersion = Environment.OSVersion.VersionString,
        AllowedAuthModes = _state.Auth.EnabledAuthModes(),
        AgentConnected = _agent.Link.IsConnected,
        SecureDesktopAvailable = _agent.Link.AgentIsSystem,
        RemoteSessionId = _agent.Link.AgentSessionId,
        ConsoleUser = _agent.Link.AgentSessionId >= 0
            ? SessionHelper.QueryString(_agent.Link.AgentSessionId, Win32Types.WTSUserName)
            : null,
        UptimeSeconds = (int)(DateTime.UtcNow - _startedUtc).TotalSeconds,
        TimeUtc = DateTime.UtcNow.ToString("O"),
    };

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Start();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        try
        {
            await Task.Delay(Timeout.Infinite, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // штатная остановка
        }
        finally
        {
            await StopAsync().ConfigureAwait(false);
        }
    }

    public async Task StopAsync()
    {
        if (!IsRunning)
        {
            return;
        }

        IsRunning = false;
        Log.Info("Остановка сервера RemoteControl…", nameof(ServerHost));

        _discovery?.Dispose();
        _discovery = null;

        await _listener.CloseAllAsync("сервер останавливается").ConfigureAwait(false);
        await _listener.StopAsync().ConfigureAwait(false);

        List<ClientSession> sessions;
        lock (_gate)
        {
            sessions = _sessions.Values.ToList();
            _sessions.Clear();
            _byWireId.Clear();
        }

        foreach (var session in sessions)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }

        // Критично: вернуть мышь и клавиатуру при остановке службы.
        _devices.Release("остановка службы");
        _devices.Dispose();

        await _agent.DisposeAsync().ConfigureAwait(false);
        _cts.Cancel();
        Log.Info("Сервер остановлен.", nameof(ServerHost));
    }

    // ---------------------------------------------------------------- подключение клиента

    private async Task HandleConnectionAsync(RcIncomingConnection incoming)
    {
        var channel = incoming.Connection.Channel;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));

        ClientHelloDto? hello = null;
        try
        {
            var frame = await channel.ReceiveAsync(timeout.Token).ConfigureAwait(false);
            if (frame is null)
            {
                return;
            }

            if (frame.Type != MessageType.ClientHello)
            {
                Log.Warn($"{incoming.Describe()}: первым сообщением ожидался ClientHello, " +
                         $"получено {frame.Type}.", nameof(ServerHost));
                return;
            }

            hello = frame.Deserialize<ClientHelloDto>();
        }
        catch (Exception ex)
        {
            Log.Warn($"{incoming.Describe()}: рукопожатие не состоялось — {ex.Message}", nameof(ServerHost));
            return;
        }

        if (hello is null)
        {
            return;
        }

        var active = SessionCount;
        var auth = _state.Auth.Authenticate(hello, active, incoming.RemoteAddress);

        if (!auth.Success)
        {
            var rejection = new ServerHelloDto
            {
                Accepted = false,
                ErrorCode = auth.Kind.ToString(),
                ErrorText = auth.Error,
                ServerName = _state.Config.ServerName,
                ServerVersion = Version,
                AllowedAuthModes = _state.Auth.EnabledAuthModes(),
            };

            Log.Warn($"{incoming.Describe()}: отказ в подключении — {auth.Kind}: {auth.Error}", nameof(ServerHost));
            try
            {
                await channel.SendJsonAsync(MessageType.ServerHello, rejection, timeout.Token).ConfigureAwait(false);
                await incoming.Connection.CloseAsync(DisconnectCodes.AuthFailed, auth.Error).ConfigureAwait(false);
            }
            catch
            {
                // ignore
            }

            return;
        }

        Log.Info($"Подключён клиент «{auth.DisplayName}» ({auth.ClientId}) с {incoming.Describe()}: " +
                 $"права {auth.Permissions}, вход {auth.AuthMethod}",
            nameof(ServerHost));

        var wireId = Interlocked.Increment(ref _wireCounter);
        Interlocked.Increment(ref _totalConnections);

        var session = new ClientSession(incoming, auth, wireId,
            new ServerConfigQuality(_state.Config.DefaultQuality.Clone()), _state.Config.DefaultAudio.Clone(),
            _cts.Token)
        {
            ClientVersion = hello.ClientVersion,
            OsVersion = hello.OsVersion,
        };

        // Открываем видеопоток у агента и получаем сведения об экране.
        ScreenInfoDto? screen = null;
        string? agentWarning = null;
        try
        {
            var open = await _agent.Link.CallAsync<AgentSessionOpenResult>(AgentMethods.SessionOpen,
                new AgentSessionOpenDto
                {
                    SessionId = wireId,
                    Quality = session.Quality,
                    Audio = session.Audio,
                }, TimeSpan.FromSeconds(10), _cts.Token).ConfigureAwait(false);

            screen = open?.Screen;
        }
        catch (Exception ex)
        {
            agentWarning = "Агент недоступен: " + ex.Message;
            Log.Warn($"{incoming.Describe()}: {agentWarning}", nameof(ServerHost));
        }

        // Назначаем управляющего, если его ещё нет.
        var becomeController = false;
        lock (_gate)
        {
            _sessions[session.SessionId] = session;
            _byWireId[wireId] = session;
            if (_controllerSessionId is null && session.Has(Permissions.Control))
            {
                _controllerSessionId = session.SessionId;
                session.IsController = true;
                becomeController = true;
            }
        }

        var agentInfo = new
        {
            connected = _agent.Link.IsConnected,
            sessionId = _agent.Link.AgentSessionId,
            isSystem = _agent.Link.AgentIsSystem,
            desktop = _agent.Link.AgentDesktopName,
        };

        var response = new ServerHelloDto
        {
            Accepted = true,
            ServerName = _state.Config.ServerName,
            ServerVersion = Version,
            ServerId = Environment.MachineName,
            SessionId = session.SessionId,
            Permissions = session.Permissions,
            RemoteSessionId = _agent.Link.AgentSessionId,
            ConsoleUser = SessionHelper.QueryString(_agent.Link.AgentSessionId, Win32Types.WTSUserName),
            HasController = _controllerSessionId is not null,
            ControllerClientId = _controllerSessionId,
            Screen = screen,
            Quality = session.Quality,
            Audio = session.Audio,
            Devices = SafeDeviceState(),
            AllowedAuthModes = _state.Auth.EnabledAuthModes(),
            ServerTimeUtc = DateTime.UtcNow.ToString("O"),
        };

        try
        {
            await channel.SendJsonAsync(MessageType.ServerHello, response, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"{incoming.Describe()}: не удалось отправить ServerHello — {ex.Message}", nameof(ServerHost));
            await RemoveSessionAsync(session, "ошибка рукопожатия").ConfigureAwait(false);
            return;
        }

        // Подключаем обработчики и запускаем насос приёма.
        var connection = incoming.Connection;
        connection.RequestHandler = (_, method, payload) => HandleRequestAsync(session, method, payload);
        connection.MessageHandler = (_, message) => HandleMessageAsync(session, message);
        connection.Start();

        _ = Task.Run(async () =>
        {
            if (becomeController)
            {
                await BroadcastEventAsync(RpcEvents.ControlLeaseChanged, BuildLeaseState()).ConfigureAwait(false);
            }

            if (agentWarning is not null)
            {
                await session.SendEventAsync(RpcEvents.Notification, new NotificationDto
                {
                    Level = "warning",
                    Text = agentWarning + ". Картинка недоступна, пока агент не запустится.",
                }).ConfigureAwait(false);
            }
            else if (screen is not null && screen.IsSecureDesktop)
            {
                await session.SendEventAsync(RpcEvents.Notification, new NotificationDto
                {
                    Level = "info",
                    Text = "Активен защищённый рабочий стол (вход в систему / UAC).",
                }).ConfigureAwait(false);
            }
        });

        // Ждём закрытия соединения.
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = connection.Closed;
        connection.Closed = (conn, ex) =>
        {
            previous?.Invoke(conn, ex);
            closed.TrySetResult();
        };

        await Task.WhenAny(closed.Task, Task.Delay(Timeout.Infinite, session.Token)).ConfigureAwait(false);
        await RemoveSessionAsync(session, "клиент отключился").ConfigureAwait(false);
    }

    private sealed class AgentSessionOpenResult
    {
        public int SessionId { get; set; }
        public ScreenInfoDto? Screen { get; set; }
    }

    private async Task RemoveSessionAsync(ClientSession session, string reason)
    {
        bool wasController;
        int remaining;
        lock (_gate)
        {
            _sessions.Remove(session.SessionId);
            _byWireId.Remove(session.WireId);
            wasController = session.IsController || _controllerSessionId == session.SessionId;
            if (wasController)
            {
                _controllerSessionId = null;
                session.IsController = false;
            }

            remaining = _sessions.Count;
        }

        Log.Info($"Сеанс «{session.ClientName}» завершён ({reason}). Осталось подключений: {remaining}.",
            nameof(ServerHost));

        try
        {
            await _agent.Link.CallAsync(AgentMethods.SessionClose, new { sessionId = session.WireId },
                TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug($"Закрытие сеанса у агента: {ex.Message}", nameof(ServerHost));
        }

        await session.DisposeAsync().ConfigureAwait(false);

        // Последний ушедший администратор обязан вернуть мышь и клавиатуру.
        if (remaining == 0)
        {
            _devices.Release("сеансы завершены");
        }

        if (wasController)
        {
            ClientSession? next = null;
            lock (_gate)
            {
                next = _sessions.Values.FirstOrDefault(s => s.Has(Permissions.Control));
                if (next is not null)
                {
                    _controllerSessionId = next.SessionId;
                    next.IsController = true;
                }
            }

            await BroadcastEventAsync(RpcEvents.ControlLeaseChanged, BuildLeaseState()).ConfigureAwait(false);
            await BroadcastEventAsync(RpcEvents.PeerList, BuildPeerList()).ConfigureAwait(false);
        }
    }

    private void OnAgentVideoFrame(int wireId, byte[] packet)
    {
        ClientSession? session;
        lock (_gate)
        {
            _byWireId.TryGetValue(wireId, out session);
        }

        if (session is not null && session.Has(Permissions.View))
        {
            _ = session.SendVideoFrameAsync(packet);
        }
    }

    private void OnAgentAudioFrame(int wireId, byte[] packet)
    {
        ClientSession? session;
        lock (_gate)
        {
            _byWireId.TryGetValue(wireId, out session);
        }

        if (session is not null && session.Has(Permissions.AudioListen))
        {
            _ = session.SendAudioAsync(packet);
        }
    }

    private void OnAgentEvent(string name, JsonElement? payload)
    {
        if (name == AgentEvents.ScreenInfoChanged && payload is { ValueKind: JsonValueKind.Object })
        {
            var info = payload.Value.Deserialize<ScreenInfoDto>(RcJson.Options);
            if (info is not null)
            {
                _ = BroadcastEventAsync("video.screenChanged", info);
            }
        }
        else if (name == AgentEvents.Fatal)
        {
            Log.Error($"Агент сообщил о критической ошибке: {payload}", nameof(ServerHost));
        }
    }

    private void OnAgentDisconnected()
    {
        Log.Warn("Связь с агентом потеряна: картинка и ввод недоступны до перезапуска агента.", nameof(ServerHost));
        _ = BroadcastEventAsync(RpcEvents.Notification, new NotificationDto
        {
            Level = "warning",
            Text = "Агент на удалённом компьютере недоступен. Ожидается перезапуск…",
        });
    }

    // ---------------------------------------------------------------- сообщения от клиента

    private async Task HandleMessageAsync(ClientSession session, RcMessage message)
    {
        switch (message.Type)
        {
            case MessageType.InputEvent:
            {
                session.AccountReceivedBytes(message.Payload.Length);
                if (!session.Has(Permissions.Control))
                {
                    return;
                }

                if (!session.IsController)
                {
                    // Управление разрешено только текущему управляющему сеансу.
                    return;
                }

                await _agent.Link.SendInputAsync(session.WireId, message.Payload, session.Token)
                    .ConfigureAwait(false);
                break;
            }

            case MessageType.AudioFrame:
            {
                session.AccountReceivedBytes(message.Payload.Length);
                if (!session.Has(Permissions.AudioTalk) || !session.Audio.ClientMicrophoneToServer)
                {
                    return;
                }

                await _agent.Link.SendAudioAsync(session.WireId, message.Payload, session.Token)
                    .ConfigureAwait(false);
                break;
            }

            case MessageType.UpdatePackage:
            {
                session.AccountReceivedBytes(message.Payload.Length);
                await HandleUpdateAsync(session, message.Payload).ConfigureAwait(false);
                break;
            }
        }
    }

    /// <summary>
    /// Приём пакета обновления от клиента: проверка прав, версии и контрольных сумм,
    /// затем запуск подмены файлов отдельным процессом.
    /// </summary>
    private async Task HandleUpdateAsync(ClientSession session, byte[] payload)
    {
        if (!session.Has(Permissions.Update))
        {
            Log.Warn($"{session.ClientName}: попытка обновления без права Update.", nameof(ServerHost));
            await NotifyAsync(session, "warning", "Недостаточно прав для обновления сервера.").ConfigureAwait(false);
            return;
        }

        if (!_state.Config.AllowUpdates)
        {
            await NotifyAsync(session, "warning", "Приём обновлений отключён в настройках сервера.").ConfigureAwait(false);
            return;
        }

        if (!Update.UpdateApplier.TryStage(payload, Version, out var staged, out var error))
        {
            Log.Warn($"{session.ClientName}: обновление отклонено — {error}", nameof(ServerHost));
            await NotifyAsync(session, "error", "Обновление отклонено: " + error).ConfigureAwait(false);
            return;
        }

        var target = Path.GetFullPath(AppContext.BaseDirectory);
        if (!Update.UpdateApplier.TryStartDetached(staged!, target, Environment.ProcessId, out var startError))
        {
            await NotifyAsync(session, "error", "Не удалось запустить обновление: " + startError).ConfigureAwait(false);
            return;
        }

        var message = $"Пакет {staged!.Manifest.Version} принят и проверен. " +
                      "Сервер перезапустится через несколько секунд — подключитесь заново.";
        Log.Info(message, nameof(ServerHost));
        await NotifyAsync(session, "warning", message).ConfigureAwait(false);

        // Если этот сервер зарегистрирован как служба, остановит её применяющий процесс
        // через SCM. В портативном режиме службы нет — завершаемся сами, чтобы обновление
        // не ждало нас впустую.
        _ = Task.Run(async () =>
        {
            await Task.Delay(2000).ConfigureAwait(false);
            if (Update.UpdateApplier.FindServiceForDirectory(AppContext.BaseDirectory) is null)
            {
                _cts.Cancel();
            }
        });
    }

    private Task NotifyAsync(ClientSession session, string level, string text)
        => session.SendEventAsync(RpcEvents.Notification, new NotificationDto { Level = level, Text = text });

    // ---------------------------------------------------------------- RPC от клиента

    private async Task<object?> HandleRequestAsync(ClientSession session, string method, JsonElement? payload)
    {
        switch (method)
        {
            case RpcMethods.ServerInfo:
                return new
                {
                    serverName = _state.Config.ServerName,
                    version = Version,
                    port = _state.Config.Port,
                    os = Environment.OSVersion.VersionString,
                    agent = new { connected = _agent.Link.IsConnected, sessionId = _agent.Link.AgentSessionId },
                    uptime = (long)(DateTime.UtcNow - _startedUtc).TotalSeconds,
                };

            case RpcMethods.SessionGetInfo:
                return BuildSessionInfo(session);

            case RpcMethods.StatsGet:
                return BuildStats();

            case RpcMethods.VideoGetScreenInfo:
                return await GetAgentScreenInfoAsync().ConfigureAwait(false);

            case RpcMethods.VideoSetQuality:
            {
                var request = JsonPayload.As<SetQualityRequest>(payload) ?? new SetQualityRequest();
                session.Quality = request.Apply(session.Quality);
                await _agent.Link.CallAsync(AgentMethods.SetQuality, new AgentSessionQualityDto
                {
                    SessionId = session.WireId,
                    Quality = session.Quality,
                }, TimeSpan.FromSeconds(8), session.Token).ConfigureAwait(false);

                Log.Info($"Сеанс «{session.ClientName}»: качество {session.Quality.Preset} " +
                         $"(JPEG {session.Quality.JpegQuality}, {session.Quality.MaxFps} fps, " +
                         $"{session.Quality.Scale:P0})", nameof(ServerHost));
                return new { quality = session.Quality };
            }

            case RpcMethods.VideoRequestKeyframe:
                await _agent.Link.CallAsync(AgentMethods.RequestKeyFrame,
                    new { sessionId = session.WireId }, TimeSpan.FromSeconds(5), session.Token).ConfigureAwait(false);
                return new { ok = true };

            case RpcMethods.VideoSetMonitor:
            {
                var request = JsonPayload.As<MonitorSelectionDto>(payload) ?? new MonitorSelectionDto();
                var result = await _agent.Link.CallAsync<AgentSessionOpenResult>(AgentMethods.SetMonitorSelection,
                    request, TimeSpan.FromSeconds(8), session.Token).ConfigureAwait(false);
                return new { ok = true, screen = result?.Screen };
            }

            case RpcMethods.ClipboardGetText:
                Require(session, Permissions.Clipboard, "буфер обмена");
                return await _agent.Link.CallAsync<object?>(AgentMethods.ClipboardGetText, null, TimeSpan.FromSeconds(8),
                    session.Token).ConfigureAwait(false);

            case RpcMethods.ClipboardSetText:
                Require(session, Permissions.Clipboard, "буфер обмена");
                return await _agent.Link.CallAsync<object?>(AgentMethods.ClipboardSetText, payload, TimeSpan.FromSeconds(8),
                    session.Token).ConfigureAwait(false);

            case RpcMethods.SessionLockWorkstation:
                Require(session, Permissions.Control, "блокировка рабочей станции");
                return await _agent.Link.CallAsync<object?>(AgentMethods.LockWorkstation, null, TimeSpan.FromSeconds(8),
                    session.Token).ConfigureAwait(false);

            case RpcMethods.SessionSendSas:
                Require(session, Permissions.SendSas, "отправка Ctrl+Alt+Del");
                return SendSas(session);

            case RpcMethods.SessionLogoff:
            {
                Require(session, Permissions.Power, "завершение сеанса");
                var sessionId = _agent.Link.AgentSessionId;
                if (sessionId < 0)
                {
                    throw new RpcException(method, "интерактивный сеанс не найден");
                }

                Log.Warn($"Сеанс «{session.ClientName}» инициировал завершение сеанса Windows {sessionId}.",
                    nameof(ServerHost));
                return new { ok = SessionHelper.Logoff(sessionId) };
            }

            case RpcMethods.SessionReboot:
            case RpcMethods.SessionShutdown:
            {
                Require(session, Permissions.Power, "управление питанием");
                var reboot = method == RpcMethods.SessionReboot;
                PrivilegeHelper.TryEnable("SeShutdownPrivilege", out _);
                PrivilegeHelper.TryEnable("SeRemoteShutdownPrivilege", out _);
                var flags = (reboot ? User32.EWX_REBOOT : User32.EWX_POWEROFF) | User32.EWX_FORCEIFHUNG;
                Log.Warn($"Сеанс «{session.ClientName}» инициировал {(reboot ? "перезагрузку" : "выключение")} ПК.",
                    nameof(ServerHost));
                _ = BroadcastEventAsync(RpcEvents.SessionEnding, new { reason = reboot ? "reboot" : "shutdown" });
                var ok = User32.ExitWindowsEx(flags, 0);
                return new { ok, error = ok ? null : $"ExitWindowsEx: {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}" };
            }

            case RpcMethods.ControlRequestLease:
                return await RequestControlAsync(session).ConfigureAwait(false);

            case RpcMethods.ControlReleaseLease:
                Require(session, Permissions.Control, "управление");
                lock (_gate)
                {
                    if (session.IsController)
                    {
                        session.IsController = false;
                        _controllerSessionId = null;
                    }
                }

                await BroadcastEventAsync(RpcEvents.ControlLeaseChanged, BuildLeaseState()).ConfigureAwait(false);
                return BuildLeaseState();

            case RpcMethods.ControlGrantTo:
            {
                Require(session, Permissions.ManagePeers, "передача управления");
                var targetId = payload?.TryGetProperty("sessionId", out var property) == true
                    ? property.GetString()
                    : null;

                lock (_gate)
                {
                    if (targetId is not null && _sessions.TryGetValue(targetId, out var target) &&
                        target.Has(Permissions.Control))
                    {
                        foreach (var other in _sessions.Values)
                        {
                            other.IsController = ReferenceEquals(other, target);
                        }

                        _controllerSessionId = target.SessionId;
                    }
                }

                await BroadcastEventAsync(RpcEvents.ControlLeaseChanged, BuildLeaseState()).ConfigureAwait(false);
                return BuildLeaseState();
            }

            case RpcMethods.ControlGetState:
                return BuildLeaseState();

            case RpcMethods.DeviceEnumerate:
            {
                Require(session, Permissions.Devices, "управление устройствами");
                var devices = new DeviceController().Enumerate();
                return new { devices, state = _devices.GetState() };
            }

            case RpcMethods.DeviceGetState:
                return _devices.GetState();

            case RpcMethods.DeviceSetEnabled:
                return await SetDevicesAsync(session, payload).ConfigureAwait(false);

            case RpcMethods.AudioGetDevices:
                Require(session, Permissions.AudioListen, "звук");
                return new { devices = AudioDeviceCatalog.Enumerate() };

            case RpcMethods.AudioGetOptions:
                return session.Audio;

            case RpcMethods.AudioSetOptions:
            {
                var request = JsonPayload.As<AudioOptionsDto>(payload) ?? session.Audio;
                request.Normalize();

                if (request.ClientMicrophoneToServer)
                {
                    Require(session, Permissions.AudioTalk, "передача микрофона на сервер");
                }

                if (request.SystemAudioToClient)
                {
                    Require(session, Permissions.AudioListen, "прослушивание звука сервера");
                }

                session.Audio = request;
                var state = await _agent.Link.CallAsync<AudioStateDto>(AgentMethods.AudioOptions,
                    new AgentAudioOptionsDto { SessionId = session.WireId, Options = request },
                    TimeSpan.FromSeconds(10), session.Token).ConfigureAwait(false);

                await BroadcastEventAsync(RpcEvents.AudioStateChanged, new { sessionId = session.SessionId, state })
                    .ConfigureAwait(false);
                return state ?? new AudioStateDto();
            }

            default:
                throw new RpcException(method, "неизвестный метод");
        }
    }

    private object SendSas(ClientSession session)
    {
        // SendSAS требует SYSTEM: служба подходит лучше агента.
        var ok = DesktopAccess.TrySendSecureAttention(out var error);
        if (!ok)
        {
            try
            {
                var result = _agent.Link.CallAsync<object?>(AgentMethods.SendSas, null, TimeSpan.FromSeconds(5),
                    session.Token).GetAwaiter().GetResult();
                ok = true;
                error = string.Empty;
                Log.Info($"Ctrl+Alt+Del отправлен через агент (сеанс «{session.ClientName}»).", nameof(ServerHost));
                return new { ok, result };
            }
            catch (Exception ex)
            {
                Log.Warn($"Не удалось отправить Ctrl+Alt+Del: {error}; агент: {ex.Message}", nameof(ServerHost));
            }
        }
        else
        {
            Log.Info($"Ctrl+Alt+Del отправлен службой по запросу сеанса «{session.ClientName}».",
                nameof(ServerHost));
        }

        return new { ok, error = ok ? null : error };
    }

    private async Task<object> SetDevicesAsync(ClientSession session, JsonElement? payload)
    {
        Require(session, Permissions.Devices, "управление устройствами");

        if (!_state.Config.AllowDeviceControl)
        {
            throw new RpcException(RpcMethods.DeviceSetEnabled, "управление устройствами запрещено настройками сервера");
        }

        var command = JsonPayload.As<DeviceCommandDto>(payload)
                      ?? throw new RpcException(RpcMethods.DeviceSetEnabled, "нет параметров команды");

        if (!command.Disable)
        {
            var (success, errors, state) = _devices.Release($"запрос «{session.ClientName}»");
            return new { ok = success, errors, state };
        }

        if (_state.Config.RequireDeviceLockConfirmation && !command.Confirmed)
        {
            throw new RpcException(RpcMethods.DeviceSetEnabled,
                "требуется явное подтверждение риска отключения мыши и клавиатуры");
        }

        var autoRestore = command.AutoRestoreSeconds > 0
            ? command.AutoRestoreSeconds
            : _state.Config.DeviceAutoRestoreSeconds;

        var (lockSuccess, lockErrors, lockState) = _devices.Lock(command.Keyboards, command.Mice, command.DeviceIds,
            autoRestore, session.ClientId);

        Log.Warn($"Сеанс «{session.ClientName}» отключил устройства " +
                 $"({(command.Keyboards ? "клавиатуры" : string.Empty)}{(command.Mice ? " мыши" : string.Empty)}, " +
                 $"авто-восстановление: {(autoRestore > 0 ? autoRestore + " с" : "при завершении сеанса")}).",
            nameof(ServerHost));

        await BroadcastEventAsync(RpcEvents.Notification, new NotificationDto
        {
            Level = "warning",
            Text = $"Оператор «{session.ClientName}» отключил устройства ввода. " +
                   (autoRestore > 0 ? $"Авто-восстановление через {autoRestore} с." : "Восстановление при завершении сеанса."),
        }).ConfigureAwait(false);

        return new { ok = lockSuccess, errors = lockErrors, state = lockState };
    }

    private Task<object> RequestControlAsync(ClientSession session)
    {
        Require(session, Permissions.Control, "управление");

        string? holder;
        lock (_gate)
        {
            holder = _controllerSessionId;
            if (holder is null)
            {
                _controllerSessionId = session.SessionId;
                session.IsController = true;
            }
        }

        if (holder is null)
        {
            _ = BroadcastEventAsync(RpcEvents.ControlLeaseChanged, BuildLeaseState());
        }

        return Task.FromResult<object>(BuildLeaseState());
    }

    private object BuildLeaseState()
    {
        lock (_gate)
        {
            var controller = _controllerSessionId is not null &&
                             _sessions.TryGetValue(_controllerSessionId, out var found)
                ? found
                : null;

            return new
            {
                controllerSessionId = controller?.SessionId,
                controllerName = controller?.ClientName,
                canRequest = controller is null,
                sessions = _sessions.Values.Select(s => new
                {
                    sessionId = s.SessionId,
                    name = s.ClientName,
                    isController = s.IsController,
                    permissions = s.Permissions.ToString(),
                }).ToList(),
            };
        }
    }

    private object BuildPeerList()
    {
        lock (_gate)
        {
            return new
            {
                peers = _sessions.Values.Select(s => new
                {
                    sessionId = s.SessionId,
                    name = s.ClientName,
                    address = s.RemoteAddress,
                    isController = s.IsController,
                    connectedUtc = s.ConnectedUtc.ToString("O"),
                }).ToList(),
            };
        }
    }

    private object BuildSessionInfo(ClientSession session) => new
    {
        sessionId = session.SessionId,
        clientName = session.ClientName,
        clientId = session.ClientId,
        permissions = session.Permissions,
        isController = session.IsController,
        remoteSessionId = _agent.Link.AgentSessionId,
        interactiveUser = SessionHelper.QueryString(_agent.Link.AgentSessionId, Win32Types.WTSUserName),
        desktop = _agent.Link.AgentDesktopName,
        agentConnected = _agent.Link.IsConnected,
        agentIsSystem = _agent.Link.AgentIsSystem,
        quality = session.Quality,
        audio = session.Audio,
        devices = SafeDeviceState(),
    };

    private ServerStatsDto BuildStats()
    {
        var stats = new ServerStatsDto
        {
            AgentConnected = _agent.Link.IsConnected,
            AgentSessionId = _agent.Link.AgentSessionId,
            AgentState = _agent.Link.IsConnected
                ? $"{(_agent.Link.AgentIsSystem ? "SYSTEM" : _agent.Link.AgentUserName)} @ «{_agent.Link.AgentDesktopName}»"
                : "не подключён",
            DevicesLocked = _devices.State.Active,
            UptimeSeconds = (long)(DateTime.UtcNow - _startedUtc).TotalSeconds,
            ControllerSessionId = _controllerSessionId,
            DiscoveryPort = _discovery is { IsRunning: true } ? _discovery.Port : 0,
            DiscoveryRequests = _discovery?.RequestsHandled ?? 0,
            DiscoveryResponses = _discovery?.ResponsesSent ?? 0,
            DiscoveryRejected = _discovery?.RejectedDatagrams ?? 0,
        };

        lock (_gate)
        {
            stats.Sessions = _sessions.Values.Select(s => s.ToStatistics()).ToList();
        }

        return stats;
    }

    private DeviceStateDto SafeDeviceState()
    {
        try
        {
            return _devices.GetState();
        }
        catch (Exception ex)
        {
            Log.Debug($"Состояние устройств: {ex.Message}", nameof(ServerHost));
            return new DeviceStateDto();
        }
    }

    private async Task<ScreenInfoDto?> GetAgentScreenInfoAsync()
    {
        try
        {
            return await _agent.Link.CallAsync<ScreenInfoDto>(AgentMethods.ScreenInfo, null,
                TimeSpan.FromSeconds(8), _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug($"Сведения об экране: {ex.Message}", nameof(ServerHost));
            return null;
        }
    }

    private static void Require(ClientSession session, Permissions permission, string what)
    {
        if (!session.Has(permission))
        {
            throw new RpcException("permission", $"нет прав на {what} ({permission})");
        }
    }

    private async Task BroadcastEventAsync(string name, object? payload)
    {
        List<ClientSession> sessions;
        lock (_gate)
        {
            sessions = _sessions.Values.ToList();
        }

        foreach (var session in sessions)
        {
            await session.SendEventAsync(name, payload).ConfigureAwait(false);
        }
    }

    public static string Version =>
        typeof(ServerHost).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}

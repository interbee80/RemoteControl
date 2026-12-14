using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using RemoteControl.Client.Controls;
using RemoteControl.Client.Models;
using RemoteControl.Client.Services;
using RemoteControl.Client.Views;
using RemoteControl.Core.Audio;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Input;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Security;
using RemoteControl.Core.Util;
using RemoteControl.Core.Video;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Client.ViewModels;

/// <summary>Один открытый сеанс удалённого управления (вкладка).</summary>
public sealed class RemoteSessionViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly SessionStore _store;
    private readonly VideoAssembler _assembler = new();
    private readonly InputBatcher _batcher = new();
    private readonly Queue<string> _logLines = new();
    private readonly object _frameLock = new();

    private RcClientSession? _session;
    private AudioRelay? _audio;
    private CancellationTokenSource? _sessionCts;
    private Task? _inputLoop;
    private Task? _statsLoop;
    private DispatcherTimer? _qualityDebounce;

    private bool _frameScheduled;
    private long _bytesReceived;
    private long _framesReceived;
    private DateTime _statsPeriodStart = DateTime.UtcNow;
    private string _statusText = "Не подключено";
    private string _notificationText = string.Empty;
    private bool _isConnected;
    private bool _isConnecting;
    private string? _errorText;
    private double _fps;
    private double _kbps;
    private int _latencyMs;
    private bool _isController;

    /// <summary>О том, что ввод не отправляется, сообщаем один раз, а не на каждое событие.</summary>
    private bool _inputBlockedNotified;

    /// <summary>Права, выданные сервером при подключении.</summary>
    private Permissions _permissions;

    private string _selectedPreset = QualityPresets.Balanced;
    private int _jpegQuality = 70;
    private int _maxFps = 20;
    private double _scale = 1.0;
    private bool _systemAudio;
    private bool _microphoneToServer;
    private int _playbackVolume = 80;
    private string _desktopInfo = "—";
    private string _screenInfo = "—";

    public RemoteSessionViewModel(SessionProfileViewModel profile, SessionStore store, Dispatcher dispatcher)
    {
        Profile = profile;
        _store = store;
        _dispatcher = dispatcher;

        _selectedPreset = profile.Model.QualityPreset;
        _jpegQuality = profile.Model.JpegQuality;
        _maxFps = profile.Model.MaxFps;
        _scale = profile.Model.Scale;
        _systemAudio = profile.Model.EnableSystemAudio;
        _microphoneToServer = profile.Model.EnableMicrophoneToServer;
        _playbackVolume = profile.Model.PlaybackVolume;

        ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => !IsConnected && !IsConnecting);
        DisconnectCommand = new AsyncRelayCommand(DisconnectAsync, () => IsConnected || IsConnecting);
        ReconnectCommand = new AsyncRelayCommand(ReconnectAsync, () => !IsConnecting);
        CtrlAltDelCommand = new AsyncRelayCommand(SendCtrlAltDelAsync, () => IsConnected);
        LockWorkstationCommand = new AsyncRelayCommand(LockWorkstationAsync, () => IsConnected);
        RequestControlCommand = new AsyncRelayCommand(RequestControlAsync, () => IsConnected && !IsController);
        ScreenshotCommand = new RelayCommand(SaveScreenshot, () => IsConnected && _assembler.Width > 0);
        RequestKeyFrameCommand = new AsyncRelayCommand(RequestKeyFrameAsync, () => IsConnected);
        RefreshStatsCommand = new AsyncRelayCommand(UpdateStatsAsync, () => IsConnected);
        UpdateServerCommand = new AsyncRelayCommand(SendServerUpdateAsync, () => IsConnected && CanUpdateServer);
    }

    public SessionProfileViewModel Profile { get; }

    public SessionProfile Model => Profile.Model;

    public string Title => Profile.Name;

    public string Address => Profile.Model.Address;

    public VideoAssembler Assembler => _assembler;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string NotificationText
    {
        get => _notificationText;
        private set => SetProperty(ref _notificationText, value);
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                RaiseCommandStates();
                OnPropertyChanged(nameof(ConnectionStateText));
            }
        }
    }

    public bool IsConnecting
    {
        get => _isConnecting;
        private set
        {
            if (SetProperty(ref _isConnecting, value))
            {
                RaiseCommandStates();
                OnPropertyChanged(nameof(ConnectionStateText));
            }
        }
    }

    public string ConnectionStateText => IsConnected ? "Подключено" : IsConnecting ? "Подключение…" : "Отключено";

    public string? ErrorText
    {
        get => _errorText;
        private set => SetProperty(ref _errorText, value);
    }

    public double Fps
    {
        get => _fps;
        private set => SetProperty(ref _fps, value);
    }

    public double Kbps
    {
        get => _kbps;
        private set => SetProperty(ref _kbps, value);
    }

    public int LatencyMs
    {
        get => _latencyMs;
        private set => SetProperty(ref _latencyMs, value);
    }

    public bool IsController
    {
        get => _isController;
        private set
        {
            if (SetProperty(ref _isController, value))
            {
                RaiseCommandStates();
                OnPropertyChanged(nameof(ControlStateText));
            }
        }
    }

    public string ControlStateText => IsController ? "Управление: вы" : "Только просмотр (управляет другой оператор)";

    /// <summary>Сервер разрешил обновление этому сеансу.</summary>
    public bool CanUpdateServer => (_permissions & Permissions.Update) == Permissions.Update;

    /// <summary>
    /// Перехват системных комбинаций клавиатуры. Хранится в настройках клиента, чтобы
    /// состояние переключателя переживало перезапуск.
    /// </summary>
    public bool CaptureSystemKeys
    {
        get => _store.Settings.CaptureSystemKeys;
        set
        {
            if (_store.Settings.CaptureSystemKeys == value)
            {
                return;
            }

            _store.Settings.CaptureSystemKeys = value;
            _store.Save();
            OnPropertyChanged();
        }
    }

    public string DesktopInfo
    {
        get => _desktopInfo;
        private set => SetProperty(ref _desktopInfo, value);
    }

    public string ScreenInfo
    {
        get => _screenInfo;
        private set => SetProperty(ref _screenInfo, value);
    }

    public string SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (!SetProperty(ref _selectedPreset, value))
            {
                return;
            }

            ApplyPreset(value);
            ScheduleQualityUpdate();
        }
    }

    public int JpegQuality
    {
        get => _jpegQuality;
        set
        {
            if (SetProperty(ref _jpegQuality, value))
            {
                _selectedPreset = QualityPresets.Custom;
                OnPropertyChanged(nameof(SelectedPreset));
                ScheduleQualityUpdate();
            }
        }
    }

    public int MaxFps
    {
        get => _maxFps;
        set
        {
            if (SetProperty(ref _maxFps, value))
            {
                _selectedPreset = QualityPresets.Custom;
                OnPropertyChanged(nameof(SelectedPreset));
                ScheduleQualityUpdate();
            }
        }
    }

    public double Scale
    {
        get => _scale;
        set
        {
            if (SetProperty(ref _scale, value))
            {
                _selectedPreset = QualityPresets.Custom;
                OnPropertyChanged(nameof(SelectedPreset));
                ScheduleQualityUpdate();
            }
        }
    }

    public bool SystemAudio
    {
        get => _systemAudio;
        set
        {
            if (SetProperty(ref _systemAudio, value))
            {
                _ = ApplyAudioOptionsAsync();
            }
        }
    }

    public bool MicrophoneToServer
    {
        get => _microphoneToServer;
        set
        {
            if (SetProperty(ref _microphoneToServer, value))
            {
                _ = ApplyAudioOptionsAsync();
            }
        }
    }

    public int PlaybackVolume
    {
        get => _playbackVolume;
        set
        {
            if (SetProperty(ref _playbackVolume, value))
            {
                if (_audio is not null)
                {
                    var options = _audio.Options;
                    options.ClientPlaybackVolume = value;
                    _audio.ApplyOptions(options);
                }
            }
        }
    }

    public ObservableCollection<string> LogLines { get; } = [];

    public AsyncRelayCommand ConnectCommand { get; }
    public AsyncRelayCommand DisconnectCommand { get; }
    public AsyncRelayCommand ReconnectCommand { get; }
    public AsyncRelayCommand CtrlAltDelCommand { get; }
    public AsyncRelayCommand LockWorkstationCommand { get; }
    public AsyncRelayCommand RequestControlCommand { get; }
    public RelayCommand ScreenshotCommand { get; }
    public AsyncRelayCommand RequestKeyFrameCommand { get; }
    public AsyncRelayCommand RefreshStatsCommand { get; }

    /// <summary>Отправка пакета обновления сервера (нужно право Update).</summary>
    public AsyncRelayCommand UpdateServerCommand { get; }

    public IReadOnlyList<QualityPresetItem> Presets { get; } = QualityPresetItem.All;

    /// <summary>Кадр обновлён (вызывается в потоке UI).</summary>
    public event Action? FrameUpdated;

    public event Action? Closed;

    // ---------------------------------------------------------------- подключение

    public async Task ConnectAsync()
    {
        if (IsConnecting || IsConnected)
        {
            return;
        }

        ErrorText = null;
        IsConnecting = true;
        StatusText = "Подключение…";
        AddLog($"Подключение к {Address}…");

        try
        {
            if (!Model.AllowSelfConnection && IsSelfTarget(Model.Host))
            {
                throw new InvalidOperationException(
                    $"Клиент и сервер — один и тот же компьютер ({Model.Host}). Подключение к самому " +
                    "себе запрещено: это управление машиной через неё же. Укажите адрес другого ПК.");
            }

            var request = BuildConnectRequest();
            _sessionCts?.Dispose();
            _sessionCts = new CancellationTokenSource();

            var session = new RcClientSession();
            session.VideoFrameReceived += OnVideoFrame;
            session.AudioFrameReceived += OnAudioFrame;
            session.ServerEventReceived += OnServerEvent;
            session.Closed += OnSessionClosed;

            _session = session;
            var hello = await session.ConnectAsync(request, _sessionCts.Token).ConfigureAwait(true);

            IsConnected = true;
            IsConnecting = false;
            var tlsProtocol = session.Connection?.Channel.BaseStream is System.Net.Security.SslStream sslStream
                ? sslStream.SslProtocol.ToString()
                : "TLS";
            StatusText = $"Подключено к «{hello.ServerName}» ({tlsProtocol})";

            _permissions = hello.Permissions;
            OnPropertyChanged(nameof(CanUpdateServer));

            var windowSessionId = hello.SessionId;
            IsController = hello.ControllerClientId is null || hello.ControllerClientId == windowSessionId;
            if (!IsController)
            {
                RequestControlCommand.RaiseCanExecuteChanged();
            }

            DesktopInfo = hello.ConsoleUser is null
                ? $"сеанс {hello.RemoteSessionId}"
                : $"{hello.ConsoleUser} @ сеанс {hello.RemoteSessionId}";
            _userSessionId = windowSessionId;

            if (hello.Screen is not null)
            {
                ScreenInfo = $"{hello.Screen.VirtualWidth}×{hello.Screen.VirtualHeight} · " +
                             $"мониторов {hello.Screen.Monitors.Count} · «{hello.Screen.DesktopName}»";
                if (hello.Screen.IsSecureDesktop)
                {
                    AddLog("Активен защищённый рабочий стол (вход в систему / UAC).");
                }
            }
            if (hello.Quality is not null)
            {
                ApplyQualityFromServer(hello.Quality);
            }

            Model.ConnectCount++;
            Model.LastConnectedUtc = DateTime.UtcNow.ToString("O");
            Model.LastError = null;
            _store.Save();

            _inputLoop = Task.Run(() => InputLoopAsync(_sessionCts.Token));
            _statsLoop = Task.Run(() => StatsLoopAsync(_sessionCts.Token));

            await StartAudioAsync().ConfigureAwait(true);
            AddLog("Сеанс установлен.");
            StatusText = "Подключено";
        }
        catch (Exception ex)
        {
            IsConnecting = false;
            IsConnected = false;
            ErrorText = ex.Message;
            StatusText = "Ошибка подключения";
            Model.LastError = ex.Message;
            _store.Save();
            AddLog("Ошибка: " + ex.Message);
            Log.Warn($"Не удалось подключиться к {Address}: {ex.Message}", nameof(RemoteSessionViewModel));

            if (_session is not null)
            {
                await _session.DisposeAsync().ConfigureAwait(true);
                _session = null;
            }
        }
        finally
        {
            RaiseCommandStates();
        }
    }

    /// <summary>
    /// Собрать запрос подключения по выбранному способу входа. Никаких сертификатов:
    /// пароль сервера или учётной записи спрашивается один раз и запоминается через DPAPI,
    /// файл-ключ — просто байты файла, который выдал администратор сервера.
    /// </summary>
    private ConnectRequest BuildConnectRequest()
    {
        var mode = string.IsNullOrWhiteSpace(Model.AuthMode) ? AuthModes.ServerPassword : Model.AuthMode;
        var password = SessionStore.Unprotect(Model.ProtectedPassword);

        ConnectRequest Build(string authMode, string? user, string? secret, byte[]? keyBytes = null) => new()
        {
            Host = Model.Host,
            Port = Model.Port,
            ClientName = Environment.MachineName,
            AuthMode = authMode,
            UserName = user,
            Password = secret,
            KeyFileBytes = keyBytes,
            WantSystemAudio = SystemAudio,
            WantMicrophone = MicrophoneToServer,
            Quality = BuildQuality(),
        };

        switch (mode)
        {
            case AuthModes.KeyFile:
            {
                if (string.IsNullOrWhiteSpace(Model.KeyFilePath))
                {
                    throw new InvalidOperationException(
                        "Для входа по файлу-ключу укажите файл в свойствах сеанса «" + Profile.Name + "».");
                }

                if (!File.Exists(Model.KeyFilePath))
                {
                    throw new InvalidOperationException($"Файл-ключ не найден: {Model.KeyFilePath}");
                }

                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(Model.KeyFilePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException($"Не удалось прочитать файл-ключ: {ex.Message}", ex);
                }

                return Build(AuthModes.KeyFile, null, null, bytes);
            }

            case AuthModes.WindowsAccount:
            {
                var user = string.IsNullOrWhiteSpace(Model.UserName) ? Environment.UserName : Model.UserName!.Trim();
                if (string.IsNullOrEmpty(password))
                {
                    password = PasswordPromptWindow.Ask("Учётная запись ПК",
                        $"Учётная запись Windows на сервере «{Profile.Name}» (логин {user}):");
                    if (password is null)
                    {
                        throw new InvalidOperationException("Подключение отменено: пароль не введён.");
                    }

                    RememberPassword(password);
                }

                return Build(AuthModes.WindowsAccount, user, password);
            }

            default:
            {
                if (string.IsNullOrEmpty(password))
                {
                    password = PasswordPromptWindow.Ask("Пароль сервера",
                        $"Пароль сервера «{Profile.Name}» (задан при установке):");
                    if (password is null)
                    {
                        throw new InvalidOperationException("Подключение отменено: пароль не введён.");
                    }

                    RememberPassword(password);
                }

                return Build(AuthModes.ServerPassword, null, password);
            }
        }
    }

    private void RememberPassword(string password)
    {
        Model.ProtectedPassword = SessionStore.Protect(password);
        _store.Save();
    }

    /// <summary>
    /// Указывает ли адрес на этот же компьютер. Ловим loopback, имя своей машины и все
    /// её сетевые адреса: подключение клиента к собственному серверу бессмысленно
    /// (картинка сама себя, ввод сам в себя) и раньше приводило к эху.
    /// </summary>
    public static bool IsSelfTarget(string? host)
    {
        var target = (host ?? string.Empty).Trim();
        if (target.Length == 0)
        {
            return false;
        }

        if (target.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            target.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ||
            target is "0.0.0.0" or "::" or "::1")
        {
            return true;
        }

        if (System.Net.IPAddress.TryParse(target, out var parsed))
        {
            return System.Net.IPAddress.IsLoopback(parsed) || IsLocalAddress(parsed);
        }

        // Имя узла: разрешаем и сравниваем с локальными адресами.
        try
        {
            foreach (var address in System.Net.Dns.GetHostAddresses(target))
            {
                if (System.Net.IPAddress.IsLoopback(address) || IsLocalAddress(address))
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"Не удалось разрешить адрес «{target}»: {ex.Message}", nameof(RemoteSessionViewModel));
        }

        return false;
    }

    private static bool IsLocalAddress(System.Net.IPAddress address)
    {
        try
        {
            foreach (var local in System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName()))
            {
                if (local.Equals(address))
                {
                    return true;
                }
            }
        }
        catch
        {
            // нет сети — считаем, что адрес не наш
        }

        return false;
    }

    private string? _userSessionId;

    public async Task DisconnectAsync()
    {
        await StopAsync().ConfigureAwait(true);
        StatusText = "Отключено пользователем";
        AddLog("Отключено.");
    }

    private async Task ReconnectAsync()
    {
        await DisconnectAsync().ConfigureAwait(true);
        await Task.Delay(400).ConfigureAwait(true);
        await ConnectAsync().ConfigureAwait(true);
    }

    private async Task StopAsync()
    {
        try
        {
            _sessionCts?.Cancel();
        }
        catch
        {
            // ignore
        }

        if (_audio is not null)
        {
            _audio.Dispose();
            _audio = null;
        }

        if (_session is not null)
        {
            _session.VideoFrameReceived -= OnVideoFrame;
            _session.AudioFrameReceived -= OnAudioFrame;
            _session.ServerEventReceived -= OnServerEvent;
            _session.Closed -= OnSessionClosed;
            await _session.DisposeAsync().ConfigureAwait(true);
            _session = null;
        }

        _inputLoop = null;
        _statsLoop = null;
        IsConnected = false;
        IsController = false;
        Fps = 0;
        Kbps = 0;
        RaiseCommandStates();
    }

    private void RaiseCommandStates()
    {
        ConnectCommand.RaiseCanExecuteChanged();
        DisconnectCommand.RaiseCanExecuteChanged();
        ReconnectCommand.RaiseCanExecuteChanged();
        CtrlAltDelCommand.RaiseCanExecuteChanged();
        LockWorkstationCommand.RaiseCanExecuteChanged();
        RequestControlCommand.RaiseCanExecuteChanged();
        ScreenshotCommand.RaiseCanExecuteChanged();
        RequestKeyFrameCommand.RaiseCanExecuteChanged();
        RefreshStatsCommand.RaiseCanExecuteChanged();
        UpdateServerCommand.RaiseCanExecuteChanged();
    }

    private void OnSessionClosed(string code, string? reason)
    {
        _dispatcher.InvokeAsync(() =>
        {
            IsConnected = false;
            IsController = false;
            StatusText = reason is null ? "Соединение закрыто" : $"Соединение закрыто: {reason}";
            AddLog($"Соединение закрыто ({code}).");
            RaiseCommandStates();
            Closed?.Invoke();
        });
    }

    // ---------------------------------------------------------------- видео

    private void OnVideoFrame(byte[] packet)
    {
        bool schedule;
        lock (_frameLock)
        {
            if (!_assembler.Apply(packet))
            {
                return;
            }

            _bytesReceived += packet.Length;
            _framesReceived++;
            schedule = !_frameScheduled;
            if (schedule)
            {
                _frameScheduled = true;
            }
        }

        if (schedule)
        {
            _dispatcher.InvokeAsync(FlushFrame, DispatcherPriority.Render);
        }
    }

    private void FlushFrame()
    {
        lock (_frameLock)
        {
            _frameScheduled = false;
        }

        FrameUpdated?.Invoke();
    }

    /// <summary>Отрисовать текущий кадр в поверхность (поток UI).</summary>
    public void RenderInto(RemoteSurface surface)
    {
        lock (_frameLock)
        {
            if (_assembler.Width <= 0 || _assembler.Height <= 0)
            {
                return;
            }

            surface.UpdateFrame(_assembler);
        }
    }

    public void SendInput(InputRecord record)
    {
        if (!IsConnected)
        {
            return;
        }

        if (!IsController)
        {
            // Раньше ввод пропадал молча, и это выглядело как «мышь не работает».
            if (!_inputBlockedNotified)
            {
                _inputBlockedNotified = true;
                NotificationText = "Управление у другого оператора — ввод не отправляется";
                AddLog("Ввод не отправляется: управление принадлежит другому оператору.");
            }

            return;
        }

        _inputBlockedNotified = false;

        // Диагностика ввода: по этим записям видно, дошёл ли ввод до отправки.
        if (Log.MinLevel <= LogLevel.Trace)
        {
            Log.Debug($"Ввод: {record.Kind} → отправляю (в очереди {_batcher.PendingCount + 1}).",
                nameof(RemoteSessionViewModel));
        }

        _batcher.Add(record);
    }

    private async Task InputLoopAsync(CancellationToken cancellationToken)
    {
        var writer = new PooledBufferWriter(4096);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var records = _batcher.Take();
                if (records.Count == 0)
                {
                    await Task.Delay(8, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                writer.Reset();
                InputPacket.Encode(writer, CollectionsMarshal.AsSpan(records));

                var session = _session;
                if (session is not null)
                {
                    try
                    {
                        await session.SendInputAsync(writer.WrittenMemory, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.Debug($"Отправка ввода: {ex.Message}", nameof(RemoteSessionViewModel));
                    }
                }

                if (records.Count < 4)
                {
                    await Task.Delay(2, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // нормальное завершение
        }
        finally
        {
            writer.Dispose();
        }
    }

    // ---------------------------------------------------------------- звук

    private async Task StartAudioAsync()
    {
        if (!SystemAudio && !MicrophoneToServer)
        {
            return;
        }

        try
        {
            _audio = new AudioRelay(new AudioOptionsDto
            {
                SystemAudioToClient = SystemAudio,
                ClientMicrophoneToServer = MicrophoneToServer,
                ClientPlaybackVolume = PlaybackVolume,
                ServerPlaybackVolume = 100,
            });

            _audio.DataReady += OnAudioDataReady;
            _audio.Error += message => _dispatcher.InvokeAsync(() => AddLog("Звук: " + message));

            if (SystemAudio)
            {
                _audio.StartPlayback();
            }

            if (MicrophoneToServer)
            {
                _audio.StartMicrophone();
            }

            await ApplyAudioOptionsAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AddLog("Звук недоступен: " + ex.Message);
            Log.Warn($"Звук: {ex.Message}", nameof(RemoteSessionViewModel));
        }
    }

    private void OnAudioDataReady(byte[] buffer, int count, AudioDirection direction)
    {
        var session = _session;
        if (session is null || direction != AudioDirection.ClientToServer)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var writer = new PooledBufferWriter(count + 64);
                try
                {
                    AudioFramePacket.Encode(writer, AudioDirection.ClientToServer, AudioCodecs.Pcm16,
                        _audio?.Format.SampleRate ?? 48000, _audio?.Format.Channels ?? 2, 0, buffer.AsSpan(0, count));
                    await session.SendAudioAsync(writer.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    writer.Dispose();
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"Отправка звука: {ex.Message}", nameof(RemoteSessionViewModel));
            }
        });
    }

    private void OnAudioFrame(byte[] packet)
    {
        _audio?.Push(packet, AudioCodecs.Pcm16);
    }

    private async Task ApplyAudioOptionsAsync()
    {
        var session = _session;
        if (session is null || !IsConnected)
        {
            return;
        }

        try
        {
            var options = new AudioOptionsDto
            {
                SystemAudioToClient = SystemAudio,
                ClientMicrophoneToServer = MicrophoneToServer,
                ClientPlaybackVolume = PlaybackVolume,
            };

            _audio ??= new AudioRelay(options);
            _audio.ApplyOptions(options);

            if (SystemAudio)
            {
                _audio.StartPlayback();
            }

            if (MicrophoneToServer)
            {
                _audio.StartMicrophone();
            }

            await session.CallAsync(RpcMethods.AudioSetOptions, options, CancellationToken.None)
                .ConfigureAwait(true);
            AddLog($"Звук: система={(SystemAudio ? "вкл" : "выкл")}, микрофон={(MicrophoneToServer ? "вкл" : "выкл")}");
        }
        catch (Exception ex)
        {
            AddLog("Не удалось настроить звук: " + ex.Message);
        }
    }

    // ---------------------------------------------------------------- качество

    public QualityProfileDto BuildQuality()
    {
        var quality = QualityProfileDto.FromPreset(SelectedPreset);
        quality.JpegQuality = JpegQuality;
        quality.MaxFps = MaxFps;
        quality.Scale = Scale;
        quality.Preset = SelectedPreset;
        quality.Normalize();
        return quality;
    }

    private void ApplyPreset(string preset)
    {
        if (preset == QualityPresets.Custom)
        {
            return;
        }

        var quality = QualityProfileDto.FromPreset(preset);
        quality.Normalize();
        _jpegQuality = quality.JpegQuality;
        _maxFps = quality.MaxFps;
        _scale = quality.Scale;
        OnPropertyChanged(nameof(JpegQuality));
        OnPropertyChanged(nameof(MaxFps));
        OnPropertyChanged(nameof(Scale));
    }

    private void ApplyQualityFromServer(QualityProfileDto quality)
    {
        _selectedPreset = quality.Preset;
        _jpegQuality = quality.JpegQuality;
        _maxFps = quality.MaxFps;
        _scale = quality.Scale;
        OnPropertyChanged(nameof(SelectedPreset));
        OnPropertyChanged(nameof(JpegQuality));
        OnPropertyChanged(nameof(MaxFps));
        OnPropertyChanged(nameof(Scale));
    }

    private void ScheduleQualityUpdate()
    {
        _qualityDebounce ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(350),
        };
        _qualityDebounce.Tick -= OnQualityDebounceTick;
        _qualityDebounce.Tick += OnQualityDebounceTick;
        _qualityDebounce.Stop();
        _qualityDebounce.Start();
    }

    private void OnQualityDebounceTick(object? sender, EventArgs e)
    {
        _qualityDebounce?.Stop();
        _ = PushQualityAsync();
    }

    private async Task PushQualityAsync()
    {
        var session = _session;
        if (session is null || !IsConnected)
        {
            return;
        }

        try
        {
            var quality = BuildQuality();
            Model.QualityPreset = quality.Preset;
            Model.JpegQuality = quality.JpegQuality;
            Model.MaxFps = quality.MaxFps;
            Model.Scale = quality.Scale;

            await session.CallAsync(RpcMethods.VideoSetQuality, quality, CancellationToken.None)
                .ConfigureAwait(true);
            AddLog($"Качество: JPEG {quality.JpegQuality}, {quality.MaxFps} fps, масштаб {quality.Scale:P0}");
        }
        catch (Exception ex)
        {
            AddLog("Не удалось изменить качество: " + ex.Message);
        }
    }

    private async Task RequestKeyFrameAsync()
    {
        if (_session is null)
        {
            return;
        }

        try
        {
            await _session.CallAsync(RpcMethods.VideoRequestKeyframe, null, CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AddLog("Опорный кадр: " + ex.Message);
        }
    }

    // ---------------------------------------------------------------- обновление сервера

    /// <summary>
    /// Отправить на сервер пакет обновления: клиент выбирает zip, сервер сам проверяет
    /// версию и контрольные суммы, после чего заменяет файлы и перезапускает службу.
    /// </summary>
    private async Task SendServerUpdateAsync()
    {
        if (_session is null || _sessionCts is null)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Пакет обновления сервера",
            Filter = "Пакет обновления (*.zip)|*.zip|Все файлы (*.*)|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        byte[] package;
        try
        {
            package = File.ReadAllBytes(dialog.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось прочитать пакет:\n\n" + ex.Message, "RemoteControl",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (!Core.Update.UpdatePackage.TryReadManifest(package, out var manifest, out var error))
        {
            MessageBox.Show("Это не пакет обновления RemoteControl:\n\n" + error, "RemoteControl",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var answer = MessageBox.Show(
            $"Отправить обновление на сервер «{Profile.Name}»?\n\n" +
            $"Новая версия: {manifest!.Version}\n" +
            $"Файлов: {manifest.Files.Count} ({manifest.TotalSize / 1024} КБ)\n" +
            $"Передача: {package.Length / 1024} КБ\n\n" +
            "Сервер проверит контрольные суммы, заменит файлы и перезапустит службу. " +
            "Соединение прервётся — подключитесь заново.",
            "RemoteControl — обновление сервера", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            AddLog($"Отправка обновления {manifest.Version} ({package.Length / 1024} КБ)…");
            await _session.SendUpdatePackageAsync(package, _sessionCts.Token).ConfigureAwait(true);
            NotificationText = "Пакет отправлен: сервер обновляется и перезапустится";
            AddLog("Пакет отправлен. Сервер проверит его и перезапустится.");
        }
        catch (Exception ex)
        {
            AddLog("Обновление не отправлено: " + ex.Message);
            MessageBox.Show("Не удалось отправить обновление:\n\n" + ex.Message, "RemoteControl",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ---------------------------------------------------------------- действия

    private async Task SendCtrlAltDelAsync()
    {
        if (_session is null)
        {
            return;
        }

        try
        {
            var result = await _session.CallAsync(RpcMethods.SessionSendSas, null, CancellationToken.None)
                .ConfigureAwait(true);
            var ok = result?.TryGetProperty("ok", out var okProperty) == true && okProperty.GetBoolean();
            AddLog(ok
                ? "Ctrl+Alt+Del отправлен на сервер."
                : "Не удалось отправить Ctrl+Alt+Del (нужны права SYSTEM на сервере).");
        }
        catch (Exception ex)
        {
            AddLog("Ctrl+Alt+Del: " + ex.Message);
        }
    }

    private async Task LockWorkstationAsync()
    {
        if (_session is null)
        {
            return;
        }

        var confirm = MessageBox.Show("Заблокировать рабочую станцию на удалённом компьютере?",
            "RemoteControl", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await _session.CallAsync(RpcMethods.SessionLockWorkstation, null, CancellationToken.None)
                .ConfigureAwait(true);
            AddLog("Рабочая станция заблокирована.");
        }
        catch (Exception ex)
        {
            AddLog("Блокировка: " + ex.Message);
        }
    }

    private async Task RequestControlAsync()
    {
        if (_session is null)
        {
            return;
        }

        try
        {
            var result = await _session.CallAsync(RpcMethods.ControlRequestLease, null, CancellationToken.None)
                .ConfigureAwait(true);
            var controllerId = result?.TryGetProperty("controllerSessionId", out var property) == true &&
                               property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;
            IsController = controllerId is not null && controllerId == _userSessionId;
            AddLog(IsController ? "Управление получено." : "Управляет другой оператор.");
        }
        catch (Exception ex)
        {
            AddLog("Запрос управления: " + ex.Message);
        }
    }

    private void SaveScreenshot()
    {
        try
        {
            using var bitmap = _assembler.ToBitmap();
            if (bitmap is null)
            {
                return;
            }

            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "RemoteControl");
            RcPaths.EnsureDirectory(directory);
            var path = Path.Combine(directory,
                $"screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            bitmap.Save(path, ImageFormat.Png);
            AddLog("Снимок сохранён: " + path);
        }
        catch (Exception ex)
        {
            AddLog("Снимок экрана: " + ex.Message);
        }
    }

    // ---------------------------------------------------------------- события сервера и статистика

    private void OnServerEvent(string name, JsonElement? payload)
    {
        _dispatcher.InvokeAsync(() =>
        {
            switch (name)
            {
                case RpcEvents.Notification:
                    var notification = payload?.Deserialize<NotificationDto>(RcJson.Options);
                    if (notification is not null)
                    {
                        NotificationText = notification.Text;
                        AddLog(notification.Text);
                    }

                    break;

                case RpcEvents.DeviceStateChanged:
                    var deviceState = payload?.Deserialize<DeviceStateDto>(RcJson.Options);
                    if (deviceState is not null)
                    {
                        AddLog(deviceState.DisabledDevices.Count == 0
                            ? "Устройства ввода на сервере в порядке."
                            : $"На сервере отключено устройств ввода: {deviceState.DisabledDevices.Count} " +
                              "(отключались не этим приложением).");
                    }

                    break;

                case RpcEvents.ControlLeaseChanged:
                    var controllerId = payload?.TryGetProperty("controllerSessionId", out var property) == true &&
                                       property.ValueKind == JsonValueKind.String
                        ? property.GetString()
                        : null;
                    IsController = controllerId is not null && controllerId == _userSessionId;
                    break;

                case "video.screenChanged":
                    var screen = payload?.Deserialize<ScreenInfoDto>(RcJson.Options);
                    if (screen is not null)
                    {
                        ScreenInfo = $"{screen.VirtualWidth}×{screen.VirtualHeight} · " +
                                     $"мониторов {screen.Monitors.Count} · «{screen.DesktopName}»";
                    }

                    break;

                case RpcEvents.AudioStateChanged:
                    var audioState = payload?.TryGetProperty("state", out var stateProperty) == true
                        ? stateProperty.Deserialize<AudioStateDto>(RcJson.Options)
                        : null;
                    if (audioState?.Error is not null)
                    {
                        AddLog("Звук сервера: " + audioState.Error);
                    }

                    break;

                case RpcEvents.SessionEnding:
                    AddLog("Сервер завершает сеанс.");
                    break;
            }
        });
    }

    private async Task StatsLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var now = DateTime.UtcNow;
            var seconds = Math.Max(0.2, (now - _statsPeriodStart).TotalSeconds);
            var bytes = Interlocked.Exchange(ref _bytesReceived, 0);
            var frames = Interlocked.Exchange(ref _framesReceived, 0);
            _statsPeriodStart = now;

            var kbps = bytes * 8 / 1000.0 / seconds;
            var fps = frames / seconds;

            if (_session is not null)
            {
                try
                {
                    var latency = await _session.MeasureLatencyAsync(cancellationToken).ConfigureAwait(false);
                    if (latency is not null)
                    {
                        _ = _dispatcher.InvokeAsync(() => LatencyMs = (int)latency.Value.TotalMilliseconds);
                    }
                }
                catch
                {
                    // измерение задержки не критично
                }
            }

            _ = _dispatcher.InvokeAsync(() =>
            {
                Fps = Math.Round(fps, 1);
                Kbps = Math.Round(kbps, 0);
            });
        }
    }

    private async Task UpdateStatsAsync()
    {
        if (_session is null)
        {
            return;
        }

        try
        {
            var stats = await _session.CallAsync<ServerStatsDto>(RpcMethods.StatsGet, null, CancellationToken.None)
                .ConfigureAwait(true);
            if (stats is not null)
            {
                AddLog($"Сервер: агент «{stats.AgentState}», сеансов {stats.Sessions.Count}, " +
                       $"работает {stats.UptimeSeconds / 60} мин.");
            }
        }
        catch (Exception ex)
        {
            AddLog("Статистика: " + ex.Message);
        }
    }

    private void AddLog(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {message}";
        Log.Info(message, $"session:{Profile.Name}");

        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.InvokeAsync(() => AddLog(message));
            return;
        }

        LogLines.Add(line);
        while (LogLines.Count > 200)
        {
            LogLines.RemoveAt(0);
        }

        NotificationText = message;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _audio?.Dispose();
        _audio = null;
        _assembler.Dispose();
    }
}

public sealed record QualityPresetItem(string Id, string Title)
{
    public static readonly IReadOnlyList<QualityPresetItem> All =
    [
        new(QualityPresets.Low, "Низкое (экономно)"),
        new(QualityPresets.Medium, "Среднее"),
        new(QualityPresets.Balanced, "Сбалансированное"),
        new(QualityPresets.High, "Высокое"),
        new(QualityPresets.Maximum, "Максимальное"),
        new(QualityPresets.Text, "Текст/документы"),
        new(QualityPresets.Lan, "Локальная сеть"),
        new(QualityPresets.Custom, "Настраиваемое"),
    ];
}

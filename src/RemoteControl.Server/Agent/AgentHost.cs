using System.Drawing;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using RemoteControl.Core.Audio;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Devices;
using RemoteControl.Core.Input;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Util;
using RemoteControl.Core.Video;
using RemoteControl.Core.Win32;
using RemoteControl.Server.AgentIpc;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Server.Agent;

/// <summary>
/// Агент — процесс, работающий в интерактивном сеансе пользователя от имени SYSTEM.
/// Именно он захватывает экран (включая защищённые рабочие столы), внедряет ввод,
/// воспроизводит и захватывает звук, работает с буфером обмена.
/// Связь со службой — через именованный канал.
/// </summary>
public sealed class AgentHost : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly int _sessionId;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<int, AgentVideoConsumer> _consumers = new();
    private readonly object _gate = new();

    private RcConnection? _connection;
    private ScreenCaptureService? _capture;
    private InputInjector? _injector;
    private int _exitCode;

    public AgentHost(string pipeName, int sessionId)
    {
        _pipeName = pipeName;
        _sessionId = sessionId;
    }

    public static async Task<int> RunAsync(string pipeName, int sessionId, CancellationToken cancellationToken)
    {
        var agent = new AgentHost(pipeName, sessionId);
        try
        {
            return await agent.RunInternalAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await agent.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<int> RunInternalAsync(CancellationToken externalToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(externalToken, _cts.Token);
        var token = linked.Token;

        Log.Info($"Агент запущен: сеанс {_sessionId}, канал «{_pipeName}», " +
                 $"пользователь {SessionHelper.GetCurrentProcessUser()}, " +
                 $"рабочий стол «{DesktopAccess.GetThreadDesktopName()}»", nameof(AgentHost));

        _injector = new InputInjector();

        // Подключаемся к каналу службы с повторами: служба могла освободить канал.
        for (var attempt = 1; attempt <= 30 && !token.IsCancellationRequested; attempt++)
        {
            try
            {
                var client = AgentPipe.CreateClient(_pipeName);
                await client.ConnectAsync(2000, token).ConfigureAwait(false);

                var channel = new MessageChannel(client);
                var connection = new RcConnection(channel, "agent")
                {
                    RequestHandler = HandleRequestAsync,
                    MessageHandler = HandleMessageAsync,
                    Closed = (_, ex) =>
                    {
                        Log.Warn($"Канал со службой закрыт: {ex?.Message ?? "нормальное завершение"}",
                            nameof(AgentHost));
                        _cts.Cancel();
                    },
                };
                connection.Start();
                _connection = connection;

                Log.Info($"Агент подключён к службе (канал «{_pipeName}»).", nameof(AgentHost));

                await connection.SendEventAsync(AgentEvents.Hello, new
                {
                    ProcessId = Environment.ProcessId,
                    SessionId = _sessionId,
                    UserName = SessionHelper.GetCurrentProcessUser(),
                    IsSystem = SessionHelper.IsSystem,
                    DesktopName = DesktopAccess.GetThreadDesktopName(),
                    CanCaptureSecureDesktop = SessionHelper.IsSystem,
                    Version = typeof(AgentHost).Assembly.GetName().Version?.ToString() ?? "1.0",
                    OsVersion = Environment.OSVersion.VersionString,
                }, token).ConfigureAwait(false);

                // Ждём, пока служба не закроет канал.
                while (!token.IsCancellationRequested && !connection.IsClosed)
                {
                    await Task.Delay(1000, token).ConfigureAwait(false);
                }

                break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Debug($"Попытка {attempt} подключения к каналу: {ex.Message}", nameof(AgentHost));
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
        }

        return _exitCode;
    }

    // ---------------------------------------------------------------- RPC от службы

    private async Task<object?> HandleRequestAsync(RcConnection connection, string method,
        System.Text.Json.JsonElement? payload)
    {
        switch (method)
        {
            case AgentMethods.Ping:
                return new { ok = true, ticks = Environment.TickCount64 };

            case AgentMethods.Info:
                return new AgentInfoDto
                {
                    ProcessId = Environment.ProcessId,
                    SessionId = _sessionId,
                    UserName = SessionHelper.GetCurrentProcessUser(),
                    IsSystem = SessionHelper.IsSystem,
                    DesktopName = DesktopAccess.GetThreadDesktopName(),
                    CanCaptureSecureDesktop = SessionHelper.IsSystem,
                    Version = typeof(AgentHost).Assembly.GetName().Version?.ToString() ?? "1.0",
                    OsVersion = Environment.OSVersion.VersionString,
                };

            case AgentMethods.ScreenInfo:
                EnsureCapture();
                return _capture!.ScreenInfo;

            case AgentMethods.SessionOpen:
            {
                var request = payload?.Deserialize<AgentSessionOpenDto>(RcJson.Options);
                if (request is null)
                {
                    throw new RpcException(method, "не переданы параметры сеанса");
                }

                EnsureCapture();
                RegisterConsumer(request.SessionId, request.Quality ?? QualityProfileDto.FromPreset(QualityPresets.Balanced));
                return new { ok = true, sessionId = request.SessionId, screen = _capture!.ScreenInfo };
            }

            case AgentMethods.SessionClose:
            {
                var sessionId = ReadSessionId(payload);
                UnregisterConsumer(sessionId);
                return new { ok = true };
            }

            case AgentMethods.SetQuality:
            {
                var request = payload?.Deserialize<AgentSessionQualityDto>(RcJson.Options);
                if (request is not null)
                {
                    lock (_gate)
                    {
                        if (_consumers.TryGetValue(request.SessionId, out var consumer))
                        {
                            request.Quality?.Normalize();
                            if (request.Quality is not null)
                            {
                                consumer.Quality = request.Quality;
                            }

                            consumer.ForceKeyFrame = true;
                        }
                    }
                }

                return new { ok = true };
            }

            case AgentMethods.RequestKeyFrame:
            {
                var sessionId = ReadSessionId(payload);
                lock (_gate)
                {
                    if (_consumers.TryGetValue(sessionId, out var consumer))
                    {
                        consumer.ForceKeyFrame = true;
                    }
                }

                return new { ok = true };
            }

            case AgentMethods.SetMonitorSelection:
            {
                var request = payload?.Deserialize<MonitorSelectionDto>(RcJson.Options);
                EnsureCapture();
                _capture!.SetMonitorSelection(request?.AllMonitors ?? true, request?.MonitorIndex ?? -1);
                return new { ok = true, screen = _capture.ScreenInfo };
            }

            case AgentMethods.SendSas:
            {
                var ok = _injector!.SendSecureAttention(out var error);
                return new { ok, error };
            }

            case AgentMethods.LockWorkstation:
            {
                var ok = User32.LockWorkStation();
                return new { ok, error = ok ? null : $"LockWorkStation: {Marshal.GetLastWin32Error()}" };
            }

            case AgentMethods.ClipboardGetText:
                return new { text = ClipboardBridge.GetText() };

            case AgentMethods.ClipboardSetText:
            {
                var request = payload?.Deserialize<ClipboardTextDto>(RcJson.Options);
                var ok = request?.Text is not null && ClipboardBridge.SetText(request.Text);
                return new { ok };
            }

            case AgentMethods.AudioOptions:
            {
                var request = payload?.Deserialize<AgentAudioOptionsDto>(RcJson.Options);
                return await ApplyAudioOptionsAsync(request).ConfigureAwait(false);
            }

            default:
                throw new RpcException(method, "неизвестный метод агента");
        }
    }

    private Task<object?> ApplyAudioOptionsAsync(AgentAudioOptionsDto? request)
    {
        if (request is null)
        {
            return Task.FromResult<object?>(new { ok = false, error = "нет параметров" });
        }

        EnsureCapture();

        lock (_gate)
        {
            if (!_consumers.TryGetValue(request.SessionId, out var consumer))
            {
                consumer = RegisterConsumer(request.SessionId,
                    request.Quality ?? QualityProfileDto.FromPreset(QualityPresets.Balanced));
            }

            var relay = consumer.Audio;
            if (request.Options is not null)
            {
                relay.ApplyOptions(request.Options);
            }

            return Task.FromResult<object?>(relay.DescribeState());
        }
    }

    // ---------------------------------------------------------------- входящие кадры

    private Task HandleMessageAsync(RcConnection connection, RcMessage message)
    {
        switch (message.Type)
        {
            case MessageType.InputEvent:
                HandleInput(message.Payload);
                break;

            case MessageType.AudioFrame:
                HandleClientAudio(message.Payload);
                break;
        }

        return Task.CompletedTask;
    }

    private void HandleInput(byte[] payload)
    {
        try
        {
            if (!AgentPipe.TryReadSessionId(payload, out var sessionId, out var body))
            {
                return;
            }

            var records = new List<InputRecord>(32);
            InputPacket.Decode(body, records);
            if (records.Count == 0)
            {
                return;
            }

            Rectangle sourceRect;
            lock (_gate)
            {
                if (!_consumers.TryGetValue(sessionId, out var consumer))
                {
                    return;
                }

                // Координаты нормализованы относительно кадра, который видит клиент.
                sourceRect = consumer.LastSourceRect;
            }

            if (sourceRect.Width <= 0 || sourceRect.Height <= 0)
            {
                var info = _capture?.ScreenInfo ?? ScreenInfoProvider.Query();
                sourceRect = ScreenInfoProvider.CaptureRectangle(info);
            }

            if (!_injector!.Inject(records, sourceRect, out var error))
            {
                Log.Debug($"Ввод не применён: {error}", nameof(AgentHost));
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Обработка ввода: {ex.Message}", nameof(AgentHost));
        }
    }

    private void HandleClientAudio(byte[] payload)
    {
        try
        {
            if (!AgentPipe.TryReadSessionId(payload, out var sessionId, out var body))
            {
                return;
            }

            AgentVideoConsumer? consumer;
            lock (_gate)
            {
                _consumers.TryGetValue(sessionId, out consumer);
            }

            consumer?.Audio.Push(body, AudioCodecs.Pcm16);
        }
        catch (Exception ex)
        {
            Log.Debug($"Воспроизведение звука клиента: {ex.Message}", nameof(AgentHost));
        }
    }

    // ---------------------------------------------------------------- видеопоток

    private void EnsureCapture()
    {
        lock (_gate)
        {
            if (_capture is not null)
            {
                return;
            }

            var info = ScreenInfoProvider.Query();
            _capture = new ScreenCaptureService(() => ScreenInfoProvider.Query(
                _capture?.ScreenInfo.CaptureAllMonitors ?? true,
                _capture?.ScreenInfo.ActiveMonitorIndex ?? -1));

            _capture.ScreenInfoChanged += changed =>
            {
                foreach (var consumer in SnapshotConsumers())
                {
                    consumer.OnScreenInfo(changed);
                }

                _ = PublishEventAsync(AgentEvents.ScreenInfoChanged, changed);
            };

            _capture.Start();
            Log.Info($"Захват экрана запущен: {info.VirtualWidth}x{info.VirtualHeight}, " +
                     $"мониторов {info.Monitors.Count}, рабочий стол «{info.DesktopName}»", nameof(AgentHost));
        }
    }

    private List<AgentVideoConsumer> SnapshotConsumers()
    {
        lock (_gate)
        {
            return _consumers.Values.ToList();
        }
    }

    private AgentVideoConsumer RegisterConsumer(int sessionId, QualityProfileDto quality)
    {
        lock (_gate)
        {
            if (_consumers.TryGetValue(sessionId, out var existing))
            {
                return existing;
            }

            var consumer = new AgentVideoConsumer(sessionId, quality, this);
            _consumers[sessionId] = consumer;
            _capture!.Register(consumer);
            Log.Info($"Сеанс {sessionId}: видеопоток запущен (качество {quality.Preset}, " +
                     $"{quality.MaxFps} fps, {quality.Scale:P0} масштаб).", nameof(AgentHost));
            return consumer;
        }
    }

    private void UnregisterConsumer(int sessionId)
    {
        AgentVideoConsumer? consumer;
        lock (_gate)
        {
            if (!_consumers.Remove(sessionId, out consumer))
            {
                return;
            }
        }

        _capture?.Unregister(consumer.ConsumerId);
        consumer.Dispose();
        Log.Info($"Сеанс {sessionId}: видеопоток остановлен.", nameof(AgentHost));
    }

    private int ReadSessionId(System.Text.Json.JsonElement? payload)
        => payload?.ValueKind == System.Text.Json.JsonValueKind.Object &&
           payload.Value.TryGetProperty("sessionId", out var property)
            ? property.GetInt32()
            : 0;

    internal async Task SendVideoFrameAsync(int sessionId, ReadOnlyMemory<byte> packet)
    {
        var connection = _connection;
        if (connection is null || connection.IsClosed)
        {
            return;
        }

        try
        {
            var envelope = AgentPipe.WithSessionId(sessionId, packet.Span);
            await connection.SendRawAsync(MessageType.VideoFrame, envelope, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug($"Отправка кадра: {ex.Message}", nameof(AgentHost));
        }
    }

    internal async Task SendAudioAsync(int sessionId, AudioDirection direction, byte[] data, int count)
    {
        var connection = _connection;
        if (connection is null || connection.IsClosed)
        {
            return;
        }

        try
        {
            var writer = new PooledBufferWriter(count + 64);
            try
            {
                AudioFramePacket.Encode(writer, direction, AudioCodecs.Pcm16, 48000, 2, 0, data.AsSpan(0, count));
                var envelope = AgentPipe.WithSessionId(sessionId, writer.WrittenMemory.Span);
                await connection.SendRawAsync(MessageType.AudioFrame, envelope, _cts.Token).ConfigureAwait(false);
            }
            finally
            {
                writer.Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"Отправка звука: {ex.Message}", nameof(AgentHost));
        }
    }

    private async Task PublishEventAsync(string name, object? payload)
    {
        var connection = _connection;
        if (connection is null || connection.IsClosed)
        {
            return;
        }

        try
        {
            await connection.SendEventAsync(name, payload, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug($"Событие {name}: {ex.Message}", nameof(AgentHost));
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();

        List<AgentVideoConsumer> consumers;
        lock (_gate)
        {
            consumers = _consumers.Values.ToList();
            _consumers.Clear();
        }

        foreach (var consumer in consumers)
        {
            consumer.Dispose();
        }

        _capture?.Dispose();
        _capture = null;

        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }

        _cts.Dispose();
        Log.Info("Агент остановлен.", nameof(AgentHost));
    }

    /// <summary>Потребитель видеопотока для одного удалённого сеанса.</summary>
    private sealed class AgentVideoConsumer : IVideoConsumer, IDisposable
    {
        private readonly AgentHost _host;
        private readonly VideoFrameProducer _producer;
        private DateTime _lastFrameUtc = DateTime.MinValue;
        private int _disposed;

        public AgentVideoConsumer(int sessionId, QualityProfileDto quality, AgentHost host)
        {
            SessionId = sessionId;
            _host = host;
            _producer = new VideoFrameProducer(quality);
            Audio = new AudioRelay(new AudioOptionsDto());
            Audio.DataReady += OnAudioReady;
        }

        public int SessionId { get; }
        public string ConsumerId => "session-" + SessionId;
        public QualityProfileDto Quality
        {
            get => _producer.Quality;
            set => _producer.Quality = value;
        }

        public AudioRelay Audio { get; set; }

        public Rectangle LastSourceRect { get; private set; }

        public bool ForceKeyFrame { get; set; }

        public void OnScreenInfo(ScreenInfoDto info)
        {
            LastSourceRect = ScreenInfoProvider.CaptureRectangle(info);
        }

        public void OnFrame(FrameContext context, bool forceKeyFrame)
        {
            if (_disposed != 0)
            {
                return;
            }

            var maxFps = Math.Clamp(Quality.MaxFps, 1, 60);
            if (_lastFrameUtc != DateTime.MinValue &&
                (DateTime.UtcNow - _lastFrameUtc).TotalMilliseconds < 1000.0 / maxFps)
            {
                return;
            }

            LastSourceRect = context.SourceRect;
            var keyFrame = forceKeyFrame || ForceKeyFrame;
            ForceKeyFrame = false;

            var packet = _producer.Produce(context, keyFrame);
            if (packet is null)
            {
                return;
            }

            _lastFrameUtc = DateTime.UtcNow;
            _ = _host.SendVideoFrameAsync(SessionId, packet.Value);
        }

        private void OnAudioReady(byte[] buffer, int count, AudioDirection direction)
        {
            if (_disposed != 0)
            {
                return;
            }

            _ = _host.SendAudioAsync(SessionId, direction, buffer, count);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Audio.DataReady -= OnAudioReady;
            Audio.Dispose();
            _producer.Dispose();
        }
    }
}

public sealed class AgentSessionOpenDto
{
    public int SessionId { get; set; }
    public QualityProfileDto? Quality { get; set; }
    public AudioOptionsDto? Audio { get; set; }
}

public sealed class AgentSessionQualityDto
{
    public int SessionId { get; set; }
    public QualityProfileDto? Quality { get; set; }
}

public sealed class AgentAudioOptionsDto
{
    public int SessionId { get; set; }
    public AudioOptionsDto? Options { get; set; }
    public QualityProfileDto? Quality { get; set; }
}

public sealed class MonitorSelectionDto
{
    public bool AllMonitors { get; set; } = true;
    public int MonitorIndex { get; set; } = -1;
}

public sealed class ClipboardTextDto
{
    public string? Text { get; set; }
}

/// <summary>Буфер обмена на интерактивном рабочем столе.</summary>
internal static class ClipboardBridge
{
    public static string? GetText()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                if (!User32.OpenClipboard(IntPtr.Zero))
                {
                    Thread.Sleep(20);
                    continue;
                }

                handle = new IntPtr(1); // маркер открытого буфера
                if (!User32.IsClipboardFormatAvailable(User32.CF_UNICODETEXT))
                {
                    return null;
                }

                var data = User32.GetClipboardData(User32.CF_UNICODETEXT);
                if (data == IntPtr.Zero)
                {
                    return null;
                }

                var pointer = AdvApi32.GlobalLock(data);
                if (pointer == IntPtr.Zero)
                {
                    return null;
                }

                try
                {
                    return Marshal.PtrToStringUni(pointer);
                }
                finally
                {
                    AdvApi32.GlobalUnlock(data);
                }
            }
            catch (Exception ex)
            {
                Log.Debug($"Чтение буфера обмена: {ex.Message}", nameof(ClipboardBridge));
                return null;
            }
            finally
            {
                if (handle != IntPtr.Zero)
                {
                    User32.CloseClipboard();
                }
            }
        }

        return null;
    }

    public static bool SetText(string text)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var opened = false;
            try
            {
                if (!User32.OpenClipboard(IntPtr.Zero))
                {
                    Thread.Sleep(20);
                    continue;
                }

                opened = true;
                User32.EmptyClipboard();

                var bytes = (text.Length + 1) * 2;
                var handle = AdvApi32.GlobalAlloc(AdvApi32.GMEM_MOVEABLE, (UIntPtr)bytes);
                if (handle == IntPtr.Zero)
                {
                    return false;
                }

                var pointer = AdvApi32.GlobalLock(handle);
                if (pointer == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    var buffer = new byte[bytes];
                    System.Text.Encoding.Unicode.GetBytes(text, 0, text.Length, buffer, 0);
                    Marshal.Copy(buffer, 0, pointer, bytes);
                }
                finally
                {
                    AdvApi32.GlobalUnlock(handle);
                }

                if (User32.SetClipboardData(User32.CF_UNICODETEXT, handle) == IntPtr.Zero)
                {
                    return false;
                }

                // Владение памятью перешло к буферу обмена.
                return true;
            }
            catch (Exception ex)
            {
                Log.Debug($"Запись буфера обмена: {ex.Message}", nameof(ClipboardBridge));
                return false;
            }
            finally
            {
                if (opened)
                {
                    User32.CloseClipboard();
                }
            }
        }

        return false;
    }
}

using System.Text.Json;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Security;
using RemoteControl.Core.Transport;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Server;

/// <summary>Подключённый администратор: права, качество картинки, звук и статистика.</summary>
public sealed class ClientSession : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts;
    private int _pendingVideoFrames;
    private long _bytesSent;
    private long _bytesReceived;
    private long _videoFramesSent;
    private long _videoFramesDropped;
    private DateTime _lastFrameUtc = DateTime.MinValue;
    private double _fps;

    public ClientSession(RcIncomingConnection incoming, AuthPolicy.Result auth, int wireId, ServerConfigQuality quality,
        AudioOptionsDto audio, CancellationToken serverToken)
    {
        Connection = incoming.Connection;
        Connection.Closed = (_, _) => _cts.Cancel();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);

        SessionId = Guid.NewGuid().ToString("N")[..12];
        WireId = wireId;
        Permissions = auth.Permissions;
        ClientId = auth.ClientId;
        ClientName = auth.DisplayName;
        RemoteAddress = incoming.Describe();
        AuthMethod = auth.AuthMethod;
        ConnectedUtc = DateTime.UtcNow;
        Quality = quality.Quality;
        Audio = audio;
    }

    public string SessionId { get; }
    public int WireId { get; }
    public RcConnection Connection { get; }
    public Permissions Permissions { get; }
    public string ClientId { get; }
    public string ClientName { get; }
    public string RemoteAddress { get; }

    /// <summary>Способ входа, которым подключился клиент (для журнала и статуса).</summary>
    public string AuthMethod { get; } = string.Empty;

    public DateTime ConnectedUtc { get; }
    public QualityProfileDto Quality { get; set; }
    public AudioOptionsDto Audio { get; set; }
    public bool IsController { get; set; }
    public string? ClientVersion { get; set; }
    public string? OsVersion { get; set; }

    public bool IsClosed => Connection.IsClosed;
    public CancellationToken Token => _cts.Token;

    public bool Has(Permissions permission) => (Permissions & permission) == permission;

    public long BytesSent => Interlocked.Read(ref _bytesSent);
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);
    public long VideoFramesSent => Interlocked.Read(ref _videoFramesSent);
    public long VideoFramesDropped => Interlocked.Read(ref _videoFramesDropped);
    public double Fps => _fps;

    /// <summary>Отправка видеокадра. При перегрузке канала кадр отбрасывается (важнее отзывчивость).</summary>
    public async Task SendVideoFrameAsync(byte[] packet)
    {
        if (IsClosed)
        {
            return;
        }

        if (Interlocked.Increment(ref _pendingVideoFrames) > 3)
        {
            Interlocked.Decrement(ref _pendingVideoFrames);
            Interlocked.Increment(ref _videoFramesDropped);
            return;
        }

        try
        {
            await Connection.SendRawAsync(MessageType.VideoFrame, packet, _cts.Token).ConfigureAwait(false);
            Interlocked.Add(ref _bytesSent, packet.Length);
            Interlocked.Increment(ref _videoFramesSent);

            var now = DateTime.UtcNow;
            if (_lastFrameUtc != DateTime.MinValue)
            {
                var delta = (now - _lastFrameUtc).TotalSeconds;
                if (delta > 0)
                {
                    _fps = (_fps * 0.8) + ((1.0 / delta) * 0.2);
                }
            }

            _lastFrameUtc = now;
        }
        catch (Exception ex)
        {
            Log.Debug($"Отправка кадра клиенту {ClientName}: {ex.Message}", nameof(ClientSession));
        }
        finally
        {
            Interlocked.Decrement(ref _pendingVideoFrames);
        }
    }

    public async Task SendAudioAsync(byte[] packet)
    {
        if (IsClosed)
        {
            return;
        }

        try
        {
            await Connection.SendRawAsync(MessageType.AudioFrame, packet, _cts.Token).ConfigureAwait(false);
            Interlocked.Add(ref _bytesSent, packet.Length);
        }
        catch (Exception ex)
        {
            Log.Debug($"Отправка звука клиенту {ClientName}: {ex.Message}", nameof(ClientSession));
        }
    }

    public void AccountReceivedBytes(int count) => Interlocked.Add(ref _bytesReceived, count);

    public async Task SendEventAsync(string name, object? payload)
    {
        if (IsClosed)
        {
            return;
        }

        try
        {
            await Connection.SendEventAsync(name, payload, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Debug($"Событие {name} клиенту {ClientName}: {ex.Message}", nameof(ClientSession));
        }
    }

    public async Task CloseAsync(string code, string reason)
    {
        try
        {
            await Connection.CloseAsync(code, reason).ConfigureAwait(false);
        }
        catch
        {
            // ignore
        }
    }

    public SessionStatisticsDto ToStatistics() => new()
    {
        SessionId = SessionId,
        ClientName = ClientName,
        ClientId = ClientId,
        RemoteAddress = RemoteAddress,
        IsController = IsController,
        ViaCertificate = false,
        Quality = Quality.Preset,
        ConnectedUtc = ConnectedUtc.ToString("O"),
        BytesSent = BytesSent,
        BytesReceived = BytesReceived,
        VideoFramesSent = VideoFramesSent,
        VideoFramesDropped = VideoFramesDropped,
        Fps = Math.Round(_fps, 1),
    };

    public async ValueTask DisposeAsync()
    {
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // ignore
        }

        _cts.Dispose();
        await Connection.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>Обёртка для передачи качества в конструктор сеанса.</summary>
public readonly struct ServerConfigQuality(QualityProfileDto quality)
{
    public QualityProfileDto Quality { get; } = quality;
}

/// <summary>DTO для запроса установки качества (RPC video.setQuality).</summary>
public sealed class SetQualityRequest
{
    public string? Preset { get; set; }
    public int? JpegQuality { get; set; }
    public double? Scale { get; set; }
    public int? MaxFps { get; set; }
    public int? TileSize { get; set; }
    public bool? OnlyChangedRegions { get; set; }
    public int? FullFrameIntervalMs { get; set; }
    public bool? AdaptiveBitrate { get; set; }
    public int? TargetKbps { get; set; }
    public int? ColorBits { get; set; }
    public bool? DrawCursor { get; set; }

    public QualityProfileDto Apply(QualityProfileDto baseline)
    {
        var quality = !string.IsNullOrEmpty(Preset)
            ? QualityProfileDto.FromPreset(Preset)
            : baseline.Clone();

        if (JpegQuality.HasValue)
        {
            quality.JpegQuality = JpegQuality.Value;
        }

        if (Scale.HasValue)
        {
            quality.Scale = Scale.Value;
        }

        if (MaxFps.HasValue)
        {
            quality.MaxFps = MaxFps.Value;
        }

        if (TileSize.HasValue)
        {
            quality.TileSize = TileSize.Value;
        }

        if (OnlyChangedRegions.HasValue)
        {
            quality.OnlyChangedRegions = OnlyChangedRegions.Value;
        }

        if (FullFrameIntervalMs.HasValue)
        {
            quality.FullFrameIntervalMs = FullFrameIntervalMs.Value;
        }

        if (AdaptiveBitrate.HasValue)
        {
            quality.AdaptiveBitrate = AdaptiveBitrate.Value;
        }

        if (TargetKbps.HasValue)
        {
            quality.TargetKbps = TargetKbps.Value;
        }

        if (ColorBits.HasValue)
        {
            quality.ColorBits = ColorBits.Value;
        }

        if (DrawCursor.HasValue)
        {
            quality.DrawCursor = DrawCursor.Value;
        }

        if (!string.IsNullOrEmpty(Preset) && Preset != QualityPresets.Custom)
        {
            quality.Preset = Preset;
        }
        else if (JpegQuality.HasValue || Scale.HasValue || MaxFps.HasValue)
        {
            quality.Preset = QualityPresets.Custom;
        }

        quality.Normalize();
        return quality;
    }
}

/// <summary>Разбор необязательного JSON-объекта в типизированный запрос.</summary>
public static class JsonPayload
{
    public static T? As<T>(JsonElement? payload) where T : class
        => payload is null || payload.Value.ValueKind != JsonValueKind.Object
            ? null
            : payload.Value.Deserialize<T>(RcJson.Options);
}

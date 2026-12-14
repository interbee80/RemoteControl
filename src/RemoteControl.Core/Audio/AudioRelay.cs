using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Audio;

/// <summary>
/// Двунаправленный звуковой канал сеанса:
///   • системный звук сервера → клиент (WASAPI loopback);
///   • микрофон клиента → сервер (голос оператора на удалённой машине).
/// Один и тот же класс используется обеими сторонами.
/// </summary>
public sealed class AudioRelay : IDisposable
{
    private readonly AudioFormatInfo _format;
    private WasapiCapture? _systemCapture;
    private WasapiCapture? _microphone;
    private WasapiRender? _playback;
    private long _sendSequence;
    private int _disposed;

    public AudioRelay(AudioOptionsDto options)
    {
        Options = options.Clone();
        Options.Normalize();
        _format = AudioFormatInfo.FromOptions(Options);
    }

    public AudioOptionsDto Options { get; private set; }

    public AudioFormatInfo Format => _format;

    /// <summary>Готовый кусок PCM для отправки удалённой стороне.</summary>
    public event Action<byte[], int, AudioDirection>? DataReady;

    /// <summary>Ошибки запуска/останова устройств (для интерфейса).</summary>
    public event Action<string>? Error;

    public string? LastError { get; private set; }

    public bool SystemCaptureRunning => _systemCapture?.IsRunning == true;
    public bool MicrophoneRunning => _microphone?.IsRunning == true;
    public bool PlaybackRunning => _playback?.IsRunning == true;

    public long BytesSent { get; private set; }
    public long BytesReceived { get; private set; }

    public void ApplyOptions(AudioOptionsDto options)
    {
        options.Normalize();
        Options = options.Clone();

        if (options.SystemAudioToClient != (_systemCapture is not null))
        {
            if (options.SystemAudioToClient)
            {
                StartSystemCapture();
            }
            else
            {
                StopSystemCapture();
            }
        }

        if (options.ClientMicrophoneToServer != (_microphone is not null))
        {
            if (options.ClientMicrophoneToServer)
            {
                StartMicrophone();
            }
            else
            {
                StopMicrophone();
            }
        }

        // Звук собеседника воспроизводим тогда же, когда включён приём микрофона.
        if (options.ClientMicrophoneToServer)
        {
            StartPlayback();
        }
        else
        {
            StopPlayback();
        }

        if (_playback is not null)
        {
            _playback.Volume = options.ClientPlaybackVolume;
        }
    }

    /// <summary>Запуск захвата системного звука (сервер) или микрофона (клиент).</summary>
    public bool StartSystemCapture()
    {
        if (_systemCapture is not null)
        {
            return true;
        }

        var capture = new WasapiCapture(true, Options.RenderDeviceId, _format);
        capture.DataAvailable += (buffer, count) => Publish(buffer, count, AudioDirection.ServerToClient);
        if (!capture.Start())
        {
            ReportError("Не удалось запустить захват системного звука.");
            return false;
        }

        _systemCapture = capture;
        return true;
    }

    public void StopSystemCapture()
    {
        _systemCapture?.Dispose();
        _systemCapture = null;
    }

    public bool StartMicrophone()
    {
        if (_microphone is not null)
        {
            return true;
        }

        var capture = new WasapiCapture(false, Options.CaptureDeviceId, _format);
        capture.DataAvailable += (buffer, count) => Publish(buffer, count, AudioDirection.ClientToServer);
        if (!capture.Start())
        {
            ReportError("Не удалось запустить микрофон.");
            return false;
        }

        _microphone = capture;
        return true;
    }

    public void StopMicrophone()
    {
        _microphone?.Dispose();
        _microphone = null;
    }

    /// <summary>Включить воспроизведение присланного звука.</summary>
    public bool StartPlayback()
    {
        if (_playback is not null)
        {
            return true;
        }

        var render = new WasapiRender(Options.RenderDeviceId, _format) { Volume = Options.ClientPlaybackVolume };
        if (!render.Start())
        {
            ReportError("Не удалось запустить воспроизведение звука.");
            return false;
        }

        _playback = render;
        return true;
    }

    public void StopPlayback()
    {
        _playback?.Dispose();
        _playback = null;
    }

    /// <summary>Принять звук от удалённой стороны.</summary>
    public void Push(ReadOnlySpan<byte> payload, string codec)
    {
        if (_playback is null || payload.Length <= AudioFramePacket.HeaderBytes)
        {
            return;
        }

        if (!AudioFramePacket.TryReadHeader(payload, out _, out var packetCodec, out var rate, out var channels,
                out _, out var offset))
        {
            return;
        }

        if (!string.Equals(packetCodec, AudioCodecs.Pcm16, StringComparison.OrdinalIgnoreCase) ||
            rate != _format.SampleRate || channels != _format.Channels)
        {
            // Несовпадение форматов: принимаем только PCM16 с совпадающими параметрами.
            if (!string.Equals(codec, AudioCodecs.Pcm16, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        var data = payload[offset..];
        BytesReceived += data.Length;
        var copy = data.ToArray();
        _playback.Write(copy, copy.Length);
    }

    private void Publish(byte[] buffer, int count, AudioDirection direction)
    {
        try
        {
            BytesSent += count;
            _sendSequence++;
            DataReady?.Invoke(buffer, count, direction);
        }
        catch (Exception ex)
        {
            Log.Debug($"Отправка звука: {ex.Message}", nameof(AudioRelay));
        }
    }

    public long NextSequence() => Interlocked.Increment(ref _sendSequence);

    private void ReportError(string message)
    {
        LastError = message;
        Log.Warn(message, nameof(AudioRelay));
        try
        {
            Error?.Invoke(message);
        }
        catch
        {
            // ignore
        }
    }

    public AudioStateDto DescribeState() => new()
    {
        SystemAudioActive = SystemCaptureRunning,
        MicrophoneActive = MicrophoneRunning,
        Error = LastError,
        SampleRate = _format.SampleRate,
        Channels = _format.Channels,
        Codec = Options.Codec,
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        StopSystemCapture();
        StopMicrophone();
        StopPlayback();
    }
}

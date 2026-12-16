using System.Runtime.InteropServices;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Core.Audio;

/// <summary>
/// Захват звука через WASAPI в общем режиме. При <c>loopback = true</c> захватывается
/// системный звук устройства вывода (микширование всей системы), иначе — микрофон.
/// </summary>
public sealed class WasapiCapture : IDisposable
{
    private readonly bool _loopback;
    private readonly string? _deviceId;
    private readonly AudioFormatInfo _targetFormat;

    private Thread? _thread;
    private volatile bool _running;
    private int _disposed;
    private byte[] _scratch = new byte[64 * 1024];

    public WasapiCapture(bool loopback, string? deviceId, AudioFormatInfo targetFormat)
    {
        _loopback = loopback;
        _deviceId = deviceId;
        _targetFormat = targetFormat;
    }

    /// <summary>Данные в формате <see cref="AudioFormatInfo"/>; буфер действителен только на время вызова.</summary>
    public event Action<byte[], int>? DataAvailable;

    public string? Error { get; private set; }

    public bool IsRunning => _running;

    public long BytesCaptured { get; private set; }

    public bool Start()
    {
        if (_thread is not null)
        {
            return true;
        }

        _running = true;
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = _loopback ? "RC-AudioLoopback" : "RC-AudioMic",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
        return true;
    }

    private void Loop()
    {
        var initialized = false;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        IntPtr mixFormat = IntPtr.Zero;
        try
        {
            var hr = WasapiInterop.CoInitializeEx(IntPtr.Zero, WasapiInterop.COINIT_MULTITHREADED);
            initialized = hr >= 0 || hr == unchecked((int)WasapiInterop.RPC_E_CHANGED_MODE);

            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            IMMDevice? device = null;
            if (!string.IsNullOrEmpty(_deviceId))
            {
                if (enumerator.GetDevice(_deviceId, out device) != 0)
                {
                    device = null;
                }
            }

            if (device is null)
            {
                var flow = _loopback ? WasapiInterop.eRender : WasapiInterop.eCapture;
                if (enumerator.GetDefaultAudioEndpoint(flow, WasapiInterop.eMultimedia, out var defaultDevice) != 0)
                {
                    Error = "Не найдено звуковое устройство по умолчанию.";
                    return;
                }

                device = defaultDevice;
            }

            var iid = WasapiInterop.IID_IAudioClient;
            if (device.Activate(ref iid, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out var instance) != 0 ||
                instance is not IAudioClient audioClient)
            {
                Error = "Не удалось активировать IAudioClient.";
                return;
            }

            client = audioClient;

            var streamFlags = WasapiInterop.AUDCLNT_STREAMFLAGS_NOPERSIST |
                              WasapiInterop.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
                              WasapiInterop.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            if (_loopback)
            {
                streamFlags |= WasapiInterop.AUDCLNT_STREAMFLAGS_LOOPBACK;
            }

            var duration = 100 * WasapiInterop.RefTimesPerMillisecond;
            var formatPointer = WasapiInterop.AllocateFormat(_targetFormat);
            SourceFormat = new AudioConvert.SourceFormat(_targetFormat.SampleRate, _targetFormat.Channels,
                _targetFormat.BitsPerSample, false);
            try
            {
                hr = client.Initialize(WasapiInterop.AUDCLNT_SHAREMODE_SHARED, streamFlags, duration, 0,
                    formatPointer, IntPtr.Zero);
            }
            finally
            {
                Marshal.FreeHGlobal(formatPointer);
            }

            if (hr != 0)
            {
                // Устройство не умеет заданный формат — работаем в его собственном.
                if (client.GetMixFormat(out mixFormat) != 0 || mixFormat == IntPtr.Zero)
                {
                    Error = $"Не удалось получить формат микширования: {WasapiInterop.DescribeHResult(hr)}";
                    return;
                }

                SourceFormat = AudioConvert.ReadSourceFormat(mixFormat);
                hr = client.Initialize(WasapiInterop.AUDCLNT_SHAREMODE_SHARED, streamFlags, duration, 0, mixFormat,
                    IntPtr.Zero);
                if (hr != 0)
                {
                    Error = $"IAudioClient.Initialize: {WasapiInterop.DescribeHResult(hr)}";
                    return;
                }
            }

            var captureIid = WasapiInterop.IID_IAudioCaptureClient;
            if (client.GetService(ref captureIid, out var service) != 0 || service is not IAudioCaptureClient captureClient)
            {
                Error = "Не удалось получить IAudioCaptureClient.";
                return;
            }

            capture = captureClient;

            if (client.Start() != 0)
            {
                Error = "IAudioClient.Start не удался.";
                return;
            }

            Error = null;
            Log.Info($"Захват звука запущен ({( _loopback ? "системный" : "микрофон")}): " +
                     $"источник {SourceFormat.SampleRate} Гц/{SourceFormat.Channels} кан. → " +
                     $"{_targetFormat}", nameof(WasapiCapture));

            var phase = 0.0;
            var sourceBlock = Math.Max(1, SourceFormat.BlockAlign);

            while (_running)
            {
                if (capture.GetNextPacketSize(out var packetFrames) != 0)
                {
                    Thread.Sleep(20);
                    continue;
                }

                if (packetFrames == 0)
                {
                    Thread.Sleep(10);
                    continue;
                }

                while (packetFrames > 0 && _running)
                {
                    if (capture.GetBuffer(out var data, out var frames, out var flags, out _, out _) != 0)
                    {
                        break;
                    }

                    var bytes = (int)frames * sourceBlock;
                    if (bytes > 0)
                    {
                        var source = new byte[bytes];
                        if ((flags & WasapiInterop.AUDCLNT_BUFFERFLAGS_SILENT) != 0)
                        {
                            Array.Clear(source);
                        }
                        else
                        {
                            Marshal.Copy(data, source, 0, bytes);
                        }

                        var destinationLength = Math.Max(bytes * 4, _targetFormat.BytesForMilliseconds(50)) + 64;
                        if (_scratch.Length < destinationLength)
                        {
                            _scratch = new byte[destinationLength];
                        }

                        var converted = AudioConvert.ConvertToPcm16(source, SourceFormat, _targetFormat, ref phase,
                            _scratch, out _);
                        if (converted > 0)
                        {
                            BytesCaptured += converted;
                            try
                            {
                                DataAvailable?.Invoke(_scratch, converted);
                            }
                            catch (Exception ex)
                            {
                                Log.Debug($"Обработчик звука: {ex.Message}", nameof(WasapiCapture));
                            }
                        }
                    }

                    capture.ReleaseBuffer(frames);
                    if (capture.GetNextPacketSize(out packetFrames) != 0)
                    {
                        break;
                    }
                }
            }

            try
            {
                client.Stop();
            }
            catch
            {
                // ignore
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            Log.Warn($"Захват звука остановлен: {ex.Message}", nameof(WasapiCapture));
        }
        finally
        {
            capture = null;
            client = null;
            if (mixFormat != IntPtr.Zero)
            {
                WasapiInterop.CoTaskMemFree(mixFormat);
            }

            if (initialized)
            {
                WasapiInterop.CoUninitialize();
            }

            _running = false;
        }
    }

    /// <summary>Формат, который фактически отдаёт устройство.</summary>
    public AudioConvert.SourceFormat SourceFormat { get; private set; }

    public void Stop()
    {
        _running = false;
        try
        {
            _thread?.Join(1500);
        }
        catch
        {
            // ignore
        }

        _thread = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
    }
}

/// <summary>Воспроизведение PCM 16 бит через WASAPI в общем режиме.</summary>
public sealed class WasapiRender : IDisposable
{
    private readonly string? _deviceId;
    private readonly AudioFormatInfo _format;
    private readonly Queue<byte[]> _queue = new();
    private readonly object _gate = new();

    private Thread? _thread;
    private volatile bool _running;
    private int _disposed;
    private int _queuedBytes;
    private byte[]? _currentChunk;
    private int _currentOffset;
    private int _volume = 100;

    public WasapiRender(string? deviceId, AudioFormatInfo format)
    {
        _deviceId = deviceId;
        _format = format;
    }

    public string? Error { get; private set; }
    public bool IsRunning => _running;
    public long BytesPlayed { get; private set; }

    /// <summary>Громкость 0..100 (применяется при постановке в очередь).</summary>
    public int Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0, 100);
    }

    public int QueuedBytes
    {
        get
        {
            lock (_gate)
            {
                return _queuedBytes;
            }
        }
    }

    public bool Start()
    {
        if (_thread is not null)
        {
            return true;
        }

        _running = true;
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "RC-AudioRender",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
        return true;
    }

    /// <summary>Поставить PCM в очередь воспроизведения.</summary>
    public void Write(byte[] data, int count)
    {
        if (count <= 0)
        {
            return;
        }

        var copy = new byte[count];
        Buffer.BlockCopy(data, 0, copy, 0, count);
        if (_volume < 100)
        {
            AudioConvert.ApplyVolume(copy, _volume);
        }

        lock (_gate)
        {
            _queue.Enqueue(copy);
            _queuedBytes += count;

            // Ограничиваем задержку примерно двумя секундами.
            var limit = _format.AverageBytesPerSecond * 2;
            while (_queuedBytes > limit && _queue.Count > 1)
            {
                var dropped = _queue.Dequeue();
                _queuedBytes -= dropped.Length;
            }
        }
    }

    private void Loop()
    {
        var initialized = false;
        IAudioClient? client = null;
        try
        {
            var hr = WasapiInterop.CoInitializeEx(IntPtr.Zero, WasapiInterop.COINIT_MULTITHREADED);
            initialized = hr >= 0 || hr == unchecked((int)WasapiInterop.RPC_E_CHANGED_MODE);

            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            IMMDevice? device = null;
            if (!string.IsNullOrEmpty(_deviceId) && enumerator.GetDevice(_deviceId, out device) != 0)
            {
                device = null;
            }

            if (device is null)
            {
                if (enumerator.GetDefaultAudioEndpoint(WasapiInterop.eRender, WasapiInterop.eMultimedia,
                        out var defaultDevice) != 0)
                {
                    Error = "Не найдено устройство вывода звука.";
                    return;
                }

                device = defaultDevice;
            }

            var iid = WasapiInterop.IID_IAudioClient;
            if (device.Activate(ref iid, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out var instance) != 0 ||
                instance is not IAudioClient audioClient)
            {
                Error = "Не удалось активировать IAudioClient для вывода.";
                return;
            }

            client = audioClient;

            var flags = WasapiInterop.AUDCLNT_STREAMFLAGS_NOPERSIST |
                        WasapiInterop.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
                        WasapiInterop.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            var duration = 100 * WasapiInterop.RefTimesPerMillisecond;

            var formatPointer = WasapiInterop.AllocateFormat(_format);
            try
            {
                hr = client.Initialize(WasapiInterop.AUDCLNT_SHAREMODE_SHARED, flags, duration, 0, formatPointer,
                    IntPtr.Zero);
            }
            finally
            {
                Marshal.FreeHGlobal(formatPointer);
            }

            if (hr != 0)
            {
                if (client.GetMixFormat(out var mix) != 0 || mix == IntPtr.Zero)
                {
                    Error = $"IAudioClient.Initialize: {WasapiInterop.DescribeHResult(hr)}";
                    return;
                }

                try
                {
                    hr = client.Initialize(WasapiInterop.AUDCLNT_SHAREMODE_SHARED, flags, duration, 0, mix, IntPtr.Zero);
                }
                finally
                {
                    WasapiInterop.CoTaskMemFree(mix);
                }

                if (hr != 0)
                {
                    Error = $"IAudioClient.Initialize (mix): {WasapiInterop.DescribeHResult(hr)}";
                    return;
                }
            }

            if (client.GetBufferSize(out var bufferFrames) != 0)
            {
                Error = "Не удалось получить размер буфера воспроизведения.";
                return;
            }

            var renderIid = WasapiInterop.IID_IAudioRenderClient;
            if (client.GetService(ref renderIid, out var service) != 0 || service is not IAudioRenderClient renderClient)
            {
                Error = "Не удалось получить IAudioRenderClient.";
                return;
            }

            if (client.Start() != 0)
            {
                Error = "IAudioClient.Start (вывод) не удался.";
                return;
            }

            Error = null;
            Log.Info($"Воспроизведение звука запущено: {_format}", nameof(WasapiRender));

            var blockAlign = _format.BlockAlign;
            while (_running)
            {
                if (client.GetCurrentPadding(out var padding) != 0)
                {
                    Thread.Sleep(20);
                    continue;
                }

                var availableFrames = (long)bufferFrames - padding;
                if (availableFrames <= 0)
                {
                    Thread.Sleep(5);
                    continue;
                }

                var framesToWrite = TakeFrames((int)availableFrames, blockAlign);
                if (framesToWrite <= 0)
                {
                    Thread.Sleep(5);
                    continue;
                }

                if (renderClient.GetBuffer((uint)framesToWrite, out var destination) != 0)
                {
                    Thread.Sleep(10);
                    continue;
                }

                var written = CopyQueuedData(destination, framesToWrite * blockAlign);
                if (written < framesToWrite * blockAlign)
                {
                    // Недостаток данных добиваем тишиной, чтобы не было щелчков.
                    unsafe
                    {
                        var start = (byte*)destination + written;
                        var length = (framesToWrite * blockAlign) - written;
                        new Span<byte>(start, length).Clear();
                    }
                }

                renderClient.ReleaseBuffer((uint)framesToWrite, 0);
                BytesPlayed += framesToWrite * blockAlign;
            }

            try
            {
                client.Stop();
            }
            catch
            {
                // ignore
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            Log.Warn($"Воспроизведение звука остановлено: {ex.Message}", nameof(WasapiRender));
        }
        finally
        {
            client = null;
            if (initialized)
            {
                WasapiInterop.CoUninitialize();
            }

            _running = false;
        }
    }

    private int TakeFrames(int maxFrames, int blockAlign)
    {
        lock (_gate)
        {
            if (_currentChunk is null || _currentOffset >= _currentChunk.Length)
            {
                _currentChunk = null;
                _currentOffset = 0;
                if (_queue.Count == 0)
                {
                    return 0;
                }

                _currentChunk = _queue.Dequeue();
                _currentOffset = 0;
            }

            var availableBytes = _currentChunk.Length - _currentOffset;
            var frames = Math.Min(maxFrames, availableBytes / blockAlign);
            return Math.Max(0, frames);
        }
    }

    private unsafe int CopyQueuedData(IntPtr destination, int maxBytes)
    {
        lock (_gate)
        {
            var written = 0;
            while (written < maxBytes && _currentChunk is not null)
            {
                var available = Math.Min(maxBytes - written, _currentChunk.Length - _currentOffset);
                if (available <= 0)
                {
                    _currentChunk = _queue.Count > 0 ? _queue.Dequeue() : null;
                    _currentOffset = 0;
                    if (_currentChunk is null)
                    {
                        break;
                    }

                    continue;
                }

                Marshal.Copy(_currentChunk, _currentOffset, destination + written, available);
                _currentOffset += available;
                _queuedBytes -= available;
                written += available;

                if (_currentOffset >= _currentChunk.Length)
                {
                    _currentChunk = _queue.Count > 0 ? _queue.Dequeue() : null;
                    _currentOffset = 0;
                }
            }

            if (_queuedBytes < 0)
            {
                _queuedBytes = 0;
            }

            return written;
        }
    }

    public void Stop()
    {
        _running = false;
        try
        {
            _thread?.Join(1500);
        }
        catch
        {
            // ignore
        }

        _thread = null;
        lock (_gate)
        {
            _queue.Clear();
            _queuedBytes = 0;
            _currentChunk = null;
            _currentOffset = 0;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
    }
}

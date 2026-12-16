using System.Runtime.InteropServices;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Audio;

/// <summary>Формат звука, используемый в протоколе (PCM 16 бит).</summary>
public sealed class AudioFormatInfo
{
    public AudioFormatInfo(int sampleRate, int channels, int bitsPerSample = 16)
    {
        SampleRate = sampleRate;
        Channels = channels;
        BitsPerSample = bitsPerSample;
    }

    public int SampleRate { get; }
    public int Channels { get; }
    public int BitsPerSample { get; }
    public int BlockAlign => Channels * (BitsPerSample / 8);
    public int AverageBytesPerSecond => SampleRate * BlockAlign;

    /// <summary>Байт на кусок указанной длительности.</summary>
    public int BytesForMilliseconds(int milliseconds)
        => Math.Max(BlockAlign, AverageBytesPerSecond * milliseconds / 1000);

    public override string ToString() => $"{SampleRate} Гц, {Channels} кан., {BitsPerSample} бит";

    public static AudioFormatInfo FromOptions(Protocol.V1.AudioOptionsDto options)
        => new(options.SampleRate, options.Channels, 16);
}

/// <summary>Сырые структуры WASAPI и COM-константы.</summary>
internal static class WasapiInterop
{
    public const uint CLSCTX_ALL = 0x17;

    public const int eRender = 0;
    public const int eCapture = 1;
    public const int eAll = 2;

    public const int eConsole = 0;
    public const int eMultimedia = 1;
    public const int eCommunications = 2;

    public const int DEVICE_STATE_ACTIVE = 0x00000001;
    public const int DEVICE_STATE_DISABLED = 0x00000002;
    public const int DEVICE_STATE_NOTPRESENT = 0x00000004;
    public const int DEVICE_STATE_UNPLUGGED = 0x00000008;
    public const int DEVICE_STATEMASK_ALL = 0x0000000F;

    public const int AUDCLNT_SHAREMODE_SHARED = 0;
    public const int AUDCLNT_SHAREMODE_EXCLUSIVE = 1;

    public const int AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    public const int AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    public const int AUDCLNT_STREAMFLAGS_NOPERSIST = 0x00080000;
    public const int AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = unchecked((int)0x80000000);
    public const int AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;

    public const int AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY = 0x1;
    public const int AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    public const int AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR = 0x4;

    public const uint WAVE_FORMAT_PCM = 0x0001;
    public const uint WAVE_FORMAT_IEEE_FLOAT = 0x0003;
    public const uint WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    public const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    public const int AUDCLNT_E_SERVICE_NOT_RUNNING = unchecked((int)0x88890010);
    public const int AUDCLNT_E_UNSUPPORTED_FORMAT = unchecked((int)0x88890008);
    public const int AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED = unchecked((int)0x8889000E);

    /// <summary>20 мс в единицах REFERENCE_TIME (100 нс).</summary>
    public const long RefTimesPerMillisecond = 10_000;

    public static Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    public static Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    public static Guid IID_IAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    public struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    public struct WAVEFORMATEXTENSIBLE
    {
        public WAVEFORMATEX Format;
        public ushort wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    [DllImport("ole32.dll")]
    public static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    public static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    public static extern void CoTaskMemFree(IntPtr ptr);

    public const uint COINIT_MULTITHREADED = 0x0;
    public const uint COINIT_APARTMENTTHREADED = 0x2;
    public const uint RPC_E_CHANGED_MODE = 0x80010106;

    /// <summary>Создание WAVEFORMATEX в неуправляемой памяти (освобождать Marshal.FreeHGlobal).</summary>
    public static IntPtr AllocateFormat(AudioFormatInfo format, bool extensible = false)
    {
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEX>());
        var wave = new WAVEFORMATEX
        {
            wFormatTag = (ushort)(extensible ? WAVE_FORMAT_EXTENSIBLE : WAVE_FORMAT_PCM),
            nChannels = (ushort)format.Channels,
            nSamplesPerSec = (uint)format.SampleRate,
            wBitsPerSample = (ushort)format.BitsPerSample,
            nBlockAlign = (ushort)format.BlockAlign,
            nAvgBytesPerSec = (uint)format.AverageBytesPerSecond,
            cbSize = 0,
        };

        // Для shared mode Windows ожидает WAVEFORMATEXTENSIBLE при >2 каналов или 32 битах.
        if (extensible)
        {
            var size = Marshal.SizeOf<WAVEFORMATEXTENSIBLE>();
            Marshal.FreeHGlobal(pointer);
            pointer = Marshal.AllocHGlobal(size);
            var ext = new WAVEFORMATEXTENSIBLE
            {
                Format = wave,
                wValidBitsPerSample = (ushort)format.BitsPerSample,
                dwChannelMask = format.Channels == 1 ? 0x4u : format.Channels == 2 ? 0x3u : 0u,
                SubFormat = new Guid("00000001-0000-0010-8000-00aa00389b71"), // KSDATAFORMAT_SUBTYPE_PCM
            };
            ext.Format.wFormatTag = (ushort)WAVE_FORMAT_EXTENSIBLE;
            ext.Format.cbSize = (ushort)(size - Marshal.SizeOf<WAVEFORMATEX>());
            Marshal.StructureToPtr(ext, pointer, false);
            return pointer;
        }

        Marshal.StructureToPtr(wave, pointer, false);
        return pointer;
    }

    public static string DescribeHResult(int hr) => hr switch
    {
        AUDCLNT_E_DEVICE_INVALIDATED => "устройство отключено или сменилось",
        AUDCLNT_E_SERVICE_NOT_RUNNING => "служба аудио не запущена",
        AUDCLNT_E_UNSUPPORTED_FORMAT => "формат не поддерживается устройством",
        AUDCLNT_E_EXCLUSIVE_MODE_NOT_ALLOWED => "монопольный режим запрещён",
        _ => $"HRESULT 0x{hr:X8}",
    };
}

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal class MMDeviceEnumeratorComObject
{
}

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    [PreserveSig]
    int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);

    [PreserveSig]
    int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);

    [PreserveSig]
    int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);

    [PreserveSig]
    int RegisterEndpointNotificationCallback(IntPtr client);

    [PreserveSig]
    int UnregisterEndpointNotificationCallback(IntPtr client);
}

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceCollection
{
    [PreserveSig]
    int GetCount(out int count);

    [PreserveSig]
    int Item(int index, out IMMDevice device);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    [PreserveSig]
    int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams,
        [MarshalAs(UnmanagedType.IUnknown)] out object? instance);

    [PreserveSig]
    int OpenPropertyStore(int access, out IntPtr propertyStore);

    [PreserveSig]
    int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);

    [PreserveSig]
    int GetState(out int state);
}

[ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    [PreserveSig]
    int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity, IntPtr format,
        IntPtr audioSessionGuid);

    [PreserveSig]
    int GetBufferSize(out uint bufferFrames);

    [PreserveSig]
    int GetStreamLatency(out long latency);

    [PreserveSig]
    int GetCurrentPadding(out uint paddingFrames);

    [PreserveSig]
    int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);

    [PreserveSig]
    int GetMixFormat(out IntPtr deviceFormat);

    [PreserveSig]
    int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

    [PreserveSig]
    int Start();

    [PreserveSig]
    int Stop();

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int SetEventHandle(IntPtr eventHandle);

    [PreserveSig]
    int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object? service);
}

[ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    [PreserveSig]
    int GetBuffer(out IntPtr data, out uint framesToRead, out uint flags, out long devicePosition,
        out long qpcPosition);

    [PreserveSig]
    int ReleaseBuffer(uint framesRead);

    [PreserveSig]
    int GetNextPacketSize(out uint framesInNextPacket);
}

[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioRenderClient
{
    [PreserveSig]
    int GetBuffer(uint framesRequested, out IntPtr data);

    [PreserveSig]
    int ReleaseBuffer(uint framesWritten, uint flags);
}

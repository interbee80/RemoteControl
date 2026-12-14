using System.Buffers.Binary;
using RemoteControl.Core.Util;

#pragma warning disable CS0618 // legacy-код v1 законно ссылается на собственные типы

// === Протокол RemoteControl v1 — LEGACY (obsolete) ========================================
// Заморожен: раскладки кадров и пакетов менять нельзя, пока обмен идёт через него.
// Новый протокол — src\RemoteControl.Core\Protocol\V2, описание — docs\PROTOCOL.md.
// ==========================================================================================
namespace RemoteControl.Core.Protocol.V1;

/// <summary>Направление звукового потока.</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public enum AudioDirection : byte
{
    /// <summary>Сервер → клиент: системный звук компьютера (WASAPI loopback).</summary>
    ServerToClient = 0,

    /// <summary>Клиент → сервер: микрофон оператора, воспроизводится на сервере.</summary>
    ClientToServer = 1,
}

[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public static class AudioCodecs
{
    public const string Pcm16 = "pcm16";
    public const string ImaAdpcm = "adpcm-ima";
    public const string Off = "off";

    public static readonly string[] All = [Pcm16, ImaAdpcm, Off];
}

/// <summary>Звуковое устройство сервера.</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class AudioDeviceDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>"capture" или "render".</summary>
    public string Kind { get; set; } = "render";
    public bool IsDefault { get; set; }
    public bool IsLoopbackCapable { get; set; }
}

/// <summary>Настройки звука сеанса.</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class AudioOptionsDto
{
    public bool SystemAudioToClient { get; set; } = true;
    public bool ClientMicrophoneToServer { get; set; }
    public int SampleRate { get; set; } = 48000;
    public int Channels { get; set; } = 2;
    public int BitsPerSample { get; set; } = 16;
    public string Codec { get; set; } = AudioCodecs.Pcm16;

    /// <summary>Размер куска передачи, мс.</summary>
    public int ChunkMilliseconds { get; set; } = 20;

    /// <summary>Громкость воспроизведения на сервере (0..100).</summary>
    public int ServerPlaybackVolume { get; set; } = 100;

    /// <summary>Громкость воспроизведения на клиенте (0..100).</summary>
    public int ClientPlaybackVolume { get; set; } = 100;

    /// <summary>Выбранное устройство вывода-источника (пусто — устройство по умолчанию).</summary>
    public string? RenderDeviceId { get; set; }

    /// <summary>Выбранный микрофон клиента (пусто — по умолчанию).</summary>
    public string? CaptureDeviceId { get; set; }

    public AudioOptionsDto Clone() => (AudioOptionsDto)MemberwiseClone();

    public void Normalize()
    {
        SampleRate = SampleRate is 8000 or 16000 or 22050 or 32000 or 44100 or 48000 ? SampleRate : 48000;
        Channels = Channels is 1 or 2 ? Channels : 2;
        BitsPerSample = 16;
        ChunkMilliseconds = Math.Clamp(ChunkMilliseconds, 10, 100);
        ServerPlaybackVolume = Math.Clamp(ServerPlaybackVolume, 0, 100);
        ClientPlaybackVolume = Math.Clamp(ClientPlaybackVolume, 0, 100);
        if (Codec != AudioCodecs.Pcm16 && Codec != AudioCodecs.ImaAdpcm)
        {
            Codec = AudioCodecs.Pcm16;
        }
    }
}

/// <summary>Бинарный звуковой кадр: 16-байтовый заголовок + данные.</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public static class AudioFramePacket
{
    /// <summary>Заголовок: direction(1) codec(1) channels(1) reserved(1) sampleRate(4) reserved(4) sequence(8).</summary>
    public const int HeaderBytes = 20;

    public static void Encode(PooledBufferWriter writer, AudioDirection direction, string codec, int sampleRate,
        int channels, long sequence, ReadOnlySpan<byte> data)
    {
        writer.WriteByte((byte)direction);
        writer.WriteByte(CodecId(codec));
        writer.WriteByte((byte)channels);
        writer.WriteByte(0);
        writer.WriteInt32(sampleRate);
        writer.WriteInt32(0);
        writer.WriteInt64(sequence);
        writer.Write(data);
    }

    public static byte CodecId(string codec) => codec switch
    {
        AudioCodecs.ImaAdpcm => 1,
        _ => 0,
    };

    public static string CodecName(byte id) => id switch
    {
        1 => AudioCodecs.ImaAdpcm,
        _ => AudioCodecs.Pcm16,
    };

    public static bool TryReadHeader(ReadOnlySpan<byte> payload, out AudioDirection direction, out string codec,
        out int sampleRate, out int channels, out long sequence, out int dataOffset)
    {
        direction = AudioDirection.ServerToClient;
        codec = AudioCodecs.Pcm16;
        sampleRate = 48000;
        channels = 2;
        sequence = 0;
        dataOffset = 0;

        if (payload.Length < HeaderBytes)
        {
            return false;
        }

        direction = (AudioDirection)payload[0];
        codec = CodecName(payload[1]);
        channels = payload[2];
        sampleRate = BinaryPrimitives.ReadInt32LittleEndian(payload[4..]);
        sequence = BinaryPrimitives.ReadInt64LittleEndian(payload[12..]);
        dataOffset = HeaderBytes;
        return true;
    }
}

[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class AudioStateDto
{
    public bool SystemAudioActive { get; set; }
    public bool MicrophoneActive { get; set; }
    public string? Error { get; set; }
    public int SampleRate { get; set; }
    public int Channels { get; set; }
    public string Codec { get; set; } = AudioCodecs.Pcm16;
}

namespace RemoteControl.Core.Audio;

/// <summary>
/// Приведение захваченного звука к формату протокола (PCM 16 бит) и обратное
/// преобразование для воспроизведения. Поддерживаются источники PCM 8/16/24/32 и float32,
/// линейное ресемплирование и пересчёт каналов.
/// </summary>
public static class AudioConvert
{
    /// <summary>Описание источника в понятных полях.</summary>
    public readonly record struct SourceFormat(int SampleRate, int Channels, int BitsPerSample, bool IsFloat)
    {
        public int BlockAlign => Channels * Math.Max(1, BitsPerSample / 8);
    }

    public static SourceFormat ReadSourceFormat(IntPtr waveFormat)
    {
        if (waveFormat == IntPtr.Zero)
        {
            return new SourceFormat(48000, 2, 16, false);
        }

        var wave = System.Runtime.InteropServices.Marshal.PtrToStructure<WasapiInterop.WAVEFORMATEX>(waveFormat);
        var isFloat = wave.wFormatTag == WasapiInterop.WAVE_FORMAT_IEEE_FLOAT;
        if (wave.wFormatTag == WasapiInterop.WAVE_FORMAT_EXTENSIBLE && wave.cbSize >= 22)
        {
            var ext = System.Runtime.InteropServices.Marshal.PtrToStructure<WasapiInterop.WAVEFORMATEXTENSIBLE>(
                waveFormat);
            // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
            isFloat = ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71");
        }

        return new SourceFormat((int)wave.nSamplesPerSec, Math.Max(1, (int)wave.nChannels),
            Math.Max(8, (int)wave.wBitsPerSample), isFloat);
    }

    /// <summary>
    /// Конвертация источника в PCM16 с ресемплированием.
    /// <paramref name="phase"/> переносит дробную позицию между кусками, чтобы не было щелчков.
    /// </summary>
    public static int ConvertToPcm16(ReadOnlySpan<byte> source, SourceFormat sourceFormat, AudioFormatInfo target,
        ref double phase, Span<byte> destination, out int samplesWritten)
    {
        samplesWritten = 0;
        if (source.Length == 0)
        {
            return 0;
        }

        var sourceBlock = sourceFormat.BlockAlign;
        if (sourceBlock <= 0)
        {
            return 0;
        }

        var sourceFrames = source.Length / sourceBlock;
        if (sourceFrames == 0)
        {
            return 0;
        }

        var ratio = (double)sourceFormat.SampleRate / target.SampleRate;
        var targetFrames = (int)Math.Floor((sourceFrames - phase - 1) / ratio) + 1;
        if (targetFrames <= 0)
        {
            phase -= sourceFrames;
            return 0;
        }

        var maxFrames = destination.Length / target.BlockAlign;
        if (targetFrames > maxFrames)
        {
            targetFrames = maxFrames;
        }

        var destinationSamples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(destination);
        var written = 0;
        var position = phase;

        for (var frame = 0; frame < targetFrames; frame++)
        {
            var sourceIndex = (int)position;
            var nextIndex = Math.Min(sourceIndex + 1, sourceFrames - 1);
            var fraction = position - sourceIndex;

            for (var channel = 0; channel < target.Channels; channel++)
            {
                var sourceChannel = MapChannel(channel, sourceFormat.Channels, target.Channels);
                var first = ReadSample(source, sourceFormat, sourceIndex, sourceChannel);
                var second = ReadSample(source, sourceFormat, nextIndex, sourceChannel);
                var mixed = first + ((second - first) * (float)fraction);
                destinationSamples[written++] = ToPcm16(mixed);
            }

            position += ratio;
            if (position >= sourceFrames - 1)
            {
                break;
            }
        }

        phase = position - sourceFrames;
        if (phase < 0)
        {
            phase = 0;
        }

        samplesWritten = written;
        return written * sizeof(short);
    }

    private static int MapChannel(int targetChannel, int sourceChannels, int targetChannels)
    {
        if (sourceChannels == targetChannels)
        {
            return targetChannel;
        }

        if (sourceChannels == 1)
        {
            return 0; // моно дублируется во все каналы
        }

        if (targetChannels == 1)
        {
            return 0; // берём левый канал при сведении в моно
        }

        return Math.Min(targetChannel, sourceChannels - 1);
    }

    private static float ReadSample(ReadOnlySpan<byte> source, SourceFormat format, int frame, int channel)
    {
        var bytes = Math.Max(1, format.BitsPerSample / 8);
        var offset = (frame * format.BlockAlign) + (channel * bytes);
        if (offset + bytes > source.Length)
        {
            return 0f;
        }

        if (format.IsFloat)
        {
            return format.BitsPerSample switch
            {
                32 => System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(source[offset..]),
                >= 64 => (float)System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(source[offset..]),
                _ => 0f,
            };
        }

        return format.BitsPerSample switch
        {
            8 => (source[offset] - 128) / 128f,
            16 => System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(source[offset..]) / 32768f,
            24 => ReadInt24(source, offset) / 8388608f,
            32 => System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(source[offset..]) / 2147483648f,
            _ => 0f,
        };
    }

    private static int ReadInt24(ReadOnlySpan<byte> source, int offset)
    {
        var value = source[offset] | (source[offset + 1] << 8) | (source[offset + 2] << 16);
        if ((value & 0x800000) != 0)
        {
            value |= unchecked((int)0xFF000000);
        }

        return value;
    }

    private static short ToPcm16(float sample)
    {
        if (sample > 1f)
        {
            sample = 1f;
        }
        else if (sample < -1f)
        {
            sample = -1f;
        }

        return (short)(sample * 32767f);
    }

    /// <summary>Применение усиления (громкости) к PCM16 на месте.</summary>
    public static void ApplyVolume(Span<byte> pcm16, int volumePercent)
    {
        if (volumePercent is >= 100 or < 0 || pcm16.Length < 2)
        {
            if (volumePercent <= 0)
            {
                pcm16.Clear();
            }

            return;
        }

        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(pcm16);
        var factor = volumePercent / 100f;
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)(samples[i] * factor);
        }
    }

    /// <summary>Микширование двух потоков PCM16 одинакового формата (наложение).</summary>
    public static void MixInto(Span<byte> destination, ReadOnlySpan<byte> source)
    {
        var destinationSamples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(destination);
        var sourceSamples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(source);
        var count = Math.Min(destinationSamples.Length, sourceSamples.Length);
        for (var i = 0; i < count; i++)
        {
            var sum = destinationSamples[i] + sourceSamples[i];
            destinationSamples[i] = (short)Math.Clamp(sum, short.MinValue, short.MaxValue);
        }
    }
}

using RemoteControl.Core.Util;

#pragma warning disable CS0618 // legacy-код v1 законно ссылается на собственные типы

// === Протокол RemoteControl v1 — LEGACY (obsolete) ========================================
// Заморожен: раскладки кадров и пакетов менять нельзя, пока обмен идёт через него.
// Новый протокол — src\RemoteControl.Core\Protocol\V2, описание — docs\PROTOCOL.md.
// ==========================================================================================
namespace RemoteControl.Core.Protocol.V1;

/// <summary>Описание одного монитора в координатах виртуального рабочего стола.</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class MonitorDto
{
    public int Index { get; set; }
    public string DeviceName { get; set; } = string.Empty;
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool IsPrimary { get; set; }
    public int Dpi { get; set; } = 96;

    public override string ToString()
        => $"[{Index}] {DeviceName} {Width}x{Height} @({X},{Y}){(IsPrimary ? " (основной)" : string.Empty)}";
}

/// <summary>Сведения об экране сервера и текущем рабочем столе.</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class ScreenInfoDto
{
    public int VirtualX { get; set; }
    public int VirtualY { get; set; }
    public int VirtualWidth { get; set; }
    public int VirtualHeight { get; set; }

    /// <summary>true — захватывается весь виртуальный стол (все мониторы), false — только выбранный.</summary>
    public bool CaptureAllMonitors { get; set; } = true;

    /// <summary>-1 = все мониторы.</summary>
    public int ActiveMonitorIndex { get; set; } = -1;

    /// <summary>Имя входного рабочего стола: Default, Winlogon, Winlogon (UAC) и т. п.</summary>
    public string DesktopName { get; set; } = "Default";

    /// <summary>Признак защищённого рабочего стола (UAC/вход в систему).</summary>
    public bool IsSecureDesktop { get; set; }

    public List<MonitorDto> Monitors { get; set; } = [];

    public int Width => CaptureAllMonitors || ActiveMonitorIndex < 0
        ? VirtualWidth
        : Monitors.FirstOrDefault(m => m.Index == ActiveMonitorIndex)?.Width ?? VirtualWidth;

    public int Height => CaptureAllMonitors || ActiveMonitorIndex < 0
        ? VirtualHeight
        : Monitors.FirstOrDefault(m => m.Index == ActiveMonitorIndex)?.Height ?? VirtualHeight;

    public int OriginX => CaptureAllMonitors || ActiveMonitorIndex < 0
        ? VirtualX
        : Monitors.FirstOrDefault(m => m.Index == ActiveMonitorIndex)?.X ?? VirtualX;

    public int OriginY => CaptureAllMonitors || ActiveMonitorIndex < 0
        ? VirtualY
        : Monitors.FirstOrDefault(m => m.Index == ActiveMonitorIndex)?.Y ?? VirtualY;
}

/// <summary>Настройки качества передаваемой картинки.</summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public sealed class QualityProfileDto
{
    public string Preset { get; set; } = QualityPresets.Balanced;

    /// <summary>Качество JPEG, 10..95.</summary>
    public int JpegQuality { get; set; } = 70;

    /// <summary>Масштаб изображения, 0.25..1.0.</summary>
    public double Scale { get; set; } = 1.0;

    /// <summary>Предел частоты кадров, 1..60.</summary>
    public int MaxFps { get; set; } = 20;

    /// <summary>Сторона тайла детекции изменений: 32, 64 или 128.</summary>
    public int TileSize { get; set; } = 64;

    /// <summary>Передавать только изменившиеся области (иначе всегда полный кадр).</summary>
    public bool OnlyChangedRegions { get; set; } = true;

    /// <summary>Период принудительного полного кадра, мс (0 — не слать).</summary>
    public int FullFrameIntervalMs { get; set; } = 3000;

    /// <summary>Подстраивать качество под целевой битрейт.</summary>
    public bool AdaptiveBitrate { get; set; } = true;

    /// <summary>Целевой битрейт, кбит/с.</summary>
    public int TargetKbps { get; set; } = 8000;

    /// <summary>Глубина цвета: 32 (полная) или 16 (ускоренная, экономичнее).</summary>
    public int ColorBits { get; set; } = 32;

    /// <summary>Рисовать курсор мыши поверх кадра.</summary>
    public bool DrawCursor { get; set; } = true;

    public QualityProfileDto Clone() => (QualityProfileDto)MemberwiseClone();

    public void Normalize()
    {
        JpegQuality = Math.Clamp(JpegQuality, 10, 95);
        Scale = Math.Clamp(Scale, 0.25, 1.0);
        MaxFps = Math.Clamp(MaxFps, 1, 60);
        TileSize = TileSize is 32 or 64 or 128 ? TileSize : 64;
        FullFrameIntervalMs = Math.Clamp(FullFrameIntervalMs, 0, 60_000);
        TargetKbps = Math.Clamp(TargetKbps, 256, 200_000);
        ColorBits = ColorBits == 16 ? 16 : 32;
    }

    public static QualityProfileDto FromPreset(string preset) => preset switch
    {
        QualityPresets.Low => new QualityProfileDto
        {
            Preset = QualityPresets.Low,
            JpegQuality = 45,
            Scale = 0.5,
            MaxFps = 10,
            TileSize = 64,
            TargetKbps = 1500,
            ColorBits = 16,
        },
        QualityPresets.Medium => new QualityProfileDto
        {
            Preset = QualityPresets.Medium,
            JpegQuality = 60,
            Scale = 0.75,
            MaxFps = 15,
            TileSize = 64,
            TargetKbps = 4000,
        },
        QualityPresets.High => new QualityProfileDto
        {
            Preset = QualityPresets.High,
            JpegQuality = 80,
            Scale = 1.0,
            MaxFps = 25,
            TileSize = 64,
            TargetKbps = 12000,
        },
        QualityPresets.Maximum => new QualityProfileDto
        {
            Preset = QualityPresets.Maximum,
            JpegQuality = 92,
            Scale = 1.0,
            MaxFps = 60,
            TileSize = 64,
            TargetKbps = 40000,
            OnlyChangedRegions = true,
            FullFrameIntervalMs = 5000,
        },
        QualityPresets.Text => new QualityProfileDto
        {
            Preset = QualityPresets.Text,
            JpegQuality = 90,
            Scale = 1.0,
            MaxFps = 8,
            TileSize = 32,
            TargetKbps = 6000,
            OnlyChangedRegions = true,
            ColorBits = 32,
        },
        QualityPresets.Lan => new QualityProfileDto
        {
            Preset = QualityPresets.Lan,
            JpegQuality = 88,
            Scale = 1.0,
            MaxFps = 30,
            TileSize = 64,
            TargetKbps = 25000,
            AdaptiveBitrate = false,
        },
        _ => new QualityProfileDto { Preset = QualityPresets.Balanced },
    };
}

[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public static class QualityPresets
{
    public const string Low = "low";
    public const string Medium = "medium";
    public const string Balanced = "balanced";
    public const string High = "high";
    public const string Maximum = "maximum";
    public const string Text = "text";
    public const string Lan = "lan";
    public const string Custom = "custom";

    public static readonly string[] All =
        [Low, Medium, Balanced, High, Maximum, Text, Lan, Custom];
}

/// <summary>Один закодированный прямоугольник кадра.</summary>
public readonly struct EncodedTile(int x, int y, int width, int height, byte[] data)
{
    public int X { get; } = x;
    public int Y { get; } = y;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Data { get; } = data;

    public int DataLength => Data.Length;
}

/// <summary>
/// Бинарный кадр видео: заголовок + набор JPEG-прямоугольников.
/// Прямоугольники заданы в координатах уже масштабированного изображения.
/// </summary>
[Obsolete("Протокол RemoteControl v1 (legacy): оставлен для совместимости с уже установленными серверами и агентами. Новый код работает через RemoteControl.Core.Protocol.V2.")]
public static class VideoFramePacket
{
    public const int HeaderBytes = 44;
    public const int TileHeaderBytes = 20;

    [Flags]
    public enum VideoFlags
    {
        None = 0,

        /// <summary>Полный кадр (все прямоугольники, предыдущее изображение не нужно).</summary>
        KeyFrame = 1,

        /// <summary>Разрешение/раскладка изменились — клиент должен сбросить буфер.</summary>
        GeometryChanged = 2,

        /// <summary>Курсор нарисован внутри изображения.</summary>
        HasCursor = 4,
    }

    public static void Encode(PooledBufferWriter writer, int frameId, VideoFlags flags, int srcX, int srcY,
        int srcWidth, int srcHeight, int imageWidth, int imageHeight, double scale, List<EncodedTile> tiles)
    {
        writer.WriteInt32(frameId);
        writer.WriteInt32((int)flags);
        writer.WriteInt32(srcX);
        writer.WriteInt32(srcY);
        writer.WriteInt32(srcWidth);
        writer.WriteInt32(srcHeight);
        writer.WriteInt32(imageWidth);
        writer.WriteInt32(imageHeight);
        writer.WriteDouble(scale);
        writer.WriteInt32(tiles.Count);

        foreach (var tile in tiles)
        {
            writer.WriteInt32(tile.X);
            writer.WriteInt32(tile.Y);
            writer.WriteInt32(tile.Width);
            writer.WriteInt32(tile.Height);
            writer.WriteInt32(tile.DataLength);
            writer.Write(tile.Data);
        }
    }
}

/// <summary>Читатель бинарного видеокадра.</summary>
public ref struct VideoFrameReader(ReadOnlySpan<byte> payload)
{
    private readonly ReadOnlySpan<byte> _payload = payload;
    private int _offset;

    public int FrameId { get; private set; }
    public VideoFramePacket.VideoFlags Flags { get; private set; }
    public int SourceX { get; private set; }
    public int SourceY { get; private set; }
    public int SourceWidth { get; private set; }
    public int SourceHeight { get; private set; }
    public int ImageWidth { get; private set; }
    public int ImageHeight { get; private set; }
    public double Scale { get; private set; }
    public int TileCount { get; private set; }

    public bool ReadHeader()
    {
        if (_payload.Length < VideoFramePacket.HeaderBytes)
        {
            return false;
        }

        FrameId = ReadInt32();
        Flags = (VideoFramePacket.VideoFlags)ReadInt32();
        SourceX = ReadInt32();
        SourceY = ReadInt32();
        SourceWidth = ReadInt32();
        SourceHeight = ReadInt32();
        ImageWidth = ReadInt32();
        ImageHeight = ReadInt32();
        Scale = ReadDouble();
        TileCount = ReadInt32();
        return TileCount >= 0;
    }

    public bool TryReadTile(out EncodedTile tile)
    {
        tile = default;
        if (_offset + VideoFramePacket.TileHeaderBytes > _payload.Length)
        {
            return false;
        }

        var x = ReadInt32();
        var y = ReadInt32();
        var w = ReadInt32();
        var h = ReadInt32();
        var len = ReadInt32();
        if (len < 0 || _offset + len > _payload.Length)
        {
            return false;
        }

        var data = _payload.Slice(_offset, len).ToArray();
        _offset += len;
        tile = new EncodedTile(x, y, w, h, data);
        return true;
    }

    private int ReadInt32()
    {
        var value = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(_payload[_offset..]);
        _offset += 4;
        return value;
    }

    private double ReadDouble()
    {
        var value = System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(_payload[_offset..]);
        _offset += 8;
        return value;
    }
}

using RemoteControl.Core.Protocol.V2.Enums;

namespace RemoteControl.Core.Protocol.V2.Commands.CommandData;

/// <summary>
/// Настройка передачи данных: частота кадров, степень сжатия, частота курсора и прочее.
/// <c>null</c> в свойстве означает «поле не задано»: при отправке оно не уходит на провод,
/// при приёме остаётся неизменным. Именно это и даёт правилу «не обновлять то, что не
/// пришло» — сервер применяет только присланные поля.
/// </summary>
/// <remarks>
/// Расширяемость: каждое поле уходит парой «идентификатор + длина значения + значение»
/// (TLV). Новое поле — это новый <see cref="TransferConfigField"/> и новый код в
/// <see cref="WriteFields"/>; старые стороны такое поле пропустят по длине, ничего не
/// сломав. В отличие от «дописывать в конец и обрывать по концу данных», порядок полей
/// здесь не важен, можно прислать одно поле из середины набора, и добавление поля в
/// середину не ломает разбор. Цена — по два байта на поле, а команда отправляется редко.
/// </remarks>
public sealed class TransferConfig
{
    public const int MinFrameRate = 1;
    public const int MaxFrameRate = 60;
    public const int MinJpegQuality = 10;
    public const int MaxJpegQuality = 95;
    public const int MinScalePercent = 25;
    public const int MaxScalePercent = 100;
    public const int MinCursorRate = 1;
    public const int MaxCursorRate = 60;
    public const int MinKeyFrameIntervalMs = 0;
    public const int MaxKeyFrameIntervalMs = 60_000;
    public const int MinTargetKbps = 256;
    public const int MaxTargetKbps = 200_000;

    /// <summary>Допустимые размеры тайла детекции изменений.</summary>
    public static readonly int[] TileSizes = [32, 64, 128];

    /// <summary>Частота кадров, кадров в секунду.</summary>
    public int? FrameRate { get; set; }

    /// <summary>Качество JPEG (степень сжатия).</summary>
    public int? JpegQuality { get; set; }

    /// <summary>Масштаб картинки, проценты.</summary>
    public int? ScalePercent { get; set; }

    /// <summary>Частота передачи координат курсора, раз в секунду.</summary>
    public int? CursorRate { get; set; }

    /// <summary>Передавать ли координаты курсора.</summary>
    public bool? CursorEnabled { get; set; }

    /// <summary>Сторона тайла детекции изменений, пикселей.</summary>
    public int? TileSize { get; set; }

    /// <summary>Передавать только изменившиеся области.</summary>
    public bool? OnlyChangedRegions { get; set; }

    /// <summary>Период принудительного опорного кадра, миллисекунды.</summary>
    public int? KeyFrameIntervalMs { get; set; }

    /// <summary>Целевой битрейт, кбит/с.</summary>
    public int? TargetKbps { get; set; }

    /// <summary>Глубина цвета: 32 или 16 бит.</summary>
    public int? ColorBits { get; set; }

    /// <summary>
    /// Настройка по умолчанию: 20 кадров/с, JPEG 70, полный масштаб, курсор 10 раз в секунду,
    /// только изменившиеся области, опорный кадр раз в 3 секунды, 8 Мбит/с, 32 бита.
    /// </summary>
    public static TransferConfig CreateDefault() => new()
    {
        FrameRate = 20,
        JpegQuality = 70,
        ScalePercent = 100,
        CursorRate = 10,
        CursorEnabled = true,
        TileSize = 64,
        OnlyChangedRegions = true,
        KeyFrameIntervalMs = 3000,
        TargetKbps = 8000,
        ColorBits = 32,
    };

    /// <summary>Ни одного заданного поля: такая настройка ничего не меняет.</summary>
    public bool IsEmpty => FieldCount == 0;

    /// <summary>Сколько полей задано.</summary>
    public int FieldCount
    {
        get
        {
            var count = 0;
            foreach (var _ in Fields())
            {
                count++;
            }

            return count;
        }
    }

    public TransferConfig Clone() => (TransferConfig)MemberwiseClone();

    /// <summary>
    /// Применяет к себе заданные поля другого набора. Поля, которых в источнике нет,
    /// остаются как были — это и есть «не обновлять неполученное».
    /// </summary>
    /// <returns>Сколько полей изменено.</returns>
    public int ApplyFrom(TransferConfig source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var changed = 0;

        if (source.FrameRate is { } frameRate)
        {
            FrameRate = frameRate;
            changed++;
        }

        if (source.JpegQuality is { } jpegQuality)
        {
            JpegQuality = jpegQuality;
            changed++;
        }

        if (source.ScalePercent is { } scale)
        {
            ScalePercent = scale;
            changed++;
        }

        if (source.CursorRate is { } cursorRate)
        {
            CursorRate = cursorRate;
            changed++;
        }

        if (source.CursorEnabled is { } cursorEnabled)
        {
            CursorEnabled = cursorEnabled;
            changed++;
        }

        if (source.TileSize is { } tileSize)
        {
            TileSize = tileSize;
            changed++;
        }

        if (source.OnlyChangedRegions is { } onlyChanged)
        {
            OnlyChangedRegions = onlyChanged;
            changed++;
        }

        if (source.KeyFrameIntervalMs is { } keyFrameInterval)
        {
            KeyFrameIntervalMs = keyFrameInterval;
            changed++;
        }

        if (source.TargetKbps is { } targetKbps)
        {
            TargetKbps = targetKbps;
            changed++;
        }

        if (source.ColorBits is { } colorBits)
        {
            ColorBits = colorBits;
            changed++;
        }

        return changed;
    }

    /// <summary>
    /// Приводит заданные поля к допустимым значениям. Непригодное заменяется ближайшим
    /// допустимым и попадает в список отказов — клиент должен узнать, что его настройка
    /// не применилась как есть.
    /// </summary>
    public void Clamp(List<ConfigRejection>? rejected = null)
    {
        ClampField(TransferConfigField.FrameRate, MinFrameRate, MaxFrameRate, rejected);
        ClampField(TransferConfigField.JpegQuality, MinJpegQuality, MaxJpegQuality, rejected);
        ClampField(TransferConfigField.ScalePercent, MinScalePercent, MaxScalePercent, rejected);
        ClampField(TransferConfigField.CursorRate, MinCursorRate, MaxCursorRate, rejected);
        ClampField(TransferConfigField.KeyFrameIntervalMs, MinKeyFrameIntervalMs, MaxKeyFrameIntervalMs, rejected);
        ClampField(TransferConfigField.TargetKbps, MinTargetKbps, MaxTargetKbps, rejected);

        if (TileSize is { } tileSize && Array.IndexOf(TileSizes, tileSize) < 0)
        {
            TileSize = 64;
            rejected?.Add(new ConfigRejection(TransferConfigField.TileSize, ConfigRejectReason.OutOfRange));
        }

        if (ColorBits is { } colorBits && colorBits is not (16 or 32))
        {
            ColorBits = 32;
            rejected?.Add(new ConfigRejection(TransferConfigField.ColorBits, ConfigRejectReason.OutOfRange));
        }
    }

    private void ClampField(TransferConfigField field, int min, int max, List<ConfigRejection>? rejected)
    {
        var value = field switch
        {
            TransferConfigField.FrameRate => FrameRate,
            TransferConfigField.JpegQuality => JpegQuality,
            TransferConfigField.ScalePercent => ScalePercent,
            TransferConfigField.CursorRate => CursorRate,
            TransferConfigField.KeyFrameIntervalMs => KeyFrameIntervalMs,
            TransferConfigField.TargetKbps => TargetKbps,
            _ => null,
        };

        if (value is not { } current)
        {
            return;
        }

        var clamped = Math.Clamp(current, min, max);
        if (clamped == current)
        {
            return;
        }

        switch (field)
        {
            case TransferConfigField.FrameRate:
                FrameRate = clamped;
                break;
            case TransferConfigField.JpegQuality:
                JpegQuality = clamped;
                break;
            case TransferConfigField.ScalePercent:
                ScalePercent = clamped;
                break;
            case TransferConfigField.CursorRate:
                CursorRate = clamped;
                break;
            case TransferConfigField.KeyFrameIntervalMs:
                KeyFrameIntervalMs = clamped;
                break;
            case TransferConfigField.TargetKbps:
                TargetKbps = clamped;
                break;
        }

        rejected?.Add(new ConfigRejection(field, ConfigRejectReason.OutOfRange));
    }

    /// <summary>Записывает только заданные поля: число полей, затем пары «идентификатор, длина, значение».</summary>
    public void WriteFields(CommandWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        var buffer = new CommandWriter();
        var count = 0;

        foreach (var (field, bytes) in Fields())
        {
            buffer.WriteByte((byte)field);
            buffer.WriteByte((byte)bytes.Length);
            buffer.WriteBytesRaw(bytes);
            count++;
        }

        writer.WriteByte((byte)count);
        writer.WriteBytesRaw(buffer.ToArray());
    }

    /// <summary>
    /// Читает набор полей. Неизвестные идентификаторы и значения неподходящей длины
    /// пропускаются (с записью в <paramref name="ignored"/>), а не ломают разбор: так старый
    /// сервер принимает настройку от нового клиента и наоборот.
    /// </summary>
    public static bool TryReadFields(CommandReader reader, out TransferConfig config,
        List<ConfigRejection>? ignored = null)
    {
        config = new TransferConfig();

        if (!reader.TryReadByte(out var count))
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if (!reader.TryReadByte(out var rawField) || !reader.TryReadByte(out var length) ||
                !reader.TryReadRaw(length, out var value))
            {
                return false;
            }

            var field = (TransferConfigField)rawField;
            if (!TryApplyValue(config, field, value))
            {
                ignored?.Add(new ConfigRejection(field,
                    Enum.IsDefined(field) ? ConfigRejectReason.BadValue : ConfigRejectReason.UnknownField));
            }
        }

        return true;
    }

    private static bool TryApplyValue(TransferConfig config, TransferConfigField field, ReadOnlySpan<byte> value)
    {
        switch (field)
        {
            case TransferConfigField.FrameRate when value.Length == 1:
                config.FrameRate = value[0];
                return true;

            case TransferConfigField.JpegQuality when value.Length == 1:
                config.JpegQuality = value[0];
                return true;

            case TransferConfigField.ScalePercent when value.Length == 1:
                config.ScalePercent = value[0];
                return true;

            case TransferConfigField.CursorRate when value.Length == 1:
                config.CursorRate = value[0];
                return true;

            case TransferConfigField.CursorEnabled when value.Length == 1:
                config.CursorEnabled = value[0] != 0;
                return true;

            case TransferConfigField.TileSize when value.Length == 1:
                config.TileSize = value[0];
                return true;

            case TransferConfigField.OnlyChangedRegions when value.Length == 1:
                config.OnlyChangedRegions = value[0] != 0;
                return true;

            case TransferConfigField.KeyFrameIntervalMs when value.Length == 2:
                config.KeyFrameIntervalMs = value[0] | (value[1] << 8);
                return true;

            case TransferConfigField.TargetKbps when value.Length == 4:
                config.TargetKbps = value[0] | (value[1] << 8) | (value[2] << 16) | (value[3] << 24);
                return true;

            case TransferConfigField.ColorBits when value.Length == 1:
                config.ColorBits = value[0];
                return true;

            default:
                return false;
        }
    }

    /// <summary>Заданные поля в виде пар «идентификатор, значение в байтах».</summary>
    private List<(TransferConfigField Field, byte[] Bytes)> Fields()
    {
        var fields = new List<(TransferConfigField, byte[])>(10);

        if (FrameRate is { } frameRate)
        {
            fields.Add((TransferConfigField.FrameRate, [(byte)frameRate]));
        }

        if (JpegQuality is { } jpegQuality)
        {
            fields.Add((TransferConfigField.JpegQuality, [(byte)jpegQuality]));
        }

        if (ScalePercent is { } scale)
        {
            fields.Add((TransferConfigField.ScalePercent, [(byte)scale]));
        }

        if (CursorRate is { } cursorRate)
        {
            fields.Add((TransferConfigField.CursorRate, [(byte)cursorRate]));
        }

        if (CursorEnabled is { } cursorEnabled)
        {
            fields.Add((TransferConfigField.CursorEnabled, [(byte)(cursorEnabled ? 1 : 0)]));
        }

        if (TileSize is { } tileSize)
        {
            fields.Add((TransferConfigField.TileSize, [(byte)tileSize]));
        }

        if (OnlyChangedRegions is { } onlyChanged)
        {
            fields.Add((TransferConfigField.OnlyChangedRegions, [(byte)(onlyChanged ? 1 : 0)]));
        }

        if (KeyFrameIntervalMs is { } keyFrameInterval)
        {
            fields.Add((TransferConfigField.KeyFrameIntervalMs,
                [(byte)(keyFrameInterval & 0xFF), (byte)((keyFrameInterval >> 8) & 0xFF)]));
        }

        if (TargetKbps is { } targetKbps)
        {
            fields.Add((TransferConfigField.TargetKbps,
            [
                (byte)(targetKbps & 0xFF),
                (byte)((targetKbps >> 8) & 0xFF),
                (byte)((targetKbps >> 16) & 0xFF),
                (byte)((targetKbps >> 24) & 0xFF),
            ]));
        }

        if (ColorBits is { } colorBits)
        {
            fields.Add((TransferConfigField.ColorBits, [(byte)colorBits]));
        }

        return fields;
    }

    public override string ToString()
    {
        var parts = new List<string>(10);
        if (FrameRate is { } frameRate)
        {
            parts.Add($"кадры {frameRate}/с");
        }

        if (JpegQuality is { } quality)
        {
            parts.Add($"JPEG {quality}");
        }

        if (ScalePercent is { } scale)
        {
            parts.Add($"масштаб {scale}%");
        }

        if (CursorRate is { } cursorRate)
        {
            parts.Add($"курсор {cursorRate}/с");
        }

        if (CursorEnabled is { } cursorEnabled)
        {
            parts.Add(cursorEnabled ? "курсор вкл" : "курсор выкл");
        }

        if (TileSize is { } tileSize)
        {
            parts.Add($"тайл {tileSize}");
        }

        if (OnlyChangedRegions is { } onlyChanged)
        {
            parts.Add(onlyChanged ? "только изменения" : "полный кадр");
        }

        if (KeyFrameIntervalMs is { } interval)
        {
            parts.Add($"опорный кадр {interval} мс");
        }

        if (TargetKbps is { } kbps)
        {
            parts.Add($"{kbps} кбит/с");
        }

        if (ColorBits is { } bits)
        {
            parts.Add($"{bits} бита");
        }

        return parts.Count == 0 ? "настройка не задана" : string.Join(", ", parts);
    }
}

/// <summary>Поле настройки, которое сервер не принял как есть.</summary>
/// <param name="Field">Идентификатор поля.</param>
/// <param name="Reason">Почему значение не применено (или применено не как прислано).</param>
public readonly record struct ConfigRejection(TransferConfigField Field, ConfigRejectReason Reason)
{
    public override string ToString() => $"{Field}: {Reason}";
}

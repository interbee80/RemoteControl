namespace RemoteControl.Core.Video;

/// <summary>
/// Один монитор рабочего стола: положение, размер, DPI и признак основного.
/// </summary>
/// <remarks>
/// Раньше тип жил в описании протокола v1. Протокол удалён, а сведения о мониторах нужны самому
/// захвату экрана — поэтому они здесь, рядом с ним, без привязки к обмену по сети.
/// </remarks>
public sealed class MonitorInfo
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

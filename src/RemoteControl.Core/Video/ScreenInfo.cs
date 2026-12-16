namespace RemoteControl.Core.Video;

/// <summary>
/// Сведения об экране сервера: виртуальный стол, мониторы и текущий рабочий стол.
/// </summary>
/// <remarks>
/// Раньше тип жил в описании протокола v1 и был помечен устаревшим, хотя им пользуется захват
/// экрана и в v2. Протокол v1 удалён, тип остался нужным — теперь он часть видеоподсистемы, а не
/// сетевого обмена.
/// </remarks>
public sealed class ScreenInfo
{
    public int VirtualX { get; set; }

    public int VirtualY { get; set; }

    public int VirtualWidth { get; set; }

    public int VirtualHeight { get; set; }

    /// <summary>true — захватывается весь виртуальный стол (все мониторы), false — только выбранный.</summary>
    public bool CaptureAllMonitors { get; set; } = true;

    /// <summary>-1 — все мониторы.</summary>
    public int ActiveMonitorIndex { get; set; } = -1;

    /// <summary>Имя входного рабочего стола: Default, Winlogon, Secure Desktop и т. п.</summary>
    public string DesktopName { get; set; } = "Default";

    /// <summary>Признак защищённого рабочего стола (UAC, экран входа).</summary>
    public bool IsSecureDesktop { get; set; }

    public List<MonitorInfo> Monitors { get; set; } = [];

    public int Width => CaptureAllMonitors || ActiveMonitorIndex < 0
        ? VirtualWidth
        : Monitors.FirstOrDefault(monitor => monitor.Index == ActiveMonitorIndex)?.Width ?? VirtualWidth;

    public int Height => CaptureAllMonitors || ActiveMonitorIndex < 0
        ? VirtualHeight
        : Monitors.FirstOrDefault(monitor => monitor.Index == ActiveMonitorIndex)?.Height ?? VirtualHeight;

    public int OriginX => CaptureAllMonitors || ActiveMonitorIndex < 0
        ? VirtualX
        : Monitors.FirstOrDefault(monitor => monitor.Index == ActiveMonitorIndex)?.X ?? VirtualX;

    public int OriginY => CaptureAllMonitors || ActiveMonitorIndex < 0
        ? VirtualY
        : Monitors.FirstOrDefault(monitor => monitor.Index == ActiveMonitorIndex)?.Y ?? VirtualY;
}

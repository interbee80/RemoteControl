using System.Drawing;
using System.Runtime.InteropServices;
using RemoteControl.Core.Diagnostics;
using RemoteControl.Core.Protocol.V1;
using RemoteControl.Core.Win32;
using static RemoteControl.Core.Win32.Win32Types;
#pragma warning disable CS0618 // протокол v1 (legacy): файл ещё работает через старый протокол, перевод на v2 — в AGENTS.md

namespace RemoteControl.Core.Video;

/// <summary>Перечисление мониторов и параметров виртуального рабочего стола.</summary>
public static class ScreenInfoProvider
{
    /// <summary>Текущая конфигурация экранов (в координатах виртуального рабочего стола).</summary>
    public static ScreenInfoDto Query(bool captureAllMonitors = true, int activeMonitorIndex = -1)
    {
        var info = new ScreenInfoDto
        {
            CaptureAllMonitors = captureAllMonitors,
            ActiveMonitorIndex = activeMonitorIndex,
        };

        var monitors = new List<MonitorDto>();
        try
        {
            User32.MonitorEnumProc callback = (IntPtr hMonitor, IntPtr hdcMonitor, ref RECT monitorRect, IntPtr data) =>
            {
                var monitorInfo = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (User32.GetMonitorInfo(hMonitor, ref monitorInfo))
                {
                    monitors.Add(new MonitorDto
                    {
                        Index = monitors.Count,
                        DeviceName = monitorInfo.szDevice,
                        X = monitorInfo.rcMonitor.Left,
                        Y = monitorInfo.rcMonitor.Top,
                        Width = monitorInfo.rcMonitor.Width,
                        Height = monitorInfo.rcMonitor.Height,
                        IsPrimary = (monitorInfo.dwFlags & MONITORINFOF_PRIMARY) != 0,
                    });
                }

                return true;
            };

            User32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Log.Warn($"Не удалось перечислить мониторы: {ex.Message}", nameof(ScreenInfoProvider));
        }

        // DPI по каждому монитору (для корректного сопоставления координат).
        foreach (var monitor in monitors)
        {
            try
            {
                var point = new POINT(monitor.X + (monitor.Width / 2), monitor.Y + (monitor.Height / 2));
                var handle = User32.MonitorFromPoint(point, MONITOR_DEFAULTTONEAREST);
                if (handle != IntPtr.Zero &&
                    ShCore.GetDpiForMonitor(handle, ShCore.MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0)
                {
                    monitor.Dpi = (int)dpiX;
                }
            }
            catch
            {
                // DPI — необязательная информация
            }
        }

        info.Monitors = monitors;

        var virtualX = User32.GetSystemMetrics(SM_XVIRTUALSCREEN);
        var virtualY = User32.GetSystemMetrics(SM_YVIRTUALSCREEN);
        var virtualWidth = User32.GetSystemMetrics(SM_CXVIRTUALSCREEN);
        var virtualHeight = User32.GetSystemMetrics(SM_CYVIRTUALSCREEN);

        if (virtualWidth <= 0 || virtualHeight <= 0)
        {
            virtualWidth = User32.GetSystemMetrics(SM_CXSCREEN);
            virtualHeight = User32.GetSystemMetrics(SM_CYSCREEN);
            virtualX = 0;
            virtualY = 0;
        }

        if (virtualWidth <= 0 || virtualHeight <= 0)
        {
            virtualWidth = 1024;
            virtualHeight = 768;
        }

        info.VirtualX = virtualX;
        info.VirtualY = virtualY;
        info.VirtualWidth = virtualWidth;
        info.VirtualHeight = virtualHeight;

        var desktop = DesktopAccess.QueryInputDesktop();
        info.DesktopName = desktop.Name;
        info.IsSecureDesktop = desktop.IsSecure;

        if (monitors.Count > 0 && activeMonitorIndex >= 0 &&
            !monitors.Any(m => m.Index == activeMonitorIndex))
        {
            info.ActiveMonitorIndex = -1;
            info.CaptureAllMonitors = true;
        }

        return info;
    }

    /// <summary>Прямоугольник захвата для указанной конфигурации.</summary>
    public static Rectangle CaptureRectangle(ScreenInfoDto info)
        => new(info.OriginX, info.OriginY, Math.Max(1, info.Width), Math.Max(1, info.Height));

    /// <summary>Сравнение двух конфигураций (чтобы понять, что нужно обновить клиентов).</summary>
    public static bool IsSameGeometry(ScreenInfoDto? left, ScreenInfoDto? right)
        => left is not null && right is not null &&
           left.VirtualX == right.VirtualX && left.VirtualY == right.VirtualY &&
           left.VirtualWidth == right.VirtualWidth && left.VirtualHeight == right.VirtualHeight &&
           left.CaptureAllMonitors == right.CaptureAllMonitors &&
           left.ActiveMonitorIndex == right.ActiveMonitorIndex &&
           string.Equals(left.DesktopName, right.DesktopName, StringComparison.OrdinalIgnoreCase);
}

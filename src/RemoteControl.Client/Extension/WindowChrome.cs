using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RemoteControl.Client.Extension;

/// <summary>
/// Тёмный заголовок окна. Палитра клиента тёмная, а системный заголовок Windows
/// по умолчанию светлый — окно выглядит «отрезанным» от содержимого.
/// Атрибут DWM включается для каждого окна отдельно: в Windows 11 это 20,
/// в Windows 10 (17763+) — 19. На более старых системах вызов просто ничего не делает.
/// </summary>
public static partial class WindowChrome
{
    private const string Dll = "dwmapi.dll";

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;

    /// <summary>Ошибка вызова DWM — ожидаемый результат на старых системах, а не сбой.</summary>
    private const int S_OK = 0;

    [DllImport(Dll)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// Включить тёмный заголовок. Вызывается из конструктора окна: пока окно не показано,
    /// HWND ещё не существует, поэтому атрибут ставится сразу после его создания
    /// (SourceInitialized); для уже открытого окна — немедленно.
    /// </summary>
    public static void UseDarkTitleBar<T>(this T window) 
        where T : Window
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            return;
        }

        if (window.IsLoaded)
        {
            Apply(new WindowInteropHelper(window).Handle);
            return;
        }

        window.SourceInitialized += (_, _) => Apply(new WindowInteropHelper(window).Handle);
    }

    private static void Apply(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var enabled = 1;
        var result = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
        if (result != S_OK)
        {
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, ref enabled, sizeof(int));
        }
    }
}

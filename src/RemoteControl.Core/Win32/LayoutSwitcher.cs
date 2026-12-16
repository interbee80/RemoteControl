using System.Globalization;
using RemoteControl.Core.Diagnostics;

namespace RemoteControl.Core.Win32;

/// <summary>
/// Переключение раскладки в процессе клиента.
/// </summary>
/// <remarks>
/// Зачем это нужно: перехват клавиатуры подавляет комбинацию смены языка локально, поэтому
/// собственная раскладка клиента не переключается — человек нажимает Alt+Shift, а символы
/// продолжают считаться в прежней раскладке. Мы переключаем её сами: берём следующий язык из
/// списка установленных для пользователя и делаем его активным для потока, в котором считается
/// символ.
/// </remarks>
public static class LayoutSwitcher
{
    /// <summary>Текущая раскладка потока — та, в которой считаются символы.</summary>
    public static string CurrentName()
    {
        try
        {
            var layout = User32.GetKeyboardLayout(0);
            var culture = new CultureInfo((int)(layout.ToInt64() & 0xFFFF));
            return culture.Name.Length > 0 ? culture.Name : $"0x{layout.ToInt64() & 0xFFFF:X4}";
        }
        catch (Exception ex)
        {
            Log.Debug($"Раскладка не определена: {ex.Message}", nameof(LayoutSwitcher));
            return "?";
        }
    }

    /// <summary>
    /// Делает активной следующую раскладку из установленных и возвращает её название.
    /// Возвращает прежнюю, если переключить не удалось.
    /// </summary>
    public static string SwitchToNext()
    {
        var current = CurrentName();
        try
        {
            var count = User32.GetKeyboardLayoutList(0, null);
            if (count <= 1)
            {
                return current;
            }

            var layouts = new IntPtr[count];
            var filled = User32.GetKeyboardLayoutList(count, layouts);
            if (filled <= 1)
            {
                return current;
            }

            var active = User32.GetKeyboardLayout(0);
            var index = Array.IndexOf(layouts, active);
            var next = layouts[(index + 1) % filled];
            if (User32.ActivateKeyboardLayout(next, 0) == IntPtr.Zero)
            {
                Log.Debug("ActivateKeyboardLayout не сработала", nameof(LayoutSwitcher));
                return current;
            }

            var name = new CultureInfo((int)(next.ToInt64() & 0xFFFF)).Name;
            Log.Info($"Раскладка клиента переключена: {current} → {name}", nameof(LayoutSwitcher));
            return name.Length > 0 ? name : current;
        }
        catch (Exception ex)
        {
            Log.Warn($"Переключить раскладку не удалось: {ex.Message}", nameof(LayoutSwitcher));
            return current;
        }
    }
}
